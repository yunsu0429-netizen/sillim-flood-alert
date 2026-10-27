# 시나리오 분석 데이터 약속 (Phase 1)

시나리오 분석(엔진 2)이 읽는 자료의 단일 기준입니다. 판정 수식과 기준값의 근거는 팀 문서 `기술근거_문서.md`를 따릅니다.
기존 판정(등급·실내 침수, 학교 과목용)은 이 자료를 읽지 않고, 이 자료도 기존 `spaces.json`을 읽지 않습니다.

## 1. 기준면과 단위
- **기준면 = 그 건물의 지반고** = 엔진 1(SWMM) 건물 앞 수심의 0 = Revit 가져오기의 「SF 지면」 레벨 0.
  (기존 연동이 이미 이 기준이라 불러오기·내보내기 동작은 바꾸지 않음)
- 모든 표고는 기준면 기준 m, 지하는 음수. 예외: `barrier_height_m`는 개구부 하단에서 잰 차수판 자체의 높이.
- 길이 m, 면적 m², 부피 m³, 유량 m³/s, 시간 계산 s / 표시 min, 강우 mm/h → m/s(÷3,600,000).
- 외부 수위 표고 `WSE_GROUND(t) = 0 + h_ext(t)`. h_ext는 엔진 1의 10분 간격 수심을 선형 보간.
- 관리 화면 파일(여러 동, `src/revit/site.py`)은 중심 건물 지반고 기준이므로, 시나리오 자료로 쓸 때는 건물별 `base_m`을 빼서 그 건물 기준으로 바꾼다.

## 2. 파일
`data/manual/scenarios.json` — 키 = 건물 gid(건물통합정보 A1, 배열 순서 bid는 쓰지 않음). 검사: `src/engine/scenario_data.py`.

```json
{"schema": "sillim-flood-scenario/1",
 "buildings": {"<gid>": {
   "jibun": "419-1", "datum_elevation_m": null, "reviewed": false,
   "is_test": false, "test_meta": null, "source": "자료 출처",
   "scenario_a": {"openings": [{"id": "W1", "sill_elev_m": 0.30, "barrier_installed": true, "barrier_height_m": 0.60}]},
   "scenario_b": {
     "nodes": [{"id": "N01", "name": "지하 공용복도", "floor_elev_m": -2.70, "area_effective_m2": 16.3, "area_rain_exposed_m2": 0.0}],
     "links": [{"id": "L01", "type": "유입구|턱|계단", "from": "GROUND|N..", "to": "N..", "width_m": 1.2, "crest_elev_m": 0.45,
                "top_elev_m": 0.45, "bottom_elev_m": -2.70, "plan_area_m2": 3.6, "area_rain_exposed_m2": 0.0, "inlet_door": "있음|없음"}],
     "doors": [{"id": "D01", "unit": "B01호", "node": "N01", "swing": "바깥여닫이|안여닫이|미상", "block_depth_m": null}]}}}}
```

| 필드 | 단위 | 비고 |
|---|---|---|
| sill_elev_m | m (기준면) | 개구부 하단 |
| barrier_height_m | m | 개구부 하단에서 잰 차수판 높이. 윗변 = sill + 높이 |
| floor_elev_m | m (기준면) | 노드 바닥 |
| area_effective_m2 | m² | As = 총면적 − 벽·기둥 겹침 − 계단 투영 |
| crest_elev_m | m (기준면) | 넘어야 하는 가장 높은 점. 지표보다 높은 공동현관은 양수 |
| top/bottom_elev_m | m (기준면) | 계단만 필수 |
| plan_area_m2 | m² | 계단 수평투영면적 (잠김 보정) |
| block_depth_m | m | 비우면 열림 방향 기준: 바깥여닫이 0.26 · 안여닫이 0.47 · 미상 0.26 |
| inlet_door | — | 기록만. 계산에서는 공동현관문 항상 열림 |
| barrier_m (연결) | m | 그 연결의 턱 상단에서 잰 차수판 높이 (없으면 0). 물이 넘는 높이 = crest_elev_m + barrier_m. 「차수판 설계」가 씀 |

- ID: 노드 `N01…`, 연결 `L01…`, 문 `D01…`, 바깥 지표 `GROUND`(예약어). 건물 안에서만 고유.
- 유입구 = 상류가 GROUND인 모든 연결(외부 지하계단 포함). GROUND 쪽으로는 물이 빠지지 않음.
- `is_test: true` 건물은 화면에 "테스트" 표시, 실제 건물 통계에 섞지 않음.

