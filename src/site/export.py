r"""공개 웹(Vercel 정적 호스팅)용 JSON 내보내기.

정적 사이트는 서버가 없으므로 FastAPI 응답을 미리 파일로 만든다.
  static : 설정·건물·지형 타일·2022-08-08 재생 전 단계(상태·등급·건물 상세)  → site/data/
  live   : 지금 시각의 실시간 판정 1단계                                     → <out>/live/
           GitHub Actions가 10분마다 실행해 live-data 브랜치에 올리고, 화면은 raw.githubusercontent.com에서 읽는다.

개인정보 보호: 구독자 이메일·알림 기록이 섞이지 않도록 항상 빈 임시 DB(DB_PATH)로 실행하고,
개구부는 저장소의 data/manual/openings.csv만 넣는다. 건물 상세의 도로명 주소(네이버 키 필요)는 넣지 않는다.

실행: .venv\\Scripts\\python -m src.site.export static site/data
      .venv\\Scripts\\python -m src.site.export live out/
      .venv\\Scripts\\python -m src.site.export extras site/data   (최근 화면 기능 자료만 다시: 건물 주변·시나리오·Revit 모델)
"""
import json
import logging
import math
import os
import sys
import tempfile
from pathlib import Path

os.environ["DB_PATH"] = os.environ.get("EXPORT_DB_PATH") or str(Path(tempfile.mkdtemp()) / "export.db")
os.environ["GMAIL_USER"] = ""            # 내보내기 중 메일 발송 금지
os.environ["GMAIL_APP_PASSWORD"] = ""
os.environ["NAVER_MAP_CLIENT_SECRET"] = ""   # 도로명 역지오코딩 호출 안 함

import numpy as np  # noqa: E402

log = logging.getLogger("export")
CHUNK = 200                              # 건물 상세 파일 하나에 담는 건물 수 (bid // CHUNK)


def _n(v, nd=2):
    if v is None:
        return None
    v = float(v)
    return None if math.isnan(v) or math.isinf(v) else round(v, nd)


def _dump(path: Path, obj):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(obj, ensure_ascii=False, separators=(",", ":"), allow_nan=False), encoding="utf-8")


def _clean(o):
    """NaN → None (JSON 표준)."""
    if isinstance(o, float):
        return None if math.isnan(o) or math.isinf(o) else o
    if isinstance(o, dict):
        return {k: _clean(v) for k, v in o.items()}
    if isinstance(o, (list, tuple)):
        return [_clean(v) for v in o]
    if isinstance(o, np.generic):
        return _clean(o.item())
    return o


def _boot(with_replay: bool):
    from src.config import settings
    assert settings.db_path == os.environ["DB_PATH"], "로컬 구독자 DB를 쓰면 안 됨"
    from src.alerts import subscriptions
    from src.api import main
    from src.api.runtime import LiveRuntime, ReplayRuntime
    from src.config import load_params
    subscriptions.init()
    params = load_params()
    main.live = LiveRuntime(params)
    main._seed_openings()
    main.live.engine.set_openings(subscriptions.all_openings())
    main.replay_rt = ReplayRuntime(params, main.live.engine.static) if with_replay else None
    return main


def engine_consts(rm: dict) -> dict:
    """공개 웹(static-adapter.js)이 화면 문구에 쓰는 판정 상수 — settings.yaml 값을 그대로 넘겨 숫자를 두 곳에 두지 않는다."""
    from src.engine.forecast import GATE_LABEL
    dg = rm.get("district_gate") or {}
    return {"horizons": rm["horizons_min"], "station_radius_m": rm["sewer"]["station_radius_m"],
            "watch_min": rm.get("watch_min"), "confidence_levels": rm["confidence"]["levels"],
            "gate_rule_label": GATE_LABEL.get(dg.get("rule"), dg.get("rule"))}


