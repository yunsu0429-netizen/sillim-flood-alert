"""클릭한 곳의 침수 위험 설명 (Claude). 숫자·등급은 엔진이 정하고 LLM은 문장만 쓴다.

1) LLM에는 값과 함께 '자리표시자 이름'을 주고, 문장에는 {depth_now} 같은 자리표시자만 쓰게 한다.
2) 코드가 값을 채우기 전에 검사한다: 자리표시자 밖 숫자 금지, 없는 자리표시자 금지, 단정 표현 금지, 등급·수심 문맥 오용 방지.
3) 하나라도 어긋나거나 API가 실패하면 기본 문장(템플릿)으로 대체하고 화면에 그렇게 표시한다.
주의 문구(limit)는 코드가 정한 문장을 그대로 쓰고, 행동 요령은 LLM이 쓰지 않고 ACTIONS의 문구 번호만 고른다.

보내는 값: 자치구, 대상 종류, 수치, 침수 기록 수. 지번·상세 주소·이용자 정보는 보내지 않는다.
"""
import hashlib
import json
import logging
import os
import re
import threading
from collections import OrderedDict

from src.config import load_params
try:
    from src.revit.ai_judge import _env_key
except ImportError:                          # Revit 모듈이 없는 배포본
    def _env_key():
        return None

log = logging.getLogger(__name__)
ACTIONS = {
    "basement_now": "지금 지상층이나 높은 곳으로 이동하세요.",
    "basement_ready": "이동할 준비를 하고 창문·출입구 쪽 물을 확인하세요.",
    "basement_no_door": "문 앞에 물이 차면 억지로 열지 말고 119에 신고하세요.",
    "barrier": "물막이판이 있으면 미리 설치하세요.",
    "road_detour": "이 구간을 피해 우회하세요.",
    "road_no_entry": "물이 고인 도로와 지하차도에 들어가지 마세요.",
    "subway_exit": "물이 고인 출입구는 피하고 역 안내를 따르세요.",
    "watch": "비 예보와 재난 문자를 계속 확인하세요.",
    "none": "지금은 특별한 조치가 필요하지 않지만 비가 오면 다시 확인하세요.",
}
BANNED = ("안전합니다", "안전해요", "걱정하지 않아도", "침수되지 않습니다", "침수되지 않을", "반드시 침수", "확실히", "틀림없이", "100%", "위험 신호", "직접 살피", "직접 확인", "들어가서", "걱정 없", "바탕으로", "때문에", "기준으로", "근거로", "따라서")
FIXED = ((r"1\s*시간", {"rain60"}), (r"60\s*분", {"depth_60", "depth_max60", "grade_60"}), (r"500\s*m", {"records", "record_years"}),
         (r"(?:300|500|1000)\s*m", {"near_high", "near_total"}))
GRADES = ("낮음", "주의", "경고", "위험", "판정 불가")
SYSTEM = """당신은 서울 침수 위험 정보를 주민에게 쉬운 한국어로 설명하는 도우미입니다.
입력 JSON의 values는 판정 엔진이 이미 확정한 값입니다. 판정을 바꾸거나 새로 추정하지 마세요.

문장 규칙
- 숫자, 시각, 등급을 직접 쓰지 마세요. 반드시 values의 이름을 중괄호로 쓴 자리표시자만 쓰세요. 예: {depth_now}, {grade}. 단위까지 자리표시자가 채우므로 단위를 덧붙이지 마세요.
- 숫자로 써도 되는 표현은 labels에 있는 기간·반경(최근 1시간, 60분 뒤, 60분 안, 반경 500m 등)뿐이며, 그 값의 자리표시자와 같은 문장에서만 씁니다. 대상 이름은 {place}로 씁니다.
- 자리표시자는 labels의 뜻과 같은 문맥에서만 쓰세요. 지금 값을 예상 값처럼 쓰지 마세요.
- mode가 replay면 과거 호우를 다시 계산한 것이므로 '당시'로 쓰고, live면 '지금'으로 쓰세요.
- 안전을 보장하거나 침수를 단정하지 마세요. 자료가 부족하면 부족하다고 쓰세요.
- summary는 한 문장, reasons는 2~3개(각 한 문장). 짧고 쉬운 말로 씁니다.
- reasons에는 values에 있는 근거만 씁니다. 지명 소개나 일반 상식을 덧붙이지 마세요.
- 등급이 어떤 값 때문에 나왔다고 원인을 쓰지 마세요(바탕으로, 때문에, 기준으로, 따라서 금지). 값을 나란히 설명만 합니다.
- 행동을 권하거나 안심시키는 말은 쓰지 마세요. 사실만 설명합니다.
- action_ids는 allowed_actions 안에서 1~3개 고릅니다. 등급이 높을수록 즉시 행동을 고릅니다."""
SCHEMA = {
    "type": "object", "additionalProperties": False, "required": ["summary", "reasons", "action_ids"],
    "properties": {"summary": {"type": "string"}, "reasons": {"type": "array", "items": {"type": "string"}},
                   "action_ids": {"type": "array", "items": {"type": "string", "enum": list(ACTIONS)}}}}
