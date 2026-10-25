"""Revit AI 판정의 코드 부분 (Claude 호출 없이): 파생 사실, 면적 계산, 결과 조립, 채점."""
import pytest

from src.revit import ai_judge, geom_area


def rect(x0, y0, x1, y1):
    return [[x0, y0], [x1, y0], [x1, y1], [x0, y1]]


def outline_walls():
    pts = rect(0, 0, 12, 8) + [[0, 0]]
    return [{"id": f"W{k}", "p0": pts[k], "p1": pts[k + 1], "thickness_m": 0.2, "base_z": -1.2, "top_z": 1.2,
             "is_building_outline": True} for k in range(4)]


@pytest.fixture
def facts():
    """B형: 지면 현관 홀(0m) → 경사 계단(0 → −1.9m) → 턱 띠(−1.78m) → 지하 복도(−1.9m), 복도 쪽 벽에 세대 문 2개."""
    return {
        "schema": "sillim-flood-facts/1", "web_id": "g-test", "building_outline": rect(0, 0, 12, 8),
        "floors": [
            {"id": "F1", "polygon": rect(0, 4.9, 2.2, 8), "top_z_min": 0.0, "top_z_max": 0.0},
            {"id": "F2", "polygon": rect(2.2, 6.0, 5.0, 7.8), "top_z_min": -1.9, "top_z_max": 0.0,
             "slope_low": [5.0, 6.9, -1.9], "slope_high": [2.2, 6.9, 0.0]},
            {"id": "F3", "polygon": rect(5.0, 4.9, 5.15, 8), "top_z_min": -1.78, "top_z_max": -1.78},
            {"id": "F4", "polygon": rect(5.15, 4.9, 12, 8), "top_z_min": -1.9, "top_z_max": -1.9},
        ],
        "walls": outline_walls() + [{"id": "WI", "p0": [0.2, 4.9], "p1": [11.8, 4.9], "thickness_m": 0.2,
                                     "base_z": -1.9, "top_z": 2.4, "is_building_outline": False}],
        "doors": [
            {"id": "D-a", "host_wall": "WI", "xy": [7, 4.9], "sill_z": -1.9, "width_m": 0.82, "facing": [0, 1], "opens_toward": [0, 1]},
            {"id": "D-b", "host_wall": "WI", "xy": [10, 4.9], "sill_z": -1.9, "width_m": 0.85, "facing": [0, 1], "opens_toward": [0, -1]},
        ],
        "openings": [{"id": "O1", "host_wall": "W3", "p0": [0, 5.1], "p1": [0, 7.8], "bottom_z": 0.0, "top_z": 2.1}],
    }


AI = {
    "floors": [{"id": "F1", "role": "저류노드", "reason": "지면 현관 홀", "confidence": "높음"},
               {"id": "F2", "role": "계단", "reason": "경사 바닥", "confidence": "높음"},
               {"id": "F3", "role": "제외", "reason": "계단 아래 턱 띠", "confidence": "중간"},
               {"id": "F4", "role": "저류노드", "reason": "지하 복도", "confidence": "높음"}],
    "nodes": [{"id": "N01", "name": "현관 홀", "floor_ids": ["F1"], "reason": "", "confidence": "높음"},
              {"id": "N02", "name": "지하 공용복도", "floor_ids": ["F4"], "reason": "", "confidence": "높음"}],
    "links": [{"id": "L01", "type": "유입구", "from": "GROUND", "to": "N01", "element_ids": ["O1"], "reason": "", "confidence": "높음"},
              {"id": "L02", "type": "계단", "from": "N01", "to": "N02", "element_ids": ["F2", "F3"], "reason": "", "confidence": "높음"}],
    "doors": [{"element_id": "D-a", "is_target": True, "door_id": "D01", "unit": "B01호", "node": "N02", "reason": "", "confidence": "높음"},
              {"element_id": "D-b", "is_target": True, "door_id": "D02", "unit": "B02호", "node": "N02", "reason": "", "confidence": "높음"}],
    "notes": [],
}


def test_derive_finds_door_sides_and_swing(facts):
    d = {x["id"]: x for x in geom_area.derive(facts)["doors"]}
    assert d["D-a"]["floor_facing_side"] == "F4" and d["D-a"]["floor_back_side"] is None
    assert d["D-a"]["opens_toward_side"] == "facing" and d["D-b"]["opens_toward_side"] == "back"
    fl = {x["id"]: x for x in geom_area.derive(facts)["floors"]}
    assert fl["F2"]["sloped"] and fl["F4"]["covered_ratio"] == 1.0


def test_wall_overlap_is_removed_from_area(facts):
    a = geom_area.node_areas(facts, ["F4"], ["F2"])
    assert a["total_m2"] == pytest.approx(6.85 * 3.1, abs=0.01)
    # 바닥(−1.9m)에 닿는 안쪽 벽(−1.9 ~ 2.4m)의 절반 두께만 뺀다. 외벽은 −1.2m부터라 이 바닥에 닿지 않아 빼지 않음
    assert a["effective_m2"] == pytest.approx(a["total_m2"] - (11.8 - 5.15) * 0.1, abs=0.01)
    assert a["excluded_m2"] == pytest.approx(0.665, abs=0.01) and a["cover"] == "있음" and a["rain_exposed_m2"] == 0


