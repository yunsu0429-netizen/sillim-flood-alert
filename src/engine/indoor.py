"""반지하 실내 침수 — 유입량 누적 + 공간 사슬 (docs/references.md §12).

원칙: 바깥(도로) 수위 ≠ 실내 수위. 바깥은 물이 흘러 지나가는 곳이고 반지하는 빠져나갈 곳이 없는 막다른 곳이므로,
바깥 수위가 얕아도 입구를 넘는 유입이 이어지면 실내 물은 계속 쌓인다 → 유입량(m³/s)을 시간 적분해 실내 수위를 구한다.

공간 모델 (공간 종류와 무관하게 하나의 구조: 노드 + 다음 노드)
  노드 속성: 공간유형(이름표, 계산에 안 씀) · 저류공간여부 · 연결대상(next) · 진입점(none/surface/sewer)
             · 문턱(sill_m, 지면 기준) · 폭(width_m) · 차수판(barrier, barrier_m) · 체크밸브(check_valve)
             · 바닥 높이(floor_m, 지면 기준, 음수) · 면적(area_m2) · 넘침 높이(height_m, 바닥에서 이 높이까지 차면 다음 노드로)
  저류 노드는 물을 쌓고, 통과 노드(창문·계단실·바닥배수구 등)는 받은 물을 즉시 다음 노드로 넘긴다.

유입 공식
  지표수 입구 — 사각 위어 (SWMM 5 Reference Manual Vol. II 위어식, Cw = 1.84 m^0.5/s = 3.33 ft^0.5/s)
      Q = Cw·L·h_u^1.5,  h_u = 바깥수심 − (문턱 + 차수판)
      실내 물이 문턱보다 높아지면 잠긴 위어 보정 (Villemonte 1947): Q ×= (1 − (h_d/h_u)^1.5)^0.385, h_d ≥ h_u면 0
      → 실내 수면이 바깥 수면에 닿으면 유입이 저절로 멈춘다 (인위적 상한 없음)
  하수 역류 입구 — 오리피스 (SWMM 맨홀 역류와 같은 식)
      Q = CdA·√(2g·Δh),  Δh = 하수 수면 − max(바닥, 실내 수면),  하수 수면 = −관 위 흙두께 + (U − 1)·H_crit
      체크밸브가 있으면 0. 하수관 자료가 없으면(U = NaN) 0.

단위: m, s, m³. 모든 배열은 [건물] (같은 구조의 공간망을 여러 건물에 한꺼번에 계산).
"""
from dataclasses import dataclass, field

import numpy as np

G = 9.81
ENTRIES = ("none", "surface", "sewer")


@dataclass
class Net:
    """공간망 (구조는 건물 공통, 수치는 노드×건물 배열). order는 상류 → 하류."""
    ids: list
    kind: list
    storage: np.ndarray                  # [K] bool
    nxt: np.ndarray                      # [K] 하류 노드 번호, -1 없음
    entry: list                          # [K] none/surface/sewer
    p: dict                              # 이름 → [K, n] (sill, width, barrier_h, check_valve, area, floor, height)
    occupied: int                        # 사람이 지내는 노드 (실내 수위로 보여줄 곳)
    assumed: dict = field(default_factory=dict)   # 노드 id → 가정값인 속성 이름 목록 (화면 표시용)
    order: list = field(default_factory=list)

    @property
    def n(self):
        return self.p["sill"].shape[1]


