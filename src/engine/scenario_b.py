"""시나리오 B: 지하 유입 + 세대 현관문 막힘 — 저류(pond) 노드 그래프 (엔진 2, 시나리오 분석 전용).

  근거: 기술근거_문서.md (日 국토교통성 2002 「地下空間における浸水対策ガイドライン」 G-2·G-4·G-12)
  연결 유량  Q = c·B·H^e  (c 1.59, e 1.65, SI 단위). H = 상류 수위 − 턱 상단 표고(차수판이 있으면 + 차수판 높이).
             턱이 잠기면 H_eff = 높은 쪽 수위 − max(턱, 낮은 쪽 수위), 높은 쪽 → 낮은 쪽 (프로젝트 가정)
             GROUND 쪽으로는 빠지지 않음 (배수 무시). 내부 턱·계단에도 같은 식 (프로젝트 가정)
  계단       저장 0인 연결 — 넘은 물은 같은 단계에 하류 노드로. 하류 노드가 계단을 잠그면 잠긴 투영면적을 수면 면적에 더함
  노드 수심  V(d) = As·d + Σ A_st·(d²/2H_st  또는  d − H_st/2),  h = V/As 의 일반형 (G-4)
  직접 강우  Q = i·A_노출 (계단에 떨어진 비는 하류 노드로)
  문틈 누수  닫힌 세대 현관문 아래 틈(잠긴 오리피스 cd·w·g·√(2gΔh)) + 양옆 틈(세로 슬릿 2줄 cd·s·⅔√(2g)·(h_hi^1.5−h_lo^1.5))으로
             세대 안(바닥 = 문 앞 노드 바닥, 면적 unit_area_m2)에 물이 스며듦 → 문 앞 노드 수위 상승이 느려짐 (프로젝트 가정, door_leak)
  출력       t_inflow(유입구 H>0) · t_arrive(문 앞 ≥ ε) · t_block(문 양쪽 수위차 ≥ 막힘 기준, 바깥여닫이 0.26 / 안여닫이 0.47 / 미상 0.26)
             · 세대 안 수심 (t_unit_wet = 세대 안 ≥ ε)
  세대 현관문은 항상 닫힘, 공동현관문·노드 사이 일반 문은 항상 열림. 시각은 엔진 1과 같은 원점(분).
  door_leak.enabled = false면 예전처럼 세대 안은 마름(문 앞 수심 ≥ 막힘 기준이면 막힘).
"""
import math

import numpy as np

from src.engine.scenario_data import GROUND, Building


class _Stage:
    """노드 하나의 저류량 ↔ 수심 (계단 잠김 보정 포함, 구간별 2차식)."""

    def __init__(self, As: float, stairs: list):
        self.As = As
        self.st = [(a, h) for a, h in stairs if a > 0 and h > 0]
        self.bps = sorted({h for _, h in self.st})

    def coef(self, d):
        """d가 속한 구간의 V = a·d² + b·d + c 계수."""
        a, b, c = 0.0, self.As, 0.0
        for A, H in self.st:
            if d <= H:
                a += A / (2 * H)
            else:
                b += A
                c -= A * H / 2
        return a, b, c

    def volume(self, d):
        if d <= 0:
            return 0.0
        a, b, c = self.coef(d)
        return a * d * d + b * d + c

    def depth(self, V):
        if V <= 0:
            return 0.0
        lo = 0.0
        for hb in self.bps + [math.inf]:
            if hb == math.inf or V <= self.volume(hb):
                a, b, c = self.coef((lo + hb) / 2 if hb != math.inf else lo + 1.0)
                if a == 0:
                    return (V - c) / b
                return (-b + math.sqrt(b * b - 4 * a * (c - V))) / (2 * a)
            lo = hb
        return 0.0


