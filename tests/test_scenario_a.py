from src.engine import scenario_a as sa
from src.engine.scenario_data import Opening

T = [0, 10, 20, 30, 40, 50, 60]


def test_crossing_is_interpolated_between_steps():
    h = [0.0, 0.10, 0.30, 0.30, 0.30, 0.30, 0.30]
    assert sa.first_crossing_min(T, h, 0.20) == 15.0


def test_barrier_splits_the_verdict():
    """수위 0.5m: 개구부(0.3m)는 넘지만 차수판 윗변(0.3+0.6=0.9m)은 넘지 못함 → 차수판이 있으면 침수 아님."""
    h = [0.0, 0.2, 0.5, 0.5, 0.5, 0.5, 0.5]
    without = sa.evaluate([Opening("W1", 0.3)], T, h)
    with_b = sa.evaluate([Opening("W1", 0.3, True, 0.6)], T, h)
    assert without["flooded"] and without["t_A_flood_min"] == 13.33
    assert not with_b["flooded"] and with_b["t_A_flood_min"] is None
    assert with_b["openings"][0]["barrier_top_elev_m"] == 0.9


def test_water_above_barrier_top_floods():
    h = [0.0, 0.5, 1.0, 1.0, 1.0, 1.0, 1.0]
    r = sa.evaluate([Opening("W1", 0.3, True, 0.6)], T, h)
    assert r["flooded"] and r["t_A_flood_min"] == 18.0


def test_building_result_is_earliest_opening():
    h = [0.0, 0.1, 0.2, 0.3, 0.4, 0.5, 0.6]
    r = sa.evaluate([Opening("W1", 0.35), Opening("W2", 0.15)], T, h)
    assert r["first_opening"] == "W2" and r["t_A_flood_min"] == 15.0


def test_already_over_at_start_and_never_reached():
    assert sa.first_crossing_min(T, [0.4] * 7, 0.2) == 0.0
    assert sa.first_crossing_min(T, [0.1] * 7, 0.2) is None


def test_equal_to_top_is_not_flooding():
    assert sa.first_crossing_min(T, [0.0, 0.2, 0.2, 0.2, 0.2, 0.2, 0.2], 0.2) is None


def test_fallback_uses_existing_sill_and_barrier():
    o = sa.from_existing(0.12, 0.3)[0]
    assert o.barrier_installed and abs(o.barrier_top_elev_m - 0.42) < 1e-9
    assert sa.from_existing(0.12, 0.0)[0].barrier_top_elev_m == 0.12
    assert sa.from_existing(float("nan"), 0.0) == []
