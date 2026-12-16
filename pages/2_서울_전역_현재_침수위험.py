"""Streamlit Community Cloud용 서울 전역 반지하 침수 위험 화면 (src/seoul 판정 엔진을 그대로 부른다).

- 과거 호우 2건(2022-08-08, 2025-08-13): 미리 계산한 결과(GitHub Release 자료)를 내려받아 보여 준다.
- 실시간: Secrets에 SEOUL_OPEN_API_KEY·KMA_API_KEY가 있으면 10분마다 다시 판정 (앱이 깨어 있는 동안).
- 클릭 설명은 공개 앱이라 LLM을 부르지 않고 코드가 정한 기본 문장만 쓴다 (API 요금 없음).
인증키는 Streamlit 화면의 Secrets에만 넣는다. 저장소에는 키가 없다.
"""
import os
import time
from pathlib import Path

os.environ["TZ"] = "Asia/Seoul"            # 서울시·기상청 자료는 한국 시간
if hasattr(time, "tzset"):
    time.tzset()

import streamlit as st  # noqa: E402

KEYS = ("SEOUL_OPEN_API_KEY", "KMA_API_KEY", "NAVER_MAP_CLIENT_ID", "NAVER_MAP_CLIENT_SECRET")
for k in KEYS:
    try:
        if k in st.secrets:
            os.environ[k] = str(st.secrets[k])
    except Exception:                       # secrets.toml이 없으면 (로컬 실행) .env 사용
        pass

import logging  # noqa: E402
import threading  # noqa: E402

import numpy as np  # noqa: E402
import pandas as pd  # noqa: E402
import pydeck as pdk  # noqa: E402

logging.getLogger("httpx").setLevel(logging.WARNING)    # 요청 주소에 인증키가 들어 있어 기록하지 않음

from src.config import DATA, settings  # noqa: E402

for k in KEYS:
    if os.environ.get(k):
        setattr(settings, k.lower(), os.environ[k])
HAS_LIVE = bool(settings.seoul_open_api_key and settings.kma_api_key)     # Secrets(클라우드) 또는 .env(로컬)
LIVE_EVERY_S = 600

RELEASE = "https://github.com/yunsu0429-netizen/sillim-flood-alert/releases/download/seoul-data-v1/"
FILES = ("static.npz", "hotspots.json", "ev_20220808.npz", "ev_20250813.npz")
OUT = DATA / "seoul_web"
GRADE = ["낮음", "주의", "경고", "위험"]
COLORS = [[46, 158, 91], [242, 194, 48], [240, 124, 30], [214, 49, 43]]
NONE = [154, 154, 154]

st.set_page_config(page_title="서울 반지하 침수 위험", page_icon="🌧️", layout="wide")


# ---------------------------------------------------------------- 자료·엔진 (프로세스당 한 번)
def _download():
    import httpx
    OUT.mkdir(parents=True, exist_ok=True)
    for f in FILES:
        p = OUT / f
        if p.exists() and p.stat().st_size > 0:
            continue
        tmp = p.with_suffix(p.suffix + ".part")
        with httpx.stream("GET", RELEASE + f, follow_redirects=True, timeout=300) as r:
            r.raise_for_status()
            with open(tmp, "wb") as fh:
                for chunk in r.iter_bytes(1 << 20):
                    fh.write(chunk)
        tmp.replace(p)
    later = time.time() + 60                 # 계산 결과 저장본을 입력 자료보다 새것으로 (다시 계산하지 않게)
    for f in FILES:
        if f.startswith("ev_"):
            os.utime(OUT / f, (later, later))


@st.cache_resource(show_spinner="판정 자료를 내려받고 엔진을 준비하는 중입니다 (처음 한 번, 1~2분)…")
def runtime():
    _download()
    from src.seoul import app as A
    from src.seoul.engine import EVENTS, Engine
    from src.seoul.live import Live
    A.E = Engine()
    A.L = Live(A.E)
    if HAS_LIVE:
        A.L.cycle()                          # 첫 화면부터 현재 판정이 보이게 한 번은 바로 계산

        def loop():                          # 앱이 깨어 있는 동안 10분마다 다시 수집·판정
            while True:
                time.sleep(LIVE_EVERY_S)
                A.L.cycle()
        threading.Thread(target=loop, daemon=True, name="seoul-live").start()
    return A, threading.Lock()


