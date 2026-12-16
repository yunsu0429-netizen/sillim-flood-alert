"""서울 전역 침수 위험 + 클릭 설명(LLM) 로컬 웹 서버.

실행: .venv\\Scripts\\python -m uvicorn src.seoul.app:app --host 127.0.0.1 --port 5174
처음 한 번은 과거 호우 2건을 계산하느라 3~4분 걸리고, 다음부터는 저장본을 읽는다.
"""
import logging
import threading
from contextlib import asynccontextmanager
from functools import lru_cache
from typing import Literal

import numpy as np
from fastapi import FastAPI, HTTPException, Response
from fastapi.middleware.gzip import GZipMiddleware
from fastapi.staticfiles import StaticFiles
from pydantic import BaseModel
from starlette.middleware.trustedhost import TrustedHostMiddleware

from src.config import ROOT
from src.engine.risk_model import LEVELS_KO
from src.geo import naver
from src.seoul import llm
from src.seoul.engine import EVENTS, SILL, Engine
from src.seoul.live import Live

logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(name)s: %(message)s")
logging.getLogger("httpx").setLevel(logging.WARNING)      # 요청 주소에 인증키가 들어 있어 기록하지 않음
log = logging.getLogger("seoul")
KO = LEVELS_KO
E: Engine | None = None
L: Live | None = None
EV: dict[str, dict] = {}
READY = {"error": None}


def _prepare():
    try:
        for k in EVENTS:
            EV[k] = E.replay(k)
            log.info("과거 호우 %s 준비 완료", k)
    except Exception as e:      # noqa: BLE001
        READY["error"] = f"과거 호우 계산 실패 ({type(e).__name__})"
        log.exception("과거 호우 계산 실패")
    L.start()                   # 계산이 겹치지 않게 과거 호우 뒤에 실시간 시작


@asynccontextmanager
async def lifespan(app: FastAPI):
    global E, L
    E = Engine()
    L = Live(E)
    threading.Thread(target=_prepare, daemon=True, name="seoul-prepare").start()
    yield
    L.stop()


app = FastAPI(title="서울 전역 침수 위험", lifespan=lifespan)
app.add_middleware(GZipMiddleware, minimum_size=2000, compresslevel=4)
app.add_middleware(TrustedHostMiddleware, allowed_hosts=["127.0.0.1", "localhost"])


def _view(mode: str, step: int):
    """(결과, 시각 번호). mode = live 또는 과거 호우 번호."""
    if mode == "live":
        if L.snap is None:
            raise HTTPException(503, "실시간 판정을 준비하고 있습니다")
        o = L.snap
    elif mode in EVENTS:
        if mode not in EV:
            raise HTTPException(503, READY["error"] or "과거 호우를 계산하고 있습니다 (처음 한 번만 3~4분)")
        o = EV[mode]
    else:
        raise HTTPException(404, "알 수 없는 모드")
    if not 0 <= step < len(o["times"]):
        raise HTTPException(404, "없는 시각")
    return o, step


def _f(v, nd=2):
    return None if v is None or np.isnan(v) else round(float(v), nd)


@lru_cache(1)
def _centers() -> dict:
    S = E.S
    return {n: [float(np.median(S.lng[S.gu_i == g])), float(np.median(S.lat[S.gu_i == g]))] for g, n in enumerate(S.gu_names)}


@app.get("/api/meta")
def meta():
    S = E.S
    ev = {k: {**{q: e[q] for q in ("name", "note")}, "ready": k in EV,
              "times": [t.isoformat(timespec="minutes") for t in EV[k]["times"]] if k in EV else []} for k, e in EVENTS.items()}
    spots = [{k: s[k] for k in ("id", "name", "kind", "source", "gu", "lng", "lat")} for s in S.spots]
    lt = [t.isoformat(timespec="minutes") for t in L.snap["times"]] if L.snap else []
    return {"n": S.n, "gus": S.gu_names, "events": ev, "spots": spots, "gu_centers": _centers(), "live": L.status | {"times": lt, "ready": L.snap is not None},
            "llm": llm.enabled(), "error": READY["error"], "model_version": E.rm["model_version"]}


@lru_cache(1)
def _points_bytes() -> bytes:
    S = E.S
    ll = np.empty((S.n, 2), np.float32)
    ll[:, 0], ll[:, 1] = S.lng, S.lat
    return ll.tobytes()


@app.get("/api/points")
def points():
    return Response(_points_bytes(), media_type="application/octet-stream", headers={"Cache-Control": "no-cache"})


