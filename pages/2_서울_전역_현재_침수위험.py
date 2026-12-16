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
        found = _osm(q2) or _osm(q)
        out += sorted(found, key=lambda h: not any(ch.isdigit() for ch in h["name"]))   # 번지까지 찾은 결과를 먼저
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



# ---------------------------------------------------------------- 공통 표시 부품
HEX = ["#2e9e5b", "#f2c230", "#f07c1e", "#d6312b"]
ACTIONS = {
    "낮음": ["지금은 특별히 할 일이 없습니다. 비 예보가 있으면 이 화면과 재난문자를 확인하세요."],
    "주의": ["물막이판·모래주머니가 어디 있는지 확인하세요.", "귀중품과 전기제품을 바닥에서 높은 곳으로 옮기세요.",
             "창문 앞·출입구 배수구가 막혀 있지 않은지 살피세요."],
    "경고": ["물막이판(차수판)을 설치하세요.", "대피할 곳(지상층·이웃집·주민센터)과 길을 정해 두세요.",
             "두꺼비집(차단기) 위치를 확인하고, 물이 들어오면 내리세요."],
    "위험": ["바로 지상층이나 높은 곳으로 대피하세요.", "물이 문 앞까지 차면 문이 안 열릴 수 있습니다. 망설이지 말고 나가세요.",
             "갇히면 119에 전화하세요."],
}


def badge(grade, big=False):
    color = HEX[GRADE.index(grade)] if grade in GRADE else "#9a9a9a"
    size = "1.35rem" if big else "0.85rem"
    return (f"<span style='background:{color};color:white;border-radius:6px;padding:2px 10px;"
            f"font-weight:700;font-size:{size}'>{grade}</span>")


def legend():
    chips = " ".join(f"<span style='display:inline-block;width:10px;height:10px;border-radius:50%;background:{c};"
                     f"margin:0 4px 0 10px'></span>{g}" for g, c in zip(GRADE, HEX))
    st.markdown(f"<div style='font-size:0.85rem'>{chips}"
                "<span style='display:inline-block;width:12px;height:12px;border-radius:50%;border:2px solid #293b46;"
                "margin:0 4px 0 14px'></span>위험 지대 (지하차도·역 출입구 등)</div>", unsafe_allow_html=True)


# ---------------------------------------------------------------- 사이드바: 무엇을 볼지
from src.seoul.engine import EVENTS  # noqa: E402

opts = {"live": "지금 (실시간)", **{k: f"과거 호우: {e['name']}" for k, e in EVENTS.items()}}
sb = st.sidebar
sb.header("보는 자료")
mode = sb.selectbox("시점", list(opts), format_func=opts.get, label_visibility="collapsed")
if mode == "live":
    o = A.L.snap
    if not HAS_LIVE:
        st.warning("현재 판정에 필요한 서울 열린데이터광장·기상청 인증키가 설정되지 않았습니다. 왼쪽에서 과거 호우를 선택하세요.")
        st.stop()
    if o is None:
        st.warning(f"현재 판정을 만들지 못했습니다 ({A.L.status.get('state')}: {', '.join(A.L.status.get('errors') or [])}). 잠시 뒤 다시 시도합니다.")
        st.stop()
else:
    load_event(mode)
    o = A.EV[mode]
times = o["times"]
default = next((i for i, t in enumerate(times) if t.strftime("%H:%M") == "21:00"), len(times) - 1) if mode != "live" else 0
if mode == "live":
    fmt = lambda i: f"지금 {times[i]:%H:%M}" if i == 0 else f"{i * 10}분 뒤 {times[i]:%H:%M} (예보)"  # noqa: E731
else:
    fmt = lambda i: times[i].strftime("%m월 %d일 %H:%M")  # noqa: E731
step = sb.select_slider("시각" + (" (오른쪽은 기상청 예보로 계산한 앞으로 60분)" if mode == "live" else ""),
                        options=list(range(len(times))), value=default, format_func=fmt)