def building_static(rt) -> dict:
    """반지하 후보별 고정 정보 (건물 상세 패널용)."""
    from src.alerts import subscriptions
    st, m, e = rt.engine.static, rt.engine.model, rt.engine
    ops = {}
    for o in subscriptions.all_openings():
        ops.setdefault(o["bid"], []).append({k: o.get(k) for k in ("kind", "sill_above_ground_m", "barrier_m", "source")})
    out = {}
    for b in np.flatnonzero(st.is_banjiha.to_numpy()):
        r = st.iloc[b]
        j = int(e.st_idx[b])
        out[int(b)] = {"gid": str(r.gid) if "gid" in st.columns else None, "use": r.use_name, "structure": r.structure,
                       "approved": r.approved, "fu": int(r.floors_up), "fd": int(r.floors_down), "gl": _n(r.gl_m),
                       "rel": _n(r.rel_elev_m, 1), "slope": _n(r.slope_pct, 1), "sill": _n(m.sill[b]),
                       "barrier": _n(m.barrier[b]), "sq": m.op_quality[b], "st": j, "sd": _n(e.st_dist[b], 0) if j >= 0 else None,
                       "dl": _n(m.delta[b], 1), "src": getattr(r, "src_label", None), "ops": ops.get(int(b), []),
                       "indoor": _clean(e.indoor_static(int(b)))}
    return out


def step_arrays(rt, snap) -> dict:
    """한 단계의 건물별 수치 (반지하 후보만): 시점별 등급, 점수, 물깊이·개구부 초과(지금·60분), 이용률, 요소 점수."""
    r = rt.engine.model.compute(snap.ctx)
    bj = np.flatnonzero(rt.engine.banjiha)
    out = {}
    barrier = rt.engine.model.barrier
    for b in bj:
        out[int(b)] = {"g": int(snap.grades[b]), "l": [int(v) for v in snap.levels[:, b]], "s": _n(snap.scores[b], 1),
                       "d": [_n(r["depth"][0, b], 3), _n(r["depth"][-1, b], 3)],
                       "x": [_n(r["opening_excess"][0, b], 3), _n(r["opening_excess"][-1, b], 3)],
                       "u": _n(r["util"][0, b], 2), "c": [_n(r[f"s_{k}"][0, b], 0) for k in ("opening", "sewer", "rain", "terrain")],
                       "tf": int(snap.t_flood[b]), "cf": int(snap.confidence[b])}
        # 실내: 물이 없으면 생략(화면은 0으로), 차수판 없는 건물은 차수판 값 생략 — 파일 크기
        ind = [_n(r["indoor"][0, b], 3), _n(r["indoor"][-1, b], 3)]   # 엔진 상세(3자리)와 같게 — 근거 문구 반올림 일치
        if any(ind):
            out[int(b)].update({"in": ind, "iv": [_n(r["indoor_vol_surface"][0, b], 1), _n(r["indoor_vol_sewer"][0, b], 1)],
                                "it": int(r["t_indoor"][b])})
            if barrier[b] > 0:
                out[int(b)]["ip"] = [_n(r["indoor_protected"][0, b], 2), _n(r["indoor_protected"][-1, b], 2)]
    return out