def build(nodes: list[dict], n: int = 1) -> Net:
    """노드 목록(dict, spaces.json 형식) → Net. 값은 스칼라(모든 건물 같음) 또는 길이 n 배열."""
    ids = [d["id"] for d in nodes]
    if len(set(ids)) != len(ids):
        raise ValueError(f"공간 id 중복: {ids}")
    K = len(nodes)
    for d in nodes:
        if d.get("next") and d["next"] not in ids:
            raise ValueError(f"{d['id']}: 연결대상 {d['next']} 없음")
        if d.get("entry", "none") not in ENTRIES:
            raise ValueError(f"{d['id']}: 진입점은 {ENTRIES} 중 하나")
    nxt = np.array([ids.index(d["next"]) if d.get("next") else -1 for d in nodes])
    storage = np.array([bool(d.get("storage")) for d in nodes])

    def arr(key, default):
        out = np.zeros((K, n))
        for k, d in enumerate(nodes):
            v = d.get(key)
            out[k] = default if v is None else np.broadcast_to(np.asarray(v, dtype=float), (n,))
        return out
    p = {"sill": arr("sill_m", 0.0), "width": arr("width_m", 0.0), "area": arr("area_m2", 1.0),
         "floor": arr("floor_m", 0.0), "height": arr("height_m", 0.0), "cda": arr("drain_cda_m2", 0.0)}
    p["barrier_h"] = np.array([np.broadcast_to(np.asarray(0.0 if d.get("barrier_m") is None else d["barrier_m"],
                                                          dtype=float), (n,))
                               if d.get("barrier") else np.zeros(n) for d in nodes])
    p["check_valve"] = np.array([np.broadcast_to(np.asarray(bool(d.get("check_valve")), dtype=bool), (n,))
                                 for d in nodes])
    occ = [k for k, d in enumerate(nodes) if d.get("occupied")]
    stores = list(np.flatnonzero(storage))
    if not stores:
        raise ValueError("저류 공간이 하나도 없음")
    net = Net(ids, [d.get("kind", "") for d in nodes], storage, nxt, [d.get("entry", "none") for d in nodes], p,
              occ[0] if occ else stores[-1], {d["id"]: list(d.get("assumed", [])) for d in nodes})
    net.order = _topo(net)
    lost = [net.ids[k] for k in range(K) if net.entry[k] != "none" and _sink(net, k) < 0]
    if lost:
        raise ValueError(f"입구 {lost}의 물이 쌓일 저류 공간으로 이어지지 않음")
    return net


def _topo(net: Net) -> list:
    """상류 → 하류 순서. 고리가 있으면 오류."""
    K = len(net.ids)
    indeg = np.zeros(K, dtype=int)
    for j in net.nxt:
        if j >= 0:
            indeg[j] += 1
    order, ready = [], [k for k in range(K) if indeg[k] == 0]
    while ready:
        k = ready.pop(0)
        order.append(k)
        j = net.nxt[k]
        if j >= 0:
            indeg[j] -= 1
            if indeg[j] == 0:
                ready.append(j)
    if len(order) != K:
        raise ValueError("공간 연결에 고리가 있음")
    return order


def _sink(net: Net, k: int) -> int:
    """노드 k의 물이 결국 쌓이는 저류 노드 (없으면 -1)."""
    path = _path(net, k)
    return path[0] if path else -1


def _path(net: Net, k: int) -> list:
    """노드 k에서 하류로 이어지는 저류 노드들 (가까운 순)."""
    out, seen = [], 0
    while k >= 0 and seen <= len(net.ids):
        if net.storage[k]:
            out.append(k)
        k, seen = net.nxt[k], seen + 1
    return out


def default_nodes(cfg: dict, sill, barrier_m, width_m, footprint_m2, deployed: bool = False) -> list[dict]:
    """실내 자료가 없는 건물의 가정 공간망: 대표 입구(창문·출입구 중 가장 낮은 문턱) → 반지하 한 칸.
    deployed = 차수판을 세운 경우 (개구부 초과·차수판 고려 초과와 같은 구분). 무엇이 가정값인지 assumed에 남긴다."""
    d = cfg["default"]
    bar = np.nan_to_num(np.asarray(barrier_m, dtype=float))
    nodes = [{"id": "opening", "kind": "대표 입구(창문·출입구)", "storage": False, "next": "unit", "entry": "surface",
              "sill_m": np.nan_to_num(np.asarray(sill, dtype=float), nan=0.0), "width_m": width_m,
              "barrier": deployed, "barrier_m": bar, "assumed": ["width_m"]},
             {"id": "unit", "kind": "반지하 세대", "storage": True, "occupied": True,
              "area_m2": np.maximum(np.asarray(footprint_m2, dtype=float) * d["area_ratio"], d["area_min_m2"]),
              "floor_m": d["floor_m"], "height_m": d["height_m"], "assumed": ["area_m2", "floor_m", "height_m"]}]
    if d.get("sewer_drain"):
        nodes.append({"id": "drain", "kind": "바닥배수구", "storage": False, "next": "unit", "entry": "sewer",
                      "check_valve": False, "drain_cda_m2": cfg["sewer"]["drain_cda_m2"],
                      "assumed": ["check_valve", "drain_cda_m2"]})
    return nodes