A, _lock = runtime()
S = A.E.S


@st.cache_resource(show_spinner="과거 호우 판정 결과를 읽는 중…")
def load_event(k):                           # 과거 호우는 고를 때만 메모리에 올린다
    A.EV[k] = A.E.replay(k)
    return True


def rain_now():
    """서울시 강우량계 최근 1시간 강우 (Live가 받아 둔 10분 자료)."""
    from datetime import timedelta
    rain = dict(A.L.rain)
    if not rain:
        return None
    last = max(t for _, t in rain)
    tot = {}
    for (name, t), v in rain.items():
        if t > last - timedelta(hours=1):
            tot[name] = tot.get(name, 0.0) + v
    wet = sorted(((v, n) for n, v in tot.items() if v > 0), reverse=True)
    return {"last": last, "n": len(tot), "wet": wet}


OSM_UA = "sillim-flood-alert/1.0 (+https://github.com/yunsu0429-netizen/sillim-flood-alert)"
_osm_lock = threading.Lock()
_osm_last = [0.0]


def _osm(q):
    """OpenStreetMap Nominatim (인증키 없음, 초당 1회 이하로만 부름). 도로명 주소·장소명은 잘 찾고 지번은 동 단위까지."""
    import httpx
    with _osm_lock:
        time.sleep(max(0.0, 1.1 - (time.time() - _osm_last[0])))
        r = httpx.get("https://nominatim.openstreetmap.org/search", timeout=10,
                      params={"q": q, "format": "jsonv2", "limit": 5, "countrycodes": "kr",
                              "viewbox": "126.76,37.70,127.19,37.42", "bounded": 1},
                      headers={"User-Agent": OSM_UA, "Accept-Language": "ko"})
        _osm_last[0] = time.time()
    r.raise_for_status()
    out = []
    for h in r.json():
        parts = [p.strip() for p in h["display_name"].split(",")]
        parts = [p for p in parts if p != "대한민국" and not (p.isdigit() and len(p) == 5)]     # 나라·우편번호 빼기
        out.append({"name": " ".join(reversed(parts)), "lng": float(h["lon"]), "lat": float(h["lat"])})
    return out


@st.cache_data(ttl=24 * 3600, show_spinner=False, max_entries=500)     # 메모리에만 둠 (저장하지 않음)
def geocode(q):
    """주소·장소 검색. 네이버 키가 있으면 네이버, 없거나 실패하면 OpenStreetMap. 위험 지대 이름도 함께 찾음."""
    out = [{"name": f"[위험 지대] {s['name']}", "lng": s["lng"], "lat": s["lat"], "spot": j}
           for j, s in enumerate(S.spots) if q.replace(" ", "") in s["name"].replace(" ", "")][:3]
    from src.geo import naver
    err = None
    if naver.enabled():
        try:
            for h in naver.geocode(q if q.startswith("서울") else "서울특별시 " + q)[:5]:
                if h["address"] and "서울" in h["address"]:
                    out.append({"name": h["road"] or h["address"], "lng": h["lng"], "lat": h["lat"]})
            return out, None
        except Exception as e:           # noqa: BLE001
            err = type(e).__name__
    try:
        q2 = q if "서울" in q else "서울 " + q
        out += _osm(q2) or _osm(q)
    except Exception as e:               # noqa: BLE001
        err = type(e).__name__
    return out, (err if not out else None)


def nearest(lng, lat):
    d = np.hypot((S.lng - lng) * 88.3, (S.lat - lat) * 111.0) * 1000      # m (서울 위도 근사)
    return d


@st.cache_data
def points():
    return pd.DataFrame({"i": np.arange(S.n), "name": "반지하 후보", "lng": S.lng.astype(float).round(6), "lat": S.lat.astype(float).round(6), "gu": S.gu})


@st.cache_data
def spots():
    return pd.DataFrame([{"i": j, "name": s["name"], "kind": s["kind"], "gu": s["gu"], "lng": s["lng"], "lat": s["lat"]}
                         for j, s in enumerate(S.spots)])


