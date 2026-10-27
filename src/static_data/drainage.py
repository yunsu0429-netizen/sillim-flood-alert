"""배수시설: 서울시 빗물펌프장 위치(data/raw/seoul_open/rainpump/RAINPUMP.shp, 서울 열린데이터광장)에서
건물마다 가장 가까운 빗물펌프장과 거리를 구한다 (건물 상세 표시용, 판정 점수에는 넣지 않음).

- 파일에 좌표계(.prj)가 없지만 좌표 범위(x 18~21만, y 53~55만)가 건물(EPSG:5186)과 같은 체계라 EPSG:5186으로 읽는다.
- 하수관로 관망(관경·경사·맨홀)은 공개 자료가 없어 넣지 못함 — 자치구 하수도 GIS 자료를 받으면 이 모듈에 추가.
"""
import logging
import warnings

import geopandas as gpd
import pyogrio

from src.config import DATA

log = logging.getLogger(__name__)
PUMP_SHP = DATA / "raw" / "seoul_open" / "rainpump" / "RAINPUMP.shp"
_pumps: gpd.GeoDataFrame | None = None


def pumps() -> gpd.GeoDataFrame:
    global _pumps
    if _pumps is None:
        if not PUMP_SHP.exists():
            log.warning("빗물펌프장 자료 없음: %s", PUMP_SHP)
            _pumps = gpd.GeoDataFrame(geometry=[], crs=5186)
        else:
            with warnings.catch_warnings():
                warnings.simplefilter("ignore")
                d = pyogrio.read_dataframe(PUMP_SHP, encoding="cp949")
            _pumps = d.set_crs(5186, allow_override=True)[["PUMP_NM", "geometry"]]
    return _pumps


def nearest_pump(geom) -> dict | None:
    """건물(EPSG:5186)에서 가장 가까운 빗물펌프장 {name, dist_m}. 자료가 없으면 None."""
    p = pumps()
    if p.empty:
        return None
    pt = geom.representative_point()
    d = p.distance(pt)
    i = d.idxmin()
    return {"name": str(p.at[i, "PUMP_NM"]), "dist_m": round(float(d[i]))}
