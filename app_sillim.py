"""Streamlit Community Cloud용 신림동 반지하 침수 위험 대시보드 (판정 엔진을 직접 실행).

- 실시간: 서울시 강우량계·하수관 수위·기상청 초단기예보를 받아 10분마다 다시 판정 (앱이 깨어 있는 동안)
- 2022-08-08 사례: 실측 강우 재생
인증키는 Streamlit 화면의 Secrets(SEOUL_OPEN_API_KEY, KMA_API_KEY)에만 넣는다. 저장소에는 키가 없다.
공개 앱이라 이메일 알림 신청·개구부 입력은 받지 않는다 (개인정보를 저장하지 않음).
"""
import os
import tempfile
import time
from pathlib import Path

# 서울시·기상청 자료는 한국 시간(시간대 표기 없음) → 서버(UTC) 시간대를 맞춘다
os.environ["TZ"] = "Asia/Seoul"
if hasattr(time, "tzset"):
    time.tzset()

import streamlit as st  # noqa: E402

KEYS = ("SEOUL_OPEN_API_KEY", "KMA_API_KEY")
for k in KEYS:
    try:
        if k in st.secrets:
            os.environ[k] = str(st.secrets[k])   # Secrets를 바꾸면 다음 실행 때 바로 반영
    except Exception:          # secrets.toml이 없으면 (로컬 실행) .env 사용
        pass
os.environ["DB_PATH"] = str(Path(tempfile.gettempdir()) / "sillim_streamlit.db")   # 구독자 없는 빈 DB
os.environ["GMAIL_USER"] = ""
os.environ["GMAIL_APP_PASSWORD"] = ""
os.environ["NAVER_MAP_CLIENT_SECRET"] = ""

import logging  # noqa: E402

logging.getLogger("httpx").setLevel(logging.WARNING)   # 요청 URL에 인증키가 들어 있어 로그에 남기지 않음

import json  # noqa: E402
import threading  # noqa: E402
from datetime import datetime, timedelta  # noqa: E402

import numpy as np  # noqa: E402
import pandas as pd  # noqa: E402
import pydeck as pdk  # noqa: E402

from src.config import PROCESSED, load_params, settings  # noqa: E402

for k in KEYS:                 # 이미 불러온 설정 객체에도 반영 (앱 재시작 없이 키 변경 적용)
    if os.environ.get(k):
        setattr(settings, k.lower(), os.environ[k])
KEY_SIG = tuple(bool(os.environ.get(k)) for k in KEYS)

GRADE_KO = ["낮음", "주의", "경고", "위험"]
COLORS = [[46, 158, 91], [242, 194, 48], [240, 124, 30], [214, 49, 43]]
NONE = [154, 154, 154]
VERCEL_URL = os.environ.get("VERCEL_URL_PUBLIC", "")
try:
    VERCEL_URL = VERCEL_URL or str(st.secrets.get("VERCEL_URL_PUBLIC", ""))
except Exception:
    pass

st.set_page_config(page_title="신림동 반지하 침수 위험", page_icon="🌧️", layout="wide")


# ---------------------------------------------------------------- 엔진 (프로세스당 한 번)
@st.cache_resource(show_spinner="판정 엔진 준비 중 (처음 한 번, 약 1분)…")
def runtimes(key_sig):
    from src.alerts import subscriptions
    from src.api import main
    from src.api.runtime import LiveRuntime, ReplayRuntime
    subscriptions.init()
    params = load_params()
    live = LiveRuntime(params)
    main.live = live
    main._seed_openings()
    live.engine.set_openings(subscriptions.all_openings())
    replay = ReplayRuntime(params, live.engine.static)
    return live, replay, threading.Lock()


@st.cache_resource
def buildings():
    return json.loads((PROCESSED / "buildings_3d.json").read_text(encoding="utf-8"))


INPUTS_URL = "https://raw.githubusercontent.com/yunsu0429-netizen/sillim-flood-alert/live-data/live/inputs.json"


