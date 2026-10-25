"""Revit 사실 자료(애드인 FactExtractor가 보낸 JSON)의 기하 처리 — AI 판정 전 파생 사실, AI 판정 후 수치 계산.

  원칙 (개발_프롬프트 Phase 3.1): 면적·표고·거리 같은 수치는 LLM이 아니라 이 코드가 계산한다.
  좌표는 건물 기준 m (평면 = 건물 외곽 중심, 높이 = 기준면 = 지반고 0).
  유효면적 As = 바닥 합집합 − (바닥과 실제로 겹치는 벽의 겹친 부분) − (그 노드로 내려오는 계단 투영) (Phase 3.3 (7))
"""
import math

from shapely.geometry import LineString, Point, Polygon
from shapely.ops import unary_union

TOL = 0.3                 # 인접 판단 거리 허용오차 (m, 개발_프롬프트 3.3 (5))
PROBE = 0.4               # 문 양쪽 바닥 찾기: 문 중심에서 앞뒤로 (m)
COVER_CLEAR = 1.8         # 이만큼 위에 있는 바닥은 덮개 후보 (m)


def _poly(f) -> Polygon:
    p = Polygon(f["polygon"])
    return p if p.is_valid else p.buffer(0)


def _z_at(f, x, y) -> float:
    """바닥 윗면 높이 (경사 바닥은 낮은 끝 → 높은 끝 사이 투영으로 보간)."""
    lo, hi = f.get("slope_low"), f.get("slope_high")
    if not lo or not hi:
        return f["top_z_max"]
    dx, dy = hi[0] - lo[0], hi[1] - lo[1]
    L2 = dx * dx + dy * dy
    t = 0.0 if L2 == 0 else max(0.0, min(1.0, ((x - lo[0]) * dx + (y - lo[1]) * dy) / L2))
    return lo[2] + t * (hi[2] - lo[2])


def _is_sloped(f) -> bool:
    return f["top_z_max"] - f["top_z_min"] > 0.05


def _rect_sides(poly: Polygon):
    r = poly.minimum_rotated_rectangle
    c = list(r.exterior.coords)
    a, b = math.dist(c[0], c[1]), math.dist(c[1], c[2])
    return max(a, b), min(a, b)


def wall_footprint(w) -> Polygon:
    return LineString([w["p0"], w["p1"]]).buffer(max(w.get("thickness_m", 0.2), 0.01) / 2, cap_style="flat")


def _floor_at(floors, x, y, z, ztol=0.5):
    """(x, y)에 있고 윗면이 z 근처(±ztol)인 바닥 id. 여러 개면 높이가 가장 가까운 것."""
    p = Point(x, y)
    best = None
    for f in floors:
        if _poly(f).buffer(0.05).contains(p):
            dz = abs(_z_at(f, x, y) - z)
            if dz <= ztol and (best is None or dz < best[0]):
                best = (dz, f["id"])
    return best[1] if best else None


def derive(facts: dict) -> dict:
    """AI에게 줄 파생 사실: 바닥 크기·경사·건물 안팎·덮개, 바닥끼리 맞닿음(높이 차), 문·개구부 양쪽 바닥, 문 열림 쪽."""
    floors = facts.get("floors") or []
    outline = Polygon(facts["building_outline"]) if len(facts.get("building_outline") or []) >= 3 else None
    out = {"floors": [], "adjacency": [], "doors": [], "openings": []}
    for f in floors:
        P = _poly(f)
        long_, short = _rect_sides(P)
        inside = 0.0 if outline is None else P.intersection(outline).area / max(P.area, 1e-9)
        above = [g for g in floors if g["id"] != f["id"] and g["top_z_min"] > f["top_z_max"] + COVER_CLEAR
                 and _poly(g).intersects(P)]
        covered = P.intersection(unary_union([_poly(g) for g in above] + ([outline] if outline else []))).area / max(P.area, 1e-9) \
            if (above or outline) else 0.0
        d = {"id": f["id"], "area_m2": round(P.area, 2), "length_m": round(long_, 2), "width_m": round(short, 2),
             "top_z_min": round(f["top_z_min"], 3), "top_z_max": round(f["top_z_max"], 3), "sloped": _is_sloped(f),
             "inside_building_ratio": round(inside, 2), "covered_ratio": round(covered, 2)}
        if d["sloped"]:
            d["slope_low_z"], d["slope_high_z"] = round(f["slope_low"][2], 3), round(f["slope_high"][2], 3)
            hx, hy = f["slope_high"][:2]
            d["high_end_inside_building"] = bool(outline and outline.buffer(0.05).contains(Point(hx, hy)))
        out["floors"].append(d)
    for i, a in enumerate(floors):
        A = _poly(a)
        for b in floors[i + 1:]:
            B = _poly(b)
            if A.distance(B) > TOL:
                continue
            contact = A.buffer(TOL).intersection(B.buffer(TOL))
            if contact.is_empty:
                continue
            c = contact.centroid
            za, zb = _z_at(a, c.x, c.y), _z_at(b, c.x, c.y)
            if abs(za - zb) > 1.0 and not (_is_sloped(a) or _is_sloped(b)):
                continue                                           # 위아래로 떨어진 바닥 (덮개 등)
            L = max(contact.minimum_rotated_rectangle.length / 2 - 2 * TOL, 0.0)
            out["adjacency"].append({"a": a["id"], "b": b["id"], "z_a_m": round(za, 3), "z_b_m": round(zb, 3),
                                     "contact_length_m": round(L, 2), "overlap_area_m2": round(A.intersection(B).area, 2)})
    for d in facts.get("doors") or []:
        x, y = d["xy"]
        fx, fy = d["facing"]
        sides = {s: _floor_at(floors, x + k * fx * PROBE, y + k * fy * PROBE, d["sill_z"]) for s, k in (("facing", 1), ("back", -1))}
        opens = None
        if d.get("opens_toward"):
            ox, oy = d["opens_toward"]
            opens = "facing" if ox * fx + oy * fy > 0 else "back"
        out["doors"].append({"id": d["id"], "host_wall": d.get("host_wall"), "width_m": d.get("width_m"),
                             "sill_z": round(d["sill_z"], 3), "floor_facing_side": sides["facing"],
                             "floor_back_side": sides["back"], "opens_toward_side": opens,
                             "host_is_building_outline": _is_outline_wall(facts, d.get("host_wall"))})
    for o in facts.get("openings") or []:
        (x0, y0), (x1, y1) = o["p0"], o["p1"]
        mx, my = (x0 + x1) / 2, (y0 + y1) / 2
        L = math.hypot(x1 - x0, y1 - y0) or 1.0
        nx, ny = -(y1 - y0) / L, (x1 - x0) / L
        s1 = _floor_at(floors, mx + nx * PROBE, my + ny * PROBE, o["bottom_z"])
        s2 = _floor_at(floors, mx - nx * PROBE, my - ny * PROBE, o["bottom_z"])
        out["openings"].append({"id": o["id"], "width_m": round(L, 2), "bottom_z": round(o["bottom_z"], 3),
                                "top_z": round(o["top_z"], 3), "floor_side_1": s1, "floor_side_2": s2,
                                "host_is_building_outline": _is_outline_wall(facts, o.get("host_wall"))})
    return out