sb.header("지도 표시")
gu = sb.selectbox("자치구", ["서울 전체"] + list(S.gu_names))
only = sb.checkbox("주의 이상만 표시", value=True, help="끄면 '낮음' 건물까지 모두 표시합니다 (느려질 수 있음).")
show_spot = sb.checkbox("위험 지대 표시", value=True)
sb.header("자료 상태")
if mode == "live":
    st_ = A.L.status
    sb.caption(f"판정 기준 시각 {o['times'][0]:%m월 %d일 %H:%M} · 계산 {(st_.get('updated') or '-')[11:]} · 10분마다 갱신  \n"
               f"강우량계 {st_.get('gauges', 0)}곳 · 기상청 예보 {st_.get('forecast', 0)}개 구")
    for e in st_.get("errors") or []:
        sb.warning(e)
    if sb.button("지금 다시 계산", width="stretch"):
        with st.spinner("서울시·기상청 자료를 다시 받는 중…"):
            A.L.cycle()
        st.rerun()
else:
    sb.caption(EVENTS[mode]["note"])
sb.caption("참고 지표이며 침수 확률이 아닙니다. 공식 재난문자를 우선하세요.")

lv = o["level"][step]
cnt = np.bincount(lv + 1, minlength=5)

# ---------------------------------------------------------------- 1. 제목과 지금 상황 한 줄
st.title("서울 반지하 침수 위험")
when = fmt(step) if mode == "live" else f"{EVENTS[mode]['name']} · {fmt(step)}"
worst = next((g for g, n in zip(["위험", "경고", "주의"], [cnt[4], cnt[3], cnt[2]]) if n), None)
if worst:
    msg = (f"**{when}** — 서울 반지하 후보 {S.n:,}동 중 **위험 {cnt[4]:,} · 경고 {cnt[3]:,} · 주의 {cnt[2]:,}동**. "
           f"가장 높은 등급은 '{worst}'입니다. 아래에서 주소를 검색하거나 지도에서 건물을 눌러 확인하세요.")
    (st.error if worst == "위험" else st.warning)(msg)
else:
    st.success(f"**{when}** — 서울 반지하 후보 {S.n:,}동이 모두 '낮음'입니다. 지금은 침수 걱정이 크지 않습니다.")

if mode == "live":
    r = rain_now()
    if r:
        top = ", ".join(f"{n} {v:.1f}mm" for v, n in r["wet"][:3])
        upto = r["last"] - __import__("datetime").timedelta(minutes=10)
        st.caption(f"현재 강우 ({upto:%H:%M}까지 최근 1시간, 서울시 강우량계 {r['n']}곳): "
                   + (f"비가 온 곳 {len(r['wet'])}곳 · 많은 곳 {top}" if r["wet"] else "비가 온 강우량계 없음"))
        if r["wet"] and r["wet"][0][0] < 3 and not worst:
            with st.expander("비가 오는데 왜 '낮음'인가요?"):
                st.markdown("1시간 강우가 **3mm 미만**이고, 하수관이 **70% 넘게 차지 않았으며**, 건물 앞 물이 **문턱을 넘지 않으면** "
                            "'낮음'으로 판정합니다 (판정 규칙 5). 약한 비는 하수관이 감당할 수 있어 반지하로 물이 들어오지 않는다고 봅니다.")

# ---------------------------------------------------------------- 2. 우리 집·동네 찾기
NEAR_M = 30          # 검색 위치에서 이 거리 안의 반지하 후보를 '그 건물'로 봄
SHOW_M = 100         # 이 거리 안이면 가장 가까운 후보의 판정을 바로 보여 줌
AROUND_M = 200       # 주변 요약 반경
hit = None
sc1, sc2 = st.columns([3, 2])
q = sc1.text_input("우리 집·동네 찾기", placeholder="도로명 주소가 가장 정확합니다 · 예: 관악구 신림로 330, 신림역, 봉천동",
                   max_chars=60).strip()
