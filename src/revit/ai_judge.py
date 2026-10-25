"""Revit AI 판정 (개발_프롬프트 Phase 3): 사실 자료 → Claude가 의미 해석 → 코드가 수치 계산·검증 → 매개변수 기록 목록.

  역할 분담: ① 사실 추출 = Revit 애드인 / ② 해석 = Claude (역할·그래프·판정 대상 문, 근거·확신도)
            ③ 검증·계산 = 이 파일 + geom_area (면적·표고·폭, scenario_data 그래프 검사) / ④ 기록 = Revit 애드인
  자동 생성 표시(FL_자동생성*)와 정답 파일은 Claude 입력에 넣지 않는다 (애드인이 보내지 않고, 정답은 채점에만).
  API 키는 .env의 ANTHROPIC_API_KEY (판정 서버에서만 읽음).
"""
import json
import logging
import os
from datetime import datetime
from pathlib import Path

from src.config import load_params
from src.engine import scenario_data
from src.engine.scenario_data import BLOCK_DEPTH_M, GROUND
from src.revit import geom_area

log = logging.getLogger(__name__)

ROLES = ("저류노드", "계단", "제외")
CONF = ("높음", "중간", "낮음")

SYSTEM = """You interpret a simplified (LOD100) Revit model of a Korean semi-basement (반지하) building for a flood-evacuation check.
You receive measured facts (code-extracted geometry, metres, elevations relative to the ground datum 0 at the building) and must
classify elements and build a water-flow graph. Do not invent numbers: every area, elevation and width is computed afterwards by code.

Rules (the project's agreed modelling conventions):
1. Storage node (저류노드): a level floor where water can pond. Level floors at the same elevation that touch with no sill or door
   between them may be grouped into one node. Give nodes ids N01, N02... in flow order from the entrance.
2. Stair (계단): every sloped floor (and any Revit stair object) on the flow path is a 계단 link with zero storage, connecting the
   node at its high end to the node at its low end. A stair whose high end is outside the building and starts at ground level is an
   inlet stair: its upstream is GROUND.
3. Inlet (유입구): where outside ground water enters the path (common entrance door/opening on the building outline, or the top of an
   outside basement stair). Upstream is the reserved id GROUND. An entrance raised above ground counts as an inlet into the entrance
   hall node; an outside ramp/stair that goes UP from ground to that raised entrance is NOT a flow link - mark that floor 제외 and say
   "오르는 계단 → 유입구 턱으로 반영" in its reason (code then uses its top as the inlet crest). Common entrance doors are treated as open.
4. Sill (턱): a raised strip or step between two nodes (or between a stair foot and a node) - a 턱 link between those nodes, or simply
   include the raised strip's floor id in the stair link's element_ids when it sits at the stair foot. A thin raised floor strip itself
   is never a node; mark it 제외.
5. Target door (판정 대상 문 = unit entrance door): a door with a node floor on one side and NO floor on the other side (the unit
   interior is not modelled). Give ids D01, D02... and unit names B01호, B02호... Doors with floors on both sides are ordinary open doors
   (not targets). The door's node is the floor side.
6. Floors far above the path (canopies, upper storeys) are 제외; they only matter as cover.
7. Every link lists element_ids: the floor ids (stairs, raised strips, outside steps) and/or door/opening ids that form it.
For each decision give a short Korean reason and confidence 높음/중간/낮음 (use 낮음 when the model is ambiguous)."""

