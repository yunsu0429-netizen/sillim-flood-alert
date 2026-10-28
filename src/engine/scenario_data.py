"""시나리오 분석 입력 자료 (data/manual/scenarios.json) — 불러오기·검사. 약속: docs/scenario_contract.md

  건물 gid별 시나리오 A(개구부·차수판)와 시나리오 B(지하 노드·연결·세대 현관문) 자료를 읽는다.
  모든 표고는 기준면(그 건물 지반고 = 엔진 1 수심의 0 = Revit 'SF 지면' 0) 기준 m, 면적 m², 폭 m.
  기존 실내 침수 모델(spaces.json, indoor.py)과는 별개 — 서로 읽지 않는다.

  검사 결과는 두 가지:
    오류(errors)  : 계산할 수 없는 자료 (허용값 밖, 필수 값 없음, 없는 노드 참조) → 그 건물의 시나리오 B를 건너뜀
    경고(warnings): 계산은 하되 관리자가 볼 것 (고립 노드, 판정 대상 문 없음, 턱이 하류 바닥보다 낮음 등)
"""
import json
import re
from dataclasses import dataclass, field
from pathlib import Path

from src.config import MANUAL

PATH = MANUAL / "scenarios.json"
SCHEMA = "sillim-flood-scenario/1"
GROUND = "GROUND"                                    # 건물 바깥 지표 (예약어, Revit 객체 아님)

LINK_TYPES = ("유입구", "턱", "계단")
SWINGS = ("바깥여닫이", "안여닫이", "미상")
BLOCK_DEPTH_M = {"바깥여닫이": 0.26, "안여닫이": 0.47, "미상": 0.26}   # 日 국토교통성 G-12, 미상은 안전 측
DOOR_STATES = ("있음", "없음")
ID_RE = {"node": re.compile(r"^N\d{2,}$"), "link": re.compile(r"^L\d{2,}$"), "door": re.compile(r"^D\d{2,}$")}


@dataclass
class Opening:
    id: str
    sill_elev_m: float
    barrier_installed: bool = False
    barrier_height_m: float = 0.0                    # 개구부 하단에서 잰 차수판 높이

    @property
    def barrier_top_elev_m(self) -> float:
        return self.sill_elev_m + (self.barrier_height_m if self.barrier_installed else 0.0)


@dataclass
class Node:
    id: str
    name: str
    floor_elev_m: float
    area_effective_m2: float                         # As (벽·기둥 겹침과 계단 투영을 뺀 면적)
    area_rain_exposed_m2: float = 0.0


@dataclass
class Link:
    id: str
    type: str                                        # 유입구 / 턱 / 계단
    from_id: str
    to_id: str
    width_m: float
    crest_elev_m: float                              # 넘어야 하는 가장 높은 점
    top_elev_m: float | None = None                  # 계단만
    bottom_elev_m: float | None = None
    plan_area_m2: float = 0.0                        # 계단 수평투영면적 (잠김 보정)
    area_rain_exposed_m2: float = 0.0
    inlet_door: str | None = None                    # 기록만 — 계산에서는 항상 열림
    barrier_m: float = 0.0                           # 그 연결에 놓인 차수판 높이 (턱 상단에서 잼, 차수판 설계 barrier_plan)

    @property
    def is_inlet(self) -> bool:
        return self.from_id == GROUND

    @property
    def top_m(self) -> float:
        """물이 넘어야 하는 높이 = 턱 상단 + 차수판."""
        return self.crest_elev_m + self.barrier_m


@dataclass
class Door:
    id: str
    unit: str
    node: str                                        # 문 앞(물이 차는 쪽) 노드
    swing: str = "미상"
    block_depth_m: float | None = None               # 없으면 열림 방향 기준값
    unit_area_m2: float | None = None                # 세대 바닥면적 (문틈 누수로 차는 공간). 없으면 설정 기본값

    @property
    def block_m(self) -> float:
        return BLOCK_DEPTH_M[self.swing] if self.block_depth_m is None else self.block_depth_m


@dataclass
class Building:
    gid: str
    jibun: str = ""
    datum_elevation_m: float | None = None           # 기준면의 해발 표고 (검증용)
    reviewed: bool = False
    is_test: bool = False
    test_meta: dict | None = None
    source: str = ""
    openings: list = field(default_factory=list)
    nodes: list = field(default_factory=list)
    links: list = field(default_factory=list)
    doors: list = field(default_factory=list)
    errors: list = field(default_factory=list)
    warnings: list = field(default_factory=list)

    @property
    def has_b(self) -> bool:
        """시나리오 B를 계산할 수 있는가 (자료가 있고 오류가 없음)."""
        return bool(self.nodes) and not self.errors


def _num(d: dict, key: str, errs: list, where: str, required=True, minimum=None):
    v = d.get(key)
    if v is None:
        if required:
            errs.append(f"{where}: {key} 없음")
        return None
    try:
        v = float(v)
    except (TypeError, ValueError):
        errs.append(f"{where}: {key} 숫자 아님 ({v!r})")
        return None
    if v != v:
        errs.append(f"{where}: {key} 빈 값(NaN)")
        return None
    if minimum is not None and v < minimum:
        errs.append(f"{where}: {key} {v} < {minimum}")
    return v