_cache: OrderedDict[str, dict] = OrderedDict()
_lock = threading.Lock()
_slots = threading.Semaphore(3)


def enabled() -> bool:
    return bool(os.environ.get("ANTHROPIC_API_KEY") or _env_key())


def check(text: str, values: dict) -> str | None:
    """문장 하나의 규칙 위반 이유 (없으면 None)."""
    for k in re.findall(r"\{([^{}]*)\}", text):
        if k not in values:
            return f"없는 값 {{{k}}}"
    keys = set(re.findall(r"\{([^{}]*)\}", text))
    bare = re.sub(r"\{[^{}]*\}", "", text)
    for phrase, need in FIXED:                      # 고정 표현은 그 뜻의 값이 같은 문장에 있을 때만
        if need & keys:
            bare = re.sub(phrase, "", bare)
    m = re.search(r"\d", bare)
    if m:
        return f"직접 쓴 숫자: …{bare[max(0, m.start() - 6): m.end() + 6]}…"
    if re.search(r"[일이삼사오육칠팔구십백]+\s*(?:센티|미터|밀리|퍼센트|시간|분 )", bare):
        return "글자로 쓴 수량"
    for g in GRADES[1:4]:
        if re.search(rf"['‘\"]{g}['’\"]|{g}\s*(?:등급|단계|수준)", bare):
            return f"직접 쓴 등급 '{g}'"
    for w in BANNED:
        if w in bare:
            return f"단정 표현 '{w}'"
    if re.search(r"[{}<>]", bare):
        return "허용하지 않은 기호"
    return None


def _josa(word: str, j: str | None) -> str:
    """값 뒤 조사를 받침에 맞춘다 ('주의으로' → '주의로')."""
    if not j or not "가" <= word[-1] <= "힣":
        return word + (j or "").replace("은(는)", "은")
    f = (ord(word[-1]) - 0xAC00) % 28
    for a, b in (("은", "는"), ("이", "가"), ("을", "를"), ("으로", "로")):
        if j in (a, b) or (a == "은" and j == "은(는)"):
            return word + (a if f and not (a == "으로" and f == 8) else b)
    return word + j


def fill(text: str, values: dict) -> str:
    s = re.sub(r"\{([^{}]*)\}(은\(는\)|는|은|이|가|을|를|으로|로)?(?![가-힣])", lambda m: _josa(str(values[m.group(1)]), m.group(2)), text)
    s = re.sub(r"\{([^{}]*)\}", lambda m: str(values[m.group(1)]), s)
    return re.sub(r"(cm|mm|%|동|곳|회)\s*(?:\1)", r"\1", s)


def fallback(f: dict) -> dict:
    """LLM 없이 만드는 기본 설명."""
    v, when = f["values"], "당시" if f["mode"] == "replay" else "지금"
    reasons = [f"{f['labels'][k]}: {v[k]}" for k in ("rain60", "sewer", "gate", "records") if k in v][:3]
    head = f"{when} 판정은 '{v['grade']}'입니다."
    if f.get("show_depth", True):
        head = f"{when} 판정은 '{v['grade']}'이고, 계산한 물 깊이는 {v['depth_now']}입니다."
    return {"summary": head, "reasons": reasons,
            "actions": [ACTIONS[a] for a in f["default_actions"]], "caution": f["limit"]}


