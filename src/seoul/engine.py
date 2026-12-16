"""서울 전역 판정 (반지하 후보 275,155동 + 위험 지대). 식·계수·등급 규칙은 운영 v0.3 함수를 그대로 부른다.

건물   : SWMM 물깊이 → 4요소 점수 → 건물별 경계(static_prior_v03) → 자치구 침수예보 결합 → 낮음/주의/경고/위험
위험 지대: 주변(300m, 5동 미만이면 500m·1km) 반지하 후보의 절반 이상이 도달한 등급 = '참고 등급'
         지점 하나의 수심을 15cm와 비교하면 2022-08-08 침수 지점 47곳 중 32%만 넘어 쓰지 않는다 (주변 등급 방식 83%, 비침수 41%)
         수심은 주변 후보의 상위 10% 값으로 보여 주며 실제보다 낮게 나오는 참고값

신림동 서버와 다른 점
- 문턱 높이는 실측이 없어 모두 0.10m (보정 때와 같음).
- 강우를 구 하나의 평균이 아니라 건물마다 거리 가중 보간(IDW)으로 넣는다 (보정 때와 같음).
- 시간 이력(등급 유지)은 쓰지 않는다.
"""
import csv
import json
import logging
from datetime import datetime, timedelta
from pathlib import Path

import numpy as np

from src.calibration.simulate import sewer_at
from src.config import DATA, ROOT, load_params
from src.engine import swmm_surface
from src.engine.risk_model import (apply_watch_min, classify, excess_over, gate_levels, official_rule, opening_score,
                                   predict_sewer_arx, rain_score, sewer_score, terrain_score, weighted_score)

log = logging.getLogger(__name__)
OUT = DATA / "seoul_web"
SILL = 0.10
STEP = timedelta(minutes=10)
EVENTS = {
    "20220808": {"name": "2022년 8월 8일 호우", "start": "2022-08-08T12:00", "end": "2022-08-09T06:00",
                 "days": ["20220808", "20220809"], "note": "학습 기간 호우의 재현 (시험 성적 아님)"},
    "20250813": {"name": "2025년 8월 13일 호우", "start": "2025-08-13T06:00", "end": "2025-08-13T23:50",
                 "days": ["20250813"], "note": "시험 기간 호우. 단, 건물 취약성은 2025년까지의 침수 이력을 포함"},
}


class Static:
    def __init__(self):
        with np.load(OUT / "static.npz") as z:
            for k in z.files:
                setattr(self, k, z[k])
        self.n = len(self.x)
        self.spots = json.loads((OUT / "hotspots.json").read_text(encoding="utf-8"))
        m = len(self.spots)
        self.cx = np.r_[self.x, [s["x"] for s in self.spots]]                  # 건물 + 위험 지대를 한 번에 계산
        self.cy = np.r_[self.y, [s["y"] for s in self.spots]]
        self.crel = np.r_[self.rel, [s["rel"] for s in self.spots]].astype(float)
        self.cslope = np.r_[self.slope, [s["slope"] for s in self.spots]].astype(float)
        sd = np.hypot(np.array([s["x"] for s in self.spots])[:, None] - self.sewer_x[None],
                      np.array([s["y"] for s in self.spots])[:, None] - self.sewer_y[None])
        j = sd.argmin(axis=1)
        self.spot_sewer_dist = sd[np.arange(m), j]
        self.csewer = np.r_[self.sewer_idx, np.where(self.spot_sewer_dist <= 1000, j, -1)].astype(int)
        self.gu_names = sorted(set(self.gu.tolist()))
        self.gu_i = np.searchsorted(self.gu_names, self.gu)
        from scipy.spatial import cKDTree
        tree = cKDTree(np.c_[self.x, self.y])
        self.spot_bld, self.spot_r = [], []                                   # 위험 지대 주변 반지하 후보와 그 반경
        for s in self.spots:
            for r in (300, 500, 1000):
                near = np.array(tree.query_ball_point([s["x"], s["y"]], r), dtype=int)
                if len(near) >= 5:
                    break
            self.spot_bld.append(near)
            self.spot_r.append(r)