def parse_building(gid: str, d: dict) -> Building:
    b = Building(gid=str(gid), jibun=d.get("jibun", ""), datum_elevation_m=d.get("datum_elevation_m"),
                 reviewed=bool(d.get("reviewed")), is_test=bool(d.get("is_test")), test_meta=d.get("test_meta"),
                 source=d.get("source", ""))
    E, W = b.errors, b.warnings
    for o in (d.get("scenario_a") or {}).get("openings") or []:
        w = f"개구부 {o.get('id')}"
        sill = _num(o, "sill_elev_m", E, w)
        bh = _num(o, "barrier_height_m", E, w, required=bool(o.get("barrier_installed")), minimum=0) or 0.0
        if sill is not None:
            b.openings.append(Opening(str(o.get("id")), sill, bool(o.get("barrier_installed")), bh))
    sb = d.get("scenario_b") or {}
    for n in sb.get("nodes") or []:
        w = f"노드 {n.get('id')}"
        if not ID_RE["node"].match(str(n.get("id", ""))):
            E.append(f"{w}: ID 형식 N01")
        z = _num(n, "floor_elev_m", E, w)
        a = _num(n, "area_effective_m2", E, w, minimum=0)
        if a == 0:
            E.append(f"{w}: 유효면적 0 — 수심을 계산할 수 없음")
        if z is not None and a is not None:
            b.nodes.append(Node(str(n["id"]), n.get("name", ""), z, a,
                                _num(n, "area_rain_exposed_m2", E, w, required=False, minimum=0) or 0.0))
    for l in sb.get("links") or []:
        w = f"연결 {l.get('id')}"
        if not ID_RE["link"].match(str(l.get("id", ""))):
            E.append(f"{w}: ID 형식 L01")
        if l.get("type") not in LINK_TYPES:
            E.append(f"{w}: type은 {'/'.join(LINK_TYPES)} 중 하나 ({l.get('type')!r})")
        if l.get("inlet_door") not in (None, *DOOR_STATES):
            E.append(f"{w}: inlet_door는 있음/없음 ({l.get('inlet_door')!r})")
        wd = _num(l, "width_m", E, w, minimum=0)
        cz = _num(l, "crest_elev_m", E, w)
        stair = l.get("type") == "계단"
        top = _num(l, "top_elev_m", E, w, required=stair)
        bot = _num(l, "bottom_elev_m", E, w, required=stair)
        if stair and top is not None and bot is not None and top <= bot:
            E.append(f"{w}: 계단 상단 {top} ≤ 하단 {bot}")
        if wd is not None and cz is not None:
            b.links.append(Link(str(l["id"]), l.get("type"), str(l.get("from")), str(l.get("to")), wd, cz, top, bot,
                                _num(l, "plan_area_m2", E, w, required=False, minimum=0) or 0.0,
                                _num(l, "area_rain_exposed_m2", E, w, required=False, minimum=0) or 0.0,
                                l.get("inlet_door"), _num(l, "barrier_m", E, w, required=False, minimum=0) or 0.0))
    for r in sb.get("doors") or []:
        w = f"문 {r.get('id')}"
        if not ID_RE["door"].match(str(r.get("id", ""))):
            E.append(f"{w}: ID 형식 D01")
        sw = r.get("swing") or "미상"
        if sw not in SWINGS:
            E.append(f"{w}: swing은 {'/'.join(SWINGS)} 중 하나 ({sw!r})")
            sw = "미상"
        bd = _num(r, "block_depth_m", E, w, required=False, minimum=0)
        ua = _num(r, "unit_area_m2", E, w, required=False, minimum=0)
        b.doors.append(Door(str(r.get("id")), r.get("unit", ""), str(r.get("node")), sw, bd, ua))
        if sw == "미상":
            W.append(f"{w}: 열림 방향 미상 → 0.26m 적용, 확인 필요")
    _check_graph(b)
    return b


def _check_graph(b: Building):
    """그래프 무결성: 없는 노드 참조는 오류, 나머지는 경고 (판정은 계속)."""
    E, W = b.errors, b.warnings
    ids = [n.id for n in b.nodes]
    for dup in {i for i in ids if ids.count(i) > 1}:
        E.append(f"노드 ID 중복 {dup}")
    known = set(ids)
    nz = {n.id: n.floor_elev_m for n in b.nodes}
    for l in b.links:
        if l.from_id != GROUND and l.from_id not in known:
            E.append(f"연결 {l.id}: 없는 상류 노드 {l.from_id}")
        if l.to_id not in known:
            E.append(f"연결 {l.id}: 없는 하류 노드 {l.to_id}" + (" (GROUND로 빠지는 연결은 없음)" if l.to_id == GROUND else ""))
        if l.type == "유입구" and l.from_id != GROUND:
            E.append(f"연결 {l.id}: 유입구의 상류는 GROUND")
        if l.to_id in nz and l.crest_elev_m < nz[l.to_id]:
            W.append(f"연결 {l.id}: 턱 {l.crest_elev_m}m가 하류 바닥 {nz[l.to_id]}m보다 낮음 (자료 확인)")
    for r in b.doors:
        if r.node not in known:
            E.append(f"문 {r.id}: 없는 문 앞 노드 {r.node}")
    if b.nodes and not b.doors:
        W.append("판정 대상 문(세대 현관문) 없음")
    if b.nodes and not any(l.is_inlet for l in b.links):
        W.append("유입구(GROUND에서 시작하는 연결) 없음")
    reach, front = set(), [GROUND]                   # GROUND에서 닿는 노드
    while front:
        cur = front.pop()
        for l in b.links:
            if l.from_id == cur and l.to_id not in reach:
                reach.add(l.to_id)
                front.append(l.to_id)
    for n in b.nodes:
        if n.id not in reach:
            W.append(f"노드 {n.id}: GROUND와 연결되지 않음 (고립)")


def load(path: Path = PATH) -> dict:
    """gid → Building. 파일이 없으면 빈 dict."""
    if not Path(path).exists():
        return {}
    data = json.loads(Path(path).read_text(encoding="utf-8"))
    return {str(g): parse_building(g, d) for g, d in (data.get("buildings") or {}).items()}
