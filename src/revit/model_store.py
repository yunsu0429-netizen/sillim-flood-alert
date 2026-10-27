r"""Revit 모델 보관 (웹 뷰어용, schema sillim-flood-model/1 — revit-addin/SillimFlood/ModelExport.cs와 같은 형식).

Revit '내보내기'가 건물 1동의 최종 모델(벽·바닥·계단·문·창 형상 + 요소 정보)을 판정 서버로 보내면 여기서 검사해
data/revit_models/<gid>.json 에 통째로 저장한다 (건물마다 최신 1개). 웹은 건물을 누르면 이 파일을 읽어 3D로 보여 준다.
좌표는 건물 기준 m (평면 원점 = 건물 외곽 중심, 높이 0 = 지면).

실행(서버가 꺼져 있을 때 내보낸 파일 올리기): .venv\Scripts\python -m src.revit.model_store out\revit\<gid>.model.json
"""
import json
import logging
import re
import sys
from datetime import datetime
from pathlib import Path

from src.config import ROOT

log = logging.getLogger(__name__)
SCHEMA = "sillim-flood-model/1"
MODEL_DIR = ROOT / "data" / "revit_models"
MAX_BYTES = 30 * 1024 * 1024          # 건물 1동 모델로는 충분히 큼 (419-1 자동 생성 모델 ≈ 수백 KB)
KINDS = {"wall", "floor", "ramp", "door", "window", "stair", "marker", "barrier"}
GID = re.compile(r"^\d{10,40}$")       # 건물 고유 ID(gid) = 숫자열 — 파일 이름으로 쓰므로 엄격히


def validate(doc: dict) -> dict:
    """형식 검사. 틀리면 ValueError. 반환: 요약."""
    if doc.get("schema") != SCHEMA:
        raise ValueError(f"형식이 다름: {doc.get('schema')} (기대 {SCHEMA})")
    gid = str(doc.get("web_id") or "")
    if not GID.match(gid):
        raise ValueError(f"web_id가 건물 고유 ID 형식이 아님: {gid!r}")
    els = doc.get("elements")
    if not isinstance(els, list) or not els:
        raise ValueError("elements 없음")
    tris = 0
    for e in els:
        v, f = e.get("v"), e.get("f")
        if e.get("kind") not in KINDS:
            raise ValueError(f"요소 {e.get('id')}: 알 수 없는 kind {e.get('kind')}")
        if not isinstance(v, list) or not isinstance(f, list) or len(v) % 3 or len(f) % 3:
            raise ValueError(f"요소 {e.get('id')}: 꼭짓점·삼각형 배열 길이가 3의 배수가 아님")
        n = len(v) // 3
        if any((not isinstance(i, int)) or i < 0 or i >= n for i in f):
            raise ValueError(f"요소 {e.get('id')}: 삼각형 번호가 꼭짓점 범위를 벗어남")
        if any(not isinstance(x, (int, float)) for x in v):
            raise ValueError(f"요소 {e.get('id')}: 좌표가 숫자가 아님")
        tris += len(f) // 3
    return {"web_id": gid, "elements": len(els), "triangles": tris}


def save(doc: dict, model_dir: Path | None = None) -> dict:
    """검사 후 <gid>.json 으로 교체 저장 (임시 파일 → 이름 바꾸기). 반환: 요약."""
    info = validate(doc)
    d = model_dir or MODEL_DIR
    d.mkdir(parents=True, exist_ok=True)
    doc = dict(doc, received_at=datetime.now().isoformat(timespec="seconds"))
    body = json.dumps(doc, ensure_ascii=False, separators=(",", ":"))
    if len(body.encode("utf-8")) > MAX_BYTES:
        raise ValueError(f"모델이 너무 큼 (> {MAX_BYTES // 1024 // 1024} MB)")
    path = d / f"{info['web_id']}.json"
    tmp = path.with_suffix(".tmp")
    tmp.write_text(body, encoding="utf-8")
    tmp.replace(path)
    log.info("Revit 모델 저장 %s: 요소 %d, 삼각형 %d", path.name, info["elements"], info["triangles"])
    return info | {"received_at": doc["received_at"]}


def load(gid: str, model_dir: Path | None = None) -> dict | None:
    if not GID.match(str(gid)):
        return None
    p = (model_dir or MODEL_DIR) / f"{gid}.json"
    return json.loads(p.read_text(encoding="utf-8")) if p.is_file() else None


def listing(model_dir: Path | None = None) -> list[dict]:
    """저장된 모델 목록 (형상 없이 요약만)."""
    out = []
    for p in sorted((model_dir or MODEL_DIR).glob("*.json")):
        try:
            d = json.loads(p.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            continue
        out.append({"web_id": d.get("web_id"), "exported_at": d.get("exported_at"), "received_at": d.get("received_at"),
                    "counts": d.get("counts"), "has_scenario_b": bool(d.get("scenario_b"))})
    return out


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(message)s")
    if len(sys.argv) != 2:
        raise SystemExit("사용법: python -m src.revit.model_store <gid>.model.json")
    print(save(json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))))