def parity_cases(rp, bs) -> dict:
    """공개 웹(static-adapter.js)이 만든 판정 근거 문구가 엔진(forecast.reasons)과 같은지 비교할 표본
    (tests/test_static_parity.py). 419-1 + 등급이 다양한 건물 몇 동 × 여러 단계."""
    st = rp.engine.static
    pick = [int(st.index[st.jibun == "419-1"][0])] if (st.jibun == "419-1").any() else []
    last = rp.snaps[-1]
    for g in (0, 1, 2, 3):
        hit = [int(b) for b in bs if int(last.grades[b]) == g and int(b) not in pick][:2]
        pick += hit
    steps = sorted({0, len(rp.snaps) // 3, len(rp.snaps) // 2, len(rp.snaps) - 1})
    return {"cases": [{"bid": b, "step": k, "reasons": rp.engine.reasons(rp.snaps[k], b)} for b in pick for k in steps]}


def state_extra(rt, snap) -> dict:
    g = snap.ctx.gate
    rf = snap.ctx.rain[0] or {}
    return {"gate": None if g is None else [bool(v) for v in g], "rain_i30": _n(rf.get("I30"), 1),
            "theta_shift": (rt.p["risk_model"].get("district_gate") or {}).get("theta_shift", 0),
            "level_high": rt.p["risk_model"]["levels"][1]}


def export_static(out: Path):
    from src.config import settings
    from src.config import PROCESSED
    from src.api.terrain import terrain_tile
    main = _boot(with_replay=True)
    live, rp = main.live, main.replay_rt
    cfg = _clean(main.config())
    cfg.update({"static": True, "gmail": False, "naver_client_id": settings.naver_map_client_id or None,   # 공개용 Client ID만 (Secret 제외, 도메인 제한)
                "live_base": os.environ.get("LIVE_BASE", "https://raw.githubusercontent.com/yunsu0429-netizen/sillim-flood-alert/live-data/live/"), "chunk": CHUNK,
                "streamlit_url": os.environ.get("STREAMLIT_URL", "https://sillim-flood-alert.streamlit.app"),
                "engine": engine_consts(live.p["risk_model"])})
    cfg["modes"]["live"]["label"] = "실시간: 서울시 강우량계 신림P·관악구청 + 기상청 초단기예보 (10분마다 갱신)"
    _dump(out / "config.json", cfg)
    (out / "buildings.json").write_bytes((PROCESSED / "buildings_3d.json").read_bytes())
    st = live.engine.static
    _dump(out / "gid.json", {str(g): int(b) for g, b in zip(st.gid.astype(str), st.bid)} if "gid" in st.columns else {})
    # 재생 전 단계
    bs = building_static(rp)
    steps = []
    for k, snap in enumerate(rp.snaps):
        stt = _clean(main.state("replay", k)) | state_extra(rp, snap)
        _dump(out / "replay" / f"state_{k}.json", stt)
        _dump(out / "replay" / f"risk_{k}.json", _clean(main.risk("replay", k)))
        steps.append(step_arrays(rp, snap))
        log.info("재생 %d/%d", k + 1, len(rp.snaps))
    from src.alerts import detector
    chunks: dict[int, dict] = {}
    for b, info in bs.items():
        chunks.setdefault(b // CHUNK, {})[b] = {"static": info, "steps": [s[b] for s in steps],
                                                "timeline": detector.timeline(rp.snaps, b, rp.p)}
    for c, d in chunks.items():
        _dump(out / "replay" / "detail" / f"{c}.json", _clean(d))
    _dump(out / "replay" / "parity.json", parity_cases(rp, bs))
    # 지형 타일 (줌 12~16, 신림동 범위)
    w, s_, e, n = json.loads((PROCESSED / "buildings_3d.json").read_text(encoding="utf-8"))["meta"]["bounds"]
    pad = 0.012
    cnt = 0
    for z in range(12, 17):
        x0, y1 = _tile(w - pad, s_ - pad, z)
        x1, y0 = _tile(e + pad, n + pad, z)
        for x in range(x0, x1 + 1):
            for y in range(y0, y1 + 1):
                p = out / "terrain" / str(z) / str(x) / f"{y}.png"
                p.parent.mkdir(parents=True, exist_ok=True)
                p.write_bytes(terrain_tile(z, x, y))
                cnt += 1
    log.info("정적 내보내기 완료: 재생 %d단계, 상세 %d묶음, 지형 타일 %d장", len(rp.snaps), len(chunks), cnt)
    export_extras(out, main)


def export_extras(out: Path, main=None):
    """최근 화면 기능용 추가 자료 (export_static 끝에 이어서, 또는 따로 `extras`로):
    - ctx/<묶음>.json        : 반지하 후보별 과거 침수 이력·가까운 빗물펌프장·건축물대장 지하층 (건물 상세)
    - replay/scenario/...    : 지하 모델이 있는 건물의 시나리오 분석, 재생 단계마다 차수판 모델 그대로·없음 (3D 물 차오름·차수판 비교)
    - revit/<gid>.json       : Revit에서 내보낸 모델 (건물 3D). 로컬 파일 경로는 뺀다
    config.json에 scenario_bids · revit_gids를 더한다 (없는 건물은 요청하지 않게)."""
    from src.config import ROOT
    from src.revit import model_store
    main = main or _boot(with_replay=True)
    params = main.live.p
    main.scen = main.Scenarios(params["scenario"], ROOT / params["scenario"]["path"])
    rp, st = main.replay_rt, main.replay_rt.engine.static
    ctx: dict[int, dict] = {}
    for b in np.flatnonzero(st.is_banjiha.to_numpy()):
        ctx.setdefault(int(b) // CHUNK, {})[int(b)] = main._context(st.iloc[b])
    for c, d in ctx.items():
        _dump(out / "ctx" / f"{c}.json", _clean(d))
    bids = sorted({int(b["bid"]) for b in main.scenario_summary("replay", 0)["buildings"] if b.get("bid") is not None})
    for k in range(len(rp.snaps)):
        _dump(out / "replay" / "scenario" / f"summary_{k}.json", _clean(main.scenario_summary("replay", k)))
        for b in bids:
            for barrier in ("as_is", "none"):
                _dump(out / "replay" / "scenario" / str(b) / f"{k}_{barrier}.json",
                      _clean(main.scenario_building(b, "replay", k, barrier)))
    gids = []
    for m in model_store.listing():
        d = model_store.load(m["web_id"])
        if d:
            d.pop("revit_file", None)
            _dump(out / "revit" / f"{m['web_id']}.json", d)
            gids.append(m["web_id"])
    cfg = json.loads((out / "config.json").read_text(encoding="utf-8"))
    cfg.update({"scenario_bids": bids, "revit_gids": gids})
    _dump(out / "config.json", cfg)
    log.info("추가 자료: 건물 주변 %d묶음, 시나리오 건물 %s × 재생 %d단계, Revit 모델 %d개", len(ctx), bids, len(rp.snaps), len(gids))


def _tile(lon, lat, z):
    n = 2 ** z
    x = int((lon + 180) / 360 * n)
    y = int((1 - math.asinh(math.tan(math.radians(lat))) / math.pi) / 2 * n)
    return x, y


def live_inputs(live) -> dict:
    """최근 6시간 강우계·하수관 수위 원자료와 기상청 예보 (공공 자료, 개인정보·인증키 없음)."""
    from datetime import datetime, timedelta
    from src.alerts.subscriptions import conn
    since = (datetime.now() - timedelta(hours=6)).isoformat(timespec="minutes")
    with conn() as c:
        rain = [list(r) for r in c.execute("SELECT gauge, ts, mm FROM rain_obs WHERE ts >= ? ORDER BY ts", (since,))]
        sewer = [list(r) for r in c.execute("SELECT station, ts, level_m, status FROM sewer_obs WHERE ts >= ? ORDER BY ts",
                                            (since,))]
    return {"exported_at": datetime.now().isoformat(timespec="seconds"), "rain_obs": rain, "sewer_obs": sewer,
            "forecast": [[t.isoformat(timespec="minutes"), v] for t, v in live.forecast_series],
            "forecast_info": _clean(live.forecast_info)}


def export_live(out: Path):
    from datetime import datetime, timedelta
    from src.sources import sewer_api
    try:                                   # SWMM 6시간 적분용 하수관 수위 이력 (서버처럼 누적된 DB가 없으므로)
        now = datetime.now()
        from src.alerts import subscriptions
        subscriptions.init()
        sewer_api.init_table()
        sewer_api.store(sewer_api.fetch(now - timedelta(hours=3), now))
    except Exception as e:
        log.warning("하수관 이력 수집 실패: %s", e)
    main = _boot(with_replay=False)
    live = main.live
    live._fetch_live()
    live._run_cycle(datetime.now())
    snap = live.snap
    stt = _clean(main.state("live", 0)) | state_extra(live, snap)
    stt["alerts"] = []                                   # 알림 기록은 공개하지 않음
    stt["exported_at"] = datetime.now().isoformat(timespec="seconds")
    stt["version"] = f"live-{stt['cycle_time']}"          # 실행마다 새 프로세스라 판정 시각으로 버전 구분
    rk = _clean(main.risk("live", 0))
    rk["version"] = stt["version"]
    _dump(out / "state.json", stt)
    _dump(out / "risk.json", rk)
    _dump(out / "inputs.json", live_inputs(live))       # Streamlit 앱용 원자료 (해외 서버에서 한국 API가 막힐 때)
    bs = building_static(live)
    arr = step_arrays(live, snap)
    chunks: dict[int, dict] = {}
    for b, info in bs.items():
        chunks.setdefault(b // CHUNK, {})[b] = {"static": info, "steps": [arr[b]], "timeline": None}
    for c, d in chunks.items():
        _dump(out / "detail" / f"{c}.json", _clean(d))
    log.info("실시간 내보내기 완료 %s: %s", stt["cycle_time"], stt["counts"])


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(message)s")
    logging.getLogger("httpx").setLevel(logging.WARNING)   # 요청 URL에 인증키가 들어 있어 공개 로그에 남기지 않음
    what, dest = sys.argv[1], Path(sys.argv[2])
    {"static": export_static, "live": export_live, "extras": export_extras}[what](dest)