if q:
    with st.spinner("주소를 찾는 중…"):
        res, err = geocode(q)
    if err:
        st.error("주소 검색 서비스에 연결하지 못했습니다. 잠시 뒤 다시 시도하세요.")
    elif not res:
        st.warning("서울에서 찾지 못했습니다. 도로명 주소(예: 관악구 신림로 330)나 역·건물 이름으로 검색해 보세요.")
    else:
        pick = sc2.selectbox(f"검색 결과 {len(res)}건", range(len(res)), format_func=lambda j: res[j]["name"])
        hit = res[pick]
        d = nearest(hit["lng"], hit["lat"])
        hit["bld"] = int(d.argmin())
        hit["dist"] = float(d[hit["bld"]])
        hit["exact"] = any(ch.isdigit() for ch in hit["name"])     # 번지·건물번호까지 찾은 결과 (동 이름만이면 건물을 고르지 않음)
        near = d <= AROUND_M
        hit["n"], hit["nc"] = int(near.sum()), np.bincount(lv[near] + 1, minlength=5)

# ---------------------------------------------------------------- 3. 등급별 건수
c = st.columns(5 if cnt[0] else 4)
for j, (lab, n, hlp) in enumerate([("위험", cnt[4], "지금 대피가 필요한 수준"), ("경고", cnt[3], "차수판 설치·대피 준비"),
                                   ("주의", cnt[2], "비가 오고 물이 고이기 시작"), ("낮음", cnt[1], "침수 걱정 적음"),
                                   ("판정 불가", cnt[0], "자료가 모자라 판정하지 못함")][:len(c)]):
    c[j].metric(lab, f"{n:,}동", help=hlp)

# ---------------------------------------------------------------- 4. 지도 (왼쪽) + 고른 곳 설명 (오른쪽)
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

layers = [pdk.Layer("ScatterplotLayer", P[["i", "lng", "lat", "r", "g", "b", "grade", "gu", "name"]], id="bld",
                    get_position="[lng, lat]", get_fill_color="[r, g, b, 200]", get_radius=14,
                    radius_min_pixels=1.2, radius_max_pixels=6, pickable=True)]
sl = o["spot_level"][step]
if show_spot:
    D = spots().copy()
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

left, right = st.columns([3, 2], gap="medium")
with left:
    legend()
    ev = st.pydeck_chart(pdk.Deck(layers=layers, initial_view_state=view, map_style="light", tooltip=tip),
                         on_select="rerun", selection_mode="single-object", height=600, key=mkey)
    st.caption("점을 누르면 오른쪽에 판정 근거와 행동 요령이 나옵니다."
               + (f" 파란 점은 검색 위치, 파란 원은 주변 {AROUND_M}m (이 안은 '낮음' 건물도 표시)." if hit else ""))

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

