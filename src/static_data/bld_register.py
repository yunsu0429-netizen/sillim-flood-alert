r"""건축물대장 층별개요 (국토교통부 건축HUB, 공공데이터포털 '건축HUB 건축물대장정보 서비스' getBrFlrOulnInfo).

GIS건물통합정보의 지하층수만으로는 지하층이 사는 곳인지(주거) 주차장·창고인지 모른다.
반지하 후보(주거 & 지하층 ≥ 1)의 지번마다 층별개요를 받아 지하층의 용도·면적을 확인한다.

- 받은 결과는 data/processed/bld_register.json 에 지번(PNU)별로 쌓는다 → 중단해도 이어받음, 하루 호출 한도(개발 1만 건) 대비 --limit.
- 지하 주거 여부: 지하층 용도(주용도·기타용도)에 주거 낱말(주택·다세대·다가구·연립·아파트·원룸·기숙사·오피스텔)이 있으면 주거.
  지하층이 있는데 모두 비주거면 0, 지하층 기록이 없거나 아직 안 받았으면 None(미확인 → 기존 판단 유지).
- build_static은 결과를 reg_basement_res로 기록만 한다 (대장상 지하실·창고여도 실제로 사는 반지하가 많아 후보에서 빼지 않음).
  판정 서버는 건물 상세에 지하층 용도와 '실제 거주 확인 필요'를 보여 준다.
- 인증키: .env DATA_GO_KR_KEY (없으면 KMA_API_KEY — 같은 공공데이터포털 키). 포털에서 이 서비스 '활용신청'이 승인돼야 한다.

실행: .venv\Scripts\python -m src.static_data.bld_register [--limit 3000]
"""
import argparse
import json
import logging
import time
from datetime import datetime

import geopandas as gpd
import httpx

from src.config import PROCESSED, settings

log = logging.getLogger(__name__)
URL = "https://apis.data.go.kr/1613000/BldRgstHubService/getBrFlrOulnInfo"
CACHE = PROCESSED / "bld_register.json"
RES_WORDS = ("주택", "다세대", "다가구", "연립", "아파트", "원룸", "기숙사", "오피스텔", "주거")


def _key() -> str:
    return settings.data_go_kr_key or settings.kma_api_key


def lot_params(pnu: str) -> dict:
    """PNU 19자리(법정동 10 + 대지구분 1 + 본번 4 + 부번 4) → 층별개요 조회 조건. 대지구분 1=일반(0), 2=산(1)."""
    return {"sigunguCd": pnu[:5], "bjdongCd": pnu[5:10], "platGbCd": "1" if pnu[10] == "2" else "0",
            "bun": pnu[11:15], "ji": pnu[15:19]}


def parse_floors(body: dict) -> list[dict]:
    """응답 JSON → [{dong, gb(지상/지하), no, use, area_m2}] (층 이름·용도만, 개인정보 없음)."""
    items = (((body.get("response") or {}).get("body") or {}).get("items") or {})
    rows = items.get("item") if isinstance(items, dict) else None
    if isinstance(rows, dict):
        rows = [rows]
    out = []
    for r in rows or []:
        use = " ".join(x for x in [r.get("mainPurpsCdNm"), r.get("etcPurps")] if x)
        out.append({"dong": (r.get("dongNm") or "").strip(), "gb": r.get("flrGbCdNm") or "", "no": r.get("flrNo"),
                    "name": r.get("flrNoNm") or "", "use": use.strip(), "area_m2": r.get("area")})
    return out


def basement_residential(floors: list[dict] | None) -> int | None:
    """지하층 중 주거 용도가 있으면 1, 지하층이 있는데 모두 비주거면 0, 지하층 기록이 없으면 None."""
    if not floors:
        return None
    below = [f for f in floors if f["gb"] == "지하"]
    if not below:
        return None
    return int(any(any(w in f["use"] for w in RES_WORDS) for f in below))


def load_cache() -> dict:
    return json.loads(CACHE.read_text(encoding="utf-8")) if CACHE.exists() else {}


def fetch_lot(client: httpx.Client, pnu: str) -> list[dict]:
    floors, page = [], 1
    while True:
        r = client.get(URL, params={"serviceKey": _key(), "numOfRows": 100, "pageNo": page, "_type": "json", **lot_params(pnu)})
        if r.status_code != 200:
            raise RuntimeError(f"건축HUB 응답 {r.status_code}: {r.text[:200].replace(_key(), '***')}")
        body = r.json()
        got = parse_floors(body)
        floors += got
        total = int(((body.get("response") or {}).get("body") or {}).get("totalCount") or 0)
        if len(floors) >= total or not got:
            return floors
        page += 1


def run(limit: int | None = None, pause_s: float = 0.05) -> dict:
    if not _key():
        raise RuntimeError("공공데이터포털 인증키가 없습니다 (.env DATA_GO_KR_KEY 또는 KMA_API_KEY)")
    b = gpd.read_parquet(PROCESSED / "buildings_static.parquet")
    # 반지하 후보(주거 & 지하층 ≥ 1) 지번만 (하루 호출 한도 안에서 필요한 것부터)
    pnus = sorted({p for p in b.loc[b["is_banjiha"], "pnu"].dropna().astype(str) if len(p) == 19})
    cache = load_cache()
    todo = [p for p in pnus if p not in cache][:limit]
    log.info("반지하 후보 지번 %d곳 중 받은 것 %d곳, 이번에 %d곳", len(pnus), len(pnus) - len([p for p in pnus if p not in cache]), len(todo))
    with httpx.Client(timeout=30) as client:
        for k, pnu in enumerate(todo, 1):
            try:
                cache[pnu] = {"fetched": datetime.now().isoformat(timespec="seconds"), "floors": fetch_lot(client, pnu)}
            except Exception as e:
                log.error("중단 (%s): %s — 받은 것까지 저장", pnu, e)
                break
            if k % 200 == 0:
                CACHE.write_text(json.dumps(cache, ensure_ascii=False), encoding="utf-8")
                log.info("%d/%d", k, len(todo))
            time.sleep(pause_s)
    CACHE.write_text(json.dumps(cache, ensure_ascii=False), encoding="utf-8")
    flags = [basement_residential(v["floors"]) for v in cache.values()]
    log.info("저장 %d곳: 지하 주거 %d · 지하 비주거 %d · 지하 기록 없음 %d", len(cache), flags.count(1), flags.count(0), flags.count(None))
    return cache


def summary(pnu: str | None, cache: dict | None = None) -> dict | None:
    """건물 상세용: 지하층 목록과 지하 주거 여부. 아직 안 받았으면 None."""
    c = cache if cache is not None else load_cache()
    v = c.get(str(pnu)) if pnu else None
    if v is None:
        return None
    below = [f for f in v["floors"] if f["gb"] == "지하"]
    return {"basement_residential": basement_residential(v["floors"]), "fetched": v["fetched"],
            "basement": [{"dong": f["dong"], "name": f["name"], "use": f["use"], "area_m2": f["area_m2"]} for f in below]}


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")
    ap = argparse.ArgumentParser()
    ap.add_argument("--limit", type=int, default=None, help="이번에 받을 지번 수 (하루 호출 한도 대비)")
    run(ap.parse_args().limit)