class Engine:
    def __init__(self):
        self.S = Static()
        self.rm = load_params()["risk_model"]
        coef = json.loads((ROOT / self.rm["sewer"]["arx_coef"]).read_text(encoding="utf-8"))
        self.pooled, self.arx = coef.pop("_pooled"), coef
        self.lowland = np.nan_to_num(np.clip(-self.S.crel / self.rm["surface"]["lowland_full_m"], 0, 1))
        self.h_crit_c = np.where(self.S.csewer >= 0, self.S.h_crit[np.maximum(self.S.csewer, 0)], np.nan)

    # ---- 강우 보간
    def _weights(self, have):
        """[지점, 관측소] 거리 가중치 (p=2, 50m 하한) — float32로 나눠 계산해 메모리를 줄인다."""
        S = self.S
        dx = S.cx.astype(np.float32)[:, None] - S.stn_x[have].astype(np.float32)[None]
        dy = S.cy.astype(np.float32)[:, None] - S.stn_y[have].astype(np.float32)[None]
        return 1 / np.maximum(dx * dx + dy * dy, np.float32(2500))

    @staticmethod
    def _idw(W, v):
        ok = ~np.isnan(v)
        den = W @ ok.astype(np.float32)
        return np.where(den > 0, (W @ np.nan_to_num(v).astype(np.float32)) / np.maximum(den, 1e-20), np.nan)

    # ---- 자치구 침수예보 발령 [구, 시각]. 강우량계가 없거나 자료가 끊긴 구는 NaN(구 조건 미적용)
    def gate(self, R):
        S, dg = self.S, self.rm["district_gate"]
        T, look = R.shape[1], int(dg["lookback_min"]) // 10
        out = np.full((len(S.gu_names), T), np.nan)
        for g, name in enumerate(S.gu_names):
            rows = np.flatnonzero(S.stn_gu == name)
            a = R[rows]
            if not len(rows) or np.isnan(a).all():
                continue
            hit = official_rule(a, dg["rule"]).any(axis=0)
            c = np.cumsum(np.r_[0, hit])
            for t in range(T):
                recent = a[:, max(0, t - 5): t + 1]
                if not np.isnan(recent).all():
                    out[g, t] = c[t + 1] - c[max(0, t + 1 - look)] > 0
        return out

    # ---- 전체 계산
    def run(self, times, R, U, rise, keep):
        """times [T], R [관측소,T] 10분 강우(NaN=결측), U·rise [수위계,T] 이용률·상승속도.
        keep = 결과를 남길 시각 번호. 반환: 등급 [len(keep), n] 등."""
        S, rm = self.S, self.rm
        n, N, T = S.n, len(S.cx), len(times)
        have = ~np.isnan(R).all(axis=1)
        if not have.any():
            raise ValueError("강우 자료가 없습니다")
        W = self._weights(have)
        Rh = R[have]
        p = swmm_surface.params(rm["surface"], S.cslope, self.lowland)
        st = swmm_surface.SurfaceState(N)
        sub = max(1, int(round(600 / p["sub_s"])))
        ring = np.full((6, N), np.nan, dtype=np.float32)
        gate = self.gate(R)
        ter = terrain_score(S.rel, rm["scores"]["terrain"])
        ks = {k: i for i, k in enumerate(keep)}
        K = len(keep)
        out = {"level": np.zeros((K, n), np.int8), "depth": np.zeros((K, N), np.float16), "rain60": np.zeros((K, N), np.float16),
               "score": np.zeros((K, n), np.float16), "util": np.full((K, N), np.nan, np.float16)}
        si = S.csewer
        for k in range(T):
            p10 = self._idw(W, Rh[:, k]).astype(np.float32)
            ring[k % 6] = p10
            u = np.where(si >= 0, U[np.maximum(si, 0), k], np.nan)
            for _ in range(sub):
                dep = swmm_surface.step(st, p, np.nan_to_num(p10).astype(float) / 1000 / 600, u, self.h_crit_c, 600 / sub)
            if k not in ks:
                continue
            i = ks[k]
            valid = ~np.isnan(ring)
            r60 = np.where(valid.sum(axis=0) >= 4, np.nansum(ring, axis=0), np.nan)       # 60분 중 40분 이상 자료
            ex = excess_over(dep[:n], SILL)
            comps = {"opening": opening_score(ex), "sewer": sewer_score(u[:n], rm["scores"]["sewer"]),
                     "rain": rain_score(r60[:n], rm["scores"]["rain60"]), "terrain": ter}
            score = weighted_score(comps, rm["weights"])
            score = np.where(np.isnan(r60[:n]) & np.isnan(u[:n]), np.nan, score)
            r30 = np.where(si[:n] >= 0, rise[np.maximum(si[:n], 0), k], np.nan)
            plain = classify(score, ex, rm["levels"], rm["override"], r30, r60[:n], offset=S.delta)
            gated = classify(score, ex, rm["levels"], rm["override"], r30, r60[:n],
                             offset=S.delta + rm["district_gate"]["theta_shift"])
            g = gate[S.gu_i, k]
            lv = np.where(np.isnan(g), plain, gate_levels(gated, plain, np.nan_to_num(g) > 0))
            out["level"][i] = apply_watch_min(lv, r60[:n], u[:n], ex, rm["watch_min"])
            out["depth"][i], out["rain60"][i], out["score"][i], out["util"][i] = dep, r60, score, u
        out["gate"] = gate[:, keep]
        out["times"] = [times[k] for k in keep]
        out["spot_level"] = np.full((K, len(S.spots)), -1, np.int8)
        for j, near in enumerate(S.spot_bld):
            if len(near) >= 5:
                lv = out["level"][:, near]
                out["spot_level"][:, j] = np.where((lv < 0).mean(axis=1) > 0.5, -1, sum((lv >= v).mean(axis=1) >= 0.5 for v in (1, 2, 3)))
                out["depth"][:, n + j] = np.percentile(out["depth"][:, near].astype(float), 90, axis=1)
            else:
                out["depth"][:, n + j] = np.nan
        return out

    # ---- 과거 호우
    def replay(self, eid: str) -> dict:
        path = OUT / f"ev_{eid}.npz"
        e = EVENTS[eid]
        src = [OUT / "static.npz", OUT / "hotspots.json", ROOT / "config" / "settings.yaml", __file__]
        if path.exists() and path.stat().st_mtime > max(Path(s).stat().st_mtime for s in src):
            with np.load(path) as z:
                out = {k: z[k] for k in z.files}
            out["times"] = [datetime.fromisoformat(str(t)) for t in out["times"]]
            return out
        t0, t1 = datetime.fromisoformat(e["start"]), datetime.fromisoformat(e["end"])
        warm = max(t0 - timedelta(hours=6), datetime.strptime(e["days"][0], "%Y%m%d") + STEP)
        times = [warm + STEP * i for i in range(int((t1 - warm) / STEP) + 1)]
        R = self._hist_rain(e["days"], times)
        U, rise = self._hist_sewer(e["days"], times)
        keep = [i for i, t in enumerate(times) if t >= t0]
        out = self.run(times, R, U, rise, keep)
        np.savez_compressed(path, **{k: v for k, v in out.items() if k != "times"},
                            times=np.array([t.isoformat(timespec="minutes") for t in out["times"]]))
        return out

    def _hist_rain(self, days, times):
        S = self.S
        si = {int(s): i for i, s in enumerate(S.stn)}
        ti = {t: i for i, t in enumerate(times)}
        R = np.full((len(S.stn), len(times)), np.nan)
        for d in days:
            for folder in ("10min_seoul", "10min_seoul_gauge"):
                f = DATA / "raw" / "rainfall" / folder / f"{d}.csv"
                if not f.exists():
                    log.warning("강우 파일 없음: %s/%s", folder, f.name)
                    continue
                with open(f, encoding="utf-8") as fh:
                    for r in csv.DictReader(fh):
                        t = ti.get(datetime.fromisoformat(r["ts"]))
                        s = si.get(int(r["stn"]))
                        if t is not None and s is not None and r["rn10"] and float(r["rn10"]) >= 0:
                            R[s, t] = float(r["rn10"])
        return R

    def _hist_sewer(self, days, times):
        obs: dict[str, list] = {}
        for d in days:
            f = DATA / "raw" / "sewer_seoul" / f"{d}.csv"
            if f.exists():
                with open(f, encoding="utf-8") as fh:
                    for r in csv.DictReader(fh):
                        obs.setdefault(r["station"], []).append((datetime.fromisoformat(r["ts"]), float(r["level_m"])))
        return self.sewer_arrays(obs, times)

    def sewer_arrays(self, obs, times):
        S = self.S
        U = np.full((len(S.sewer_ids), len(times)), np.nan)
        rise = np.full_like(U, np.nan)
        for j, sid in enumerate(S.sewer_ids):
            if str(sid) in obs:
                h, r = sewer_at(obs[str(sid)], times)
                U[j], rise[j] = h / S.h_crit[j], r
        return U, rise

    # ---- 실시간: 최근 6시간 + 60분 예보
    def live(self, now: datetime, rain: dict, sewer_obs: dict, forecast: dict) -> dict:
        """rain {(강우계 이름, 구간 끝 시각): mm}, sewer_obs {수위계: {t: 수위}}, forecast {구: [(t, mm)]}.
        과거에 자료가 없는 구간은 마른 것으로 두지 않고 결측으로 남긴다 (SWMM 적분에서만 0)."""
        S = self.S
        t = now.replace(minute=now.minute // 10 * 10, second=0, microsecond=0)
        times = [t + STEP * k for k in range(-35, 7)]
        ti = {x: i for i, x in enumerate(times)}
        names = {str(nm): i for i, nm in enumerate(S.stn_name) if nm}
        R = np.full((len(S.stn), len(times)), np.nan)
        for (nm, ts), mm in rain.items():
            if nm in names and ts in ti and ts <= t:
                R[names[nm], ti[ts]] = mm
        if not (~np.isnan(R[:, 30:36])).any():
            raise ValueError("최근 1시간 강우 자료가 없습니다")
        fc = np.zeros((len(S.gu_names), 6))
        for g, name in enumerate(S.gu_names):
            f = dict(forecast.get(name, []))
            fc[g] = [f.get(x, np.nan) for x in times[36:]]
        for i in range(len(S.stn)):
            if S.stn_gu[i] and not np.isnan(R[i, 30:36]).all():
                R[i, 36:] = fc[S.gu_names.index(str(S.stn_gu[i]))]
        U, rise = self.sewer_arrays({k: [(a, b) for a, b in sorted(v.items()) if a <= now] for k, v in sewer_obs.items()}, times[:36])
        U = np.c_[U, np.full((len(U), 6), np.nan)]
        rise = np.c_[rise, np.repeat(rise[:, -1:], 6, axis=1)]
        # 하수관 60분: 11주차와 같은 ARX (예보 강우가 없으면 예측하지 않음)
        have = ~np.isnan(R[:, 36:]).any(axis=1)
        if have.any():
            d2 = (S.sewer_x[:, None] - S.stn_x[have][None]) ** 2 + (S.sewer_y[:, None] - S.stn_y[have][None]) ** 2
            w = 1 / np.maximum(d2, 2500)
            rs = (w @ np.nan_to_num(R[have])) / w.sum(axis=1, keepdims=True)
            for j, sid in enumerate(S.sewer_ids):
                if np.isnan(U[j, 35]) or np.isnan(U[j, 34]):
                    continue
                hc = S.h_crit[j]
                U[j, 36:] = np.array(predict_sewer_arx(self.arx.get(str(sid), self.pooled), U[j, 35] * hc, U[j, 34] * hc, rs[j, 30:36],
                                                       rs[j, 36:], 6, hc, self.rm["sewer"]["pred_cap_ratio"])) / hc
        return self.run(times, R, U, rise, list(range(35, 42)))
