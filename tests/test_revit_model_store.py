"""Revit 모델 보관 (src/revit/model_store.py): 형식 검사·저장·읽기, 서버 엔드포인트의 localhost 제한."""
import json

import pytest

from src.revit import model_store

GID = "1983193398804417340300000000"


def _model(**kw):
    m = {
        "schema": model_store.SCHEMA, "web_id": GID, "units": "m",
        "elements": [{"id": "1", "kind": "wall", "type": "기본 벽", "source": "가져오기", "props": {},
                      "v": [0, 0, 0, 1, 0, 0, 1, 0, 1], "f": [0, 1, 2]}],
    }
    m.update(kw)
    return m


def test_save_and_load_roundtrip(tmp_path):
    info = model_store.save(_model(), tmp_path)
    assert info["elements"] == 1 and info["triangles"] == 1
    got = model_store.load(GID, tmp_path)
    assert got["elements"][0]["v"] == [0, 0, 0, 1, 0, 0, 1, 0, 1] and "received_at" in got
    assert model_store.listing(tmp_path)[0]["web_id"] == GID


@pytest.mark.parametrize("bad, msg", [
    (_model(schema="x"), "형식"),
    (_model(web_id="../etc"), "web_id"),
    (_model(elements=[]), "elements"),
    (_model(elements=[{"id": "1", "kind": "wall", "v": [0, 0], "f": [0, 0, 0]}]), "3의 배수"),
    (_model(elements=[{"id": "1", "kind": "wall", "v": [0, 0, 0], "f": [0, 1, 2]}]), "범위"),
    (_model(elements=[{"id": "1", "kind": "roof", "v": [0, 0, 0], "f": [0, 0, 0]}]), "kind"),
])
def test_rejects_bad_models(tmp_path, bad, msg):
    with pytest.raises(ValueError, match=msg):
        model_store.save(bad, tmp_path)
    assert not list(tmp_path.glob("*.json"))


def test_load_refuses_path_like_ids(tmp_path):
    assert model_store.load("../secret", tmp_path) is None
    assert model_store.load(GID, tmp_path) is None


def test_upload_endpoint_is_localhost_only(monkeypatch, tmp_path):
    from fastapi.testclient import TestClient
    from src.api import main
    monkeypatch.setattr(model_store, "MODEL_DIR", tmp_path)
    remote = TestClient(main.app, client=("203.0.113.5", 5000))
    assert remote.post("/api/revit/model", content=json.dumps(_model())).status_code == 403
    local = TestClient(main.app, client=("127.0.0.1", 5000))
    assert local.post("/api/revit/model", content=json.dumps(_model())).status_code == 200
    assert local.get(f"/api/revit/model/{GID}").json()["web_id"] == GID
    assert local.get("/api/revit/model/0000000000").status_code == 404