def simulate(net: Net, out_depth, util, h_crit, dt_s, cfg: dict) -> dict:
    """바깥 수심 out_depth [n,S] (각 단계 끝, m), 하수관 이용률 util [n,S] (NaN 허용), H_crit [n], 단계 길이 dt_s [S].
    → depth [K,n,S] 저류 노드 실내 수심(바닥 기준, m; 통과 노드는 0), vol_surface·vol_sewer [n,S] 누적 유입량(m³)."""
    y = np.asarray(out_depth, dtype=float)
    n, S = y.shape
    u = np.broadcast_to(np.asarray(util, dtype=float), (n, S))
    hc = np.nan_to_num(np.broadcast_to(np.asarray(h_crit, dtype=float), (n,)))
    K = len(net.ids)
    P = net.p
    V = np.zeros((K, n))
    cap = np.where(net.storage[:, None], P["area"] * P["height"], np.inf)
    paths = [_path(net, k) for k in range(K)]
    full_eps = 1e-9

    def behind(k, lvl):
        """입구 k 뒤 실내 수면(지면 기준)과 지금 물이 차오르는 공간의 면적. 앞 공간이 가득 차 넘치는 중이면
        다음 공간 수면이 더 높을 때 그 수면이 입구 뒤 수면이 된다 (이어진 공간은 결국 같은 높이로 찬다)."""
        path = paths[k]
        j0 = path[0]
        e, a = lvl[j0].copy(), P["area"][j0].copy()
        full = V[j0] >= cap[j0] - full_eps
        for j in path[1:]:
            e = np.where(full, np.maximum(e, lvl[j]), e)
            a = np.where(full, P["area"][j], a)
            full = full & (V[j] >= cap[j] - full_eps)
        return e, a, P["floor"][j0]
    cw, cover = cfg["weir_cw"], cfg["sewer"]["crown_cover_m"]
    sub = max(1, int(cfg.get("substeps", 10)))
    depth = np.zeros((K, n, S))
    vs, vw = np.zeros((n, S)), np.zeros((n, S))
    cum_s, cum_w = np.zeros(n), np.zeros(n)
    y_prev = np.zeros(n)
    for s in range(S):
        dt = float(dt_s[s]) / sub
        hgl = np.where(np.isnan(u[:, s]), -np.inf, -cover + (u[:, s] - 1.0) * hc)
        for j in range(sub):
            ys = y_prev + (y[:, s] - y_prev) * (j + 1) / sub          # 단계 안 선형 보간
            lvl = np.where(net.storage[:, None], P["floor"] + V / np.maximum(P["area"], 1e-9), -np.inf)
            q = np.zeros((K, n))
            for k in net.order:
                if net.entry[k] != "none":
                    elev, area_now, floor = behind(k, lvl)            # 이 입구 뒤 실내 수면 (지면 기준)
                if net.entry[k] == "surface":
                    crest = P["sill"][k] + P["barrier_h"][k]
                    hu = np.maximum(0.0, ys - crest)
                    hd = np.maximum(0.0, elev - crest)
                    ratio = np.where(hu > 0, np.minimum(hd / np.maximum(hu, 1e-9), 1.0), 1.0)
                    qk = cw * P["width"][k] * hu ** 1.5 * (1 - ratio ** 1.5) ** 0.385
                    # 한 단계 안에서 실내 수면이 바깥 수면을 넘지 않게 (양해법 오차 방지, 물리 조건 그대로)
                    qk = np.minimum(qk, np.maximum(0.0, ys - np.maximum(elev, floor)) * area_now / dt)
                    q[k] += qk
                    cum_s += qk * dt
                elif net.entry[k] == "sewer":
                    head = np.maximum(0.0, hgl - np.maximum(floor, elev))
                    qk = np.where(P["check_valve"][k], 0.0, P["cda"][k] * np.sqrt(2 * G * head))
                    q[k] += qk
                    cum_w += qk * dt
                if net.storage[k]:
                    V[k] += q[k] * dt
                    spill = np.maximum(0.0, V[k] - cap[k])               # 넘침 높이까지 차면 다음 공간으로
                    V[k] -= spill
                    if net.nxt[k] >= 0:
                        q[net.nxt[k]] += spill / dt
                elif net.nxt[k] >= 0:
                    q[net.nxt[k]] += q[k]
        y_prev = y[:, s]
        depth[:, :, s] = np.where(net.storage[:, None], V / np.maximum(P["area"], 1e-9), 0.0)
        vs[:, s], vw[:, s] = cum_s, cum_w
    return {"depth": depth, "vol_surface": vs, "vol_sewer": vw}
