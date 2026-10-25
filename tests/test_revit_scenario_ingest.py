import json

import pytest

from src.engine import scenario_data
from src.revit import sync


def test_generated_building_arrives_as_test_without_scenario_b(tmp_path):
    """Revit 자동 생성(테스트) 건물: 내보내면 scenarios.json에 is_test로 들어가고, AI 판정 전이라 시나리오 B는 비어 있다."""
    p = tmp_path / "scenarios.json"
    sync.ingest_scenario("g1", "시험", {"is_test": True, "test_meta": {"type": "C", "seed": "42"},
                                       "source": "Revit 반지하 자동 생성(테스트)"}, "x.json", p)
    b = scenario_data.load(p)["g1"]
    assert b.is_test and b.test_meta == {"type": "C", "seed": "42"}
    assert not b.has_b and b.errors == []


def test_ingest_replaces_whole_entry_and_keeps_others(tmp_path):
    p = tmp_path / "scenarios.json"
    p.write_text(json.dumps({"buildings": {"other": {"jibun": "다른"}, "g1": {"jibun": "옛", "is_test": False}}}), encoding="utf-8")
    sync.ingest_scenario("g1", "새", {"is_test": True}, "x.json", p)
    d = json.loads(p.read_text(encoding="utf-8"))["buildings"]
    assert d["other"] == {"jibun": "다른"} and d["g1"]["jibun"] == "새" and d["g1"]["is_test"] is True


def test_bad_scenario_is_rejected(tmp_path):
    with pytest.raises(ValueError):
        sync.ingest_scenario("g1", "x", {"scenario_b": {"nodes": [{"id": "hall", "floor_elev_m": 0, "area_effective_m2": 1}]}},
                             "x.json", tmp_path / "s.json")
