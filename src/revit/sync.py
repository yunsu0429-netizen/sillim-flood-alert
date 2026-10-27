r"""웹(판정 엔진) ↔ Revit 교환 파일 (revit-addin/SillimFlood 애드인과 같은 형식, schema sillim-flood-revit/1).

연결 고리는 건물 고유 ID(gid = 웹_ID) 하나뿐이다. 배열 순서(bid)는 건물 목록을 다시 만들면 바뀌므로 쓰지 않는다.

  export  건물 1동 → <out>/<gid>.json  (Revit '가져오기' 버튼이 읽음)
          외곽선·개구부·공간망(입력된 것, 없으면 가정 공간망)을 건물 기준 좌표(m)로. 좌표 변환은 src/revit/coords.py
  ingest  Revit '내보내기' 버튼이 쓴 파일 → data/manual/spaces.json 의 그 건물 항목을 통째로 교체
          (부분 수정보다 버그가 적음). 공간망이 엔진 규칙(src/engine/indoor.build)에 맞지 않으면 거부.

실행: .venv\Scripts\python -m src.revit.sync export 419-1 out\revit
      .venv\Scripts\python -m src.revit.sync ingest out\revit\1983...from_revit.json
"""
import json
import logging
import sys
from datetime import datetime
from pathlib import Path

import geopandas as gpd

from src.config import PROCESSED, ROOT, load_params
from src.engine import indoor
from src.revit.coords import to_local, to_world

log = logging.getLogger(__name__)
SCHEMA = "sillim-flood-revit/1"
NODE_KEYS = ("id", "kind", "storage", "next", "entry", "sill_m", "width_m", "barrier_m", "check_valve", "area_m2",
             "floor_m", "height_m", "occupied", "drain_cda_m2", "assumed")


def _static():
    return gpd.read_parquet(PROCESSED / "buildings_static.parquet")


def _find(st, key: str):
    """gid 또는 신림동 지번 ('419-1', '신림동 419-1', '서울특별시 관악구 신림동 419-1' 모두 됨). 없으면 LookupError."""
    key = str(key).strip()
    hit = st[st.gid.astype(str) == key]
    if not len(hit):
        j = key.split("신림동")[-1].strip().replace(" ", "")
        hit = st[st.jibun == j]
    if not len(hit):
        raise LookupError(f"건물 없음: {key} (gid 또는 신림동 지번)")
    return hit.iloc[0]


def _spaces_path(params=None) -> Path:
    ic = (params or load_params())["risk_model"]["indoor"]
    return ROOT / ic.get("spaces_path", "data/manual/spaces.json")


def _place(nodes: list[dict], ring: list) -> None:
    """Revit에 놓을 위치(건물 기준 m). 입구는 외곽선 긴 변부터 가운데, 저류 공간은 중심 근처. 위치 자료가 없으므로 가정."""
    edges = sorted(((ring[i], ring[i + 1]) for i in range(len(ring) - 1)),
                   key=lambda e: -((e[1][0] - e[0][0]) ** 2 + (e[1][1] - e[0][1]) ** 2))
    k_in = k_st = 0
    for d in nodes:
        if d.get("position"):
            continue
        if d.get("entry", "none") != "none":
            a, b = edges[k_in % len(edges)]
            d["position"] = {"x": round((a[0] + b[0]) / 2, 3), "y": round((a[1] + b[1]) / 2, 3)}
            k_in += 1
        else:
            d["position"] = {"x": round(1.5 * k_st, 3), "y": 0.0}
            k_st += 1
        d.setdefault("assumed", [])
        if "position" not in d["assumed"]:
            d["assumed"] = list(d["assumed"]) + ["position"]


def export(key: str, out_dir: Path) -> Path:
    from src.engine.forecast import RiskEngine
    from src.alerts import subscriptions
    params = load_params()
    eng = RiskEngine(params, _static(), [])
    eng.set_openings(subscriptions.all_openings())
    doc = build_doc(key, eng, params)
    out_dir.mkdir(parents=True, exist_ok=True)
    path = out_dir / f"{doc['web_id']}.json"
    path.write_text(json.dumps(doc, ensure_ascii=False, indent=2), encoding="utf-8")
    log.info("내보냄 %s (%s, 노드 %d개) → %s", doc["jibun"], doc["web_id"], len(doc["nodes"]), path)
    return path


def build_doc(key: str, eng, params=None) -> dict:
    """건물 1동 → 교환 파일 내용 (Revit '가져오기'가 읽는 형식). eng = 개구부가 들어간 RiskEngine (판정 서버의 것을 그대로 써도 됨)."""
    params = params or load_params()
    r = _find(eng.static, key)
    bid = int(eng.static.index[eng.static.gid.astype(str) == str(r.gid)][0])
    info = eng.indoor_static(bid)
    c = r.geometry.centroid
    origin = {"x": round(float(c.x), 3), "y": round(float(c.y), 3),
              "gl_m": None if r.gl_m != r.gl_m else round(float(r.gl_m), 2)}
    geom = r.geometry.geoms[0] if r.geometry.geom_type == "MultiPolygon" else r.geometry
    ring = [list(map(lambda v: round(v, 3), to_local(x, y, origin))) for x, y in geom.exterior.coords]
    raw = json.loads(_spaces_path(params).read_text(encoding="utf-8")) if _spaces_path(params).exists() else {}
    saved = (raw.get("buildings") or {}).get(str(r.gid))
    nodes = [dict(d) for d in saved["nodes"]] if saved else [{k: v for k, v in d.items() if k in NODE_KEYS}
                                                             for d in info["nodes"]]
    _place(nodes, ring)
    doc = {"schema": SCHEMA, "web_id": str(r.gid), "jibun": r.jibun, "exported_at": datetime.now().isoformat(timespec="seconds"),
           "source": saved.get("source") if saved else info["source"],
           "crs": "EPSG:5186", "units": "m", "origin": origin,
           "note": "좌표는 건물 기준(m): 평면 = 외곽 중심, 높이 = 지면 0. Revit 애드인이 피트로 바꿔 배치한다.",
           "building": {"footprint": ring, "floors_down": int(r.floors_down), "floors_up": int(r.floors_up),
                        "height_m": float(r.height_m)},
           "nodes": nodes}
    return doc


