"""서울 25개 구 실시간 자료 (서울 열린데이터광장 강우·하수관 수위, 기상청 초단기예보). 메모리에만 둔다."""
import logging
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta

import httpx
import numpy as np

from src.config import settings
from src.seoul.build import TO4326
from src.sources import kma_api, seoul_api, sewer_api

log = logging.getLogger(__name__)
RAIN_URL = "http://openapi.seoul.go.kr:8088/{key}/json/ListRainfallService/{a}/{b}/"
CYCLE_S = 600


class Live:
    def __init__(self, engine):
        self.E = engine
        self.rain, self.sewer, self.fc = {}, {}, {}
        self.fc_at = None
        self.sewer_seen = False
        self.snap = None
        self.status = {"state": "준비 중", "errors": [], "updated": None}
        self._stop = threading.Event()
        self._busy = threading.Lock()
        S = engine.S
        self.centers = {}
        for g, name in enumerate(S.gu_names):
            m = S.gu_i == g
            lng, lat = TO4326.transform(float(np.median(S.x[m])), float(np.median(S.y[m])))
            self.centers[name] = kma_api.latlon_to_grid(lat, lng)

    def start(self):
        threading.Thread(target=self._loop, daemon=True, name="seoul-live").start()

    def stop(self):
        self._stop.set()

    def _loop(self):
        while not self._stop.is_set():
            t0 = time.time()
            self.cycle()
            self._stop.wait(max(30, CYCLE_S - (time.time() - t0)))

    def cycle(self):
        if not self._busy.acquire(blocking=False):
            return
        try:
            now, errs = datetime.now(), []
            for label, fn in (("강우", self._fetch_rain), ("하수관", self._fetch_sewer), ("예보", self._fetch_forecast)):
                try:
                    miss = fn(now)
                    if miss:
                        errs.append(f"{label}: {miss}")
                except Exception as e:      # noqa: BLE001
                    log.warning("서울 실시간 %s 수집 실패: %s", label, type(e).__name__)   # 예외 문구에는 인증키가 든 주소가 있을 수 있음
                    errs.append(f"{label} 수집 실패 ({type(e).__name__})")
            snap = self.E.live(now, self.rain, self.sewer, self.fc)
            snap["computed_at"] = now
            self.snap = snap
            self.status = {"state": "정상" if not errs else "일부 자료 없음", "errors": errs, "updated": now.isoformat(timespec="minutes"),
                           "gauges": len({k[0] for k in self.rain}), "sewers": int((~np.isnan(snap["util"][0, :self.E.S.n])).sum()),
                           "forecast": len(self.fc)}
        except Exception as e:      # noqa: BLE001
            log.exception("서울 실시간 판정 실패")
            self.status = {"state": "판정 실패", "errors": [f"{type(e).__name__}: {e}" if isinstance(e, ValueError) else type(e).__name__],
                           "updated": self.status.get("updated")}
        finally:
            self._busy.release()

    def _fetch_rain(self, now):
        key = settings.seoul_open_api_key
        if not key:
            raise RuntimeError("SEOUL_OPEN_API_KEY 없음")
        for a in (1, 1001):
            body = seoul_api.get(RAIN_URL.format(key=key, a=a, b=a + 999), timeout=30).json().get("ListRainfallService") or {}
            rows = body.get("row", [])
            for r in rows:
                try:
                    t = datetime.strptime(r["DATA_CLCT_TM"], "%Y-%m-%d %H:%M")
                    t = t.replace(minute=t.minute // 10 * 10) + timedelta(minutes=10)
                    self.rain[(r["RF_NM"], t)] = float(r["RN_10M"])
                except (KeyError, ValueError, TypeError):
                    continue
            if len(rows) < 1000:
                break
        self.rain = {k: v for k, v in self.rain.items() if k[1] > now - timedelta(hours=8)}
        latest = max((k[1] for k in self.rain), default=None)
        if latest is None or latest < now - timedelta(minutes=40):
            return f"최신 자료가 {latest:%H:%M}" if latest else "자료 없음"

    def _fetch_sewer(self, now):
        since = now - (timedelta(minutes=50) if self.sewer_seen else timedelta(hours=2))

        def one(code):
            try:
                return sewer_api.fetch(since, now, f"{code:02d}")
            except Exception as e:      # noqa: BLE001
                log.warning("하수관 구 코드 %02d 실패: %s", code, type(e).__name__)
                return None
        with ThreadPoolExecutor(5) as ex:
            res = list(ex.map(one, range(1, 26)))
        cut = now - timedelta(hours=7)
        for rows in res:
            for r in rows or []:
                p = sewer_api.parse(r)
                if p:
                    self.sewer.setdefault(p[0], {})[datetime.fromisoformat(p[1])] = p[2]
        for k in list(self.sewer):
            self.sewer[k] = {t: v for t, v in self.sewer[k].items() if t > cut}
        self.sewer_seen = True
        bad = sum(r is None for r in res)
        return f"{bad}개 구 응답 없음" if bad else None

    def _fetch_forecast(self, now):
        if not settings.kma_api_key:
            return "KMA_API_KEY 없음"
        base = kma_api.base_time(now)
        if self.fc_at == base and len(self.fc) == len(self.centers):
            return None

        def one(item):
            name, (nx, ny) = item
            try:
                r = httpx.get(kma_api.URL, timeout=20, params={
                    "serviceKey": settings.kma_api_key, "numOfRows": 60, "pageNo": 1, "dataType": "JSON",
                    "base_date": base.strftime("%Y%m%d"), "base_time": base.strftime("%H%M"), "nx": nx, "ny": ny})
                r.raise_for_status()
                out = []
                for it in r.json()["response"]["body"]["items"]["item"]:
                    if it["category"] == "RN1":
                        end = datetime.strptime(it["fcstDate"] + it["fcstTime"], "%Y%m%d%H%M")
                        mm = kma_api.parse_rn1(it["fcstValue"])
                        out += [(end - timedelta(minutes=10 * k), mm / 6) for k in range(6)]
                return name, out
            except Exception as e:      # noqa: BLE001
                log.warning("초단기예보 %s 실패: %s", name, type(e).__name__)
                return name, None
        with ThreadPoolExecutor(5) as ex:
            res = dict(ex.map(one, self.centers.items()))
        self.fc = {k: v for k, v in res.items() if v}
        self.fc_at = base
        bad = len(res) - len(self.fc)
        return f"{bad}개 구 예보 없음" if bad else None