@app.get("/api/frame/{mode}/{step}")
def frame(mode: str, step: int):
    o, k = _view(mode, step)
    return Response((o["level"][k] + 1).astype(np.uint8).tobytes(), media_type="application/octet-stream",
                    headers={"Cache-Control": "no-store"})


@app.get("/api/summary/{mode}/{step}")
def summary(mode: str, step: int):
    o, k = _view(mode, step)
    S = E.S
    lv = o["level"][k]
    tot = np.bincount(lv + 1, minlength=5)
    tab = np.zeros((len(S.gu_names), 5), int)
    np.add.at(tab, (S.gu_i, lv + 1), 1)
    g = o["gate"][:, k]
    return {"time": o["times"][k].isoformat(timespec="minutes"), "counts": tot.tolist(),
            "gus": [{"name": n, "counts": tab[i].tolist(), "gate": None if np.isnan(g[i]) else bool(g[i])} for i, n in enumerate(S.gu_names)],
            "spots": [{"id": i, "level": int(v), "depth_cm": None if np.isnan(d) else round(float(d) * 100)} for i, (v, d) in
                      enumerate(zip(o["spot_level"][k], o["depth"][k, S.n:]))]}


# ---------------------------------------------------------------- 한 곳의 값
def _cm(v) -> str:
    return "자료 없음" if np.isnan(v) else "0cm" if v < 0.005 else f"{v * 100:.0f}cm"


def _common(o, k, c, mode):
    """계산 지점 번호 c(건물 뒤에 위험 지대)의 값과 시계열."""
    S = E.S
    dep, r60, ut = o["depth"][:, c].astype(float), o["rain60"][:, c].astype(float), o["util"][:, c].astype(float)
    j60 = k + 6 if k + 6 < len(o["times"]) else None
    sid = int(S.csewer[c])
    dist = float(S.sewer_dist[c]) if c < S.n else float(S.spot_sewer_dist[c - S.n])
    v, lab = {"depth_now": _cm(dep[k])}, {"depth_now": "당시 계산 수심" if mode != "live" else "지금 계산 수심"}
    if j60 is not None:
        v["depth_60"] = _cm(dep[j60])
        lab["depth_60"] = "60분 뒤 수심 (실제 내린 비로 다시 계산한 값, 예보 아님)" if mode != "live" else "60분 뒤 예상 수심 (기상청 예보 반영)"
        v["depth_max60"] = _cm(dep[k: j60 + 1].max())
        lab["depth_max60"] = "60분 안의 가장 깊은 수심"
    if not np.isnan(r60[k]):
        v["rain60"], lab["rain60"] = f"{r60[k]:.0f}mm", "최근 1시간 강우"
    if not np.isnan(ut[k]):
        v["sewer"], lab["sewer"] = f"{ut[k] * 100:.0f}%", "가까운 하수관이 찬 정도 (과거 최고 수위를 만관으로 본 비율)"
    series = {"times": [t.strftime("%H:%M") for t in o["times"]], "depth_cm": [_f(x * 100, 1) for x in dep], "rain60": [_f(x, 1) for x in r60],
              "sewer": [_f(x * 100, 0) for x in ut], "now": k}
    sewer = {"station": str(S.sewer_ids[sid]) if sid >= 0 else None, "dist_m": round(dist)}
    return v, lab, dep, j60, series, sewer