def _is_outline_wall(facts, wid) -> bool:
    return any(w["id"] == wid and w.get("is_building_outline") for w in facts.get("walls") or [])


def node_areas(facts: dict, floor_ids: list, stair_ids: list) -> dict:
    """노드 면적: 총면적(수평투영 합집합), 제외면적(겹친 벽 + 그 노드 안 계단 투영), 유효면적, 강우노출면적, 덮개 상태."""
    fl = {f["id"]: f for f in facts.get("floors") or []}
    members = [fl[i] for i in floor_ids if i in fl]
    if not members:
        return {"total_m2": 0.0, "excluded_m2": 0.0, "effective_m2": 0.0, "rain_exposed_m2": 0.0, "cover": "불확실"}
    U = unary_union([_poly(f) for f in members])
    top = max(f["top_z_max"] for f in members)
    bot = min(f["top_z_min"] for f in members)
    solids = [wall_footprint(w) for w in facts.get("walls") or []
              if w["base_z"] <= top + 0.05 and w["top_z"] >= bot]               # 바닥과 실제로 맞닿거나 관통하는 벽만
    stairs = [_poly(fl[i]) for i in stair_ids if i in fl]
    cut = unary_union(solids + stairs).intersection(U) if (solids or stairs) else Polygon()
    eff = U.difference(cut)
    outline = Polygon(facts["building_outline"]) if len(facts.get("building_outline") or []) >= 3 else None
    above = [_poly(g) for g in fl.values() if g["top_z_min"] > top + COVER_CLEAR and _poly(g).intersects(U)]
    cover = unary_union(above + ([outline] if outline else [])) if (above or outline) else Polygon()
    open_ = eff.difference(cover)
    r = open_.area / max(eff.area, 1e-9)
    state = "있음" if r < 0.02 else "없음" if r > 0.98 else "부분"
    return {"total_m2": round(U.area, 3), "excluded_m2": round(cut.area, 3), "effective_m2": round(eff.area, 3),
            "rain_exposed_m2": round(open_.area, 3), "cover": state}


def floor_cover(facts: dict, fid: str) -> tuple[float, str]:
    """계단(경사 바닥) 하나의 강우노출면적과 덮개 상태."""
    fl = {f["id"]: f for f in facts.get("floors") or []}
    f = fl[fid]
    P = _poly(f)
    outline = Polygon(facts["building_outline"]) if len(facts.get("building_outline") or []) >= 3 else None
    above = [_poly(g) for g in fl.values() if g["id"] != fid and g["top_z_min"] > f["top_z_max"] + COVER_CLEAR and _poly(g).intersects(P)]
    cover = unary_union(above + ([outline] if outline else [])) if (above or outline) else Polygon()
    open_ = P.difference(cover)
    r = open_.area / max(P.area, 1e-9)
    return round(open_.area, 3), ("있음" if r < 0.02 else "없음" if r > 0.98 else "부분")


def stair_numbers(facts: dict, fid: str) -> dict:
    f = {x["id"]: x for x in facts["floors"]}[fid]
    P = _poly(f)
    _, short = _rect_sides(P)
    return {"width_m": round(short, 3), "top_elev_m": round(f["top_z_max"], 3), "bottom_elev_m": round(f["top_z_min"], 3),
            "plan_area_m2": round(P.area, 3)}
