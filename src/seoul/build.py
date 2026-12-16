"""서울 전역 웹용 정적 자료 만들기 (반지하 후보 275,155동 + 주요 침수 위험 지대).

입력은 모두 저장소에 이미 있는 보정 자료다 (data/calibration/seoul, data/raw).
결과: data/seoul_web/static.npz, hotspots.json

위험 지대는 네 출처를 합친다
  official  자연재해위험지구 (서울시, hazard_zone.csv — 주소는 네이버 지오코딩)
  named     서울시 발표·보도에서 자주 나오는 지점 (NAMED, 대표 좌표는 지도에서 정한 근사값)
  record    침수흔적도에서 서로 다른 달의 호우 2회 이상 잠긴 250m 격자 (가까운 것끼리는 하나로)
  user      data/manual/seoul/hotspots.csv (지하철 출입구·지하차도 등, 있으면 추가)

실행: .venv\\Scripts\\python -m src.seoul.build
"""
import csv
import glob
import json
import logging
import warnings

import numpy as np
import pandas as pd
import pyproj
from scipy.spatial import cKDTree

from src.calibration import fit_seoul as fs
from src.calibration import seoul_data as sd
from src.calibration import seoul_gauges
from src.config import DATA, MANUAL

log = logging.getLogger(__name__)
OUT = DATA / "seoul_web"
USER_CSV = MANUAL / "seoul" / "hotspots.csv"
BIG_M2 = 10_000                   # 이보다 큰 흔적 폴리곤은 필지(산·대형 단지) 전체라 지대 찾기에서 뺀다
TO5186 = pyproj.Transformer.from_crs(4326, 5186, always_xy=True)
TO4326 = pyproj.Transformer.from_crs(5186, 4326, always_xy=True)
NAMED = [  # 이름, 유형, 경도, 위도, 자치구, 근거
    ("강남역 일대", "도로·지하철", 127.0276, 37.4979, "강남구·서초구", "서울시 침수 대책 지역"),
    ("논현역 일대", "도로·지하철", 127.0214, 37.5111, "강남구·서초구", "침수흔적도 기록"),
    ("대치역 일대", "도로·지하철", 127.0634, 37.4945, "강남구", "침수흔적도 기록"),
    ("사당역 일대", "도로·지하철", 126.9816, 37.4765, "동작구·서초구·관악구", "서울시 침수 대책 지역"),
    ("이수역 일대", "도로·지하철", 126.9818, 37.4854, "동작구·서초구", "2022-08-08 역 대합실 피해 보도"),
    ("동작역 일대", "지하철", 126.9803, 37.5029, "동작구·서초구", "2022-08-08 선로 침수 (서울시)"),
    ("구반포역 일대", "지하철", 126.9873, 37.5013, "서초구", "2022-08-08 선로 침수 (서울시)"),
    ("광화문 일대", "도로·지하철", 126.9769, 37.5716, "종로구", "서울시 침수 대책 지역"),
    ("신림역·도림천 일대", "도로·하천", 126.9297, 37.4842, "관악구", "서울시 침수 대책 지역"),
    ("강서구청사거리 일대", "도로", 126.8495, 37.5509, "강서구", "서울시 침수 대책 지역"),
]


def _traces() -> pd.DataFrame:
    parts = []
    for y in sorted(glob.glob(str(sd.TRACE / "*"))):
        with warnings.catch_warnings():
            warnings.simplefilter("ignore")
            d = sd.load_trace(y[-4:])
        t = d["TYPE"].astype(str) if "TYPE" in d else pd.Series("", index=d.index)
        c = d.geometry.representative_point()
        parts.append(pd.DataFrame({"year": int(y[-4:]), "x": c.x.to_numpy(), "y": c.y.to_numpy(),
                                   "area": d.geometry.area.to_numpy(), "road": t.isin(["도로", "도"]).to_numpy(),
                                   "date": d["date"].astype(str).to_numpy()}))
    return pd.concat(parts, ignore_index=True)


