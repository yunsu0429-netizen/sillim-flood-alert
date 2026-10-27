r"""과거 침수 이력: 서울시 침수흔적도(2010~2025, data/raw/flood_trace/<연도>/*.shp)에서 신림동 범위만 잘라
data/manual/flood_history.geojson 으로 저장한다 (침수 사건(시작일)마다 한 덩어리).

- build_static이 이 파일을 읽어 건물별 침수 횟수(flood_count) → 취약도 V의 '침수 이력' 항목(w_history)에 쓴다.
- 판정 서버는 건물 상세에 '과거 침수 이력'(날짜·침수심·출처)을 보여 준다 (history_at).
- 침수심 = F_SHIM(조사 침수심, 있는 해만) 또는 F_AVR_HGT(평균 침수고). 지원금·보험 신고 기반은 '신고'로 구분.
- 주의: 보정(calibration)의 정답도 같은 침수흔적도라서, 이 이력을 쓴 취약도로 같은 사건을 평가하면 낙관적으로 나온다.

실행: .venv\Scripts\python -m src.static_data.flood_history
"""
import glob
import logging
import warnings

import geopandas as gpd
import pandas as pd
import pyogrio

from src.config import DATA, MANUAL, PROCESSED

log = logging.getLogger(__name__)
TRACE_DIR = DATA / "raw" / "flood_trace"
OUT = MANUAL / "flood_history.geojson"
MARGIN_M = 300


def _read_year(path: str) -> gpd.GeoDataFrame:
    with warnings.catch_warnings():
        warnings.simplefilter("ignore")
        d = pyogrio.read_dataframe(path, encoding="cp949")
    if d.crs is None:
        raise ValueError(f"{path} 좌표계 없음")
    return d.to_crs(5186)


def build(buildings: gpd.GeoDataFrame | None = None) -> gpd.GeoDataFrame:
    b = buildings if buildings is not None else gpd.read_parquet(PROCESSED / "buildings_static.parquet")
    x0, y0, x1, y1 = b.total_bounds
    parts = []
    for folder in sorted(glob.glob(str(TRACE_DIR / "*"))):
        files = glob.glob(f"{folder}/*.shp")
        if not files:
            continue
        year = folder[-4:]
        d = _read_year(files[0]).cx[x0 - MARGIN_M:x1 + MARGIN_M, y0 - MARGIN_M:y1 + MARGIN_M]
        d = d[d.geometry.notna() & d.geometry.is_valid]
        if d.empty:
            log.info("%s: 신림동 범위 흔적 없음", year)
            continue
        depth = pd.to_numeric(d["F_SHIM"], errors="coerce") if "F_SHIM" in d else pd.Series(float("nan"), index=d.index)
        depth = depth.fillna(pd.to_numeric(d.get("F_AVR_HGT"), errors="coerce"))
        date = d["F_SAT_YMD"].astype(str).str[:8] if "F_SAT_YMD" in d else pd.Series(year, index=d.index)
        date = date.where(date.str.fullmatch(r"\d{8}"), year)
        kind = d["F_DISA_NM"].astype(str).str.contains("지원금|보험").map({True: "신고(지원금·보험)", False: "조사"}) \
            if "F_DISA_NM" in d else pd.Series("조사", index=d.index)
        parts.append(gpd.GeoDataFrame({"year": year, "date": date, "depth_m": depth, "kind": kind,
                                       "disaster": d["F_DISA_NM"].astype(str) if "F_DISA_NM" in d else ""},
                                      geometry=d.geometry, crs=5186))
        log.info("%s: 신림동 범위 흔적 폴리곤 %d개", year, len(d))
    allp = pd.concat(parts, ignore_index=True)
    # 같은 사건(시작일) 폴리곤은 하나로: 침수심은 최댓값, 조사가 하나라도 있으면 '조사'
    g = allp.dissolve(by="date", aggfunc={"year": "first", "depth_m": "max", "disaster": "first",
                                          "kind": lambda s: "조사" if (s == "조사").any() else "신고(지원금·보험)"}).reset_index()
    g["depth_m"] = g["depth_m"].round(2)
    OUT.parent.mkdir(parents=True, exist_ok=True)
    g.to_file(OUT, driver="GeoJSON")
    log.info("침수 이력 %d건(사건) 저장 → %s", len(g), OUT)
    return g


_cache: gpd.GeoDataFrame | None = None


def history_at(geom) -> list[dict]:
    """건물 외곽선(EPSG:5186)이 걸친 과거 침수 사건 목록 (최신순). 파일이 없으면 빈 목록."""
    global _cache
    if _cache is None:
        _cache = gpd.read_file(OUT).to_crs(5186) if OUT.exists() else gpd.GeoDataFrame(geometry=[], crs=5186)
    if _cache.empty:
        return []
    pt = geom.representative_point()
    hit = _cache[_cache.contains(pt)]
    return [{"date": f"{r.date[:4]}-{r.date[4:6]}-{r.date[6:]}" if len(r.date) == 8 else r.date,
             "depth_m": None if pd.isna(r.depth_m) else float(r.depth_m), "kind": r.kind, "disaster": r.disaster}
            for r in hit.sort_values("date", ascending=False).itertuples()]


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")
    build()
