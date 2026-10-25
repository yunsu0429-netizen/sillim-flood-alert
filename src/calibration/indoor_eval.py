"""실내 누적 모델 시험 (docs/references.md §12): '경고' 강제 조건을 바꾸면 성능이 어떻게 달라지나.

  현재(v0.3)  바깥 수심이 문턱을 넘는 순간(t_excess) → 경고 이상
  실내 X     입구로 들어온 물을 쌓은 실내 수심이 X 이상이 된 시각(t_indoor_X) → 경고 이상
나머지(점수 경계 θ_i+15, 자치구 침수예보 AND, 시험 2023~2025, 표본 가중)는 v0.3과 똑같이 두고 이 조건만 바꾼다.
실내 수심 계산은 엔진과 같은 함수(src/engine/indoor.py)와 같은 가정 공간망(settings.yaml risk_model.indoor.default).
개구부 문턱은 평가 표본 전부 0.10m(실측 없음, fit_seoul.SILL), 반지하 면적은 건축면적 × area_ratio.

실행: set FLOOD_RAIN_NET=aws+seoul& set FLOOD_EXTRA_FEATS=1& .venv\\Scripts\\python -m src.calibration.indoor_eval
"""
import json
import logging

import numpy as np
import pandas as pd

from src.calibration import fit_seoul as fs
from src.calibration import improve as im
from src.calibration import official_compare as oc
from src.config import load_params
from src.engine import indoor, swmm_surface
from src.engine.risk_model import excess_over

log = logging.getLogger(__name__)
OUT = im.OUT
DEPTHS = [0.01, 0.05, 0.10, 0.30]


def times_for(D, p, rm, ic, area_all) -> pd.DataFrame:
    sf = rm["surface"]
    lowland = np.nan_to_num(np.clip(-p.rel / sf["lowland_full_m"], 0, 1))
    depth = swmm_surface.simulate(sf, p.P10, p.dt_min, p.util, p.hc, p.slope, lowland)
    n, T = depth.shape
    util = np.broadcast_to(np.asarray(p.util, dtype=float), (n, T)) if np.ndim(p.util) else np.full((n, T), np.nan)
    area = area_all[p.rows]
    net = indoor.build(indoor.default_nodes(ic, p.sill, np.zeros(n), ic["default"]["width_m"],
                                            np.nan_to_num(area, nan=ic["default"]["area_min_m2"])), n)
    res = indoor.simulate(net, depth, util, p.hc, np.asarray(p.dt_min, dtype=float) * 60, ic)
    ind = res["depth"][net.occupied]
    tmin = np.array([(pd.Timestamp(t) - im.EPOCH).total_seconds() / 60 for t in p.times])

    def first(mask):
        return np.where(mask.any(axis=1), tmin[mask.argmax(axis=1)], np.nan)
    out = {"bid": p.bids, "event": p.ev.eid, "t_excess_chk": first(excess_over(depth, p.sill[:, None]) > 0),
           "max_indoor": ind.max(axis=1), "vol_surface": res["vol_surface"][:, -1]}
    for x in DEPTHS:
        out[f"t_indoor_{x:g}"] = first(ind >= x)
    return pd.DataFrame(out)


def operating(dt, tht, gate="t_g23", shift=15):
    """v0.3 운영점: 건물 경계 θ_i + 15 AND 자치구 침수예보 (official_compare.curve와 같은 규칙)."""
    t = oc.warn_at(dt, tht + shift)
    g = dt[gate]
    return pd.Series(np.where(t.notna() & g.notna(), np.fmax(t, g), np.nan), index=dt.index)


def main():
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(message)s")
    assert fs.RAIN_NET == "aws+seoul" and im.EXTRA, "FLOOD_RAIN_NET=aws+seoul, FLOOD_EXTRA_FEATS=1 필요 (v0.3과 같은 입력)"
    rep = json.loads((OUT / "official_compare.json").read_text(encoding="utf-8"))
    rm = im.seoul_model()
    rm["weights"] = rep["dense"]["weights"]
    ic = load_params()["risk_model"]["indoor"]
    D = fs.Data()
    from src.calibration import seoul_data as sd
    a = pd.read_parquet(sd.OUT / "buildings.parquet", columns=["bid", "bldg_area_m2"]).sort_values("bid")
    assert (a.bid.to_numpy() == D.b.bid.to_numpy()).all()
    area_all = a.bldg_area_m2.to_numpy(dtype=float)
    test = D.events[D.events.event.str[:4].astype(int) >= fs.SPLIT_YEAR]
    parts = []
    for _, e in test.iterrows():
        try:
            p = fs.Prepared(D, e)
        except ValueError as err:
            log.warning("%s 건너뜀: %s", e.event, err)
            continue
        parts.append(times_for(D, p, rm, ic, area_all))
        log.info("%s 실내 계산 %d동", e.event, len(p.rows))
    ti = pd.concat(parts, ignore_index=True)
    d = oc.attach_gauge_rules(pd.read_parquet(OUT / "table_dense.parquet"), pd.read_parquet(OUT / "table_gauge_rules.parquet"))
    th, z = oc.per_building_theta(d, rep["dense"]["D"]["combine_coef"])
    te = ~d.train.to_numpy()
    dt, tht = d[te].reset_index(drop=True), th[te]
    dt = dt.merge(ti, on=["bid", "event"], how="left", validate="one_to_one")
    same = np.isclose(dt.t_excess.fillna(-1), dt.t_excess_chk.fillna(-1)).mean()
    log.info("검산: 다시 계산한 t_excess가 v0.3 표와 같은 비율 %.4f (1이어야 같은 입력)", same)
    res = {"check_t_excess_same_share": round(float(same), 4), "z_star": round(z, 2),
           "n_test": {"rows": len(dt), "flooded": int(dt.flood.sum())},
           "assumptions": {k: ic["default"][k] for k in ("area_ratio", "floor_m", "height_m", "width_m")} | {"sill_m": fs.SILL},
           "v03_excess": oc.metrics(dt, operating(dt, tht))}
    for x in DEPTHS:
        dv = dt.assign(t_excess=dt[f"t_indoor_{x:g}"])
        res[f"indoor_{x:g}m"] = oc.metrics(dv, operating(dv, tht))
    fl = dt[dt.flood == 1]
    res["flooded_max_indoor_m"] = {q: round(float(fl.max_indoor.quantile(q)), 3) for q in (0.25, 0.5, 0.75)}
    res["dry_max_indoor_m_weighted_share_over_0.1"] = round(float(np.average(dt[dt.flood == 0].max_indoor >= 0.1,
                                                                            weights=dt[dt.flood == 0].weight)), 4)
    (OUT / "indoor_eval.json").write_text(json.dumps(res, ensure_ascii=False, indent=2), encoding="utf-8")
    log.info("결과 %s", json.dumps(res, ensure_ascii=False, indent=1))


if __name__ == "__main__":
    main()
