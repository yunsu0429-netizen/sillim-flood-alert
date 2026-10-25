r"""Revit 관리 화면용 현장 파일: 웹 대시보드와 같은 지형(DEM)·등고선·건물 매스·하수관 수위계 + 현재 등급.

  건물 1동(gid 또는 지번)을 중심으로 반경 안을 내보낸다. 원점은 그 건물 외곽 중심·지반고 — 건물 1동 교환 파일
  (src/revit/sync.py)과 같은 원점이라 Revit에서 두 결과가 같은 자리에 겹친다.
  지형  : 대시보드와 같은 DEM(data/processed/dem_sillim.tif, 90m)을 격자(기본 15m)로 쌍선형 보간 → Toposolid 점
  등고선: 같은 격자에서 마칭 스퀘어로 계산(기본 2m 간격, 10m마다 주곡선) → 모델 선
  건물  : 건물통합정보 외곽선 + 높이(지상) + 지반고, 반지하 여부, 현재 등급·점수·유입 예상(분)·평상시 취약
  등급  : 실행 중인 판정 서버(/api/risk, /api/state)에서 — 서버가 없으면 등급 없이(회색) 내보냄. Revit '등급 갱신' 버튼이 나중에 채운다.

실행: .venv\Scripts\python -m src.revit.site 419-1 out\revit --radius 500
"""
import argparse
import json
import logging
from datetime import datetime
from pathlib import Path

import geopandas as gpd
import numpy as np
import pyproj
import rasterio
from shapely.geometry import Point

from src.config import PROCESSED
from src.revit.coords import to_local
from src.revit.sync import _find, _static

log = logging.getLogger(__name__)
SCHEMA = "sillim-flood-revit-site/1"
DEM = PROCESSED / "dem_sillim.tif"


def dem_grid(origin: dict, half: float, step: float):
    """건물 기준 좌표(m) 정사각 격자 → 지반고(해발 m) 쌍선형 보간. 반환 (xs, ys, Z[ny, nx])."""
    xs = np.arange(-half, half + 1e-6, step)
    ys = np.arange(-half, half + 1e-6, step)
    gx, gy = np.meshgrid(xs + origin["x"], ys + origin["y"])
    with rasterio.open(DEM) as src:
        arr = src.read(1).astype(float)
        if src.nodata is not None:
            arr[arr == src.nodata] = np.nan
        tr = pyproj.Transformer.from_crs(5186, src.crs, always_xy=True)
        dx, dy = tr.transform(gx.ravel(), gy.ravel())
        col, row = ~src.transform * (np.asarray(dx), np.asarray(dy))
    col, row = col - 0.5, row - 0.5                     # 화소 중심 기준
    c0, r0 = np.floor(col).astype(int), np.floor(row).astype(int)
    fc, fr = col - c0, row - r0
    H, W = arr.shape

    def at(r, c):
        ok = (r >= 0) & (r < H) & (c >= 0) & (c < W)
        out = np.full(r.shape, np.nan)
        out[ok] = arr[r[ok], c[ok]]
        return out
    z = (at(r0, c0) * (1 - fc) * (1 - fr) + at(r0, c0 + 1) * fc * (1 - fr)
         + at(r0 + 1, c0) * (1 - fc) * fr + at(r0 + 1, c0 + 1) * fc * fr)
    return xs, ys, z.reshape(gx.shape)