# ---------------------------------------------------------------- 화면
st.title("서울 반지하 침수 위험")
st.caption(f"서울 25개 구 반지하 후보 {S.n:,}동과 위험 지대 {len(S.spots)}곳 · 판정 v0.3 (침수흔적도 보정 + 자치구 침수예보 결합). "
           "참고 지표이며 침수 확률이 아닙니다. 공식 재난문자를 우선하세요.")

from src.seoul.engine import EVENTS  # noqa: E402

opts = {"live": "현재 (실시간)", **{k: e["name"] for k, e in EVENTS.items()}}
sb = st.sidebar
mode = sb.selectbox("보는 자료", list(opts), format_func=opts.get)
if mode == "live":
    o = A.L.snap
    if not HAS_LIVE:
        st.warning("현재 판정에 필요한 서울 열린데이터광장·기상청 인증키가 설정되지 않았습니다. 왼쪽에서 과거 호우를 선택하세요.")
        st.stop()
    if o is None:
        st.warning(f"현재 판정을 만들지 못했습니다 ({A.L.status.get('state')}: {', '.join(A.L.status.get('errors') or [])}). 잠시 뒤 다시 시도합니다.")
        st.stop()
    st_ = A.L.status
    sb.caption(f"현재 판정 {o['times'][0]:%m월 %d일 %H:%M} · 계산 {(st_.get('updated') or '-')[11:]} · 10분마다 갱신\n\n"
               f"강우량계 {st_.get('gauges', 0)}곳 · 기상청 예보 {st_.get('forecast', 0)}개 구 (이후 60분은 예보 강우로 계산)")
    for e in st_.get("errors") or []:
        sb.warning(e)
    r = rain_now()
    if r:
        top = ", ".join(f"{n} {v:.1f}mm" for v, n in r["wet"][:3])
        msg = (f"**현재 강우** (서울시 강우량계 {r['n']}곳, {r['last'] - __import__('datetime').timedelta(minutes=10):%H:%M}까지 최근 1시간): "
               + (f"비가 온 곳 **{len(r['wet'])}곳**, 많은 곳 {top}" if r["wet"] else "비가 온 강우량계 없음"))
        if r["wet"] and r["wet"][0][0] < 3:
            msg += ("  \n1시간 강우가 3mm 미만이고 하수관이 차지 않았으며 건물 앞 물이 문턱을 넘지 않으면 '낮음'으로 판정합니다 (판정 규칙 5). "
                    "비가 오고 있어도 이 조건이면 '낮음'으로 나옵니다.")
        st.info(msg)
    if sb.button("지금 다시 계산"):
        with st.spinner("서울시·기상청 자료를 다시 받는 중…"):
            A.L.cycle()
        st.rerun()
else:
    load_event(mode)
    o = A.EV[mode]
    sb.caption(EVENTS[mode]["note"])
times = o["times"]
default = next((i for i, t in enumerate(times) if t.strftime("%H:%M") == "21:00"), len(times) - 1) if mode != "live" else 0
if mode == "live":
    fmt = lambda i: f"지금 {times[i]:%H:%M}" if i == 0 else f"{i * 10}분 뒤 {times[i]:%H:%M} (예보)"  # noqa: E731
else:
    fmt = lambda i: times[i].strftime("%m월 %d일 %H:%M")  # noqa: E731
step = sb.select_slider("시각", options=list(range(len(times))), value=default, format_func=fmt)

gus = ["서울 전체"] + list(S.gu_names)
gu = sb.selectbox("자치구", gus)
only = sb.checkbox("주의 이상만 표시", value=True)
show_spot = sb.checkbox("위험 지대 표시", value=True)

lv = o["level"][step]

# ---------------------------------------------------------------- 주소 검색
NEAR_M = 30          # 검색 위치에서 이 거리 안의 반지하 후보를 '그 건물'로 봄
SHOW_M = 100         # 이 거리 안이면 가장 가까운 후보의 판정을 바로 보여 줌
AROUND_M = 200       # 주변 요약 반경
hit = None
q = st.text_input("주소·장소 검색", placeholder="예: 관악구 신림로 330, 신림역, 봉천동 (도로명 주소가 가장 정확합니다)",
                  max_chars=60).strip()
