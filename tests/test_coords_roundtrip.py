"""단위·좌표 변환 왕복 검사: 원래 값 → 변환 → 역변환 → 원래 값."""
import json

import numpy as np
import pyproj
import pytest

from src.revit import coords, sync

PTS_4326 = [(126.9293, 37.4846), (126.9000, 37.4650), (126.9500, 37.4530)]   # 신림동 일대


def test_wgs84_epsg5186_roundtrip():
    fwd = pyproj.Transformer.from_crs(4326, 5186, always_xy=True)
    inv = pyproj.Transformer.from_crs(5186, 4326, always_xy=True)
    for lng, lat in PTS_4326:
        x, y = fwd.transform(lng, lat)
        assert 190000 < x < 210000 and 530000 < y < 560000          # 중부원점 범위 (축 뒤바뀜 방지)
        lng2, lat2 = inv.transform(x, y)
        assert lng2 == pytest.approx(lng, abs=1e-9) and lat2 == pytest.approx(lat, abs=1e-9)


def test_revit_local_feet_roundtrip():
    origin = {"x": 195812.34, "y": 543210.98, "gl_m": 38.7}
    rng = np.random.default_rng(1)
    for x, y, z in zip(origin["x"] + rng.uniform(-50, 50, 20), origin["y"] + rng.uniform(-50, 50, 20),
                       origin["gl_m"] + rng.uniform(-3, 10, 20)):
        lx, ly, lz = coords.to_local(x, y, origin, z)
        ft = [coords.m_to_ft(v) for v in (lx, ly, lz)]
        back = coords.to_world(*[coords.ft_to_m(v) for v in ft[:2]], origin, coords.ft_to_m(ft[2]))
        assert back == pytest.approx((x, y, z), abs=1e-9)
    assert coords.m_to_ft(0.3048) == pytest.approx(1.0)


def test_exchange_file_roundtrip(tmp_path):
    """export → (Revit에서 그대로) → ingest 하면 같은 공간망이 들어간다. 외곽선은 실제 좌표로 되돌려 원래 건물과 같다."""
    path = sync.export("419-1", tmp_path)
    doc = json.loads(path.read_text(encoding="utf-8"))
    st = sync._static()
    r = st[st.gid.astype(str) == doc["web_id"]].iloc[0]
    geom = r.geometry.geoms[0] if r.geometry.geom_type == "MultiPolygon" else r.geometry
    assert np.allclose(sync.world_points(doc), list(geom.exterior.coords), atol=2e-3)
    sp = tmp_path / "spaces.json"
    entry = sync.ingest(path, sp)
    assert [n["id"] for n in entry["nodes"]] == [n["id"] for n in doc["nodes"]]
    saved = json.loads(sp.read_text(encoding="utf-8"))["buildings"][doc["web_id"]]
    assert saved["nodes"] == entry["nodes"]


def test_ingest_rejects_broken_network(tmp_path):
    path = sync.export("419-1", tmp_path)
    doc = json.loads(path.read_text(encoding="utf-8"))
    doc["nodes"][0]["next"] = "없는공간"
    bad = tmp_path / "bad.json"
    bad.write_text(json.dumps(doc, ensure_ascii=False), encoding="utf-8")
    with pytest.raises(ValueError):
        sync.ingest(bad, tmp_path / "spaces.json")
    assert not (tmp_path / "spaces.json").exists()


def test_ingest_doc_without_file_and_bad_scenario_writes_nothing(tmp_path):
    """Revit '내보내기'가 파일 없이 보낸 내용도 같은 결과. 시나리오 자료가 틀리면 spaces.json도 바꾸지 않는다 (한쪽만 반영 금지)."""
    doc = json.loads(sync.export("419-1", tmp_path).read_text(encoding="utf-8"))
    sp = tmp_path / "spaces.json"
    entry = sync.ingest_doc(doc, "Revit에서 바로", sp)
    assert "Revit에서 바로" in entry["source"] and sp.exists()
    sp.unlink()
    bad = dict(doc, scenario={"scenario_b": {"nodes": [{"id": "hall", "floor_elev_m": 0, "area_effective_m2": 1}],
                                             "links": [{"id": "L1", "type": "계단", "from": "없음", "to": "hall"}], "doors": []}})
    with pytest.raises(ValueError, match="시나리오"):
        sync.ingest_doc(bad, "x", sp)
    assert not sp.exists()
