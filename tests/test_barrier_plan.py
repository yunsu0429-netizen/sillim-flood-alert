"""차수판 설계 1차 (src/engine/barrier_plan.py): 필요 높이·최대 높이·불필요, 연결 차수판이 시나리오 B 유입을 막는지."""
import numpy as np
import pytest

from src.config import load_params
from src.engine import barrier_plan as bp
from src.engine import scenario_b as sb
from src.engine.scenario_data import parse_building

SCEN = load_params()["scenario"]
CFG = {"freeboard_m": 0.15, "step_m": 0.05, "max_egress_m": 0.6, "max_window_m": 1.0}


def basement(entrance_crest=0.0, barrier=None):
    link = {"id": "L01", "type": "유입구", "from": "GROUND", "to": "N01", "width_m": 1.2, "crest_elev_m": entrance_crest}
    if barrier is not None:
        link["barrier_m"] = barrier
    b = parse_building("g", {"scenario_b": {
        "nodes": [{"id": "N01", "name": "복도", "floor_elev_m": -1.5, "area_effective_m2": 15.0}],
        "links": [link], "doors": [{"id": "D01", "node": "N01", "swing": "바깥여닫이"}]}})
    assert not b.errors, b.errors
    return b


def series(peak=0.42, minutes=120):
    t = np.linspace(0, minutes, minutes // 10 + 1)
    return {"times_min": t, "depth": np.array([peak * np.sin(np.pi * t / minutes)]), "rain_mm": np.zeros(len(t))}


def test_required_height_rounds_up_with_freeboard():
    """설계 수위 0.42 + 여유고 0.15 − 문턱 0.14 = 0.43 → 5cm 단위 올림 0.45."""
    p = bp.plan(0.42, [{"id": "window", "kind": "window", "sill_m": 0.14, "width_m": 2.3, "barrier_m": 0}], None, CFG)
    it = p["items"][0]
    assert it["required_m"] == pytest.approx(0.45) and it["plan_m"] == pytest.approx(0.45) and it["status"] == "설치"
    assert it["top_m"] == pytest.approx(0.59) and it["water_on_barrier_m"] == pytest.approx(0.28)
    assert it["mount"] == "고정식 가능" and not it["egress"]


def test_opening_above_design_level_needs_nothing_and_existing_barrier_counts():
    p = bp.plan(0.20, [{"id": "w", "kind": "window", "sill_m": 0.50, "barrier_m": 0},
                       {"id": "d", "kind": "door", "sill_m": 0.0, "barrier_m": 0.40}], None, CFG)
    st = {i["id"]: i["status"] for i in p["items"]}
    assert st == {"w": "불필요", "d": "기존 차수판으로 충분"}


def test_egress_cap_marks_shortfall():
    """대피로 출입문: 필요 0.80m > 최대 0.6m → 0.6까지만, 0.20m 부족, 검증 실패."""
    p = bp.plan(0.65, [{"id": "door", "kind": "door", "sill_m": 0.0, "barrier_m": 0}], None, CFG)
    it = p["items"][0]
    assert it["status"] == "최대 높이 초과" and it["plan_m"] == 0.6 and it["short_m"] == pytest.approx(0.2)
    v = bp.verify(p, None, None, SCEN)
    assert v["a_flooded_after"] == ["door"] and not v["ok"]


def test_link_barrier_stops_inflow_in_scenario_b():
    s = series(0.42)
    t, h = s["times_min"], s["depth"][0]
    open_ = sb.simulate(basement(0.0), t, h, SCEN)
    closed = sb.simulate(basement(0.0, barrier=0.6), t, h, SCEN)
    assert open_["t_block_min"] is not None
    assert closed["t_inflow_min"] is None and closed["t_block_min"] is None and closed["mass"]["inflow_m3"] == 0


def test_plan_and_verify_for_b_inlet():
    b = basement(0.0)
    s = series(0.42)
    p = bp.plan(0.42, [], b, CFG)
    inlet = p["items"][0]
    assert inlet["category"] == "B" and inlet["kind"] == "inlet" and inlet["plan_m"] == pytest.approx(0.6)
    v = bp.verify(p, b, s, SCEN)
    assert v["b"]["before"]["t_block_min"] is not None and v["b"]["after"]["t_block_min"] is None and v["ok"]
    assert any("막히지 않음" in x for x in bp.summary_lines(p, v))


def test_surface_openings_priority():
    nodes = [{"id": "window1", "kind": "창문", "entry": "surface", "sill_m": 0.14, "width_m": 2.3},
             {"id": "door1", "kind": "출입문", "entry": "surface", "sill_m": 0.0, "width_m": 1.0},
             {"id": "unit", "storage": True}]
    ops, src = bp.surface_openings(nodes, [{"id": 3, "kind": "door", "sill_above_ground_m": 0.1}], None)
    assert src == "Revit·공간망 입력" and [o["kind"] for o in ops] == ["window", "door"]
    ops, src = bp.surface_openings(None, [{"id": 3, "kind": "door", "sill_above_ground_m": 0.1}], None)
    assert src == "웹 입력" and ops[0]["id"] == "web3"