def simulate(b: Building, times_min, h_ext_m, cfg: dict, rain_mm_per_10min=None, t_start_min=None) -> dict:
    """건물 1동 시나리오 B. times_min·h_ext_m: 엔진 1 바깥 수심(m, 기준면 위) 시계열 — 사이는 선형 보간.
    rain_mm_per_10min: 각 시각까지 10분 강우(mm), 없으면 직접 강우 0. → 문별·건물 시각(분)과 노드 수심 기록."""
    t = np.asarray(times_min, dtype=float) * 60.0
    h = np.nan_to_num(np.asarray(h_ext_m, dtype=float), nan=0.0)
    rain_i = None if rain_mm_per_10min is None else np.asarray(rain_mm_per_10min, dtype=float) / 1000.0 / 600.0
    c, e = float(cfg.get("inflow_c", 1.59)), float(cfg.get("inflow_e", 1.65))
    dt = float(cfg.get("dt_s", 1.0))
    eps = float(cfg.get("arrive_eps_m", 0.01))
    rec_every = float(cfg.get("record_every_s", 60))

    nodes = {n.id: n for n in b.nodes}
    order = list(nodes)
    k_of = {nid: i for i, nid in enumerate(order)}
    z = np.array([nodes[i].floor_elev_m for i in order])
    sub = cfg.get("stair_submergence", True)
    stage = [_Stage(nodes[i].area_effective_m2,
                    [(l.plan_area_m2, (l.top_elev_m or 0) - (l.bottom_elev_m or 0))
                     for l in b.links if sub and l.type == "계단" and l.to_id == i]) for i in order]
    links = [l for l in b.links if l.to_id in k_of and (l.from_id == GROUND or l.from_id in k_of)]
    rain_area = np.array([nodes[i].area_rain_exposed_m2 for i in order])
    for l in links:                                   # 계단에 떨어진 비는 하류 노드로
        rain_area[k_of[l.to_id]] += l.area_rain_exposed_m2
    inlets = [l for l in links if l.from_id == GROUND]

    N = len(order)
    V = np.zeros(N)
    d = np.zeros(N)
    vol_in = 0.0
    t_inflow = None
    door_t = {r.id: {"arrive": None, "block": None, "wet": None} for r in b.doors}
    lk = cfg.get("door_leak") or {}
    leak = bool(lk.get("enabled", False))
    g2 = math.sqrt(2 * 9.81)
    dw = [k_of.get(r.node) for r in b.doors]                      # 문 앞 노드 번호 (없으면 None)
    ua = np.array([r.unit_area_m2 or float(lk.get("unit_area_m2", 25.0)) for r in b.doors], dtype=float)
    Vu = np.zeros(len(b.doors))                                    # 세대 안 물 부피
    du = np.zeros(len(b.doors))
    rec_t, rec_d, rec_u = [], [], []
    t0 = t[0] if t_start_min is None else t_start_min * 60.0
    tend = t[-1]
    cur, next_rec = t0, t0
    min_inlet = min((l.top_m for l in inlets), default=math.inf)

    def h_at(s):
        return float(np.interp(s, t, h))

    def i_at(s):
        if rain_i is None:
            return 0.0
        j = int(np.searchsorted(t, s, side="left"))
        return float(rain_i[min(j, len(rain_i) - 1)]) if j < len(rain_i) else 0.0

    while cur < tend - 1e-9:
        step = min(dt, tend - cur)
        hg = h_at(cur)
        ri = i_at(cur + step / 2)
        if V.sum() == 0 and Vu.sum() == 0 and hg <= min_inlet and ri == 0:   # 마른 상태: 다음 관측 시각까지 건너뜀
            j = int(np.searchsorted(t, cur, side="right"))
            nxt = t[j] if j < len(t) else tend
            if h_at(nxt) <= min_inlet:
                if nxt >= next_rec:
                    while next_rec <= nxt:
                        rec_t.append(next_rec)
                        rec_d.append(d.copy())
                        rec_u.append(du.copy())
                        next_rec += rec_every
                cur = nxt
                continue
        wse = z + d
        dV = np.zeros(N)
        out_req = np.zeros(N)
        flows = []
        for l in links:
            dn = k_of[l.to_id]
            if l.from_id == GROUND:
                H = hg - max(l.top_m, wse[dn])
                if hg > l.top_m and t_inflow is None:
                    t_inflow = cur
                if H > 0:
                    flows.append((None, dn, c * l.width_m * H ** e * step))
                continue
            up = k_of[l.from_id]
            hi, lo = (up, dn) if wse[up] >= wse[dn] else (dn, up)
            H = wse[hi] - max(l.top_m, wse[lo])
            if H > 0:
                q = c * l.width_m * H ** e * step
                flows.append((hi, lo, q))
                out_req[hi] += q
        # 질량 보존: 한 단계에 빠져나가는 양 ≤ 그 노드의 턱 위 물
        scale = np.ones(N)
        for k in range(N):
            if out_req[k] > 0:
                crests = [l.top_m for l in links if l.from_id != GROUND and
                          (k_of[l.from_id] == k or k_of[l.to_id] == k)]
                floor_d = max(0.0, min(crests) - z[k]) if crests else 0.0
                avail = max(0.0, V[k] - stage[k].volume(floor_d))
                scale[k] = min(1.0, avail / out_req[k])
        dVu = np.zeros(len(b.doors))
        if leak:                                                   # 세대 문틈: 문 앞 수심 d ↔ 세대 안 수심 du (같은 바닥 높이)
            cd, gb, gs = float(lk.get("cd", 0.6)), float(lk.get("gap_bottom_m", 0.008)), float(lk.get("gap_side_m", 0.003))
            w = float(lk.get("door_width_m", 0.9))
            for j, k in enumerate(dw):
                if k is None or abs(d[k] - du[j]) < 1e-6:
                    continue
                hi_, lo_ = max(d[k], du[j]), min(d[k], du[j])
                q = (cd * w * gb * g2 * math.sqrt(hi_ - lo_) + 2 * cd * gs * (2 / 3) * g2 * (hi_ ** 1.5 - lo_ ** 1.5)) * step
                if d[k] > du[j]:                                   # 문 앞 → 세대 안 (한 단계에 수위차의 절반 넘게 옮기지 않음)
                    q = min(q, (d[k] - du[j]) * ua[j] / 2, max(0.0, V[k] - out_req[k]))
                    dV[k] -= q
                    dVu[j] += q
                else:                                              # 세대 안이 더 높으면 다시 빠져나옴
                    q = min(q, (du[j] - d[k]) * ua[j] / 2)
                    dV[k] += q
                    dVu[j] -= q
        for src, dst, q in flows:
            q = q if src is None else q * scale[src]
            if src is None:
                vol_in += q
            else:
                dV[src] -= q
            dV[dst] += q
        dV += ri * rain_area * step
        vol_in += float((ri * rain_area * step).sum())
        V = np.maximum(0.0, V + dV)
        Vu = np.maximum(0.0, Vu + dVu)
        d = np.array([stage[k].depth(V[k]) for k in range(N)])
        du = Vu / ua
        cur += step
        for j, r in enumerate(b.doors):
            if r.node not in k_of:
                continue
            dd = d[k_of[r.node]]
            if door_t[r.id]["arrive"] is None and dd >= eps:
                door_t[r.id]["arrive"] = cur
            if door_t[r.id]["block"] is None and dd - du[j] >= r.block_m:   # 문 양쪽 수위차 (누수 없으면 du = 0)
                door_t[r.id]["block"] = cur
            if door_t[r.id]["wet"] is None and du[j] >= eps:
                door_t[r.id]["wet"] = cur
        while next_rec <= cur:
            rec_t.append(next_rec)
            rec_d.append(d.copy())
            rec_u.append(du.copy())
            next_rec += rec_every

    m = lambda s: None if s is None else round(float(s) / 60.0, 2)
    doors = [{"id": r.id, "unit": r.unit, "node": r.node, "swing": r.swing, "block_depth_m": r.block_m,
              "t_arrive_min": m(door_t[r.id]["arrive"]), "t_block_min": m(door_t[r.id]["block"]),
              "t_unit_wet_min": m(door_t[r.id]["wet"]), "unit_area_m2": float(ua[j]),
              "unit_max_depth_m": round(float(max([x[j] for x in rec_u] + [du[j]])), 3)} for j, r in enumerate(b.doors)]
    blocked = [x for x in doors if x["t_block_min"] is not None]
    arrived = [x for x in doors if x["t_arrive_min"] is not None]
    first = min(blocked, key=lambda x: x["t_block_min"]) if blocked else None
    return {"t_inflow_min": m(t_inflow),
            "t_arrive_min": min((x["t_arrive_min"] for x in arrived), default=None),
            "t_block_min": first["t_block_min"] if first else None,
            "first_blocked_door": first["id"] if first else None,
            "first_blocked_block_depth_m": first["block_depth_m"] if first else None,
            "doors": doors,
            "nodes": [{"id": i, "name": nodes[i].name, "max_depth_m": round(float(max([x[k] for x in rec_d] + [d[k]])), 3),
                       "final_depth_m": round(float(d[k]), 3)} for k, i in enumerate(order)],
            "record": {"t_min": [round(s / 60.0, 2) for s in rec_t],
                       "depth_m": {i: [round(float(x[k]), 3) for x in rec_d] for k, i in enumerate(order)},
                       "unit_depth_m": {r.id: [round(float(x[j]), 3) for x in rec_u] for j, r in enumerate(b.doors)}},
            "door_leak": leak,
            "mass": {"inflow_m3": round(float(vol_in), 4), "stored_m3": round(float(V.sum() + Vu.sum()), 4),
                     "in_units_m3": round(float(Vu.sum()), 4)}}