def contours(xs, ys, Z, level):
    """마칭 스퀘어 → 한 높이의 선분들을 이어 폴리라인 목록 [[(x, y), ...], ...]."""
    Z = np.where(Z == level, Z + 1e-6, Z)              # 격자점이 등고선 높이와 딱 같으면 선이 끊기므로 살짝 비켜 감
    segs = []
    ny, nx = Z.shape
    for j in range(ny - 1):
        for i in range(nx - 1):
            c = [(xs[i], ys[j], Z[j, i]), (xs[i + 1], ys[j], Z[j, i + 1]),
                 (xs[i + 1], ys[j + 1], Z[j + 1, i + 1]), (xs[i], ys[j + 1], Z[j + 1, i])]
            if any(np.isnan(p[2]) for p in c):
                continue
            pts = []
            for a, b in ((0, 1), (1, 2), (2, 3), (3, 0)):
                za, zb = c[a][2], c[b][2]
                if (za < level) != (zb < level):
                    t = (level - za) / (zb - za)
                    pts.append((c[a][0] + t * (c[b][0] - c[a][0]), c[a][1] + t * (c[b][1] - c[a][1])))
            if len(pts) == 2:
                segs.append(tuple(pts))
            elif len(pts) == 4:                         # 안장점: 두 선분
                segs += [(pts[0], pts[1]), (pts[2], pts[3])]
    key = lambda p: (round(p[0], 3), round(p[1], 3))
    segs = [(a, b) for a, b in segs if key(a) != key(b)]          # 길이 0인 조각(격자점 통과)은 버림
    ends: dict = {}
    for k, (a, b) in enumerate(segs):
        ends.setdefault(key(a), []).append(k)
        ends.setdefault(key(b), []).append(k)
    used, lines = set(), []
    for k in range(len(segs)):
        if k in used:
            continue
        used.add(k)
        line = list(segs[k])
        for forward in (True, False):                   # 양쪽으로 이어 붙이기
            while True:
                tip = line[-1] if forward else line[0]
                nxt = next((m for m in ends.get(key(tip), []) if m not in used), None)
                if nxt is None:
                    break
                used.add(nxt)
                a, b = segs[nxt]
                p = b if key(a) == key(tip) else a
                line.append(p) if forward else line.insert(0, p)
        lines.append([(round(x, 2), round(y, 2)) for x, y in line])
    return lines


def current_grades(server: str, mode: str, step: int):
    """판정 서버에서 건물별 등급·점수·유입 예상, 평상시 취약 목록. 서버가 없으면 None."""
    import httpx
    q = f"mode={mode}&step={step}"
    try:
        risk = httpx.get(f"{server}/api/risk?{q}", timeout=60).json()
        state = httpx.get(f"{server}/api/state?{q}", timeout=60).json()
    except Exception as e:
        log.warning("판정 서버(%s)에 연결 못 함 → 등급 없이 내보냄: %s", server, e)
        return None
    return {"grades": risk["grades"], "scores": risk["scores"], "t_flood": risk["t_flood"],
            "vulnerable": set(state.get("vulnerable") or []), "time": state.get("cycle_time"),
            "label": "실시간" if mode == "live" else f"2022-08-08 재생 {state.get('cycle_time', '')[11:16]}"}


def _clean(o):
    if isinstance(o, float):
        return None if o != o or o in (float("inf"), float("-inf")) else o
    if isinstance(o, dict):
        return {k: _clean(v) for k, v in o.items()}
    if isinstance(o, (list, tuple)):
        return [_clean(v) for v in o]
    if isinstance(o, np.generic):
        return _clean(o.item())
    return o