with right:
    if hit:                                          # 검색한 곳 주변 요약
        nc = hit["nc"]
        if hit["n"]:
            st.markdown(f"**{hit['name']}** 주변 {AROUND_M}m  \n반지하 후보 **{hit['n']:,}동** — "
                        f"위험 {nc[4]} · 경고 {nc[3]} · 주의 {nc[2]} · 낮음 {nc[1]}" + (f" · 판정 불가 {nc[0]}" if nc[0] else ""))
        else:
            st.markdown(f"**{hit['name']}** 주변 {AROUND_M}m 안에는 반지하 후보 건물이 없습니다 "
                        f"(가장 가까운 후보 {hit['dist']:.0f}m).")
        st.divider()

    if kind is None:                                 # 아무것도 고르지 않았을 때: 사용법 + 지금 주의할 곳
        st.subheader("이렇게 보세요")
        st.markdown("1. 위 **우리 집·동네 찾기**에 주소를 넣거나\n"
                    "2. 지도에서 **점**(반지하 건물)이나 **테두리 원**(위험 지대)을 누르세요.\n"
                    "3. 왼쪽 **시각** 막대로 " + ("앞으로 60분 예보를" if mode == "live" else "호우 진행을") + " 볼 수 있습니다.")
        hot = lv >= 1
        if hot.any():
            st.subheader("주의 이상 건물이 많은 자치구")
            gi = pd.DataFrame({"자치구": S.gu[hot], "등급": lv[hot]})
            t = gi.groupby("자치구").등급.agg(주의이상="size", 위험=lambda v: int((v == 3).sum()), 경고=lambda v: int((v == 2).sum()))
            t = t.sort_values(["위험", "경고", "주의이상"], ascending=False).head(6).rename(columns={"주의이상": "주의 이상(동)"})
            st.dataframe(t[["주의 이상(동)", "경고", "위험"]], width="stretch")
            st.caption("자치구를 왼쪽 '자치구'에서 고르면 그 구로 지도가 이동합니다.")
        st.subheader("위험 지대 등급")
        order = np.argsort(-sl, kind="stable")[:6]
        rows = [{"등급": GRADE[sl[j]] if sl[j] >= 0 else "판정 불가", "장소": S.spots[j]["name"]} for j in order]
        st.dataframe(pd.DataFrame(rows), hide_index=True, width="stretch")
        with st.expander("등급은 무엇을 뜻하나요?"):
            for g in GRADE:
                st.markdown(badge(g) + " " + ACTIONS[g][0], unsafe_allow_html=True)
    else:
        from src.seoul import llm  # noqa: E402
        with _lock:
            facts, d = A._place(kind, mode, step, idx)
        x = llm.fallback(facts)
        st.markdown(f"### {d['title']}")
        st.markdown(badge(d["grade"], big=True) + f"&nbsp; <span style='color:#555'>{fmt(step)} 기준</span>",
                    unsafe_allow_html=True)
        if by_search and kind == "building":
            if hit["dist"] <= NEAR_M:
                st.caption(f"검색한 주소 위치의 반지하 후보입니다 ({hit['dist']:.0f}m).")
            else:
                st.warning(f"검색한 주소의 건물은 반지하 후보 목록에 없습니다. {hit['dist']:.0f}m 떨어진 "
                           "**가장 가까운 반지하 후보**의 판정입니다.")
        st.markdown(f"**{x['summary']}**")
        st.markdown("**지금 할 일**")
        for a in ACTIONS.get(d["grade"], x["actions"]):
            st.markdown(f"- {a}")
        st.markdown("**이렇게 판정한 이유**")
        for r in x["reasons"]:
            st.markdown(f"- {r}")
        s = d["series"]
        df = pd.DataFrame({"시각": pd.to_datetime(times), "계산 물 깊이 (cm)": s["depth_cm"], "1시간 강우 (mm)": s["rain60"]}).set_index("시각")
        st.line_chart(df, height=200)
        with st.expander("자세한 자료"):
            rows = [(facts["labels"][k], v) for k, v in facts["values"].items() if k != "place"]
            rows += list(d["info"].items())
            if d["sewer"]["station"]:
                rows.append(("가까운 하수관 수위계", f"{d['sewer']['station']} ({d['sewer']['dist_m']}m)"))
            st.dataframe(pd.DataFrame(rows, columns=["항목", "값"]), hide_index=True, width="stretch")
            st.caption(x["caution"] + f" · 신뢰도 {d['confidence']}: {d['confidence_note']}")

# ---------------------------------------------------------------- 5. 판정 방법·자료 출처
st.divider()
with st.expander("판정 방법과 자료 출처"):
    st.markdown(f"- 대상: 서울 25개 구 반지하 후보 {S.n:,}동, 위험 지대 {len(S.spots)}곳\n"
                "- 판정 v0.3: 지형·하수관 수위·강우로 계산한 점수를 서울시 침수흔적도로 보정하고, 자치구 침수예보 기준과 결합\n"
                "- '주의' 이상은 비(1시간 3mm 이상)나 물이 있을 때만, '경고' 이상은 자치구 강우가 서울시 침수예보 기준을 넘을 때만 나옵니다.\n"
                "- 자료: 서울 열린데이터광장(강우량·하수관로 수위·침수흔적도), 기상청 초단기예보, 국토교통부 건축물대장 · "
                "주소 검색 © NAVER 또는 OpenStreetMap contributors · 배경지도 © CARTO")
