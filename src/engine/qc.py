"""입력 자료 이상치 점검 — 결과가 튀면 알고리즘보다 입력 한 점을 먼저 의심한다 (docs/references.md §12).

강우계·하수관 수위계 값을 주변 관측·물리 범위와 비교해 '확인 필요' 목록만 만든다.
값을 고치거나 빼지 않는다 (자동 보정 금지) — 화면에 띄워 사람이 확인하고, 처리 방침은 사용자가 정한다.

규칙 (settings.yaml risk_model.qc)
  강우  negative        10분 강우 < 0
        rain_max_10min  10분 강우가 이 값 이상 (국내 10분 최다 기록 부근 — 기록적이거나 오류)
        spatial         그 시각 다른 강우계 중앙값이 spatial_others_max 이하인데 혼자 spatial_min 이상 (spatial_ratio배 넘게)
        stuck           0이 아닌 같은 값이 stuck_steps번 넘게 연속
  하수관 range          수위 < 0 또는 > range_hcrit × H_crit
        spike           spike_window_min 안에 spike_m 넘게 올랐다가 다시 원래 근처로 (센서 순간 튐)
"""
from datetime import datetime, timedelta

import numpy as np


def _rain_flags(t: datetime, gauges: dict, q: dict) -> list[dict]:
    since = t - timedelta(minutes=q["window_min"])
    out = []
    by_ts: dict = {}
    for gid, series in (gauges or {}).items():
        rows = sorted((ts, v) for ts, v in series if since < ts <= t)
        run, prev = 0, None
        for ts, v in rows:
            by_ts.setdefault(ts, {})[gid] = v
            if v < 0:
                out.append({"kind": "rain", "id": gid, "ts": ts, "value": v, "reason": "음수 강우"})
            elif v >= q["rain_max_10min"]:
                out.append({"kind": "rain", "id": gid, "ts": ts, "value": v,
                            "reason": f"10분 {q['rain_max_10min']}mm 이상 — 기록적 강우이거나 오류"})
            run = run + 1 if (v > 0 and v == prev) else 0
            if run == q["stuck_steps"]:
                out.append({"kind": "rain", "id": gid, "ts": ts, "value": v,
                            "reason": f"같은 값 {v}mm가 {run + 1}번 연속 — 센서 멈춤 의심"})
            prev = v
    for ts, vals in by_ts.items():
        if len(vals) < 3:
            continue
        for gid, v in vals.items():
            others = [x for k, x in vals.items() if k != gid]
            med = float(np.median(others))
            if v >= q["spatial_min"] and med <= q["spatial_others_max"] and v > q["spatial_ratio"] * max(med, 0.5):
                out.append({"kind": "rain", "id": gid, "ts": ts, "value": v,
                            "reason": f"주변 강우계 {len(others)}곳 중앙값 {med:g}mm인데 혼자 {v:g}mm"})
    return out


def _sewer_flags(t: datetime, sewer_obs: dict, h_crit: dict, q: dict) -> list[dict]:
    since = t - timedelta(minutes=q["window_min"])
    win = timedelta(minutes=q["spike_window_min"])
    out = []
    for sid, series in (sewer_obs or {}).items():
        rows = sorted((r[0], r[1]) for r in series if since < r[0] <= t)
        hc = h_crit.get(sid)
        for ts, lv in rows:
            if lv < 0 or (hc and lv > q["range_hcrit"] * hc):
                out.append({"kind": "sewer", "id": sid, "ts": ts, "value": lv,
                            "reason": f"수위 범위 밖 (0 ~ {q['range_hcrit']:g}×만관 {hc:.2f}m)" if hc else "음수 수위"})
        for i in range(1, len(rows) - 1):
            (t0, a), (t1, b), (t2, c) = rows[i - 1], rows[i], rows[i + 1]
            if t2 - t0 <= win and b - a > q["spike_m"] and abs(c - a) < q["spike_m"] / 3:
                out.append({"kind": "sewer", "id": sid, "ts": t1, "value": b,
                            "reason": f"{(t2 - t0).seconds // 60}분 안에 {b - a:+.2f}m 튀었다가 되돌아옴 — 센서 순간 튐 의심"})
    return out


def check(t: datetime, gauges: dict | None, sewer_obs: dict | None, h_crit: dict, q: dict | None) -> list[dict]:
    """판정 시각 t 직전 window_min 동안의 이상치 목록 (최근 것부터, 최대 max_items)."""
    if not q or not q.get("enabled", True):
        return []
    flags = _rain_flags(t, gauges, q) + _sewer_flags(t, sewer_obs, h_crit, q)
    flags.sort(key=lambda f: f["ts"], reverse=True)
    return [f | {"ts": f["ts"].isoformat(timespec="minutes"), "value": round(float(f["value"]), 3)}
            for f in flags[:q.get("max_items", 20)]]