OUT_SCHEMA = {
    "type": "object",
    "properties": {
        "floors": {"type": "array", "items": {"type": "object", "properties": {
            "id": {"type": "string"}, "role": {"type": "string", "enum": list(ROLES)},
            "reason": {"type": "string"}, "confidence": {"type": "string", "enum": list(CONF)}},
            "required": ["id", "role", "reason", "confidence"], "additionalProperties": False}},
        "nodes": {"type": "array", "items": {"type": "object", "properties": {
            "id": {"type": "string"}, "name": {"type": "string"}, "floor_ids": {"type": "array", "items": {"type": "string"}},
            "reason": {"type": "string"}, "confidence": {"type": "string", "enum": list(CONF)}},
            "required": ["id", "name", "floor_ids", "reason", "confidence"], "additionalProperties": False}},
        "links": {"type": "array", "items": {"type": "object", "properties": {
            "id": {"type": "string"}, "type": {"type": "string", "enum": ["유입구", "턱", "계단"]},
            "from": {"type": "string"}, "to": {"type": "string"},
            "element_ids": {"type": "array", "items": {"type": "string"}},
            "reason": {"type": "string"}, "confidence": {"type": "string", "enum": list(CONF)}},
            "required": ["id", "type", "from", "to", "element_ids", "reason", "confidence"], "additionalProperties": False}},
        "doors": {"type": "array", "items": {"type": "object", "properties": {
            "element_id": {"type": "string"}, "is_target": {"type": "boolean"}, "door_id": {"type": "string"},
            "unit": {"type": "string"}, "node": {"type": "string"},
            "reason": {"type": "string"}, "confidence": {"type": "string", "enum": list(CONF)}},
            "required": ["element_id", "is_target", "door_id", "unit", "node", "reason", "confidence"], "additionalProperties": False}},
        "notes": {"type": "array", "items": {"type": "string"}},
    },
    "required": ["floors", "nodes", "links", "doors", "notes"],
    "additionalProperties": False,
}


def ask_claude(facts: dict, derived: dict, cfg: dict) -> tuple[dict, str]:
    """Claude 해석 (구조화 출력). 반환: (해석 dict, 실제로 답한 모델)."""
    import anthropic
    if not (os.environ.get("ANTHROPIC_API_KEY") or _env_key()):
        raise RuntimeError(".env에 ANTHROPIC_API_KEY가 없습니다 — 판정 서버의 .env에 넣어 주세요")
    client = anthropic.Anthropic(api_key=os.environ.get("ANTHROPIC_API_KEY") or _env_key())
    payload = {k: v for k, v in facts.items() if k not in ("manager_locked",)}
    user = ("Facts (code-extracted):\n" + json.dumps(payload, ensure_ascii=False) +
            "\n\nDerived facts (code-computed adjacency, door sides, cover):\n" + json.dumps(derived, ensure_ascii=False) +
            "\n\nClassify every floor, build nodes/links, and decide every door. Return JSON only.")
    last = None
    for attempt in range(2):                                    # 형식 검증 실패 시 한 번 더
        resp = client.beta.messages.create(
            model=cfg.get("model", "claude-sonnet-5-5"), max_tokens=16000, system=SYSTEM,
            messages=[{"role": "user", "content": user}],
            output_config={"effort": cfg.get("effort", "medium"), "format": {"type": "json_schema", "schema": OUT_SCHEMA}},
            betas=["server-side-fallback-2026-07-01"], fallbacks="default",   # 안전 분류기 거절 시 서버가 다른 모델로 재시도
        )
        if resp.stop_reason == "refusal":
            raise RuntimeError(f"Claude가 판정을 거절함: {getattr(resp, 'stop_details', None)}")
        text = next((b.text for b in resp.content if b.type == "text"), "")
        try:
            data = json.loads(text)
            _check_shape(data, facts)
            return data, resp.model
        except (ValueError, KeyError) as e:
            last = e
            log.warning("AI 판정 응답 검증 실패 (%d회): %s", attempt + 1, e)
            user += f"\n\nYour previous answer was invalid: {e}. Answer again following the schema and rules."
    raise RuntimeError(f"AI 판정 응답이 두 번 모두 형식 검증 실패: {last}")


def _env_key() -> str | None:
    from src.config import ROOT
    p = ROOT / ".env"
    if not p.exists():
        return None
    for line in p.read_text(encoding="utf-8").splitlines():
        if line.startswith("ANTHROPIC_API_KEY="):
            return line.split("=", 1)[1].strip().strip('"') or None
    return None


