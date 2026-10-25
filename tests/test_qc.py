from datetime import datetime, timedelta

from src.config import load_params
from src.engine import qc

Q = load_params()["risk_model"]["qc"]
T = datetime(2025, 7, 1, 12, 0)


def series(vals, step=10):
    return [(T - timedelta(minutes=step * (len(vals) - 1 - i)), v) for i, v in enumerate(vals)]


def reasons(flags, kind=None):
    return [f["reason"] for f in flags if kind is None or f["kind"] == kind]


def test_clean_data_has_no_flags():
    g = {"a": series([0, 1, 3, 5, 2]), "b": series([0, 2, 4, 6, 1]), "c": series([0, 1, 2, 4, 3])}
    s = {"21-0001": [(ts, 0.3 + 0.1 * i, "ok") for i, (ts, _) in enumerate(series([0] * 6, 2))]}
    assert qc.check(T, g, s, {"21-0001": 1.5}, Q) == []


def test_spatial_outlier_and_record_rain():
    g = {"a": series([0, 0, 25]), "b": series([0, 0, 0]), "c": series([0, 0, 0.5]), "d": series([0, 0, 0])}
    r = reasons(qc.check(T, g, {}, {}, Q), "rain")
    assert any("혼자 25mm" in x for x in r)
    g2 = {"a": series([45]), "b": series([40]), "c": series([42])}
    assert any("기록적" in x for x in reasons(qc.check(T, g2, {}, {}, Q)))


def test_stuck_gauge():
    g = {"a": series([2.5] * 7), "b": series([0, 1, 3, 2, 1, 0, 0]), "c": series([0, 1, 2, 2, 1, 0, 0])}
    assert any("연속" in x for x in reasons(qc.check(T, g, {}, {}, Q)))


def test_sewer_spike_and_range_flagged_but_not_changed():
    rows = [(T - timedelta(minutes=6), 0.40, "ok"), (T - timedelta(minutes=4), 1.60, "ok"),
            (T - timedelta(minutes=2), 0.42, "ok"), (T, 9.0, "ok")]
    obs = {"21-0003": list(rows)}
    f = qc.check(T, {}, obs, {"21-0003": 1.5}, Q)
    r = reasons(f, "sewer")
    assert any("튀었다가" in x for x in r) and any("범위 밖" in x for x in r)
    assert obs["21-0003"] == rows                       # 자동 보정하지 않음


def test_disabled():
    assert qc.check(T, {"a": series([99])}, {}, {}, {"enabled": False}) == []