if q:
    with st.spinner("주소를 찾는 중…"):
        res, err = geocode(q)
    if err:
        st.error("주소 검색 서비스에 연결하지 못했습니다. 잠시 뒤 다시 시도하세요.")
    elif not res:
        st.warning("서울에서 찾지 못했습니다. 도로명 주소(예: 관악구 신림로 330)나 역·건물 이름으로 검색해 보세요.")
    else:
        pick = st.selectbox("검색 결과", range(len(res)), format_func=lambda j: res[j]["name"]) if len(res) > 1 else 0
        hit = res[pick]
        d = nearest(hit["lng"], hit["lat"])
        hit["bld"] = int(d.argmin())
        hit["dist"] = float(d[hit["bld"]])
        hit["exact"] = any(ch.isdigit() for ch in hit["name"])     # 번지·건물번호까지 찾은 결과 (동 이름만이면 건물을 고르지 않음)
        near = d <= AROUND_M
        nc = np.bincount(lv[near] + 1, minlength=5)
        if near.any():
            st.success(f"**{hit['name']}** 주변 {AROUND_M}m 반지하 후보 **{int(near.sum()):,}동** — "
                       f"위험 {nc[4]} · 경고 {nc[3]} · 주의 {nc[2]} · 낮음 {nc[1]}"
                       + (f" · 판정 불가 {nc[0]}" if nc[0] else "")
                       + ("" if hit["dist"] <= NEAR_M or "spot" in hit or not hit["exact"] else
                          f"  \n검색 위치 {NEAR_M}m 안에는 반지하 후보가 없습니다 (가장 가까운 후보 {hit['dist']:.0f}m)."))
        else:
            st.info(f"**{hit['name']}** 주변 {AROUND_M}m 안에 반지하 후보 건물이 없습니다 (가장 가까운 후보 {hit['dist']:.0f}m).")

cnt = np.bincount(lv + 1, minlength=5)
c = st.columns(5)
for j, (lab, n) in enumerate(zip(["위험", "경고", "주의", "낮음", "판정 불가"], [cnt[4], cnt[3], cnt[2], cnt[1], cnt[0]])):
    c[j].metric(lab, f"{n:,}동")

P = points().copy()
P["level"] = lv
col = np.array([NONE] + COLORS, dtype=np.uint8)[lv + 1]
P["r"], P["g"], P["b"] = col[:, 0], col[:, 1], col[:, 2]
P["grade"] = np.array(["판정 불가"] + GRADE)[lv + 1]
keep = np.ones(len(P), bool)
if only:
    keep &= P.level.to_numpy() >= 1
if gu != "서울 전체":
    keep &= P.gu.to_numpy() == gu
if hit:                                  # 검색한 곳 주변은 '낮음'까지 모두 보여 줌
    keep |= nearest(hit["lng"], hit["lat"]) <= 600
P = P[keep]
if hit:
    view = pdk.ViewState(longitude=hit["lng"], latitude=hit["lat"], zoom=16.3)
elif gu != "서울 전체":
    m = S.gu == gu
    view = pdk.ViewState(longitude=float(np.median(S.lng[m])), latitude=float(np.median(S.lat[m])), zoom=12.3)
else:
    view = pdk.ViewState(longitude=126.98, latitude=37.55, zoom=10.3)

layers = [pdk.Layer("ScatterplotLayer", P[["i", "lng", "lat", "r", "g", "b", "grade", "gu"]], id="bld", get_position="[lng, lat]",
                    get_fill_color="[r, g, b, 200]", get_radius=14, radius_min_pixels=1.2, radius_max_pixels=6, pickable=True)]
if show_spot:
    D = spots().copy()
    sl = o["spot_level"][step]
    sc = np.array([NONE] + COLORS, dtype=np.uint8)[sl + 1]
    D["r"], D["g"], D["b"] = sc[:, 0], sc[:, 1], sc[:, 2]
    D["grade"] = np.array(["판정 불가"] + GRADE)[sl + 1]
    layers.append(pdk.Layer("ScatterplotLayer", D, id="spot", get_position="[lng, lat]", get_fill_color="[r, g, b, 235]",
                            get_line_color=[41, 59, 70], line_width_min_pixels=2, stroked=True, get_radius=120,
                            radius_min_pixels=6, radius_max_pixels=14, pickable=True))