def _check_shape(ai: dict, facts: dict):
    fids = {f["id"] for f in facts.get("floors") or []}
    eids = fids | {d["id"] for d in facts.get("doors") or []} | {o["id"] for o in facts.get("openings") or []}
    for f in ai["floors"]:
        if f["id"] not in fids:
            raise ValueError(f"없는 바닥 id {f['id']}")
    for n in ai["nodes"]:
        for i in n["floor_ids"]:
            if i not in fids:
                raise ValueError(f"노드 {n['id']}의 없는 바닥 {i}")
    for l in ai["links"]:
        for i in l["element_ids"]:
            if i not in eids:
                raise ValueError(f"연결 {l['id']}의 없는 객체 {i}")


def assemble(facts: dict, ai: dict, cfg: dict | None = None) -> dict:
    """해석 + 기하 → scenario_b 자료와 객체별 기록 값. 수치는 모두 코드가 계산."""
    floors = {f["id"]: f for f in facts.get("floors") or []}
    doors_f = {d["id"]: d for d in facts.get("doors") or []}
    opens_f = {o["id"]: o for o in facts.get("openings") or []}
    derived = {d["id"]: d for d in geom_area.derive(facts)["doors"]}
    role = {f["id"]: f for f in ai["floors"]}
    stair_ids = [i for i, f in role.items() if f["role"] == "계단"]
    writes: dict = {}
    markers = []
    nodes, links, doors = [], [], []
    node_floor = {}

    def w(eid, **kv):
        writes.setdefault(eid, {}).update({k: v for k, v in kv.items() if v is not None})

    for fid, f in role.items():
        w(fid, FL_객체역할=f["role"], FL_AI판단근거=f["reason"][:250], FL_AI확신도=f["confidence"])
    for n in ai["nodes"]:
        a = geom_area.node_areas(facts, n["floor_ids"], stair_ids)
        z = min((floors[i]["top_z_min"] for i in n["floor_ids"] if i in floors), default=0.0)
        node_floor[n["id"]] = z
        nodes.append({"id": n["id"], "name": n["name"], "floor_elev_m": round(z, 3), "area_effective_m2": a["effective_m2"],
                      "area_rain_exposed_m2": a["rain_exposed_m2"]})
        for i in n["floor_ids"]:
            w(i, FL_객체역할="저류노드", FL_노드ID=n["id"], FL_노드명=n["name"], FL_바닥표고_m=round(z, 3),
              FL_총면적_m2=a["total_m2"], FL_제외면적_m2=a["excluded_m2"], FL_유효면적_m2=a["effective_m2"],
              FL_강우노출면적_m2=a["rain_exposed_m2"], FL_상부덮개=a["cover"])
    for l in ai["links"]:
        els = l["element_ids"]
        rec = {"id": l["id"], "type": l["type"], "from": l["from"], "to": l["to"]}
        # 경사 바닥이 들어 있으면 계단 연결 (GROUND에서 시작하는 외부 지하계단도 계단 — 상류가 GROUND라 유입구 역할)
        stairs = [i for i in els if i in floors and role.get(i, {}).get("role") == "계단"]
        raised = [floors[i]["top_z_max"] for i in els if i in floors and role.get(i, {}).get("role") == "제외"]
        sills = [doors_f[i]["sill_z"] for i in els if i in doors_f] + [opens_f[i]["bottom_z"] for i in els if i in opens_f]
        widths = [doors_f[i].get("width_m") for i in els if i in doors_f] + \
                 [geom_area.derive({"floors": [], "openings": [opens_f[i]]})["openings"][0]["width_m"] for i in els if i in opens_f]
        if stairs:
            s = geom_area.stair_numbers(facts, stairs[0])
            exposed, cover = geom_area.floor_cover(facts, stairs[0])
            crest = max([s["top_elev_m"]] + raised)
            rec |= {"width_m": s["width_m"], "crest_elev_m": round(crest, 3), "top_elev_m": s["top_elev_m"],
                    "bottom_elev_m": s["bottom_elev_m"], "plan_area_m2": s["plan_area_m2"], "area_rain_exposed_m2": exposed}
            rec["type"] = "계단"
            w(stairs[0], FL_연결ID=l["id"], FL_연결유형="계단", FL_상류노드ID=l["from"],
              FL_하류노드ID=l["to"], FL_폭B_m=s["width_m"], FL_턱상단표고_m=round(crest, 3), FL_상단표고_m=s["top_elev_m"],
              FL_하단표고_m=s["bottom_elev_m"], FL_계단투영면적_m2=s["plan_area_m2"], FL_강우노출면적_m2=exposed, FL_상부덮개=cover,
              FL_AI판단근거=l["reason"][:250], FL_AI확신도=l["confidence"])
        else:
            to_z = node_floor.get(l["to"], 0.0)
            crest = max([to_z] + raised + sills + ([node_floor[l["from"]]] if l["from"] in node_floor else []))
            if l["type"] == "턱":
                crest = max(raised + sills) if (raised or sills) else max(node_floor.get(l["from"], to_z), to_z)
            wd = next((x for x in widths if x), None)
            if wd is None:                                       # 바닥 경계 길이로
                wd = _contact_width(facts, l, ai)
            rec |= {"width_m": round(wd, 3), "crest_elev_m": round(crest, 3)}
            if l["type"] == "유입구":
                rec["inlet_door"] = "있음" if any(i in doors_f for i in els) else "없음"
            xy, z = _marker_xy(facts, els, l, ai)
            markers.append({"link_id": l["id"], "xy": xy, "z": z, "params": {
                "FL_연결ID": l["id"], "FL_연결유형": l["type"], "FL_상류노드ID": l["from"], "FL_하류노드ID": l["to"],
                "FL_폭B_m": rec["width_m"], "FL_턱상단표고_m": rec["crest_elev_m"],
                "FL_유입구문유무": rec.get("inlet_door"), "FL_AI판단근거": l["reason"][:250], "FL_AI확신도": l["confidence"]}})
        links.append(rec)
    node_of_floor = {i: n["id"] for n in ai["nodes"] for i in n["floor_ids"]}
    corrected = []
    for d in ai["doors"]:                                  # 코드 검증: 한쪽만 노드 바닥이고 반대쪽에 바닥이 없으면 규칙상 판정 대상 문
        dd = derived.get(d["element_id"], {})
        sides = [dd.get("floor_facing_side"), dd.get("floor_back_side")]
        one = [s for s in sides if s is not None]
        if not d["is_target"] and len(one) == 1 and one[0] in node_of_floor:
            d.update(is_target=True, node=node_of_floor[one[0]], confidence="낮음",
                     reason=("규칙상 판정 대상(한쪽만 바닥) — AI 판단을 코드가 정정. " + d["reason"])[:250])
            corrected.append(d["element_id"])
    used = {d["door_id"] for d in ai["doors"] if d["is_target"] and d["door_id"]}
    k = 1
    for d in ai["doors"]:
        if d["is_target"] and (not d["door_id"] or (d["element_id"] in corrected and d["door_id"] in ("", None))):
            while f"D{k:02d}" in used:
                k += 1
            d["door_id"], d["unit"] = f"D{k:02d}", d.get("unit") or f"B{k:02d}호"
            used.add(d["door_id"])
    for d in ai["doors"]:
        if not d["is_target"]:
            w(d["element_id"], FL_판정대상=False, FL_AI판단근거=d["reason"][:250], FL_AI확신도=d["confidence"])
            continue
        dd = derived.get(d["element_id"], {})
        node_side = "facing" if dd.get("floor_facing_side") in _node_floors(ai, d["node"]) else \
                    "back" if dd.get("floor_back_side") in _node_floors(ai, d["node"]) else None
        opens = dd.get("opens_toward_side")
        swing = "미상" if node_side is None or opens is None else ("바깥여닫이" if opens == node_side else "안여닫이")
        doors.append({"id": d["door_id"], "unit": d["unit"], "node": d["node"], "swing": swing,
                      "xy": doors_f.get(d["element_id"], {}).get("xy")})
        w(d["element_id"], FL_판정대상=True, FL_문ID=d["door_id"], FL_세대명=d["unit"], FL_문앞노드ID=d["node"],
          FL_열림방향=swing, FL_막힘기준수심_m=BLOCK_DEPTH_M[swing], FL_AI판단근거=d["reason"][:250], FL_AI확신도=d["confidence"])
    sb = {"nodes": nodes, "links": links, "doors": doors}
    b = scenario_data.parse_building("check", {"scenario_b": sb})
    low = [i for i, f in role.items() if f["confidence"] == "낮음"] + [l["id"] for l in ai["links"] if l["confidence"] == "낮음"]
    warnings = list(b.warnings) + ([f"확신도 낮음: {', '.join(low)}"] if low else []) + \
               [f"덮개 불확실: {i}" for i, v in writes.items() if v.get("FL_상부덮개") == "불확실"]
    warnings += [f"판정 대상 문 정정(AI는 대상 아님으로 판단, 한쪽만 바닥): {i}" for i in corrected]
    return {"scenario_b": sb, "writes": writes, "markers": markers, "errors": b.errors, "warnings": warnings,
            "notes": ai.get("notes") or []}