def load_mirror(live):
    """한국 공공 API가 해외 클라우드(Streamlit 서버)의 요청을 막을 때: GitHub Actions가 10분마다 받아 둔
    같은 원자료(강우계·하수관 수위·기상청 예보)를 가져와 이 앱의 DB에 넣는다. 판정은 이 앱이 직접 한다."""
    import httpx
    from src.alerts.subscriptions import conn
    from src.sources import seoul_api, sewer_api
    d = httpx.get(INPUTS_URL, params={"t": int(time.time() // 60)}, timeout=20).json()
    with conn() as c:
        c.executemany("INSERT OR IGNORE INTO rain_obs VALUES(?,?,?,?)", [(*r, d["exported_at"]) for r in d["rain_obs"]])
        c.executemany("INSERT OR IGNORE INTO sewer_obs VALUES(?,?,?,?)", [tuple(r) for r in d["sewer_obs"]])
    live.series, live.rain_info = seoul_api.load_series()
    live.sewer_obs = sewer_api.load_obs(datetime.now() - timedelta(hours=3))
    live.forecast_series = [(datetime.fromisoformat(t), v) for t, v in d["forecast"]]
    live.forecast_info = {**(d.get("forecast_info") or {}), "via": "GitHub Actions 수집분"}
    live.fetch_error = live.sewer_error = None
    live.mirror_at = d["exported_at"]


def live_refresh(live, lock, max_age_min=10):
    """마지막 판정이 10분 넘었으면 다시 수집·판정 (여러 사람이 동시에 열어도 한 번만).
    직접 수집이 실패하면 GitHub Actions가 받아 둔 원자료로 대신한다."""
    with lock:
        if live.snap is None or getattr(live, "stale", False) or                 (datetime.now() - live.snap.t).total_seconds() > max_age_min * 60:
            live._fetch_live()
            live._fetch_forecast()
            if live.fetch_error or not live.series or live.forecast_info.get("error"):
                try:
                    load_mirror(live)
                except Exception as e:
                    live.mirror_error = str(e)[:200]
            live._run_cycle(datetime.now())
            live.stale = False
    return live.snap


# ---------------------------------------------------------------- 화면 부품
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
    color = HEX[GRADE_KO.index(grade)] if grade in GRADE_KO else "#9a9a9a"
    size = "1.35rem" if big else "0.85rem"
    return (f"<span style='background:{color};color:white;border-radius:6px;padding:2px 10px;"
            f"font-weight:700;font-size:{size}'>{grade}</span>")


def legend(n_vul):
    chips = " ".join(f"<span style='display:inline-block;width:10px;height:10px;border-radius:2px;background:{c};"
                     f"margin:0 4px 0 10px'></span>{g}" for g, c in zip(GRADE_KO, HEX))
    st.markdown(f"<div style='font-size:0.85rem'>{chips}"
                "<span style='display:inline-block;width:10px;height:10px;border-radius:2px;background:#b4b6ba;"
                "margin:0 4px 0 10px'></span>반지하 후보 아님"
                "<span style='display:inline-block;width:12px;height:12px;border:2px solid #7b2cbf;"
                f"margin:0 4px 0 14px'></span>평상시 취약 {n_vul:,}동</div>", unsafe_allow_html=True)


# ---------------------------------------------------------------- 사이드바: 무엇을 볼지
live, replay, lock = runtimes(KEY_SIG)     # 키가 새로 생기면 엔진을 다시 만든다
B = buildings()
sb = st.sidebar
sb.header("보는 자료")
mode = sb.radio("시점", ["지금 (실시간 강우)", "2022-08-08 집중호우 다시 보기"], index=0, label_visibility="collapsed")
if mode.startswith("지금"):
    rt, snap = live, live_refresh(live, lock)
    sb.caption(f"판정 {snap.t:%m/%d %H:%M} · 10분마다 갱신" + ("" if all(KEY_SIG) else " · 인증키 없음(샘플 자료)"))
    if getattr(live, "mirror_at", None):
        sb.caption(f"자료: GitHub Actions 수집분 ({live.mirror_at[11:16]}) — 한국 공공 API가 이 서버의 직접 요청을 막아 대신 사용")
    if sb.button("지금 다시 판정", width="stretch"):
        live.stale = True
        st.rerun()
else:
    rt = replay
    times = [t.strftime("%H:%M") for t in replay.times]
    pick = sb.select_slider("재생 시각 (2022-08-08~09)", options=times, value="20:40")
    snap = replay.snaps[times.index(pick)]
    sb.caption("2022년 8월 8일 밤 신림동 반지하 인명 피해가 난 집중호우를 10분 단위로 다시 판정합니다.")
if VERCEL_URL:
    sb.markdown(f"[3D 지도 웹 버전 열기]({VERCEL_URL})")
sb.caption("참고 지표이며 침수 확률이 아닙니다. 공식 재난문자를 우선하세요.")

eng = rt.engine
rf = snap.ctx.rain[0]
grades = snap.grades
_c = eng.counts(grades)
gc = [_c["데이터 없음"], _c["낮음"], _c["주의"], _c["경고"], _c["위험"]]     # 판정 불가·낮음·주의·경고·위험
g = snap.ctx.gate

# ---------------------------------------------------------------- 1. 제목과 지금 상황 한 줄
st.title("신림동 반지하 침수 위험")
when = f"{snap.t:%m월 %d일 %H:%M}" + (" (2022-08-08 재생)" if rt is replay else " 현재")
rain = "" if rf is None else f" 최근 60분 강우 {rf['P60']:.0f}mm."
worst = next((k for k, n in zip(["위험", "경고", "주의"], [gc[4], gc[3], gc[2]]) if n), None)
if worst:
    (st.error if worst == "위험" else st.warning)(
        f"**{when}** — 신림동 반지하 후보 11,523동 중 **위험 {gc[4]:,} · 경고 {gc[3]:,} · 주의 {gc[2]:,}동**.{rain} "
        "오른쪽에서 우리 집 지번을 넣거나 지도에서 건물을 눌러 확인하세요.")
else:
    st.success(f"**{when}** — 신림동 반지하 후보가 모두 '낮음'입니다.{rain} 지금은 침수 걱정이 크지 않습니다.")

c = st.columns(5)
c[0].metric("위험", f"{gc[4]:,}동", help="지금 대피가 필요한 수준")
c[1].metric("경고", f"{gc[3]:,}동", help="차수판 설치·대피 준비")
c[2].metric("주의", f"{gc[2]:,}동", help="비가 오고 물이 고이기 시작")
c[3].metric("최근 60분 강우", "-" if rf is None else f"{rf['P60']:.0f} mm")
c[4].metric("관악구 침수예보 기준", "자료 없음" if g is None else ("넘음" if g[0] else "안 넘음"),
            help="관악구 강우량계가 서울시 침수예보 기준을 넘어야 '경고' 이상이 나옵니다.")

# ---------------------------------------------------------------- 2. 지도 (왼쪽) + 우리 집 (오른쪽)
vul = eng.vulnerable
left, right = st.columns([3, 2], gap="medium")
with right:
    st.subheader("우리 집 찾기")
    q = st.text_input("신림동 지번", value="419-1", placeholder="예: 419-1",
                      help="지번만 넣으세요. 지도에서 건물을 눌러도 됩니다.").strip().replace("신림동", "").strip()

rows = []
for b in B["buildings"]:
    gr = int(grades[b["id"]]) if b["b"] else -2
    col = (COLORS[gr] if gr >= 0 else NONE) + [220] if b["b"] else [180, 182, 186, 90]
    rows.append({"polygon": b["p"], "h": b["h"] + (b.get("bd") or 0), "color": col, "jibun": b["j"], "bid": b["id"],
                 "grade": GRADE_KO[gr] if gr >= 0 else ("데이터 없음" if gr == -1 else "반지하 아님")})
w, s_, e, n = B["meta"]["bounds"]
layer = pdk.Layer("PolygonLayer", rows, id="bld", get_polygon="polygon", get_elevation="h", get_fill_color="color",
                  extruded=True, pickable=True, auto_highlight=True)


# 평상시 취약 건물: 보라색 3D 윤곽선 (PathLayer로 그리면 이 지도에서 선이 화면 전체로 번져 와이어프레임으로 그림)
vrows = [{"polygon": b["p"], "h": b["h"] + (b.get("bd") or 0) + 0.3} for b in B["buildings"] if b["b"] and vul[b["id"]]]
vlayer = pdk.Layer("PolygonLayer", vrows, id="vul", get_polygon="polygon", get_elevation="h", extruded=True,
                   filled=False, wireframe=True, get_line_color=[123, 44, 191, 255], pickable=False)
view = pdk.ViewState(longitude=(w + e) / 2, latitude=(s_ + n) / 2, zoom=14, pitch=45, bearing=-20)
with left:
    legend(int(vul.sum()))
    ev = st.pydeck_chart(pdk.Deck(layers=[layer, vlayer], initial_view_state=view, map_style="light",
                                  tooltip={"text": "신림동 {jibun}\n{grade}"}),
                         on_select="rerun", selection_mode="single-object", height=560, key=f"map-{q}")
    st.caption("건물을 누르면 오른쪽에 그 건물의 판정이 나옵니다. 마우스 오른쪽 버튼(또는 Ctrl)으로 끌면 지도를 기울이거나 돌릴 수 있습니다.")

sel = ((getattr(ev, "selection", None) or {}).get("objects") or {}).get("bld") or []
if sel:
    q = sel[0]["jibun"]
with right:
    hit = eng.static[eng.static.jibun == q]
    if sel:
        st.caption(f"지도에서 고른 건물: 신림동 {q}")
    if not len(hit):
        st.info("해당 지번이 없습니다. 신림동 지번(예: 419-1)을 넣거나 지도에서 건물을 누르세요.")
    else:
        bid = int(hit.iloc[0].bid)
        r = eng.static.iloc[bid]
        if not r.is_banjiha:
            st.markdown(f"**서울특별시 관악구 신림동 {q}**")
            st.info("반지하 후보가 아닙니다 (지하층 없음 또는 비주거).")
        else:
            d = eng.detail(snap, bid)
            gr = int(snap.grades[bid])
            gname = GRADE_KO[gr] if gr >= 0 else "판정 불가"
            sc = d["score"][0]
            st.markdown(f"**서울특별시 관악구 신림동 {q}**  \n{r.use_name} · 지상 {int(r.floors_up)}층 지하 {int(r.floors_down)}층")
            st.markdown(badge(gname, big=True) + (f"&nbsp; <span style='color:#555'>점수 {sc:.0f}</span>" if sc is not None else ""),
                        unsafe_allow_html=True)
            st.markdown("**지금 할 일**")
            for a in ACTIONS.get(gname, ["자료가 모자라 판정하지 못했습니다. 재난문자를 확인하세요."]):
                st.markdown(f"- {a}")
            st.markdown("**앞으로 60분**")
            st.dataframe(pd.DataFrame({"시점": ["지금"] + [f"{h}분 뒤" for h in d["horizons"][1:]],
                                       "등급": [GRADE_KO[v] if v >= 0 else "-" for v in d["level"]],
                                       "물 깊이(cm)": [None if v is None else round(v * 100) for v in d["depth"]]}).set_index("시점").T,
                         width="stretch")
            with st.expander("이렇게 판정한 이유", expanded=gr >= 1):
                for line in eng.reasons(snap, bid):
                    st.markdown(f"- {line}")
            if rt is replay:
                from src.alerts import detector
                k = replay.snaps.index(snap)
                tl = detector.timeline(replay.snaps[:k + 1], bid, replay.p)
                if tl:
                    with st.expander("알림 타임라인 (재생, 실제 발송 없음)"):
                        for a in tl:
                            st.markdown(f"- {a['t'][11:16]} " + (f"사전경보: {a['minutes']}분 뒤 {GRADE_KO[a['level']]} 예상"
                                                                 if a["kind"] == "pre" else f"현재 경보: {GRADE_KO[a['level']]}"))

# ---------------------------------------------------------------- 3. 더 보기
t1, t2, t3 = st.tabs(["위험 상위 건물", "강우 추이", "판정 방법과 자료 출처"])
with t1:
    order = np.argsort(-np.nan_to_num(snap.scores, nan=-1))[:15]
    st.dataframe(pd.DataFrame([{"지번": eng.static.iloc[b].jibun, "등급": GRADE_KO[int(snap.grades[b])] if snap.grades[b] >= 0 else "-",
                                "점수": round(float(snap.scores[b])),
                                "개구부 유입": "유입 중" if snap.t_flood[b] == 0 else (f"{snap.t_flood[b]}분 뒤" if snap.t_flood[b] > 0 else "-")}
                               for b in order if not np.isnan(snap.scores[b])]), hide_index=True, width="stretch")
    st.caption("지번을 오른쪽 '우리 집 찾기'에 넣으면 자세한 판정을 볼 수 있습니다.")
with t2:
    series = [(t, v) for t, v in rt.series if t <= snap.t][-36:]
    st.bar_chart(pd.DataFrame({"10분 강우 (mm)": [v for _, v in series]}, index=[t.strftime("%H:%M") for t, _ in series]), height=260)
    st.caption("관악구 강우량계 10분 강우, 최근 6시간")
with t3:
    st.markdown("- 대상: 관악구 신림동 반지하 후보 11,523동\n"
                "- 침수위험지수 v0.3: 지형·하수관 수위·강우·개구부(창문·출입구) 높이로 계산하고, 서울 침수흔적도로 보정한 뒤 자치구 침수예보 기준과 결합\n"
                "- '주의' 이상은 비(60분 3mm 이상)나 물이 있을 때만, '경고' 이상은 관악구 강우량계가 서울시 침수예보 기준을 넘었을 때만 나옵니다.\n"
                f"- 보라 테두리: 평상시 취약 건물 {int(vul.sum()):,}동 (과거 침수·저지대·침수예상도 기준 상위 10%, 등급과 별개)")
    st.caption("자료: 서울 열린데이터광장(강우량·하수관로 수위·침수흔적도·침수예상도), 기상청 초단기예보·AWS, 국토교통부 GIS건물통합정보, "
               "국토지리정보원 DEM · 배경지도 © CARTO, OpenStreetMap contributors")
