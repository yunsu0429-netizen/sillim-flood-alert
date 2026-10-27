"""시나리오 분석 실행: 엔진 1(SWMM 바깥 수심)의 시계열을 받아 시나리오 A·B를 건물별로 판정 (기존 등급 판정과 별개).

  바깥 수심 h_ext(t): 기존 RiskModel._swmm_depth를 그대로 호출 (판정 시각 warmup 전 ~ +60분, 10분 간격).
  시각 원점 = 판정 시각(사이클 시각) = 0분. 이미 지난 일은 음수. 물은 warmup 시작부터 쌓인다.
  시나리오 A: 모든 반지하 (scenarios.json 개구부가 없으면 기존 문턱·차수판 값)
  시나리오 B: scenarios.json에 지하 자료가 있는 건물만 — 나머지는 '데이터 없음'
"""
from dataclasses import replace

import numpy as np

from src.engine import scenario_a, scenario_b, scenario_data


def series(engine, snap, bids) -> dict | None:
    """건물들의 엔진 1 바깥 수심 시계열. → {times_min [S], depth [건물, S], rain_mm [S]} 또는 None(SWMM 꺼짐)."""
    m = engine.model
    sel = np.atleast_1d(np.asarray(bids, dtype=int))
    st = m.st_idx[sel]
    surf = m._swmm_depth(snap.ctx, sel, st, st >= 0)
    if surf is None:
        return None
    ss = snap.ctx.surface_series
    tm = np.array([(ts - snap.t).total_seconds() / 60.0 for ts in ss["times"]])
    return {"times_min": tm, "depth": surf[0], "rain_mm": np.asarray(ss["rain_mm"], dtype=float)}


def _a_vector(times_min, depth, top):
    """반지하 전체 시나리오 A (개구부 1개씩): 처음 넘는 시각(분, 선형 보간), 없으면 nan."""
    hit = (depth - top[:, None] > 0).any(axis=1)
    out = np.full(len(top), np.nan)
    for i in np.flatnonzero(hit):
        out[i] = scenario_a.first_crossing_min(times_min, depth[i], top[i])
    return out


def _kind(opening_id: str) -> str:
    """시나리오 A 개구부 종류 추정 (차수판 최대 높이: 창 / 문)."""
    s = opening_id.lower()
    return "door" if ("door" in s or "문" in s or s.startswith("d")) and "window" not in s else "window"


def _bar(mode: str, design: dict | None, id_: str, kind: str, crest: float, existing: float) -> float:
    """차수판 높이: none = 0, plan = max(현재, 설계 높이(최고 수심 + 여유고, 최대 높이 제한)) — barrier_plan과 같은 식."""
    if mode == "none":
        return 0.0
    if mode != "plan" or not design:
        return existing
    from src.engine import barrier_plan as bp           # barrier_plan이 이 모듈을 쓰므로 여기서
    it = bp._item("A", id_, kind, crest, None, existing, design["peak_m"], bp.DEFAULTS | (design.get("cfg") or {}))
    return max(existing, it["plan_m"])


