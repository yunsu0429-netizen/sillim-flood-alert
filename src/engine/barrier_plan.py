"""차수판 설계 1차 — 유입구마다 '설계 수위보다 높은' 차수판 (시나리오 A·B 공통, 기존 등급 판정과 별개).

  설계 수위   설계 강우(지금은 2022-08-08 재생) 동안 엔진 1(SWMM)이 낸 건물 앞 최고 수심 D (기준면 = 지반고 0 위 m)
  필요 높이   h = D + 여유고 − 그 유입구의 턱(지면에서 잰 높이)   → 0 이하이면 불필요. 제품 단위(step)로 올림
  최대 높이   대피로(출입문·지하 계단 입구·공용 유입구)와 창문을 따로 제한. 넘으면 '최대 높이 초과' — 최대 높이까지만 넣고
              부족분을 표시한다 (2차: 넘침 허용 설계로 넘김)
  위치 후보   시나리오 A 개구부(창·문: Revit 배치값 > 웹 입력 > scenarios.json 순) + 시나리오 B 유입구(GROUND에서 시작하는 연결)
              같은 출입문이 A·B 둘 다에 나올 수 있다 (A는 개구부 자료, B는 AI 판정 물길) — 둘 다 보여 주고 배치에서 맞춘다
  검증        A: 최고 수위가 '턱 + 차수판'을 넘는지 / B: 최고 수위가 든 재생 단계의 시계열로 scenario_b를 설치 전·후 다시 계산
  가정        차수판이 물을 건물 밖(길)에 막아 두어도 길 수심은 그대로 (길 면적 ≫ 건물). 틈새 누수·하수 역류(배수구)는 계산 밖
"""
import math
from dataclasses import replace
from datetime import timedelta

import numpy as np

from src.engine import scenario, scenario_b
from src.engine.scenario_data import Building

DEFAULTS = {"freeboard_m": 0.15, "step_m": 0.05, "max_egress_m": 0.6, "max_window_m": 1.0}
RHO_G_KN = 9.81                                       # 물 1m 깊이당 수압 kPa (= kN/m²)
KIND_KO = {"window": "창문", "door": "출입문", "opening": "개구부", "inlet": "지하 유입구", "stair": "외부 지하계단 입구"}


def design_peak(engine, snaps, bid: int) -> dict | None:
    """설계 강우 동안 건물 앞 최고 수심과 그때의 재생 단계 시계열. SWMM이 꺼져 있으면 None."""
    best = None
    for k, snap in enumerate(snaps):
        s = scenario.series(engine, snap, [bid])
        if s is None:
            return None
        d = np.asarray(s["depth"][0], dtype=float)
        if not np.isfinite(d).any():
            continue
        j = int(np.nanargmax(d))
        if best is None or d[j] > best["peak_m"]:
            best = {"peak_m": float(d[j]), "step": k, "series": s, "origin": snap.t.isoformat(timespec="minutes"),
                    "at": (snap.t + timedelta(minutes=float(s["times_min"][j]))).isoformat(timespec="minutes")}
    return best


def surface_openings(spaces_nodes: list | None, db_rows: list | None, building: Building | None) -> tuple[list, str]:
    """시나리오 A 개구부 후보 (판정 엔진과 같은 우선순위). → ([{id, kind, sill_m, width_m, barrier_m}], 출처)."""
    ents = [n for n in (spaces_nodes or []) if n.get("entry") == "surface" and n.get("sill_m") is not None]
    if ents:
        def kind(n):
            k = n.get("kind") or ""
            return "window" if "window" in n["id"] or ("창" in k and "출입" not in k and "현관" not in k) else "door"
        return [{"id": n["id"], "kind": kind(n), "sill_m": float(n["sill_m"]), "width_m": n.get("width_m"),
                 "barrier_m": float(n.get("barrier_m") or 0)} for n in ents], "Revit·공간망 입력"
    rows = [r for r in (db_rows or []) if r.get("sill_above_ground_m") is not None]
    if rows:
        return [{"id": f"web{r['id']}", "kind": r.get("kind") if r.get("kind") in ("window", "door") else "opening",
                 "sill_m": float(r["sill_above_ground_m"]), "width_m": r.get("width_m"),
                 "barrier_m": float(r.get("barrier_m") or 0)} for r in rows], "웹 입력"
    if building and building.openings:
        return [{"id": o.id, "kind": "opening", "sill_m": o.sill_elev_m, "width_m": None,
                 "barrier_m": o.barrier_height_m if o.barrier_installed else 0.0} for o in building.openings], "scenarios.json"
    return [], "없음"