def _building(mode, step, i):
    o, k = _view(mode, step)
    S = E.S
    if not 0 <= i < S.n:
        raise HTTPException(404, "없는 건물")
    v, lab, dep, j60, series, sewer = _common(o, k, i, mode)
    lv = int(o["level"][k, i])
    grade = KO[lv] if lv >= 0 else "판정 불가"
    v["grade"], lab["grade"] = grade, "판정 등급 (낮음·주의·경고·위험)"
    lv60 = int(o["level"][j60, i]) if j60 is not None else lv
    if j60 is not None:
        v["grade_60"], lab["grade_60"] = KO[lv60] if lv60 >= 0 else "판정 불가", "60분 뒤 등급"
    v["sill"], lab["sill"] = f"{SILL * 100:.0f}cm", "창·출입구 문턱 높이 (실측이 없어 가정한 값)"
    v["records"], lab["records"] = f"{int(S.hist[i])}회", "이 건물이 침수흔적도에 기록된 호우 횟수"
    g = o["gate"][S.gu_i[i], k]
    v["gate"] = "자료 없음" if np.isnan(g) else ("발령 기준 충족" if g else "발령 기준 미충족")
    lab["gate"] = "이 구의 서울시 침수예보 강우 기준 (강우량계로 다시 계산, 실제 발령 여부 아님)"
    top = float(100 * np.mean(S.p_static >= S.p_static[i]))
    v["vuln"] = f"상위 {max(top, 0.1):.0f}%" if top >= 1 else "상위 1%"
    lab["vuln"] = "평소 침수 취약성 순위 (서울 반지하 후보 중)"
    rel = float(S.rel[i])
    v["terrain"] = "주변보다 낮은 곳" if rel < -0.5 else "주변과 비슷한 높이" if rel < 1 else "주변보다 높은 곳"
    lab["terrain"] = "지형 (주변 300m 평균과 비교)"
    worst = max(lv, lv60)
    acts = ["basement_now", "basement_no_door"] if worst >= 3 else ["basement_ready", "barrier", "basement_no_door"] if worst == 2 else ["watch", "barrier"] if worst == 1 else ["watch", "none"]
    must = ["basement_now", "basement_no_door"] if worst >= 3 else ["basement_ready"] if worst == 2 else []
    limit = "문턱 높이는 가정값이고 실제 거주 여부를 확인하지 않은 참고 정보입니다."
    miss = [m for m, bad in (("가까운 하수관 수위계 자료가 없습니다", "sewer" not in v), ("강우 자료가 부족합니다", "rain60" not in v)) if bad]
    if miss:
        limit = " · ".join(miss) + ". " + limit
    v["place"], lab["place"] = f"{S.gu[i]} 반지하 후보 건물", "대상"
    facts = {"mode": "live" if mode == "live" else "replay", "target": f"{S.gu[i]} 반지하 후보 건물", "values": v, "labels": lab,
             "allowed_actions": sorted(set(acts) | {"watch"} if worst < 2 else set(acts)), "must_actions": must, "default_actions": acts, "limit": limit}
    conf = "B" if not miss else "C"
    return facts, {"kind": "building", "id": i, "title": f"{S.gu[i]} 반지하 후보", "grade": grade, "level": lv, "confidence": conf,
                   "confidence_note": "침수흔적도로 검증한 v0.3 판정, 문턱 높이는 가정" if conf == "B" else "일부 실측 자료 없음",
                   "lng": float(S.lng[i]), "lat": float(S.lat[i]), "score": _f(o["score"][k, i], 1), "series": series, "sewer": sewer,
                   "info": {"사용승인": str(S.approved[i]) if str(S.approved[i]) not in ("nan", "NaT", "None") else "자료 없음",
                            "구조": str(S.structure[i]) if str(S.structure[i]) not in ("nan", "None") else "자료 없음",
                            "층수": f"지상 {S.up[i]:.0f} · 지하 {S.down[i]:.0f}", "침수예상도 깊이": f"{S.fmap[i]:.1f}m" if S.fmap[i] > 0 else "구역 밖"}}