def _node_floors(ai, nid):
    return next((n["floor_ids"] for n in ai["nodes"] if n["id"] == nid), [])


def _contact_width(facts, l, ai) -> float:
    adj = geom_area.derive(facts)["adjacency"]
    A, B = set(_node_floors(ai, l["from"])), set(_node_floors(ai, l["to"])) | set(l["element_ids"])
    cands = [a["contact_length_m"] for a in adj if (a["a"] in A and a["b"] in B) or (a["b"] in A and a["a"] in B)]
    return max(cands) if cands else 1.0


def _marker_xy(facts, els, l, ai):
    """표시 객체 위치: 연결을 이루는 문·개구부·바닥의 중심, 없으면 하류 노드 바닥 중심."""
    from shapely.geometry import Polygon
    pts = [d["xy"] for d in facts.get("doors") or [] if d["id"] in els]
    pts += [[(o["p0"][0] + o["p1"][0]) / 2, (o["p0"][1] + o["p1"][1]) / 2] for o in facts.get("openings") or [] if o["id"] in els]
    fl = {f["id"]: f for f in facts.get("floors") or []}
    pts += [list(Polygon(fl[i]["polygon"]).centroid.coords[0]) for i in els if i in fl]
    if not pts:
        pts = [list(Polygon(fl[i]["polygon"]).centroid.coords[0]) for i in _node_floors(ai, l["to"]) if i in fl] or [[0.0, 0.0]]
    x = sum(p[0] for p in pts) / len(pts)
    y = sum(p[1] for p in pts) / len(pts)
    z = max([fl[i]["top_z_max"] for i in els if i in fl] + [d["sill_z"] for d in facts.get("doors") or [] if d["id"] in els] +
            [o["bottom_z"] for o in facts.get("openings") or [] if o["id"] in els] + [0.0 if l["from"] == GROUND else -99])
    return [round(x, 3), round(y, 3)], round(z, 3)


