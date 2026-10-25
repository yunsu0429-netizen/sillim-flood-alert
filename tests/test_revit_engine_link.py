"""Revit → 웹 반영이 판정까지 이어지는지: spaces.json 입구 값이 등급용 문턱이 되고, 파일이 바뀌면 재시작 없이 다시 읽는다."""
import copy
import json
import os
import time

import pytest

from src.config import ROOT, load_params
from src.engine.forecast import RiskEngine

GID = "1983193398804417340300000000"          # 신림동 419-1


@pytest.fixture(scope="module")
def base_spaces():
    return json.loads((ROOT / "data/manual/spaces.json").read_text(encoding="utf-8"))


def engine_with(tmp_path, spaces):
    p = load_params()
    path = tmp_path / "spaces.json"
    path.write_text(json.dumps(spaces, ensure_ascii=False), encoding="utf-8")
    p["risk_model"]["indoor"]["spaces_path"] = str(path)       # 절대 경로 → ROOT 무시
    eng = RiskEngine(p)
    eng.set_openings([])
    bid = int(eng.static.index[eng.static.gid.astype(str) == GID][0])
    return eng, path, bid


def with_sill(spaces, door, window, assumed=()):
    s = copy.deepcopy(spaces)
    for n in s["buildings"][GID]["nodes"]:
        if n["id"] == "door":
            n["sill_m"], n["assumed"] = door, list(assumed)
        if n["id"] == "window":
            n["sill_m"], n["assumed"] = window, list(assumed)
    return s


def test_revit_sill_drives_grading_threshold(tmp_path, base_spaces):
    eng, _, bid = engine_with(tmp_path, with_sill(base_spaces, 0.30, 0.45))
    m = eng.model
    assert m.sill[bid] == pytest.approx(0.30)                  # 입구 중 가장 낮은 문턱 → '물이 문턱을 넘음' 판정에 쓰임
    assert m.op_quality[bid] == "spaces"
    assert m.op_width[bid] == pytest.approx(1.2)


def test_assumed_sill_is_marked(tmp_path, base_spaces):
    eng, _, bid = engine_with(tmp_path, with_sill(base_spaces, 0.10, 0.20, assumed=["sill_m"]))
    assert eng.model.op_quality[bid] == "spaces_assumed"


def test_reload_without_restart(tmp_path, base_spaces):
    eng, path, bid = engine_with(tmp_path, with_sill(base_spaces, 0.30, 0.45))
    assert not eng.reload_spaces_if_changed()                  # 안 바뀌면 그대로
    time.sleep(0.05)
    path.write_text(json.dumps(with_sill(base_spaces, 0.05, 0.45), ensure_ascii=False), encoding="utf-8")
    os.utime(path, (time.time() + 5, time.time() + 5))         # 파일 시각이 확실히 바뀌게
    assert eng.reload_spaces_if_changed()
    assert eng.model.sill[bid] == pytest.approx(0.05)