def _spot(mode, step, i):
    o, k = _view(mode, step)
    S = E.S
    if not 0 <= i < len(S.spots):
        raise HTTPException(404, "없는 위험 지대")
    s, c = S.spots[i], S.n + i
    v, lab, dep, j60, series, sewer = _common(o, k, c, mode)
    lv = int(o["spot_level"][k, i])
    known = lv >= 0
    for q in ("depth_now", "depth_60", "depth_max60"):
        if q in lab:
            lab[q] = "주변 " + lab[q] + " (깊은 쪽 10%, 실제보다 낮게 나올 수 있음)"
    grade = KO[lv] if known else "판정 불가"
    v["grade"], lab["grade"] = grade, "참고 등급 (주변 반지하 후보 절반 이상이 도달한 등급)"
    lv60 = int(o["spot_level"][j60, i]) if j60 is not None else lv
    if j60 is not None:
        v["grade_60"], lab["grade_60"] = KO[lv60] if lv60 >= 0 else "판정 불가", "60분 뒤 참고 등급"
    tot, years = sum(s["traces"].values()), len(s["traces"])
    v["records"], lab["records"] = f"{tot}곳", "반경 500m 침수흔적도 기록 수"
    v["record_years"], lab["record_years"] = f"{years}개 해", "반경 500m에 침수 기록이 있는 해의 수"
    near = S.spot_bld[i]
    if len(near):
        hi = int((o["level"][k, near] >= 2).sum())
        v["near_high"], lab["near_high"] = f"{hi}동", f"반경 {S.spot_r[i]}m 반지하 후보 중 경고 이상"
        v["near_total"], lab["near_total"] = f"{len(near)}동", f"반경 {S.spot_r[i]}m 반지하 후보"
    if s.get("sill_m") is not None:
        v["entrance_sill"], lab["entrance_sill"] = f"{s['sill_m'] * 100:.0f}cm", "입력한 출입구 턱 높이"
    worst = max(lv, lv60)
    sub = "지하철" in s["kind"]
    acts = (["road_no_entry", "road_detour"] if worst >= 2 else ["road_detour", "watch"] if worst == 1 else ["watch", "none"]) + (["subway_exit"] if sub and worst >= 1 else [])
    must = ["road_no_entry"] if worst >= 2 else []
    limit = "도로와 지하철은 따로 검증하지 못한 참고 등급이며, 역 안이나 지하차도 안의 물은 계산하지 않습니다. 계산 수심은 실제보다 낮을 수 있습니다."
    if not known:
        limit = "강우 자료가 부족합니다. " + limit
    v["place"], lab["place"] = s["name"], "대상"
    facts = {"mode": "live" if mode == "live" else "replay", "target": f"{s['name']} ({s['kind']})", "values": v, "labels": lab,
             "allowed_actions": sorted(set(acts) | ({"watch"} if worst < 2 else set())), "must_actions": must, "default_actions": acts, "limit": limit,
             "show_depth": False}
    return facts, {"kind": "spot", "id": i, "title": s["name"], "grade": grade, "level": lv if known else -1, "confidence": "C",
                   "confidence_note": "검증 자료가 부족한 참고 등급", "lng": s["lng"], "lat": s["lat"], "series": series, "sewer": sewer,
                   "info": {"유형": s["kind"], "자치구": s["gu"], "선정 근거": s["basis"],
                            "침수 기록(500m)": " · ".join(f"{y}년 {n}" for y, n in s["traces"].items()) or "없음",
                            "도로 침수 기록": f"{s['road_traces']}곳 (2022년만 구분됨)"}}


def _place(kind, mode, step, i):
    return (_building if kind == "building" else _spot)(mode, step, i)


@app.get("/api/place/{kind}/{mode}/{step}/{i}")
def place(kind: Literal["building", "spot"], mode: str, step: int, i: int):
    facts, d = _place(kind, mode, step, i)
    return d | {"values": facts["values"], "labels": facts["labels"], "limit": facts["limit"]}


@app.get("/api/address/{i}")
def address(i: int):
    if not 0 <= i < E.S.n:
        raise HTTPException(404, "없는 건물")
    try:
        r = naver.reverse(float(E.S.lng[i]), float(E.S.lat[i]))
        return {"address": r.get("road") or r.get("jibun"), "jibun": r.get("jibun")}
    except Exception as e:      # noqa: BLE001
        log.warning("주소 조회 실패: %s", type(e).__name__)
        return {"address": None, "jibun": None}


class Ask(BaseModel):
    kind: Literal["building", "spot"]
    mode: str
    step: int
    id: int


@app.post("/api/explain")
def explain(a: Ask):
    facts, _ = _place(a.kind, a.mode, a.step, a.id)
    return llm.explain(facts)


@app.get("/api/search")
def search(q: str):
    q = q.strip()[:60]
    if not q:
        raise HTTPException(400, "검색어를 입력하세요")
    out = [{"type": "spot", "id": s["id"], "name": s["name"], "lng": s["lng"], "lat": s["lat"]} for s in E.S.spots if q.replace(" ", "") in s["name"].replace(" ", "")][:5]
    try:
        for h in naver.geocode(q if q.startswith("서울") else "서울특별시 " + q)[:3]:
            if h["address"] and "서울" in h["address"]:
                d2 = ((E.S.lng - h["lng"]) * 88.3) ** 2 + ((E.S.lat - h["lat"]) * 111.0) ** 2
                i = int(d2.argmin())
                m = float(d2[i]) ** 0.5 * 1000
                out.append({"type": "address", "name": h["road"] or h["address"], "lng": h["lng"], "lat": h["lat"],
                            "building": i if m <= 25 else None, "dist_m": round(m)})
    except Exception as e:      # noqa: BLE001
        log.warning("주소 검색 실패: %s", type(e).__name__)
        if not out:
            raise HTTPException(502, "주소 검색 서비스에 연결하지 못했습니다") from None
    return out


class _Web(StaticFiles):
    async def get_response(self, path, scope):
        r = await super().get_response(path, scope)
        r.headers.setdefault("Cache-Control", "no-cache")
        return r


app.mount("/", _Web(directory=ROOT / "web" / "seoul", html=True), name="web")
