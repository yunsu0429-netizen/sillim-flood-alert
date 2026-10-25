"""시나리오 A: 개구부 유입 — 차수판 윗변 판정 (시나리오 분석 전용, 기존 등급 판정과 별개).

  침수 시작 = 바깥 수위 h_ext(t)가 '차수판 윗변 = 개구부 하단 + 차수판 높이'를 처음 넘는 시각.
  차수판이 없으면 윗변 = 개구부 하단 (기존 판정과 같은 기준). 높이는 모두 기준면(지반고) 기준 m.
  수위 비교는 기존 risk_model.excess_over를 그대로 쓰고, 10분 간격 수심 사이는 선형 보간해 넘는 순간을 분으로 낸다.
"""
import numpy as np

from src.engine.risk_model import excess_over
from src.engine.scenario_data import Opening


def first_crossing_min(times_min, h_ext_m, top_m: float) -> float | None:
    """h_ext가 top_m을 처음 넘는 시각(분, 선형 보간). 처음부터 넘어 있으면 첫 시각. 넘지 않으면 None."""
    t = np.asarray(times_min, dtype=float)
    ex = np.nan_to_num(excess_over(h_ext_m, top_m), nan=0.0)
    hit = np.flatnonzero(ex > 0)
    if not len(hit):
        return None
    k = int(hit[0])
    if k == 0:
        return float(t[0])
    h = np.asarray(h_ext_m, dtype=float)
    h0, h1 = h[k - 1], h[k]
    if not np.isfinite(h0) or h1 == h0:
        return float(t[k])
    return float(t[k - 1] + (top_m - h0) / (h1 - h0) * (t[k] - t[k - 1]))


def evaluate(openings: list, times_min, h_ext_m) -> dict:
    """개구부별 t_A_flood(분)와 건물 결과(가장 이른 개구부). 값이 None이면 '미도달'."""
    rows = []
    for o in openings:
        t = first_crossing_min(times_min, h_ext_m, o.barrier_top_elev_m)
        rows.append({"id": o.id, "sill_elev_m": o.sill_elev_m, "barrier_installed": o.barrier_installed,
                     "barrier_height_m": o.barrier_height_m if o.barrier_installed else None,
                     "barrier_top_elev_m": round(o.barrier_top_elev_m, 3),
                     "t_A_flood_min": None if t is None else round(t, 2)})
    hits = [r for r in rows if r["t_A_flood_min"] is not None]
    first = min(hits, key=lambda r: r["t_A_flood_min"]) if hits else None
    return {"openings": rows, "flooded": first is not None,
            "t_A_flood_min": first["t_A_flood_min"] if first else None, "first_opening": first["id"] if first else None,
            "barrier_any": any(o.barrier_installed for o in openings)}


def from_existing(sill_m: float, barrier_m: float) -> list:
    """scenarios.json에 개구부가 없는 건물: 기존 판정의 문턱·차수판 높이로 개구부 1개를 만든다."""
    if sill_m is None or sill_m != sill_m:
        return []
    bar = float(barrier_m or 0.0)
    return [Opening("W1", float(sill_m), bar > 0, bar)]