def grade(result_b: dict, truth: dict) -> dict:
    """자동 생성 건물 채점 (개발_프롬프트 2.5.6): AI 판정 결과 vs 정답 (정답은 판정 입력에 쓰지 않음)."""
    t = truth["scenario_b"]
    r = result_b
    def by_z(nodes):
        return sorted(nodes, key=lambda n: -n["floor_elev_m"])
    tn, rn = by_z(t["nodes"]), by_z(r["nodes"])
    area = [round(abs(a["area_effective_m2"] - b["area_effective_m2"]) / max(b["area_effective_m2"], 1e-9) * 100, 1)
            for a, b in zip(rn, tn)]
    def sig(ls, nodes):
        rank = {n["id"]: k for k, n in enumerate(by_z(nodes))}
        return sorted((l["type"] if l["type"] != "유입구" or l["from"] == GROUND else l["type"],
                       "G" if l["from"] == GROUND else rank.get(l["from"]), rank.get(l["to"])) for l in ls)
    crest_t = {s: l["crest_elev_m"] for s, l in zip([(x["type"], x["from"] == GROUND) for x in t["links"]], t["links"])}
    crest_err = [round(abs(l["crest_elev_m"] - crest_t[(l["type"], l["from"] == GROUND)]), 3)
                 for l in r["links"] if (l["type"], l["from"] == GROUND) in crest_t]
    pairs = _match_doors(r["doors"], t["doors"])
    swing_ok = sum(1 for a, b in pairs if a is not None and a["swing"] == b["swing"])
    out = {
        "node_count": {"ai": len(rn), "truth": len(tn), "ok": len(rn) == len(tn)},
        "link_structure_ok": sig(r["links"], r["nodes"]) == sig(t["links"], t["nodes"]),
        "target_doors": {"ai": len(r["doors"]), "truth": len(t["doors"]), "ok": len(r["doors"]) == len(t["doors"]),
                         "missed": [b["id"] for a, b in pairs if a is None]},
        "swing_correct": f"{swing_ok}/{len(t['doors'])}",
        "effective_area_error_pct": area,
        "crest_error_m": crest_err,
    }
    if truth.get("expect", {}).get("outside_steps_is_inlet_crest"):
        inlet = next((l for l in r["links"] if l["from"] == GROUND), None)
        tin = next(l for l in t["links"] if l["from"] == GROUND)
        out["outside_steps_as_inlet_crest"] = bool(inlet and inlet["type"] == "유입구" and abs(inlet["crest_elev_m"] - tin["crest_elev_m"]) < 0.05)
    return out