def _record_spots(tr: pd.DataFrame, taken) -> list:
    """250m 격자마다 잠긴 호우(연·월) 수와 폴리곤 수 → 서로 다른 달 2회 이상, 600m 안에서는 가장 큰 것만."""
    t = tr[tr.area < BIG_M2].copy()
    t["cx"], t["cy"], t["ev"] = (t.x // 250).astype(int), (t.y // 250).astype(int), t.date.str[:6]
    g = t.groupby(["cx", "cy"]).agg(events=("ev", "nunique"), polys=("x", "size"), x=("x", "mean"),
                                    y=("y", "mean")).reset_index()
    g = g[(g.events >= 2) & (g.polys >= 10)].sort_values(["events", "polys"], ascending=False)
    out, pts = [], list(taken)
    for r in g.itertuples():
        if all(np.hypot(r.x - a, r.y - b) > 600 for a, b in pts):
            pts.append((r.x, r.y))
            out.append((r.x, r.y))
        if len(out) >= 60:
            break
    return out


def hotspots(b: pd.DataFrame, tr: pd.DataFrame, gu_name) -> list[dict]:
    from src.geo import naver
    rows = []
    for n, k, lo, la, gu, bs in NAMED:
        x, y = TO5186.transform(lo, la)
        rows.append(dict(name=n, kind=k, source="named", x=x, y=y, gu=gu, basis=bs))
    hz = pd.read_csv(sd.DATA / "raw" / "seoul_open" / "hazard_zone.csv", encoding="cp949")
    for r in hz.itertuples():
        q = str(r.위치).replace("일원", "").strip()
        if q.startswith(("방배", "서초2")):
            q = "서초구 " + q
        try:
            hit = naver.geocode("서울특별시 " + q)
        except Exception as e:      # noqa: BLE001
            log.warning("지오코딩 실패 %s: %s", q, e)
            hit = []
        if not hit:
            log.warning("자연재해위험지구 '%s' 좌표를 찾지 못해 제외", r.지구명)
            continue
        x, y = TO5186.transform(hit[0]["lng"], hit[0]["lat"])
        rows.append(dict(name=f"{str(r.지구명).strip()} 자연재해위험지구", kind="지정 지구", source="official", x=x, y=y,
                         gu=q.split()[0], basis=f"자연재해위험지구 지정 {r.지정일자}"))
    if USER_CSV.exists():
        with open(USER_CSV, encoding="utf-8-sig") as f:
            for r in csv.DictReader(f):
                x, y = TO5186.transform(float(r["lng"]), float(r["lat"]))
                rows.append(dict(name=r["name"], kind=r["kind"], source="user", x=x, y=y, gu=r.get("gu", ""),
                                 basis=r.get("basis") or "사용자 입력",
                                 sill_m=float(r["sill_m"]) if r.get("sill_m") else None))
    tree = cKDTree(np.c_[b.x, b.y])
    for i, (x, y) in enumerate(_record_spots(tr, [(r["x"], r["y"]) for r in rows]), 1):
        gu = str(gu_name[int(tree.query([x, y])[1])])
        rows.append(dict(name=f"{gu} 반복 침수 지점 {i}", kind="반복 침수", source="record", x=x, y=y, gu=gu,
                         basis="침수흔적도에서 서로 다른 달 2회 이상 침수"))
    small = tr[tr.area < BIG_M2]
    ttree = cKDTree(np.c_[small.x, small.y])
    for i, r in enumerate(rows):
        near = small.iloc[ttree.query_ball_point([r["x"], r["y"]], 500)]
        lng, lat = TO4326.transform(r["x"], r["y"])
        _, k20 = tree.query([r["x"], r["y"]], k=20)
        r.update(id=i, lng=round(lng, 6), lat=round(lat, 6),
                 traces={int(k): int(v) for k, v in near.year.value_counts().sort_index().items()},
                 road_traces=int(near.road.sum()), bld300=len(tree.query_ball_point([r["x"], r["y"]], 300)),
                 rel=round(float(np.nanpercentile(b.rel_elev_m.to_numpy()[k20], 25)), 2),
                 slope=round(float(np.nanmedian(b.slope_pct.to_numpy()[k20])), 2), x=round(r["x"], 1), y=round(r["y"], 1))
    return rows


def main():
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")
    OUT.mkdir(parents=True, exist_ok=True)
    D = fs.Data()
    cols = ["bid", "gid", "approved", "structure", "floors_up", "floors_down", "x", "y", "rel_elev_m", "slope_pct"]
    b = pd.read_parquet(sd.OUT / "buildings.parquet", columns=cols).sort_values("bid").reset_index(drop=True)
    ex = pd.read_parquet(sd.OUT / "static_extra.parquet").set_index("bid").reindex(b.bid)
    pr = pd.read_parquet(sd.OUT / "improve" / "static_prior_v03.parquet").drop_duplicates("gid").set_index("gid").reindex(b.gid)
    lab = pd.read_parquet(sd.OUT / "labels.parquet")
    hist = lab[lab.flood == 1].groupby("bid").event.nunique().reindex(b.bid).fillna(0)
    lng, lat = TO4326.transform(b.x.to_numpy(), b.y.to_numpy())
    ss = pd.read_csv(sd.OUT / "sewer_stations.csv").dropna(subset=["lng"])
    sx, sy = TO5186.transform(ss.lng.to_numpy(), ss.lat.to_numpy())
    dist = cKDTree(np.c_[sx, sy]).query(np.c_[b.x, b.y])[0]
    ga = seoul_gauges.stations()
    aws = sd.stations()[["stn", "lon", "lat"]].assign(gu="", name="")
    st = pd.concat([aws, ga[["stn", "lon", "lat", "gu", "name"]]], ignore_index=True)
    rx, ry = TO5186.transform(st.lon.to_numpy(), st.lat.to_numpy())
    gu_name = ex.sgg_name.astype(str).to_numpy()
    u = lambda s, n: np.array([str(v) for v in s], dtype=f"U{n}")
    np.savez(OUT / "static.npz", x=b.x.to_numpy(), y=b.y.to_numpy(), lng=lng.astype(np.float32), lat=lat.astype(np.float32),
             rel=b.rel_elev_m.to_numpy(dtype=np.float32), slope=b.slope_pct.to_numpy(dtype=np.float32),
             delta=pr.delta.fillna(0).to_numpy(dtype=np.float32), p_static=pr.p_static.to_numpy(dtype=np.float32),
             hist=hist.to_numpy(dtype=np.uint8), gu=u(gu_name, 6), approved=u(b.approved, 10), structure=u(b.structure, 20),
             up=b.floors_up.to_numpy(dtype=np.float32), down=b.floors_down.to_numpy(dtype=np.float32),
             fmap=ex.fmap_depth_m.to_numpy(dtype=np.float32), sewer_idx=D.sewer_idx, sewer_dist=dist.astype(np.float32),
             sewer_ids=u(D.sewer_ids, 12), sewer_x=sx, sewer_y=sy, h_crit=D.h_crit, stn=st.stn.astype(int).to_numpy(),
             stn_x=rx, stn_y=ry, stn_gu=u(st["gu"], 6), stn_name=u(st["name"], 20))
    hs = hotspots(b, _traces(), gu_name)
    (OUT / "hotspots.json").write_text(json.dumps(hs, ensure_ascii=False, indent=1), encoding="utf-8")
    log.info("건물 %d동(취약성 없음 %d), 위험 지대 %d곳 %s", len(b), int(pr.delta.isna().sum()), len(hs),
             pd.Series([h["source"] for h in hs]).value_counts().to_dict())


if __name__ == "__main__":
    main()
