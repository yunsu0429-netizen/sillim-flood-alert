import numpy as np
import pytest

from src.config import load_params
from src.engine import scenario_b as sb
from src.engine.scenario_data import parse_building

CFG = load_params()["scenario"]


def bld(nodes, links, doors):
    b = parse_building("g", {"scenario_b": {"nodes": nodes, "links": links, "doors": doors}})
    assert not b.errors, b.errors
    return b


def ramp(minutes, rate_m_per_min=0.02):
    t = np.linspace(0, minutes, minutes + 1)
    return t, rate_m_per_min * t


def test_hand_calculation_example():
    """개발_프롬프트 Phase 6.1: B 1.0m, 턱 0.05m, As 20m², 바깥 수위 분당 2cm → 2.50 / 4.11 / 8.00분."""
    b = bld([{"id": "N01", "floor_elev_m": -3.0, "area_effective_m2": 20.0}],
            [{"id": "L01", "type": "유입구", "from": "GROUND", "to": "N01", "width_m": 1.0, "crest_elev_m": 0.05}],
            [{"id": "D01", "node": "N01", "swing": "바깥여닫이"}])
    t, h = ramp(12)
    r = sb.simulate(b, t, h, CFG | {"dt_s": 0.01})
    assert r["t_inflow_min"] == pytest.approx(2.50, abs=0.05)
    assert r["t_arrive_min"] == pytest.approx(4.11, abs=0.05)
    assert r["t_block_min"] == pytest.approx(8.00, abs=0.05)
    assert r["first_blocked_door"] == "D01" and r["first_blocked_block_depth_m"] == 0.26


def three_node(entrance_crest=0.45):
    """C형: 지표보다 높은 공동현관(턱 +) → 현관홀 → 계단 → 지하복도."""
    return bld([{"id": "N01", "name": "현관홀", "floor_elev_m": entrance_crest, "area_effective_m2": 6.0},
                {"id": "N02", "name": "지하복도", "floor_elev_m": -2.7, "area_effective_m2": 16.0}],
               [{"id": "L01", "type": "유입구", "from": "GROUND", "to": "N01", "width_m": 1.2,
                 "crest_elev_m": entrance_crest},
                {"id": "L02", "type": "계단", "from": "N01", "to": "N02", "width_m": 1.0, "crest_elev_m": entrance_crest,
                 "top_elev_m": entrance_crest, "bottom_elev_m": -2.7, "plan_area_m2": 3.6}],
               [{"id": "D01", "node": "N02", "swing": "안여닫이"}, {"id": "D02", "node": "N02", "swing": "바깥여닫이"}])


def test_mass_is_conserved():
    t, h = ramp(30, 0.03)
    r = sb.simulate(three_node(), t, h, CFG)
    assert r["mass"]["inflow_m3"] > 1
    assert r["mass"]["stored_m3"] == pytest.approx(r["mass"]["inflow_m3"], rel=1e-3)


def test_elevated_entrance_blocks_until_water_reaches_it():
    t = np.arange(0, 61, 10.0)
    r = sb.simulate(three_node(0.45), t, np.full(len(t), 0.40), CFG)
    assert r["t_inflow_min"] is None and r["t_block_min"] is None and r["mass"]["inflow_m3"] == 0


def test_outward_door_blocks_before_inward_door():
    t, h = ramp(60, 0.02)
    r = sb.simulate(three_node(0.45), t, h, CFG)
    d = {x["id"]: x for x in r["doors"]}
    assert d["D02"]["t_block_min"] < d["D01"]["t_block_min"]          # 0.26m < 0.47m
    assert r["first_blocked_door"] == "D02"
    assert r["t_inflow_min"] <= r["t_arrive_min"] <= r["t_block_min"]