class Scenarios:
    def __init__(self, cfg: dict, path=None):
        self.cfg = cfg
        self.path = path or scenario_data.PATH
        self._mtime = None
        self.buildings: dict = {}
        self._cache: dict = {}
        self.reload_if_changed()

    def reload_if_changed(self) -> bool:
        mt = self.path.stat().st_mtime if self.path.exists() else None
        if mt == self._mtime:
            return False
        self._mtime = mt
        self.buildings = scenario_data.load(self.path)
        self._cache.clear()
        return True

    def building(self, engine, snap, bid: int, barrier: str = "as_is", design: dict | None = None) -> dict:
        """건물 1동의 시나리오 A·B 결과.
        barrier: as_is = 모델 그대로 / none = 차수판 모두 뺌 / plan = 차수판 설계안 적용 (위치마다 max(현재, 설계 높이)).
        plan이면 design = {"peak_m": 설계 수위, "cfg": barrier_plan 설정}."""
        st = engine.static
        gid = str(st.gid.iloc[bid]) if "gid" in st.columns else None
        sb_ = self.buildings.get(gid)
        m = engine.model
        out = {"bid": int(bid), "gid": gid, "jibun": getattr(st.iloc[bid], "jibun", None) or (sb_.jibun if sb_ else None),
               "is_banjiha": bool(st.is_banjiha.iloc[bid]), "is_test": bool(sb_ and sb_.is_test),
               "test_meta": sb_.test_meta if sb_ else None, "source": sb_.source if sb_ else None,
               "origin_time": snap.t.isoformat(timespec="minutes")}
        if not out["is_banjiha"]:
            return out | {"scenario_a": None, "scenario_b": None, "note": "반지하 후보가 아님"}
        s = series(engine, snap, [bid])
        if s is None:
            return out | {"scenario_a": None, "scenario_b": None, "note": "엔진 1 SWMM 수심이 꺼져 있음"}
        tm, h, rain = s["times_min"], s["depth"][0], s["rain_mm"]
        ops = sb_.openings if sb_ and sb_.openings else scenario_a.from_existing(m.sill[bid], m.barrier[bid])
        if barrier != "as_is" and sb_ and sb_.nodes:
            sb_ = replace(sb_, links=[replace(l, barrier_m=_bar(barrier, design, l.id, "stair" if l.type == "계단" else "inlet",
                                                                l.crest_elev_m, l.barrier_m) if l.is_inlet else l.barrier_m)
                                      for l in sb_.links])
        if barrier != "as_is":
            ops = [replace(o, barrier_installed=(hb := _bar(barrier, design, o.id, _kind(o.id), o.sill_elev_m,
                                                           o.barrier_height_m if o.barrier_installed else 0.0)) > 0,
                           barrier_height_m=hb) for o in ops]
        out["barrier_mode"] = barrier
        out["barriers"] = {"openings": {o.id: (o.barrier_height_m if o.barrier_installed else 0.0) for o in ops},
                           "links": {l.id: l.barrier_m for l in sb_.links if l.is_inlet} if sb_ and sb_.nodes else {}}
        a = scenario_a.evaluate(ops, tm, h)
        a["opening_source"] = "scenarios.json" if sb_ and sb_.openings else f"기존 개구부 자료 ({m.op_quality[bid]})"
        b = None
        if sb_ and sb_.nodes:
            b = {"errors": sb_.errors, "warnings": sb_.warnings}
            if sb_.has_b:
                b |= scenario_b.simulate(sb_, tm, h, self.cfg, rain_mm_per_10min=rain)
        out["h_ext"] = {"t_min": [round(float(x), 1) for x in tm], "depth_m": [round(float(x), 3) for x in h]}
        return out | {"scenario_a": a, "scenario_b": b,
                      "note": None if b else "시나리오 B 데이터 없음 (지하 모델 없음 또는 검토 전)"}

    def summary(self, engine, snap) -> dict:
        """버튼: 시나리오 자료가 있는 건물 목록 + 반지하 전체 시나리오 A 요약 (테스트 건물은 집계에서 뺌)."""
        self.reload_if_changed()
        key = (id(engine), snap.t.isoformat())
        if key in self._cache:
            return self._cache[key]
        st, m = engine.static, engine.model
        rows = []
        gid_to_bid = dict(zip(st.gid.astype(str), st.index)) if "gid" in st.columns else {}
        for gid, sbld in self.buildings.items():
            bid = gid_to_bid.get(gid)
            if bid is None:
                rows.append({"gid": gid, "jibun": sbld.jibun, "is_test": sbld.is_test, "error": "현재 건물 자료에 없는 gid"})
                continue
            r = self.building(engine, snap, int(bid))
            r.pop("h_ext", None)
            if r.get("scenario_b"):
                r["scenario_b"] = {k: v for k, v in r["scenario_b"].items() if k != "record"}
            rows.append(r)
        ban = np.flatnonzero(np.asarray(engine.static.is_banjiha, dtype=bool))
        real = np.array([str(g) not in self.buildings or not self.buildings[str(g)].is_test
                         for g in st.gid.iloc[ban]]) if "gid" in st.columns else np.ones(len(ban), bool)
        s = series(engine, snap, ban)
        a_sum = None
        if s is not None:
            top = np.nan_to_num(m.sill[ban], nan=np.inf) + np.nan_to_num(m.barrier[ban], nan=0.0)
            ta = _a_vector(s["times_min"], s["depth"], top)
            fut = ta >= 0
            a_sum = {"buildings": int(real.sum()), "flooded": int((~np.isnan(ta) & real).sum()),
                     "flooded_future": int((fut & real).sum()), "with_barrier": int(((m.barrier[ban] > 0) & real).sum())}
        out = {"origin_time": snap.t.isoformat(timespec="minutes"), "scenario_a_all": a_sum, "buildings": rows,
               "tests": sum(1 for b in self.buildings.values() if b.is_test)}
        if len(self._cache) > 16:
            self._cache.clear()
        self._cache[key] = out
        return out
