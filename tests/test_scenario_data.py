import copy

from src.engine import scenario_data as sd

OK = {
    "jibun": "시험",
    "scenario_a": {"openings": [{"id": "W1", "sill_elev_m": 0.3, "barrier_installed": True, "barrier_height_m": 0.6}]},
    "scenario_b": {
        "nodes": [{"id": "N01", "name": "현관홀", "floor_elev_m": 0.45, "area_effective_m2": 6.2},
                  {"id": "N02", "name": "지하 공용복도", "floor_elev_m": -2.7, "area_effective_m2": 16.3}],
        "links": [{"id": "L01", "type": "유입구", "from": "GROUND", "to": "N01", "width_m": 1.2, "crest_elev_m": 0.45,
                   "inlet_door": "있음"},
                  {"id": "L02", "type": "계단", "from": "N01", "to": "N02", "width_m": 1.0, "crest_elev_m": 0.45,
                   "top_elev_m": 0.45, "bottom_elev_m": -2.7, "plan_area_m2": 3.6}],
        "doors": [{"id": "D01", "unit": "B01호", "node": "N02", "swing": "바깥여닫이"},
                  {"id": "D02", "unit": "B02호", "node": "N02", "swing": "안여닫이"}],
    },
}


def parse(d):
    return sd.parse_building("g1", d)


def test_valid_example_parses_without_errors():
    b = parse(OK)
    assert b.errors == [] and b.has_b
    assert [n.id for n in b.nodes] == ["N01", "N02"] and b.links[0].is_inlet and not b.links[1].is_inlet
    assert b.openings[0].barrier_top_elev_m == 0.3 + 0.6          # 윗변 = 개구부 하단 + 차수판 높이
    assert [r.block_m for r in b.doors] == [0.26, 0.47]


def test_unknown_swing_defaults_to_outward_threshold_with_warning():
    d = copy.deepcopy(OK)
    d["scenario_b"]["doors"][0]["swing"] = "미상"
    b = parse(d)
    assert b.doors[0].block_m == 0.26 and any("미상" in w for w in b.warnings)


def test_bad_enum_and_missing_node_are_errors():
    d = copy.deepcopy(OK)
    d["scenario_b"]["links"][1]["type"] = "경사로"
    d["scenario_b"]["doors"][0]["node"] = "N09"
    b = parse(d)
    assert not b.has_b
    assert any("type" in e for e in b.errors) and any("N09" in e for e in b.errors)


def test_isolated_node_and_no_door_are_warnings_only():
    d = copy.deepcopy(OK)
    d["scenario_b"]["nodes"].append({"id": "N03", "name": "창고", "floor_elev_m": -2.7, "area_effective_m2": 4})
    d["scenario_b"]["doors"] = []
    b = parse(d)
    assert b.has_b
    assert any("N03" in w and "고립" in w for w in b.warnings) and any("문" in w for w in b.warnings)


def test_stair_requires_top_and_bottom_and_ids_follow_rule():
    d = copy.deepcopy(OK)
    del d["scenario_b"]["links"][1]["bottom_elev_m"]
    d["scenario_b"]["nodes"][0]["id"] = "hall"
    b = parse(d)
    assert any("bottom_elev_m" in e for e in b.errors) and any("N01" in e for e in b.errors)


def test_barrier_absent_means_top_is_sill():
    d = copy.deepcopy(OK)
    d["scenario_a"]["openings"][0]["barrier_installed"] = False
    assert parse(d).openings[0].barrier_top_elev_m == 0.3


def test_repo_file_loads_and_example_is_marked_test():
    bs = sd.load()
    b = bs["1983193398804417340300000000"]
    assert b.is_test and b.has_b and b.errors == []