def _item(cat: str, id_: str, kind: str, crest: float, width, existing: float, peak: float, cfg: dict) -> dict:
    fb, step = cfg["freeboard_m"], cfg["step_m"]
    cap = cfg["max_window_m"] if kind == "window" else cfg["max_egress_m"]
    need = peak + fb - crest
    h = 0.0 if need <= 0 else math.ceil(round(need / step, 6)) * step
    if h <= 0:
        status, plan = "불필요", 0.0
    elif existing >= h:
        status, plan = "기존 차수판으로 충분", existing
    elif h > cap + 1e-9:
        status, plan = "최대 높이 초과", cap
    else:
        status, plan = "설치", h
    water = max(0.0, peak - crest)                      # 차수판에 기대는 물높이
    return {"category": cat, "id": id_, "kind": kind, "kind_ko": KIND_KO.get(kind, kind),
            "crest_m": round(crest, 3), "width_m": None if width is None else round(float(width), 3),
            "existing_barrier_m": round(existing, 3), "required_m": round(h, 3), "plan_m": round(plan, 3),
            "short_m": round(max(0.0, h - plan), 3), "status": status, "cap_m": cap,
            "top_m": round(crest + max(plan, existing), 3), "water_on_barrier_m": round(water, 3),
            "load_kn_per_m": round(0.5 * RHO_G_KN * water * water, 2),
            "mount": "고정식 가능" if kind == "window" else "탈착식 (평소 통행)",
            "egress": kind != "window",
            "owner": "세대" if kind in ("window", "door", "opening") else "건물주·관리 주체 (공용부인 경우)"}


def plan(peak_m: float, openings: list, building: Building | None, cfg: dict | None = None) -> dict:
    """유입구별 차수판 계획 (검증 전). peak_m = 설계 수위."""
    cfg = DEFAULTS | (cfg or {})
    items = [_item("A", o["id"], o["kind"], o["sill_m"], o.get("width_m"), o.get("barrier_m") or 0.0, peak_m, cfg)
             for o in openings]
    if building and building.has_b:
        for l in building.links:
            if l.is_inlet:
                items.append(_item("B", l.id, "stair" if l.type == "계단" else "inlet", l.crest_elev_m, l.width_m,
                                   l.barrier_m, peak_m, cfg))
    return {"design": {"peak_depth_m": round(peak_m, 3), **cfg}, "items": items}


def verify(p: dict, building: Building | None, series: dict | None, scen_cfg: dict) -> dict:
    """계획대로 설치했을 때: A 개구부 침수 여부, B 문 막힘 (설치 전·후)."""
    peak = p["design"]["peak_depth_m"]
    a = [i for i in p["items"] if i["category"] == "A"]
    out = {"a_flooded_before": [i["id"] for i in a if peak > i["crest_m"] + i["existing_barrier_m"]],
           "a_flooded_after": [i["id"] for i in a if peak > i["top_m"]], "b": None}
    if building and building.has_b and series is not None:
        bar = {i["id"]: max(i["plan_m"], i["existing_barrier_m"]) for i in p["items"] if i["category"] == "B"}
        after = replace(building, links=[replace(l, barrier_m=bar.get(l.id, l.barrier_m)) for l in building.links])
        tm, h, rain = series["times_min"], series["depth"][0], series["rain_mm"]
        keep = ("t_inflow_min", "t_arrive_min", "t_block_min", "first_blocked_door", "doors")
        b0 = scenario_b.simulate(building, tm, h, scen_cfg, rain_mm_per_10min=rain)
        b1 = scenario_b.simulate(after, tm, h, scen_cfg, rain_mm_per_10min=rain)
        out["b"] = {"before": {k: b0[k] for k in keep}, "after": {k: b1[k] for k in keep},
                    "inflow_after_m3": b1["mass"]["inflow_m3"],
                    "note": "직접 강우(계단·마당에 떨어진 비)는 차수판으로 못 막으므로 유입이 0이 아닐 수 있음"}
    out["ok"] = (not out["a_flooded_after"] and not any(i["status"] == "최대 높이 초과" for i in p["items"])
                 and (out["b"] is None or out["b"]["after"]["t_block_min"] is None))
    return out


def summary_lines(p: dict, v: dict) -> list:
    """사람이 읽는 결론 몇 줄 (확인 창·웹용)."""
    d = p["design"]
    inst = [i for i in p["items"] if i["status"] == "설치"]
    over = [i for i in p["items"] if i["status"] == "최대 높이 초과"]
    head = f"설계 수위 {d['peak_depth_m']:.2f} m + 여유고 {d['freeboard_m']:.2f} m 기준, 설치 {len(inst)}곳"
    lines = [head + (f", 최대 높이 초과 {len(over)}곳" if over else "")]
    for i in over:
        lines.append(f"{i['kind_ko']} {i['id']}: 필요 {i['required_m']:.2f} m > 최대 {i['cap_m']:.2f} m — "
                     f"{i['short_m']:.2f} m 부족 (넘침 허용 설계·대피 경보로 보완 필요)")
    if v.get("b"):
        b0, b1 = v["b"]["before"]["t_block_min"], v["b"]["after"]["t_block_min"]
        origin = d.get("origin")
        def f(x):                                       # 분(재생 단계 기준) → 시각
            if x is None:
                return "막히지 않음"
            if not origin:
                return f"{x:.1f}분"
            from datetime import datetime
            return (datetime.fromisoformat(origin) + timedelta(minutes=x)).strftime("%H:%M")
        gain = f" ({b1 - b0:.0f}분 늦춤)" if b0 is not None and b1 is not None else ""
        lines.append(f"세대 문 막힘: 설치 전 {f(b0)} → 설치 후 {f(b1)}{gain}")
    lines.append("배수구(하수 역류)는 차수판으로 못 막음 — 역류방지기 권고")
    return lines