## 3. 검사
| 구분 | 항목 | 처리 |
|---|---|---|
| 오류 | 허용값 밖(type·swing·inlet_door), 필수 숫자 없음, ID 형식, 없는 노드 참조, 유효면적 0, 계단 상단 ≤ 하단 | 그 건물 시나리오 B 건너뜀 |
| 경고 | GROUND와 이어지지 않은 노드, 판정 대상 문 없음, 유입구 없음, 턱이 하류 바닥보다 낮음, 열림 방향 미상 | 계산은 계속, 화면에 표시 |

## 4. Revit 매개변수 대응 (Revit 단계에서 생성 — 지금은 목록만)
기존 그룹 「침수위험」을 쓰고, 기존 매개변수와 겹치는 항목은 기존 이름을 재사용, 새 항목만 `FL_` 접두어.

| 자료 필드 | Revit 매개변수 | 비고 |
|---|---|---|
| 건물 gid | `웹_ID` (기존) | |
| 차수판 설치 | `차수판여부` (기존) | |
| barrier_height_m | `차수판높이` (기존) | 개구부 하단 기준 |
| 연결 barrier_m | `FL_차수판높이_m` | 새 — 유입구 연결(표시 객체·계단 바닥)에 기록 |
| sill_elev_m | `문턱높이` (기존) | 지면 기준 |
| datum_elevation_m | `FL_기준지표면표고_m` | 새 |
| 노드 역할 | `FL_객체역할` (저류노드/계단/제외) | 새 |
| 노드 ID·이름 | `FL_노드ID`, `FL_노드명` | 새 (기존 `노드ID`는 실내 모델용이라 분리) |
| floor_elev_m | `FL_바닥표고_m` | 새 |
| 면적 | `FL_총면적_m2`, `FL_제외면적_m2`, `FL_유효면적_m2`, `FL_강우노출면적_m2`, `FL_상부덮개` | 새 |
| 연결 | `FL_연결ID`, `FL_연결유형`, `FL_상류노드ID`, `FL_하류노드ID`, `FL_폭B_m`, `FL_턱상단표고_m`, `FL_상단표고_m`, `FL_하단표고_m`, `FL_계단투영면적_m2`, `FL_유입구문유무` | 새 |
| 문 | `FL_판정대상`, `FL_문ID`, `FL_세대명`, `FL_문앞노드ID`, `FL_열림방향`, `FL_막힘기준수심_m` | 새 |
| AI·검토 | `FL_관리자확정`, `FL_AI판단근거`, `FL_AI확신도`, `FL_AI분석일시`, `FL_AI분석모델`, `FL_관리자검토완료`, `FL_검토메모`, `FL_시나리오B_대상` | 새 |
| 테스트 생성 | `FL_자동생성`, `FL_자동생성유형`, `FL_자동생성시드` | 새, AI 판정 입력에서 제외 |

## 5. 419-1 예시 (시험용)
`is_test: true`. 개구부(창문 하단 0.14m)는 기존 `openings.csv` 추정값, 지하 구조(복도 8m², 바닥 −1.2m, 외부 계단 폭 1.2m)는 가정값입니다. 실측이 들어오면 교체합니다.

## 6. 검증 (Phase 6, 2026-10-25)
| 항목 | 결과 |
|---|---|
| 손계산 예제 (B 1.0m, 턱 0.05m, As 20m², 분당 2cm) | t_inflow 2.50 · t_arrive 4.11 · t_block 8.01분 (기대 2.50 · 4.11 · 8.00, 허용 ±0.05) |
| 질량 보존 | 누적 유입 = Σ 저류 (상대 오차 < 0.1%) |
| 지표보다 높은 공동현관 | 바깥 수위가 현관 턱보다 낮으면 유입 0 |
| 계단 잠김 보정 | 켜고 끈 t_block 차이 2분 이내 |
| 시나리오 A 차수판 | 개구부보다 높고 윗변보다 낮은 수위 → 침수 아님 |
| 기존 판정 회귀 | 기준점(b344c69)과 현재 코드로 2022-08-08 재생 49단계의 등급·점수·유입 예상·419-1 상세가 **완전히 같음**. 시나리오 API를 호출한 뒤에도 /api/risk 결과 변화 없음 |
| Revit 항목 (단위 변환, 왕복, 자동 생성기) | Revit 단계(Phase 2.5~4)에서 확인 — 이번 범위 밖 |

테스트: `tests/test_scenario_data.py`, `test_scenario_a.py`, `test_scenario_b.py`