def export(key: str, out_dir: Path, radius: float = 500, step: float = 15, interval: float = 2,
           server: str = "http://localhost:5173", mode: str = "live", replay_step: int = 16) -> Path:
    st = _static()
    r = _find(st, key)
    c = r.geometry.centroid
    origin = {"x": round(float(c.x), 3), "y": round(float(c.y), 3), "gl_m": round(float(r.gl_m), 2)}
    near = st[st.geometry.intersects(Point(c.x, c.y).buffer(radius))].copy()
    g = current_grades(server, mode, replay_step)
    blds = []
    for _, b in near.iterrows():
        geom = b.geometry.geoms[0] if b.geometry.geom_type == "MultiPolygon" else b.geometry
        ring = [[round(v, 3) for v in to_local(x, y, origin)] for x, y in geom.exterior.coords]
        bid = int(b.bid)
        rec = {"bid": bid, "gid": str(b.gid), "jibun": b.jibun, "banjiha": bool(b.is_banjiha),
               "base_m": None if b.gl_m != b.gl_m else round(float(b.gl_m) - origin["gl_m"], 2),
               "height_m": round(float(b.height_m), 1), "floors_up": int(b.floors_up),
               "floors_down": int(b.floors_down), "use": b.use_name, "footprint": ring}
        if g:
            rec.update({"grade": g["grades"][bid], "score": g["scores"][bid], "t_flood": g["t_flood"][bid],
                        "vulnerable": bid in g["vulnerable"]})
        blds.append(rec)
    xs, ys, Z = dem_grid(origin, radius, step)
    Zl = Z - origin["gl_m"]
    lo, hi = np.nanmin(Z), np.nanmax(Z)
    lines = []
    for lev in np.arange(np.ceil(lo / interval) * interval, hi, interval):
        for ln in contours(xs, ys, Z, lev):
            if len(ln) >= 2:
                lines.append({"elev_m": round(float(lev), 1), "z_m": round(float(lev - origin["gl_m"]), 2),
                              "major": bool(abs(lev / 10 - round(lev / 10)) < 1e-6), "points": ln})
    pts = [[round(float(x), 2), round(float(y), 2), round(float(z), 2)]
           for j, y in enumerate(ys) for i, x in enumerate(xs) if not np.isnan(z := Zl[j, i])]
    gauges = []
    try:
        import httpx
        stt = httpx.get(f"{server}/api/state?mode={mode}&step={replay_step}", timeout=60).json()
        tr = pyproj.Transformer.from_crs(4326, 5186, always_xy=True)
        for s in stt.get("sewer") or []:
            gx, gy = tr.transform(s["lng"], s["lat"])
            lx, ly = to_local(gx, gy, origin)
            if abs(lx) <= radius and abs(ly) <= radius:
                gauges.append({"id": s["station"], "x": round(lx, 2), "y": round(ly, 2), "util": s.get("util"),
                               "level_m": s.get("level_m"), "location": s.get("query")})
    except Exception as e:
        log.warning("수위계 위치를 못 가져옴: %s", e)
    doc = {"schema": SCHEMA, "center_gid": str(r.gid), "center_jibun": r.jibun, "radius_m": radius,
           "exported_at": datetime.now().isoformat(timespec="seconds"), "crs": "EPSG:5186", "units": "m",
           "origin": origin, "dataset": {"buildings_total": int(len(st))},
           "grades": None if not g else {"mode": mode, "step": replay_step, "label": g["label"], "time": g["time"]},
           "server": server,
           "note": "좌표는 건물 기준(m): 평면 = 중심 건물 외곽 중심, 높이 = 중심 건물 지반고 0. 지형은 대시보드와 같은 90m DEM 보간.",
           "terrain": {"step_m": step, "points": pts},
           "contours": {"interval_m": interval, "lines": lines},
           "buildings": blds, "gauges": gauges}
    out_dir.mkdir(parents=True, exist_ok=True)
    path = out_dir / f"site_{r.jibun}_{int(radius)}m.json"
    # 빈 값(NaN)은 JSON에 없는 값이라 Revit(System.Text.Json)이 읽지 못함 → null로. allow_nan=False로 다시 확인
    path.write_text(json.dumps(_clean(doc), ensure_ascii=False, separators=(",", ":"), allow_nan=False), encoding="utf-8")
    log.info("관리 화면 파일 %s: 건물 %d동(반지하 %d), 지형점 %d, 등고선 %d줄, 수위계 %d, 등급 %s",
             path, len(blds), sum(b["banjiha"] for b in blds), len(pts), len(lines), len(gauges),
             doc["grades"]["label"] if g else "없음")
    return path


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(message)s")
    ap = argparse.ArgumentParser()
    ap.add_argument("center", help="중심 건물 gid 또는 신림동 지번 (예: 419-1)")
    ap.add_argument("out", nargs="?", default="out/revit")
    ap.add_argument("--radius", type=float, default=500)
    ap.add_argument("--step", type=float, default=15, help="지형 격자 간격(m)")
    ap.add_argument("--interval", type=float, default=2, help="등고선 간격(m)")
    ap.add_argument("--server", default="http://localhost:5173")
    ap.add_argument("--replay", type=int, default=None, help="2022-08-08 재생 단계로 등급 (예: 16 = 20:40)")
    a = ap.parse_args()
    export(a.center, Path(a.out), a.radius, a.step, a.interval, a.server,
           "replay" if a.replay is not None else "live", a.replay or 0)