def _match_doors(ai_doors: list, truth_doors: list) -> list:
    """정답 문마다 AI 문을 짝짓기: 위치(xy)가 있으면 가장 가까운 문(0.6m 이내), 없으면 순서대로."""
    if all(d.get("xy") for d in truth_doors) and all(d.get("xy") for d in ai_doors):
        import math
        left, out = list(ai_doors), []
        for t in truth_doors:
            best = min(left, key=lambda a: math.dist(a["xy"], t["xy"]), default=None)
            if best is not None and math.dist(best["xy"], t["xy"]) <= 0.6:
                left.remove(best)
                out.append((best, t))
            else:
                out.append((None, t))
        return out
    return [(ai_doors[k] if k < len(ai_doors) else None, t) for k, t in enumerate(truth_doors)]


def truth_path(web_id: str) -> Path:
    return Path(os.environ.get("APPDATA", "")) / "SillimFlood" / "truth" / f"{web_id}.json"


def analyze(facts: dict) -> dict:
    """판정 서버 진입점: 사실 → 파생 → Claude → 계산·검증 → (정답 있으면) 채점."""
    cfg = (load_params().get("scenario") or {}).get("ai") or {}
    derived = geom_area.derive(facts)
    ai, model = ask_claude(facts, derived, cfg)
    res = assemble(facts, ai, cfg)
    res |= {"model": model, "analyzed_at": datetime.now().isoformat(timespec="seconds"), "ai_raw": ai}
    tp = truth_path(facts.get("web_id", ""))
    if tp.exists():
        res["grading"] = grade(res["scenario_b"], json.loads(tp.read_text(encoding="utf-8")))
    log.info("AI 판정 %s: 노드 %d, 연결 %d, 문 %d, 오류 %d, 경고 %d, 모델 %s", facts.get("web_id"), len(res["scenario_b"]["nodes"]),
             len(res["scenario_b"]["links"]), len(res["scenario_b"]["doors"]), len(res["errors"]), len(res["warnings"]), model)
    return res
