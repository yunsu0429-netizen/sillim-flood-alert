"""서울 전역 웹: LLM 문장 검사·대체, 자치구 발령 조건."""
import numpy as np
import pytest

from src.seoul import llm


@pytest.fixture
def facts():
    llm._cache.clear()
    return {"mode": "live", "target": "t", "values": {"grade": "경고", "depth_now": "8cm", "depth_60": "17cm", "rain60": "58mm"},
            "labels": {"grade": "등급", "depth_now": "지금", "depth_60": "예상", "rain60": "최근 1시간 강우"},
            "allowed_actions": ["road_no_entry", "road_detour"], "must_actions": ["road_no_entry"],
            "default_actions": ["road_no_entry"], "limit": "참고 정보"}


def ai(**k):
    return {"summary": "지금 등급은 {grade}이고 60분 뒤 {depth_60}까지 고일 수 있습니다.".replace("60분 뒤", "한동안 뒤"),
            "reasons": ["최근 강우가 {rain60}입니다."], "action_ids": ["road_no_entry"]} | k


def run(f, a):
    return llm.explain(f, ask=lambda _: (a, "m"))


def test_ok_fills_values(facts):
    r = run(facts, ai())
    assert r["source"] == "ai" and "17cm" in r["summary"] and "{" not in r["summary"] + r["reasons"][0]


def test_caution_is_fixed_and_josa(facts):
    facts["values"]["grade"] = "주의"
    r = run(facts, ai(summary="지금은 {grade}으로 봅니다."))
    assert r["caution"] == "참고 정보" and "주의로" in r["summary"]


@pytest.mark.parametrize("bad", [
    {"summary": "{grade} 상태이며 30cm까지 고입니다."}, {"summary": "{grade}이고 {depth_99}입니다."},
    {"reasons": ["이곳은 안전합니다."]}, {"reasons": ["당장 위험 신호는 없습니다."]}, {"summary": "'위험' 등급이며 {depth_now}입니다."}, {"action_ids": ["basement_now"]},
    {"action_ids": ["road_detour"]}, {"reasons": []}, {"summary": "비가 많이 옵니다."}])
def test_bad_becomes_template(facts, bad):
    r = run(facts, ai(**bad))
    assert r["source"] == "template" and "경고" in r["summary"] and r["actions"] == [llm.ACTIONS["road_no_entry"]]


def test_failure_becomes_template(facts):
    def boom(_):
        raise RuntimeError("x")
    assert llm.explain(facts, ask=boom)["source"] == "template"


def test_cached_only_when_ok(facts):
    run(facts, ai(reasons=[]))
    assert run(facts, ai())["source"] == "ai"
    assert llm.explain(facts, ask=None if False else (lambda _: 1 / 0))["cached"] is True


def test_gate_missing_is_nan_and_lookback():
    from src.config import load_params
    from src.seoul.engine import Engine
    e = Engine.__new__(Engine)
    e.rm = load_params()["risk_model"]
    e.S = type("S", (), {"gu_names": ["가구", "나구"], "stn_gu": np.array(["가구"])})()
    R = np.zeros((1, 40))
    R[0, 5] = 30
    g = e.gate(R)
    assert np.isnan(g[1]).all() and g[0, 5] == 1 and g[0, 20] == 1 and g[0, 39] == 0
    R[0, 30:] = np.nan
    assert np.isnan(e.gate(R)[0, 36])