def ingest(path: Path, spaces_path: Path | None = None) -> dict:
    """Revit에서 내보낸 교환 파일 → spaces.json 그 건물 항목 통째 교체. 반환: 새 항목."""
    doc = json.loads(Path(path).read_text(encoding="utf-8-sig"))
    return ingest_doc(doc, Path(path).name, spaces_path)


def ingest_doc(doc: dict, src_name: str, spaces_path: Path | None = None, st=None) -> dict:
    """교환 파일 내용(dict) → spaces.json·scenarios.json. Revit '내보내기'가 판정 서버로 바로 보낼 때도 이것 (파일 없이).
    시나리오 자료는 쓰기 전에 먼저 검사한다 (한쪽만 바뀌지 않게)."""
    if doc.get("schema") != SCHEMA:
        raise ValueError(f"형식이 다름: {doc.get('schema')} (기대 {SCHEMA})")
    st = _static() if st is None else st
    try:
        r = _find(st, str(doc["web_id"]))
    except LookupError as e:
        raise ValueError(str(e))
    if str(r.gid) != str(doc["web_id"]):
        raise ValueError("web_id는 gid여야 함 (지번 불가)")
    o = doc["origin"]
    c = r.geometry.centroid
    if abs(o["x"] - c.x) > 0.5 or abs(o["y"] - c.y) > 0.5:     # 다른 건물 파일이 섞이는 것 방지
        raise ValueError(f"원점이 이 건물 중심과 다름 ({o['x']:.1f},{o['y']:.1f}) vs ({c.x:.1f},{c.y:.1f})")
    nodes = [{k: d[k] for k in (*NODE_KEYS, "position") if k in d and d[k] is not None} for d in doc["nodes"]]
    indoor.build(nodes)                                          # 엔진 규칙 검사 (고리·끊긴 입구 등) — 실패하면 예외
    if doc.get("scenario") is not None:
        from src.engine import scenario_data
        b = scenario_data.parse_building(str(r.gid), {"jibun": r.jibun} | {k: v for k, v in doc["scenario"].items() if k != "source"})
        if b.errors:
            raise ValueError("시나리오 자료 오류: " + "; ".join(b.errors))
    sp = Path(spaces_path) if spaces_path else _spaces_path()
    data = json.loads(sp.read_text(encoding="utf-8")) if sp.exists() else {"buildings": {}}
    entry = {"jibun": r.jibun, "source": f"Revit 내보내기 {doc.get('exported_at', '')} ({src_name})", "nodes": nodes}
    fp = (doc.get("building") or {}).get("footprint")
    if fp:
        entry["revit_footprint_local_m"] = fp          # Revit에서 고친 외곽선 (건물 기준 m) — 기록용
    old = (data.setdefault("buildings", {})).get(str(r.gid))
    data["buildings"][str(r.gid)] = entry
    sp.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
    log.info("spaces.json %s %s: 노드 %d개 (이전 %s) — 실행 중인 서버는 20초 안에 자동 반영",
             "교체" if old else "추가", r.jibun, len(nodes), len(old["nodes"]) if old else "없음")
    if doc.get("scenario") is not None:
        ingest_scenario(str(r.gid), r.jibun, doc["scenario"], src_name)
    return entry


def ingest_scenario(gid: str, jibun: str, sc: dict, src_name: str, path: Path | None = None) -> dict:
    """교환 파일의 시나리오 자료 → data/manual/scenarios.json 그 건물 항목 통째 교체 (docs/scenario_contract.md).
    자동 생성(테스트) 건물은 is_test로 표시되고, AI 판정 전이면 시나리오 B가 비어 있어 웹에 '데이터 없음'으로 보인다."""
    from src.engine import scenario_data
    entry = {"jibun": jibun, "source": sc.get("source") or f"Revit 내보내기 ({src_name})"} | \
            {k: v for k, v in sc.items() if k != "source"}
    b = scenario_data.parse_building(gid, entry)
    if b.errors:
        raise ValueError("시나리오 자료 오류: " + "; ".join(b.errors))
    p = Path(path) if path else scenario_data.PATH
    data = json.loads(p.read_text(encoding="utf-8")) if p.exists() else {"schema": scenario_data.SCHEMA, "buildings": {}}
    data.setdefault("buildings", {})[gid] = entry
    p.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
    log.info("scenarios.json %s: 테스트=%s, 노드 %d개, 경고 %d건", jibun, b.is_test, len(b.nodes), len(b.warnings))
    return entry


def world_points(doc: dict) -> list:
    """교환 파일 외곽선 → 실제 좌표 (검산용)."""
    return [to_world(x, y, doc["origin"]) for x, y in doc["building"]["footprint"]]


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(message)s")
    cmd = sys.argv[1]
    if cmd == "export":
        export(sys.argv[2], Path(sys.argv[3] if len(sys.argv) > 3 else "out/revit"))
    elif cmd == "ingest":
        ingest(Path(sys.argv[2]))
    else:
        raise SystemExit("사용법: export <gid|지번> [폴더] / ingest <파일>")
