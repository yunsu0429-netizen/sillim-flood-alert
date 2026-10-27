"""건축물대장 층별개요 (src/static_data/bld_register.py): PNU → 조회 조건, 응답 해석, 지하 주거 판정."""
from src.static_data import bld_register as br


def _body(rows, total=None):
    return {"response": {"body": {"totalCount": total if total is not None else len(rows), "items": {"item": rows}}}}


def test_lot_params_general_and_mountain():
    assert br.lot_params("1162010200104190001") == {"sigunguCd": "11620", "bjdongCd": "10200", "platGbCd": "0", "bun": "0419", "ji": "0001"}
    assert br.lot_params("1162010200200120000")["platGbCd"] == "1"          # 대지구분 2 = 산


def test_parse_single_item_dict():
    rows = br.parse_floors(_body({"dongNm": "", "flrGbCdNm": "지하", "flrNo": 1, "flrNoNm": "지1층", "mainPurpsCdNm": "공동주택", "etcPurps": "다세대주택", "area": 52.3}))
    assert rows == [{"dong": "", "gb": "지하", "no": 1, "name": "지1층", "use": "공동주택 다세대주택", "area_m2": 52.3}]


def test_basement_residential_flags():
    f = lambda gb, use: {"dong": "", "gb": gb, "no": 1, "name": "", "use": use, "area_m2": 10}
    assert br.basement_residential([f("지하", "다세대주택"), f("지상", "다세대주택")]) == 1
    assert br.basement_residential([f("지하", "주차장"), f("지하", "기계실"), f("지상", "다세대주택")]) == 0
    assert br.basement_residential([f("지상", "다세대주택")]) is None
    assert br.basement_residential(None) is None


def test_summary_unfetched_is_none():
    assert br.summary("1162010200104190001", {}) is None
    s = br.summary("p", {"p": {"fetched": "t", "floors": [{"dong": "", "gb": "지하", "no": 1, "name": "지1층", "use": "창고", "area_m2": 5}]}})
    assert s["basement_residential"] == 0 and s["basement"][0]["use"] == "창고"