def validate(ai: dict, f: dict) -> str | None:
    texts = [ai["summary"], *ai["reasons"]]
    if not 1 <= len(ai["reasons"]) <= 4 or any(not t.strip() or len(t) > 220 for t in texts):
        return "문장 수 또는 길이"
    if not ai["action_ids"] or set(ai["action_ids"]) - set(f["allowed_actions"]):
        return "허용하지 않은 행동 요령"
    need = set(f.get("must_actions", []))
    if need - set(ai["action_ids"]):
        return "꼭 필요한 행동 요령이 빠짐"
    for t in texts:
        bad = check(t, f["values"])
        if bad:
            return bad
    if "{grade}" not in ai["summary"] and "{depth_now}" not in ai["summary"] and "{depth_60}" not in ai["summary"]:
        return "요약에 판정 값이 없음"
    return None


def _ask(f: dict) -> tuple[dict, str]:
    import anthropic
    cfg = (load_params().get("seoul_llm") or {})
    client = anthropic.Anthropic(api_key=os.environ.get("ANTHROPIC_API_KEY") or _env_key(), timeout=40.0, max_retries=1)
    payload = {k: f[k] for k in ("mode", "target", "values", "labels", "allowed_actions", "limit")}
    payload["must_actions"] = f.get("must_actions", [])
    r = client.beta.messages.create(
        model=cfg.get("model", "claude-sonnet-5-5"), max_tokens=4000, system=SYSTEM,
        messages=[{"role": "user", "content": json.dumps(payload, ensure_ascii=False, sort_keys=True)}],
        output_config={"effort": cfg.get("effort", "low"), "format": {"type": "json_schema", "schema": SCHEMA}},
        betas=["server-side-fallback-2026-07-01"], fallbacks="default")
    if r.stop_reason != "end_turn":
        raise RuntimeError(f"응답이 끝나지 않음 ({r.stop_reason})")
    return json.loads(next(b.text for b in r.content if b.type == "text")), r.model


def explain(f: dict, ask=None) -> dict:
    """설명 + 검사 결과. source: ai(검사 통과) | template(기본 문장, reason에 이유)."""
    key = hashlib.sha256(json.dumps(f, ensure_ascii=False, sort_keys=True).encode()).hexdigest()
    with _lock:
        if key in _cache:
            _cache.move_to_end(key)
            return _cache[key] | {"cached": True}
    if ask is None and not enabled():
        return fallback(f) | {"source": "template", "reason": "ANTHROPIC_API_KEY가 없습니다", "cached": False}
    if not _slots.acquire(timeout=20):
        return fallback(f) | {"source": "template", "reason": "요청이 많아 기본 문장을 표시합니다", "cached": False}
    try:
        ai, model = (ask or _ask)(f)
        bad = validate(ai, f)
        if bad:
            log.warning("LLM 문장 차단: %s", bad)
            return fallback(f) | {"source": "template", "reason": f"AI 문장 검사에서 차단됨 ({bad})", "cached": False}
        v = f["values"]
        out = {"summary": fill(ai["summary"], v), "reasons": [fill(t, v) for t in ai["reasons"]],
               "actions": [ACTIONS[a] for a in dict.fromkeys(ai["action_ids"])], "caution": f["limit"],
               "source": "ai", "model": model, "reason": "", "cached": False}
        with _lock:
            _cache[key] = out
            while len(_cache) > 500:
                _cache.popitem(last=False)
        return out
    except Exception as e:      # noqa: BLE001  — 설명이 실패해도 판정 화면은 동작해야 한다
        log.warning("LLM 설명 실패: %s", type(e).__name__, exc_info=True)
        return fallback(f) | {"source": "template", "reason": f"AI 연결 실패 ({type(e).__name__})", "cached": False}
    finally:
        _slots.release()