if hit:
    M = pd.DataFrame([{"lng": hit["lng"], "lat": hit["lat"], "name": hit["name"], "gu": "검색 위치", "grade": "-"}])
    layers += [pdk.Layer("ScatterplotLayer", M, id="pin_ring", get_position="[lng, lat]", get_fill_color=[30, 80, 200, 40],
                         get_line_color=[30, 80, 200], stroked=True, line_width_min_pixels=2, get_radius=AROUND_M),
               pdk.Layer("ScatterplotLayer", M, id="pin", get_position="[lng, lat]", get_fill_color=[30, 80, 200, 255],
                         get_line_color=[255, 255, 255], stroked=True, line_width_min_pixels=2, get_radius=6,
                         radius_min_pixels=7, pickable=True)]
tip = {"html": "<b>{gu}</b> {name}<br/>등급: <b>{grade}</b>", "style": {"fontSize": "13px"}}
mkey = "map-" + (f"{hit['lng']:.6f},{hit['lat']:.6f}" if hit else "all")     # 새로 검색하면 이전 클릭 선택을 지움
ev = st.pydeck_chart(pdk.Deck(layers=layers, initial_view_state=view, map_style="light", tooltip=tip),
                     on_select="rerun", selection_mode="single-object", height=620, key=mkey)
if hit:
    st.caption(f"파란 점: 검색 위치 · 파란 원: 주변 {AROUND_M}m. 검색한 곳 근처는 '낮음' 건물도 함께 표시합니다.")

# ---------------------------------------------------------------- 클릭한 곳 (없으면 검색한 곳)
sel = (getattr(ev, "selection", None) or {}).get("objects") or {}
kind, idx = None, None
if sel.get("spot"):
    kind, idx = "spot", int(sel["spot"][0]["i"])
elif sel.get("bld"):
    kind, idx = "building", int(sel["bld"][0]["i"])
elif hit and "spot" in hit:
    kind, idx = "spot", hit["spot"]
elif hit and hit["dist"] <= SHOW_M and hit["exact"]:
    kind, idx = "building", hit["bld"]
by_search = kind is not None and not sel
if kind is None:
    st.info("지도에서 건물(점)이나 위험 지대(테두리 있는 원)를 누르면 판정 근거와 행동 요령이 나옵니다.")
    st.stop()

from src.seoul import llm  # noqa: E402

with _lock:
    facts, d = A._place(kind, mode, step, idx)
x = llm.fallback(facts)
st.subheader(f"{d['title']} — {d['grade']}")
if by_search:
    if kind == "spot":
        st.caption(f"검색한 '{hit['name']}'입니다. 건물은 지도에서 점을 누르세요.")
    elif hit["dist"] <= NEAR_M:
        st.caption(f"검색한 '{hit['name']}' 위치의 반지하 후보입니다 ({hit['dist']:.0f}m). 다른 건물은 지도에서 점을 누르세요.")
    else:
        st.warning(f"검색한 주소의 건물은 반지하 후보 목록에 없습니다. 아래는 {hit['dist']:.0f}m 떨어진 **가장 가까운 반지하 후보**의 판정입니다. "
                   "다른 건물은 지도에서 점을 누르세요.")
a, b = st.columns([3, 2])
with a:
    st.markdown(f"**{x['summary']}**")
    for r in x["reasons"]:
        st.markdown(f"- {r}")
    st.markdown("**행동 요령**")
    for r in x["actions"]:
        st.markdown(f"- {r}")
    st.caption(x["caution"] + f" · 신뢰도 {d['confidence']}: {d['confidence_note']}")
    s = d["series"]
    df = pd.DataFrame({"시각": pd.to_datetime(times), "계산 수심 (cm)": s["depth_cm"], "1시간 강우 (mm)": s["rain60"]}).set_index("시각")
    st.line_chart(df, height=220)
with b:
    rows = [(facts["labels"][k], v) for k, v in facts["values"].items() if k != "place"]
    rows += list(d["info"].items())
    if d["sewer"]["station"]:
        rows.append(("가까운 하수관 수위계", f"{d['sewer']['station']} ({d['sewer']['dist_m']}m)"))
    st.dataframe(pd.DataFrame(rows, columns=["항목", "값"]), hide_index=True, use_container_width=True)