def test_more_sills_delay_arrival():
    one = bld([{"id": "N01", "floor_elev_m": -2.0, "area_effective_m2": 15.0}],
              [{"id": "L01", "type": "유입구", "from": "GROUND", "to": "N01", "width_m": 1.0, "crest_elev_m": 0.0}],
              [{"id": "D01", "node": "N01"}])
    two = bld([{"id": "N01", "floor_elev_m": -0.3, "area_effective_m2": 4.0},
               {"id": "N02", "floor_elev_m": -2.0, "area_effective_m2": 15.0}],
              [{"id": "L01", "type": "유입구", "from": "GROUND", "to": "N01", "width_m": 1.0, "crest_elev_m": 0.0},
               {"id": "L02", "type": "턱", "from": "N01", "to": "N02", "width_m": 1.0, "crest_elev_m": -0.15}],
              [{"id": "D01", "node": "N02"}])
    t, h = ramp(60, 0.01)
    assert sb.simulate(two, t, h, CFG)["t_arrive_min"] > sb.simulate(one, t, h, CFG)["t_arrive_min"]


def test_submerged_sill_equalizes_without_overshoot():
    """같은 바닥의 두 노드 사이 낮은 턱: 수위가 같아지면 흐름이 멈추고 넘치지 않는다."""
    b = bld([{"id": "N01", "floor_elev_m": -1.0, "area_effective_m2": 10.0},
             {"id": "N02", "floor_elev_m": -1.0, "area_effective_m2": 10.0}],
            [{"id": "L01", "type": "유입구", "from": "GROUND", "to": "N01", "width_m": 1.0, "crest_elev_m": 0.0},
             {"id": "L02", "type": "턱", "from": "N01", "to": "N02", "width_m": 1.0, "crest_elev_m": -0.95}],
            [{"id": "D01", "node": "N02"}])
    t = np.array([0, 5, 10, 120.0])
    h = np.array([0, 0.1, 0.0, 0.0])                                  # 짧게 들어오고 끝
    r = sb.simulate(b, t, h, CFG)
    f = {n["id"]: n["final_depth_m"] for n in r["nodes"]}
    assert f["N01"] == pytest.approx(f["N02"], abs=0.005)
    assert r["mass"]["stored_m3"] == pytest.approx(r["mass"]["inflow_m3"], rel=1e-3)


def test_water_never_returns_to_ground():
    b = bld([{"id": "N01", "floor_elev_m": -1.0, "area_effective_m2": 5.0}],
            [{"id": "L01", "type": "유입구", "from": "GROUND", "to": "N01", "width_m": 1.0, "crest_elev_m": 0.0}],
            [{"id": "D01", "node": "N01"}])
    t = np.array([0, 10, 20, 60.0])
    r = sb.simulate(b, t, np.array([0, 0.2, 0.0, 0.0]), CFG)
    n = r["nodes"][0]
    assert n["final_depth_m"] > 0 and n["final_depth_m"] == pytest.approx(n["max_depth_m"], abs=1e-6)


def test_stair_submergence_adds_area_and_slows_rise_slightly():
    t, h = ramp(60, 0.02)
    on = sb.simulate(three_node(0.0), t, h, CFG)
    off = sb.simulate(three_node(0.0), t, h, CFG | {"stair_submergence": False})
    assert off["t_block_min"] <= on["t_block_min"] <= off["t_block_min"] + 2


def test_stage_volume_depth_round_trip():
    s = sb._Stage(16.0, [(3.6, 2.7), (2.0, 0.5)])
    for d in (0.0, 0.1, 0.5, 1.0, 3.0):
        assert s.depth(s.volume(d)) == pytest.approx(d, abs=1e-9)


def test_direct_rain_reaches_downstream_node():
    b = bld([{"id": "N01", "floor_elev_m": -2.0, "area_effective_m2": 16.0}],
            [{"id": "L01", "type": "계단", "from": "GROUND", "to": "N01", "width_m": 1.0, "crest_elev_m": 0.0,
              "top_elev_m": 0.0, "bottom_elev_m": -2.0, "plan_area_m2": 4.0, "area_rain_exposed_m2": 4.0}],
            [{"id": "D01", "node": "N01"}])
    t = np.arange(0, 61, 10.0)
    r = sb.simulate(b, t, np.zeros(len(t)), CFG, rain_mm_per_10min=np.full(len(t), 100 / 6))   # 시간당 100mm
    assert r["mass"]["inflow_m3"] == pytest.approx(0.4, rel=0.02)    # 0.1 m/h × 4 m² × 1 h
    assert r["t_inflow_min"] is None and r["nodes"][0]["final_depth_m"] > 0
