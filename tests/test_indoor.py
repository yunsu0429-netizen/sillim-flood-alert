import numpy as np
import pytest

from src.config import load_params
from src.engine import indoor

CFG = load_params()["risk_model"]["indoor"]


def one_room(sill=0.1, barrier_m=0.0, width=1.0, area=80.0, n=1, deployed=False):
    return indoor.build(indoor.default_nodes(CFG, np.full(n, sill), np.full(n, barrier_m), width,
                                             np.full(n, area / CFG["default"]["area_ratio"]), deployed), n)


def run(net, y, util=np.nan, hc=1.0):
    y = np.atleast_2d(np.asarray(y, dtype=float))
    S = y.shape[1]
    return indoor.simulate(net, y, np.full(y.shape, util), np.full(y.shape[0], hc), np.full(S, 600.0), CFG)


def test_dry_outside_no_water():
    r = run(one_room(), np.zeros((1, 12)))
    assert r["depth"].max() == 0 and r["vol_surface"].max() == 0


def test_shallow_outside_accumulates_deeper_than_outside():
    """바깥 15cm(문턱 위 5cm)가 2시간 이어지면 실내는 바깥보다 훨씬 깊어진다 — 그러나 바깥 수면보다 높아지지는 않는다."""
    net = one_room(sill=0.10)
    r = run(net, np.full((1, 12), 0.15))
    d = r["depth"][net.occupied, 0]
    assert d[-1] > 0.15                                   # 바깥 수심보다 깊다 (막다른 공간)
    assert np.all(np.diff(d) >= -1e-12)                   # 계속 쌓인다
    surface = CFG["default"]["floor_m"] + d[-1]
    assert surface <= 0.15 + 1e-6                          # 실내 수면 ≤ 바깥 수면 (잠긴 위어로 저절로 멈춤)


def test_mass_balance():
    net = one_room()
    r = run(net, np.linspace(0, 0.4, 12)[None, :])
    vol = r["depth"][net.occupied, 0, -1] * net.p["area"][net.occupied, 0]
    assert vol == pytest.approx(r["vol_surface"][0, -1], rel=1e-9)


def test_barrier_blocks_until_overtopped():
    low = run(one_room(sill=0.1, barrier_m=0.3, deployed=True), np.full((1, 6), 0.35))
    high = run(one_room(sill=0.1, barrier_m=0.3, deployed=True), np.full((1, 6), 0.5))
    open_ = run(one_room(sill=0.1, barrier_m=0.3, deployed=False), np.full((1, 6), 0.35))
    assert low["depth"].max() == 0
    assert high["depth"].max() > 0
    assert open_["depth"].max() > 0                       # 차수판을 안 세우면 들어온다


def test_chain_spills_to_next_space():
    nodes = [{"id": "door", "kind": "출입구", "entry": "surface", "sill_m": 0.0, "width_m": 1.2, "next": "stair"},
             {"id": "stair", "kind": "계단실", "storage": True, "area_m2": 4, "floor_m": -1.2, "height_m": 0.2,
              "next": "unit"},
             {"id": "unit", "kind": "반지하 세대", "storage": True, "occupied": True, "area_m2": 40, "floor_m": -1.2,
              "height_m": 2.4}]
    net = indoor.build(nodes)
    r = run(net, np.full((1, 6), 0.2))
    k_st, k_un = net.ids.index("stair"), net.ids.index("unit")
    assert r["depth"][k_st, 0, -1] == pytest.approx(0.2)        # 계단실은 넘침 높이까지만
    assert r["depth"][k_un, 0, -1] > 0                          # 넘친 물이 세대로
    total = sum(r["depth"][k, 0, -1] * net.p["area"][k, 0] for k in (k_st, k_un))
    assert total == pytest.approx(r["vol_surface"][0, -1], rel=1e-9)


def test_sewer_backflow_and_check_valve():
    def net(cv):
        return indoor.build([{"id": "drain", "entry": "sewer", "check_valve": cv, "drain_cda_m2": 0.003, "next": "unit"},
                             {"id": "unit", "storage": True, "area_m2": 40, "floor_m": -1.2, "height_m": 2.4}])
    y = np.zeros((1, 6))
    assert run(net(False), y, util=1.5, hc=1.0)["depth"].max() > 0      # 만관 초과 → 바닥배수구로 역류
    assert run(net(True), y, util=1.5, hc=1.0)["depth"].max() == 0      # 체크밸브
    assert run(net(False), y, util=np.nan)["depth"].max() == 0          # 하수관 자료 없음 → 역류 없음
    assert run(net(False), y, util=0.5, hc=1.0)["depth"].max() == 0     # 관 반만 참 → 하수 수면이 바닥보다 낮음


def test_vectorized_matches_single():
    nets = one_room(sill=0.1, n=3)
    ys = np.array([np.full(8, 0.12), np.full(8, 0.2), np.zeros(8)])
    rv = run(nets, ys)
    for i in range(3):
        r1 = run(one_room(sill=0.1), ys[i:i + 1])
        assert np.allclose(rv["depth"][:, i], r1["depth"][:, 0])


@pytest.mark.parametrize("nodes,msg", [
    ([{"id": "a", "storage": True, "next": "b"}, {"id": "b", "storage": True, "next": "a"}], "고리"),
    ([{"id": "a", "storage": True, "next": "zz"}], "연결대상"),
    ([{"id": "w", "entry": "surface"}, {"id": "u", "storage": True}], "이어지지"),
    ([{"id": "w", "entry": "river", "next": "u"}, {"id": "u", "storage": True}], "진입점"),
])
def test_build_rejects_bad_networks(nodes, msg):
    with pytest.raises(ValueError, match=msg):
        indoor.build(nodes)
