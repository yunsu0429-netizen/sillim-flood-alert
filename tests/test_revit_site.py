import json

import numpy as np

from src.revit import site


def test_contours_of_a_cone_are_closed_rings():
    xs = ys = np.arange(-50, 50.1, 5.0)
    gx, gy = np.meshgrid(xs, ys)
    Z = 100 - np.hypot(gx, gy)                       # 원뿔: 등고선은 동심원
    lines = site.contours(xs, ys, Z, 80.0)
    assert len(lines) == 1
    ring = np.array(lines[0])
    assert np.allclose(ring[0], ring[-1], atol=1e-6)  # 닫힌 고리
    assert np.allclose(np.hypot(ring[:, 0], ring[:, 1]), 20, atol=1.0)


def test_site_export_without_server(tmp_path):
    """판정 서버가 없어도 지형·등고선·건물은 나오고 등급만 비어 있다 (Revit '등급 갱신'이 나중에 채움)."""
    path = site.export("419-1", tmp_path, radius=150, step=15, interval=2, server="http://127.0.0.1:9")
    text = path.read_text(encoding="utf-8")
    assert "NaN" not in text and "Infinity" not in text   # 표준 JSON만 (Revit System.Text.Json이 거부함)
    d = json.loads(text)
    assert d["schema"] == site.SCHEMA and d["grades"] is None
    assert d["terrain"]["points"] and d["buildings"]
    center = next(b for b in d["buildings"] if b["gid"] == d["center_gid"])
    assert abs(center["base_m"]) < 1e-6              # 원점 = 중심 건물 지반고
    xs = [p[0] for b in d["buildings"] for p in b["footprint"]]
    assert max(map(abs, xs)) < 400                   # 건물 기준 좌표 (실제 좌표가 아님)
    assert "grade" not in center