def test_wall_reaching_floor_is_removed_but_floating_wall_is_not(facts):
    for w in facts["walls"]:
        if w["is_building_outline"]:
            w["base_z"] = -1.9                                           # 외벽이 지하 바닥까지 내려오면 빼야 함
    a = geom_area.node_areas(facts, ["F4"], ["F2"])
    assert a["effective_m2"] == pytest.approx((11.9 - 5.15) * (7.9 - 5.0), abs=0.05)


def test_assemble_computes_numbers_and_swing(facts):
    r = ai_judge.assemble(facts, AI)
    assert r["errors"] == []
    n = {x["id"]: x for x in r["scenario_b"]["nodes"]}
    assert n["N01"]["floor_elev_m"] == 0.0 and n["N02"]["floor_elev_m"] == -1.9
    l = {x["id"]: x for x in r["scenario_b"]["links"]}
    assert l["L02"]["top_elev_m"] == 0.0 and l["L02"]["bottom_elev_m"] == -1.9 and l["L02"]["width_m"] == pytest.approx(1.8, abs=0.01)
    assert l["L01"]["width_m"] == pytest.approx(2.7, abs=0.01) and l["L01"]["crest_elev_m"] == 0.0
    sw = {x["id"]: x["swing"] for x in r["scenario_b"]["doors"]}
    assert sw == {"D01": "바깥여닫이", "D02": "안여닫이"}
    assert r["writes"]["D-a"]["FL_막힘기준수심_m"] == 0.26 and r["writes"]["D-b"]["FL_막힘기준수심_m"] == 0.47
    assert r["writes"]["F4"]["FL_노드ID"] == "N02" and r["writes"]["F2"]["FL_연결유형"] == "계단"
    assert [m["link_id"] for m in r["markers"]] == ["L01"]                 # 개구부에는 매개변수가 없어 표시 객체로


def test_unknown_swing_when_not_measured(facts):
    facts["doors"][0]["opens_toward"] = None
    r = ai_judge.assemble(facts, AI)
    assert r["scenario_b"]["doors"][0]["swing"] == "미상" and r["writes"]["D-a"]["FL_막힘기준수심_m"] == 0.26


def test_grade_against_truth(facts):
    r = ai_judge.assemble(facts, AI)
    truth = {"scenario_b": {
        "nodes": [{"id": "N01", "floor_elev_m": 0.0, "area_effective_m2": 4.0}, {"id": "N02", "floor_elev_m": -1.9, "area_effective_m2": 19.6}],
        "links": [{"id": "L01", "type": "유입구", "from": "GROUND", "to": "N01", "crest_elev_m": 0.0},
                  {"id": "L02", "type": "계단", "from": "N01", "to": "N02", "crest_elev_m": 0.0}],
        "doors": [{"id": "D01", "swing": "바깥여닫이"}, {"id": "D02", "swing": "안여닫이"}]}, "expect": {}}
    g = ai_judge.grade(r["scenario_b"], truth)
    assert g["node_count"]["ok"] and g["link_structure_ok"] and g["target_doors"]["ok"] and g["swing_correct"] == "2/2"
    assert g["crest_error_m"] == [0.0, 0.0]


def test_check_shape_rejects_unknown_ids(facts):
    bad = dict(AI, nodes=[{"id": "N01", "name": "x", "floor_ids": ["F99"], "reason": "", "confidence": "높음"}])
    with pytest.raises(ValueError):
        ai_judge._check_shape(bad, facts)


def test_code_corrects_door_ai_missed(facts):
    """AI가 한쪽만 바닥인 문을 대상 아님으로 답해도 규칙대로 대상으로 정정하고 경고를 남긴다."""
    ai = {**AI, "doors": [dict(AI["doors"][0], is_target=False, door_id="", unit="", node=""), AI["doors"][1]]}
    r = ai_judge.assemble(facts, ai)
    ids = {d["id"] for d in r["scenario_b"]["doors"]}
    assert len(r["scenario_b"]["doors"]) == 2 and "D02" in ids and len(ids) == 2
    assert any("정정" in w for w in r["warnings"]) and r["writes"]["D-a"]["FL_AI확신도"] == "낮음"


def test_grade_matches_doors_by_position(facts):
    r = ai_judge.assemble(facts, AI)
    truth = {"scenario_b": {"nodes": r["scenario_b"]["nodes"], "links": r["scenario_b"]["links"],
                            "doors": [{"id": "D9", "swing": "안여닫이", "xy": [10, 4.9]}, {"id": "D8", "swing": "바깥여닫이", "xy": [7, 4.9]}]},
             "expect": {}}
    g = ai_judge.grade(r["scenario_b"], truth)
    assert g["swing_correct"] == "2/2" and g["target_doors"]["missed"] == []
