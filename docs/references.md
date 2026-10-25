# 침수위험 판정 로직: 수식과 참고문헌

이 문서는 판정 로직의 각 단계에 쓴 수식과 그 근거 문헌을 정리한다.
문헌은 2026-10-09 Google Scholar·Semantic Scholar 검색으로 찾았고, **초록·검색 요약만 확인**했다(본문 미검토 표시 ※).
고전 이론(SWMM, Manning, Horton, Kalman 등)은 널리 알려진 원전을 적었다.

---

## 반영 수준 구분 (2026-10-10)
**2026-10-11 갱신: SWMM 매뉴얼·Jang(2015)·서울시 기준은 원문을 열어 쪽·식 번호까지 확인해 반영했다 → §10.** 그 밖의 ※ 논문은 여전히 초록만 확인. 로직의 수식은 아래 네 가지 출처로 나뉜다.

### ① 원본(표준) 수식 그대로 — 교과서·원전에 정립된 형태
| 수식 | 원전 | 코드 | 원전과 다른 점 |
|---|---|---|---|
| 비선형 저류 q = (W/A)·√S/n·(d−d_s)^(5/3) | SWMM 매뉴얼(Rossman 2015), Manning | `swmm_surface._reservoir` | SI 단위, 반암시적 풀이. SWMM의 PctZero(웅덩이 없는 포장 비율)·증발 없음 |
| Horton f = f_min + (f₀−f_min)e^(−kt) | Horton 1940 | `swmm_surface.step` | 기본은 젖은 시간 t 방식. `exact: true`면 SWMM 원식(적분형+회복, §10.1) |
| 오리피스 Q = C_d·A·√(2gh) | 수리학 표준(SWMM Vol. II) | `swmm_surface.step` | 식은 같음. 수두 h = (U−1)·H_crit는 우리 가정(④) |
| ARX H(t+1) = aH(t) + bH(t−1) + Σc_k·r(t−k) + d | Ljung 1999 | `risk_model.predict_sewer_arx` | 표준형 |
| 칼만 갱신 Ĥ ← Ĥ + K(H_obs − Ĥ) | Kalman 1960 | `predict_sewer_arx` | **정식 필터 아님**: 매 주기 실측에서 재시작(K=1), 오차 분산 P·R 계산 없음 |
| 로지스틱 회귀, Platt 보정 | 표준 통계, Platt 1999 | `fit_seoul`, `improve` | 표준형 |
| Youden J = TPR − FPR | Youden 1950 | `improve.step_B` | 표준형 |
| Brier, 비용-손실 상대가치 V | Brier 1950, Murphy 1977 | `improve.value`, `step_F` | 표준형 |
| 그래디언트 부스팅, 블록 교차검증 | Friedman 2001, Roberts 외 2017 | `improve.step_D` | scikit-learn 구현 |

### ② 설계 문서(사용자 제공 `basement_flood_risk_logic_prototype.md`)의 식
초과수심 E = max(0, h − z), 4요소 점수표·가중합 R, 등급 20/40/70, override, 신뢰도 가중합, (이전) 하수관 직선 외삽 → v0.2에서 ARX로 교체.

### ③ 검색 논문에서 아이디어만 — 원본 수식 없음 ※
| 논문 | 가져온 것 | 실제로 쓴 방법 |
|---|---|---|
| Jo 외 2026 (SWMM + 앙상블 칼만필터) | 하수관 수위 실측 동화가 예측을 개선 | 앙상블 칼만필터가 아니라 ARX + 실측 재시작 |
| Lund 외 2019, 이소현 외 2023, Huang & Lee 2023 | 하수관 수위를 데이터로 예측 | 그들의 대리모형·ESN이 아니라 ARX |
| Qin 외 2025 | 침수 민감도 + 건물 취약성 결합 | 결합식(로지스틱)과 특성은 우리가 정함 |
| Liu & Mostafavi 2024·2025 | 불균형 자료 처리 필요 | 일반적인 표본 가중 |
| Zischg 외 2018 | 보험·지원금 신고를 정답으로 쓰는 근거 | 그들의 검증 지표는 미사용 |
| Jang 2015, Tian 외 2019, Young 외 2021, Liao 외 2019 | 다중 지속시간 강우 임계값 | ROC·Youden 방식은 우리가 정함, Tabu 탐색 미사용 (결과 미채택) |
| Thiboult 외 2017, Van Houtven 2024, Bischiniotis 외 2019, Zhang 외 2024 | 경보 경계를 비용-손실로 정하는 관점 | 식은 ①의 Murphy 표준식 (결과 미채택) |
| 서울 반지하 취약성 2024, 최유라 2025 | 취약성 특성 선택 근거 | 본문 미검토 → 실제 특성 선택엔 미반영 |
| 레이더 논문 3편 (Lee 2020, Yoon 2023, Zanchetta 2020) | — | 미사용 (자료 신청 필요) |

### ④ 문헌 근거 없는 우리 가정·구성 (근거가 가장 약함)
- 빗물받이 유입 감소: 하수관 이용률 0.8→1.0 사이 직선 감소 `clip((1−U)/0.2, 0, 1)`
- 윗동네 넘침 `r_up × 저지대지수 × 넘친 물` (SWMM RouteTo에서 착안, SWMM 식 아님)
- 도로 흘러내림에 `(1 − 저지대지수)`를 곱해 저지대에 물이 갇히게 함
- 역류 수두 h_s = (U − 1)·H_crit, 만관 수위 H_crit = 수위계별 최고수위(관경 자료 없음)
- 건물별 경계 조정 Δ = θ_i − 40을 20/40/70 모두에 더함
- 강우 비율 점수(B): 비율 0.5에서 0점, 1.5에서 100점 (미채택)
- (예전 경험식) 배수능력 초과 강우만 반영, 저지대 항은 비가 올 때만

### 원문 확보 시 우선 교체할 부분
1. Jo 외 2026 → 실제 앙상블 칼만필터 식·오차 설정 (지금은 실측 재시작 단순형)
2. SWMM 매뉴얼 Vol. I → 누적 침투량 Horton, PctZero, 증발을 원본대로
3. Jang 2015 → 다중 임계값의 실제 결합 규칙으로 B 재시험
4. Qin 외 2025 → 원본 결합 방식·특성 목록과 비교
5. Zischg 외 2018 → 신고 자료 검증 지표를 원본대로

---

## 0. 설계 출발점
- `basement_flood_risk_logic_prototype.md` (사용자 제공 설계 문서): 4요소 점수 가중합, 등급 20/40/70, override, 신뢰도, 보정 절차(§27~48).

## 1. 지표면 물 깊이 — SWMM 물수지 (`src/engine/swmm_surface.py`)
| 수식 | 내용 | 근거 |
|---|---|---|
| dV/dt = Q_runoff + Q_up + Q_back − Q_drain − Q_street, h = V/A_pond | 물수지(연속방정식), 담수 면적 | Rossman, L.A. (2015). *Storm Water Management Model Reference Manual, Vol. I – Hydrology (Revised)*. EPA/600/R-15/162A |
| q = (W/A)·√S/n·(d − d_s)^(5/3) | 비선형 저류 지표 유출 | 위 SWMM 매뉴얼; Manning, R. (1891). On the flow of water in open channels and pipes. *Trans. Inst. Civil Eng. Ireland* 20 |
| f = f_min + (f_0 − f_min)·e^(−kt) | Horton 침투 | Horton, R.E. (1940). An approach toward a physical interpretation of infiltration-capacity. *Soil Sci. Soc. Am. Proc.* 5:399–417 |
| Q_back = C_d·A_o·√(2g·h_s) | 오리피스(맨홀 역류) | 오리피스 식(베르누이·토리첼리), SWMM 매뉴얼 Vol. II(수리) |
| 계수 기본값 | 0.4ha 소유역, 폭 60m, 불투수 75% 등 | 신림동 419 시범 SWMM 모델 `data/replay/sillim419_pilot.inp` |
| 설계 강우 범위 50·75·95mm/h | 서울 방재성능목표 95→100~110mm/h | 서울시 발표(경향신문 2022-09-14, 내 손안에 서울) |

## 2. 문턱 비교·점수·등급 (`src/engine/risk_model.py`)
| 수식 | 근거 |
|---|---|
| E = max(0, h − z_sill), R = Σ wₖ·Sₖ, 등급 20/40/70, override | 설계 문서 §10–17 |
| 가중치 추정 logit P = b₀ + Σ bₖ·Sₖ → 양수 계수 정규화 | 설계 문서 §35; 로지스틱 회귀 표준 |

## 3. 보정 표본·정답 (`src/calibration/seoul_data.py`, `fit_seoul.py`)
| 내용 | 근거 |
|---|---|
| 침수흔적도(재난지원금·보험 신고 포함)를 정답으로, 공간 조인 비율 ≥ 0.1 | Zischg, A.P. 외 (2018). Validation of 2D flood models with insurance claims. *J. Hydrology* 557. doi:10.1016/j.jhydrol.2017.12.042 ※ |
| 시간 순 분리(보정 2010~2022 / 시험 2023~2025), 같은 사건을 나누지 않음 | 설계 문서 §38 |
| 비침수 무작위 표본 + 가중치(전체 비침수 수 ÷ 표본 수) | 층화 표본 가중 추정(표준) |

## 4. 개선 A — 등급 경계를 비용-손실 가치로 (`src/calibration/improve.py: value, step_A`)
- 기대비용 E(θ) = C·(H + F) + L·M, 상대가치 V = (E_무경보 − E)/(E_무경보 − E_완벽), 조건 POD ≥ 0.5
- 지표 POD = H/(H+M), FAR = F/(H+F), CSI = H/(H+M+F), 선행시간 = 피해 시각 − 첫 경보 시각
| 근거 |
|---|
| Murphy, A.H. (1977). The value of climatological, categorical and probabilistic forecasts in the cost-loss ratio situation. *Monthly Weather Review* 105:803–816 |
| Thiboult, A., Anctil, F., Ramos, M.H. (2017). How does the quantification of uncertainties affect the quality and value of flood early warning systems? *J. Hydrology* ※ |
| Van Houtven, G. (2024). Economic value of flood forecasts and early warning systems: a review. *Natural Hazards Review* ※ |
| Bischiniotis, K. 외 (2019). Assessing time, cost and quality trade-offs in forecast-based action for floods. *Int. J. Disaster Risk Reduction* ※ |
| Zhang, R. 외 (2024). Determining the threshold of issuing flash flood warnings based on people's response process simulation. *Hydrol. Earth Syst. Sci.* ※ |
| Acosta-Coll, M. 외 (2018). Real-time early warning system design for pluvial flash floods—A review. *Sensors* ※ |

## 5. 개선 B — 지속시간별 강우 임계값 (`improve.py: step_B, rain_ratio_score`)
- I_d = 최근 d분 강우 ÷ d × 60 (mm/h), d ∈ {10, 30, 60, 180}
- 임계 θ_d = argmax(TPR − FPR) (Youden 지수), 강우 점수 = 100·clip((max_d I_d/θ_d − 0.5)/1.0, 0, 1)
| 근거 |
|---|
| Jang, J.-H. (2015). An advanced method to apply multiple rainfall thresholds for urban flood warnings. *Water* ※ |
| Tian, X., Schleiss, M., Bouwens, C. 외 (2019). Critical rainfall thresholds for urban pluvial flooding inferred from citizen observations. *Sci. Total Environ.* ※ |
| Young, A., Bhattacharya, B. 외 (2021). A rainfall threshold-based approach to early warnings in urban data-scarce regions (Alexandria). *J. Flood Risk Management* ※ |
| Liao, H.Y., Pan, T.Y. 외 (2019). Using Tabu search adjusted with urban sewer flood simulation to improve pluvial flood warning via rainfall thresholds. *Water* ※ |
| Youden, W.J. (1950). Index for rating diagnostic tests. *Cancer* 3(1):32–35 |

## 6. 개선 C — 하수관 수위 예측 (`src/calibration/sewer_forecast.py`)
- ARX: H(t+1) = a·H(t) + b·H(t−1) + Σ_{k=0..5} c_k·r(t−k) + d (수위계별 최소제곱, 2020~2022), 다단계 굴림 예측
- 매 주기 관측으로 상태 갱신 = 관측 오차가 작은 칼만 필터 Ĥ ← Ĥ + K(H_obs − Ĥ), K = P/(P+R) ≈ 1
| 근거 |
|---|
| Jo, J., Duc, L., Sawada, Y. (2026). Real-time monitoring of urban flooding by ensemble Kalman filter (SWMM-DA). *J. Hydroinformatics* ※ |
| Lund, N.S.V., Madsen, H., Mazzoleni, M. 외 (2019). Assimilating flow and level data into an urban drainage surrogate model for forecasting flows and overflows. *J. Hydrology* ※ |
| 이소현, 강동호, 김병식 (2023). 시공간적 강우특성이 반영된 ESN 알고리즘을 활용한 하수관로 수위 변화 예측. 한국수자원학회 학술발표회 ※ |
| Huang, P.C., Lee, K.T. (2023). An alternative for predicting real-time water levels of urban drainage systems. *J. Environmental Management* ※ |
| Kalman, R.E. (1960). A new approach to linear filtering and prediction problems. *J. Basic Engineering* 82:35–45 |
| Ljung, L. (1999). *System Identification: Theory for the User* (2nd ed.). Prentice Hall (ARX 모형) |

## 7. 개선 D — 건물 정적 취약성 (`improve.py: step_D`)
- p_static = GBM(상대고도 100m·300m·1km, 경사, 준공연도, 조적조 여부, 면적, 층수, 과거 침수 횟수(자신·100m 블록, 그 해 이전만))
- 100m 블록 단위 공간 교차검증, 불균형은 표본 가중으로 균형
- 결합 logit P = g₀ + g₁·R/100 + g₂·logit p_static
| 근거 |
|---|
| Qin, X. 외 (2025). Enhancing urban resilience through machine learning-supported flood risk assessment: integrating flood susceptibility with building function vulnerability. *npj Urban Sustainability* ※ |
| Liu, C., Mostafavi, A. (2025). FloodGenome: interpretable machine learning for decoding features shaping property flood risk predisposition in cities. *Environ. Res.: Infrastructure and Sustainability* ※ |
| Liu, C.F., Huang, L., Yin, K., Brody, S., Mostafavi, A. (2024). FloodDamageCast: building flood damage nowcasting with machine-learning and data augmentation. *Int. J. Disaster Risk Reduction* ※ |
| 서울 반지하 가구 침수 취약성 평가 (2024). *한국기후변화학회지* 15(1). doi:10.15531/ksccr.2024.15.1.035 ※ |
| 최유라 (2025). 반지하 주택 침수 영향요인의 공간적 분포 특성 분석: 서울시를 대상으로. *토지주택연구* ※ |
| Roberts, D.R. 외 (2017). Cross-validation strategies for data with temporal, spatial, hierarchical, or phylogenetic structure. *Ecography* 40:913–929 (블록 교차검증) |
| Friedman, J.H. (2001). Greedy function approximation: a gradient boosting machine. *Annals of Statistics* 29:1189–1232; Ke, G. 외 (2017). LightGBM. *NeurIPS* (히스토그램 GBM) |

## 8. 개선 F — 확률 보정 (`improve.py: step_F`)
- P = σ(a·z + b) (보정 기간 적합), Brier = (1/N)·Σ(p − y)², 신뢰도 표(예측 확률 구간별 실제 비율)
| 근거 |
|---|
| Platt, J. (1999). Probabilistic outputs for support vector machines and comparisons to regularized likelihood methods. *Advances in Large Margin Classifiers* |
| Brier, G.W. (1950). Verification of forecasts expressed in terms of probability. *Monthly Weather Review* 78(1):1–3 |
| 설계 문서 §36 (위험점수와 침수확률 분리) |

## 9. 개선 E — 레이더 강우 (자료 신청 필요, 미실행)
| 근거 |
|---|
| Lee, J.H., Yuk, G.M., Moon, H.T., Moon, Y.I. (2020). Integrated flood forecasting and warning system against flash rainfall in the small-scaled urban stream. *Atmosphere* ※ |
| Yoon, S.S., Shin, H., Heo, J.Y., Choi, K.B. (2023). Assessment of deep learning-based nowcasting using weather radar in South Korea. *Remote Sensing* ※ |
| Zanchetta, A.D.L., Coulibaly, P. (2020). Recent advances in real-time pluvial flash flood forecasting. *Water* ※ |

---

## 실험 결과 기록 (2026-10-09, 서울 전역: 보정 2010~2022 사건 70개 / 시험 2023~2025 사건 18개)
기준 모델 = 서울 보정 SWMM(설계강우 50mm/h, 담수 50%, 넘침 3배) + 회귀 가중치(0.166/0.178/0.641/0.016), 경고 경계 40점.
결과 파일: `data/calibration/seoul/improve/` (report.json, D_F_on_base.json, C_sewer_forecast.json)

| 단계 | 시험 기간 결과 | 채택 |
|---|---|---|
| 기준 | PR-AUC 0.0084, ROC 0.946 / 경고 40점: POD 0.82, 2025-08-13 피해 전 경보 50%, 선행 중앙값 10분 | 기준 |
| A 비용-손실 경계 | C/L 0.05~0.3 모두 60점 선택 → POD 0.39, 피해 전 경보 11% | ✗ (40점 유지) |
| B 강우 임계(10·30·60·180분: 58·47·40·27 mm/h) | 단독 AUC 0.96~0.98이나 결합 점수 PR-AUC 0.0084 → 0.002 | ✗ |
| C 하수관 ARX | 60분 수위 RMSE 0.28 → 0.12 m (관 70% 이상: 0.65 → 0.34 m) | ✅ |
| D 건물 취약성 결합 | PR-AUC 0.0084 → 0.0127 (+51%), ROC 0.956; 같은 경보 규모에서 POD 0.87, 피해 전 경보 74%, 선행 20분 | ✅ |
| F 확률 보정 | Brier 0.00022이나 예측 확률이 실제보다 5~10배 높음(보정기간에 대형 사건 편중) | ✗ (확률 표시 보류) |

반영(v0.2-seoul, `config/settings.yaml`): 서울 보정 SWMM 계수·가중치, C(`risk_model.predict_sewer_arx`), D(`static_prior.parquet` → 건물별 경계 Δ).
2022-08-08 재생 419-1: 19:50 사전 경보(60분 뒤 경고), 20:40 현재 경보 → 보도된 21시대 침수보다 약 1시간 앞섬.

---

## 10. v0.3 — 원문 수식 반영 + 서울시 공공데이터 + 공식 침수예보 결합 (2026-10-10~11)
목표: 현재 운영 중인 서울시 침수예보·경보보다 정확한 건물 단위 경보. 아래는 **원문을 직접 열어 확인한** 위치와 식이다.

### 10.1 원문 위치와 식
| 문헌 (원문 확인) | 위치 | 식 (원문 그대로, 기호만 정리) | 코드 |
|---|---|---|---|
| Rossman, L.A. (2015/2016). *SWMM Reference Manual Vol. I – Hydrology*. EPA/600/R-15/162A (`docs/papers/` 저장, 인쇄 쪽 = PDF 쪽 − 2) | §3.3 Subcatchment Partitioning, p.54, Figure 3-3·3-4 | 소유역 = A1 투수 + A2 불투수(웅덩이 ds) + A3 불투수(웅덩이 0, "% Zero-Imperv") | `swmm_surface.step` exact |
| 〃 | §3.3, p.56, 식 (3-8) | α_P = 1.49·W·S^½ / (A1·n_P) — 투수 소영역 | `swmm_surface.params` exact (SI: 1.49 → 1) |
| 〃 | §3.3, p.56, 식 (3-9) | α_I = 1.49·W·S^½ / ((A2 + A3)·n_I) — 두 불투수 소영역 공통 (W₂/A₂ = W/(A₂+A₃)) | 〃 |
| 〃 | §3.4 Computational Scheme for Runoff, p.57 단계 3b–3e, 4 | d_a = i·Δt + d; (i+f)Δt ≥ d_a 이면 d=0, q=0; i_x = i − e − f; d + i_xΔt ≤ d_s 이면 q=0; Q = Σⱼ qⱼ·Aⱼ | `_reservoir`(i_x 음수 허용), `step` |
| 〃 | §4.2.1, p.88, 식 (4-1) | f_p = f_∞ + (f₀ − f_∞)·e^(−k_d·t) | `horton_exact` |
| 〃 | §4.2.2, p.90, 식 (4-3) | F(t_p) = f_∞·t_p + (f₀ − f_∞)/k_d·(1 − e^(−k_d·t_p)) | `horton_exact` 의 `F` |
| 〃 | §4.2.3 계산 절차, p.94 단계 1–7 | i_a = i + d/Δt; i_a = 0이면 t_p ← −(1/k_d)·ln(1 − e^(−k_rΔt)(1 − e^(−k_d t_p))), f=0; F_p, F₁ (t_p ≥ 16/k_d이면 평탄부); f_p = (F₁ − F_p)/Δt; t₁ > 16/k_d 또는 f_p < i_a 이면 t_p += Δt, 아니면 F_p + i_aΔt = F(t_p)를 Newton–Raphson; f = min(f_p, i_a) | `horton_exact` |
| 〃 | §4.2.4, p.100, 식 (4-14) | k_r = −ln(0.02)/T_dry = 3.912/T_dry (98% 회복) | `params` `kr`, settings `dry_days: 7` |
| Jang, J.-H. (2015). An advanced method to apply multiple rainfall thresholds for urban flood warnings. *Water* 7(11):6056–6078, doi:10.3390/w7116056 (오픈액세스) | §2.3, 식 (1) | RTᵢ = RHᵢ⁰ (RTᵢ < RHᵢ⁰, 비침수 사건) / RTᵢ = RHᵢ¹ (RTᵢ > RHᵢ¹, 침수 사건) — 사건 순서대로 임계 갱신 | `official_compare.jang_run` |
| 〃 | §2.4 및 §3.1 그림 8 workflow | 배수 임계(i ≤ 6h)·유출 임계(i ≥ 12h) 초과 조합 → 초록/노랑(유출만)/주황(배수만)/빨강(둘 다) | 〃 (서울: 10분·1h·3h / 12h) |
| 〃 | §3.1, 식 (2)–(4) | Hit rate = h/(h+m), False alarm rate = f/(f+c), Overall correctness = (h+c)/(h+m+f+c) | `official_compare.gu_metrics` |
| Palmitessa, R., Mikkelsen, P.S., Law, A.W.K., Borup, M. (2021). Data assimilation in hydrodynamic models for system-wide soft sensing and sensor validation for urban drainage tunnels. *J. Hydroinformatics* 23(3):438–452, doi:10.2166/hydro.2020.074 | Methodology › Ensemble-based data assimilation, 식 (1)–(6) (예측, 분석, 칼만 이득, 앙상블 공분산, DEnKF 절반 이득 편차 갱신, 분석 앙상블); 앙상블 100개, 1분마다 갱신 | 식 본문이 이미지라 기호를 옮기지 못함 | **미적용**: 관망 수리모형이 있어야 하는 방법. 우리는 수위계 실측을 상태로 직접 쓰는 ARX(§6)라 동화할 모형 상태가 없음 |
| 서울시 (2023-03-10). 「전국 최초 침수 예·경보제 시행」 news.seoul.go.kr/env/archives/522983 | 본문 침수예보 기준 | 자치구 단위, ① 시간당 55mm 초과 ② 15분 20mm 초과 ③ 도로수위계 침수심 15cm 초과 (2023-05~) | `risk_model.official_rule("seoul2023")` |
| 아시아경제 2026-07-18, 헤럴드경제 2026-05-10 보도 | 침수경보 기준 | 시간당 50mm 이상 + 3시간 90mm 이상; 시간당 72mm 이상이면 즉시 상황판단회의·재난문자 (2026 강화) | `official_rule("seoul2026")` |

원문 추출 시 확인한 점: p.94 단계 3a의 "F₁ = F_p + f₀Δt"는 평탄부라 f_∞가 맞다(SWMM 5 코드 `horton.c`도 f_min) → f_∞로 구현. 회복식은 PDF 텍스트 추출에서 음수 부호가 빠져 보이며, Δt→∞이면 t_p→0, Δt=0이면 t_p 그대로가 되도록 −(1/k_d)로 구현(테스트 `test_horton_exact_recovers_when_dry`). 단계 6의 우변 값은 i_a로 해석(공급이 용량보다 작을 때 공급량만큼 침투).

### 10.2 서울시 공공데이터 (서울 열린데이터광장, 공공누리 1유형) — `data/raw/seoul_open/`
| 자료 | 쓰임 | 코드 |
|---|---|---|
| OA-22715 서울시 강우량 데이터 2006~2025 (강우량계 48곳, 10분) + OA-22824/OA-1168 강우량계 위치 | ① 강우 관측망 AWS 61 → 109곳 (IDW) ② 공식 침수예보 기준을 실제 강우계로 재현 ③ 자치구 발령 판정 | `seoul_gauges.py`, `fit_seoul.RAIN_NET`, `official_compare.gauge_rule_times` |
| OA-21172 풍수해 침수예상도 (침수심 6구간) | 건물 정적 특성 `fmap_depth_m`, `fmap_dist_m` (예상도 안 건물 침수율 18% vs 밖 6.4%) | `static_extra.py` |
| OA-21179 빗물펌프장 공간정보 (118곳) | `pump_dist_m` | 〃 |
| OA-22363 자치구별 불투수면적 (2020) | `gu_imperv_pct` | 〃 |
| OA-21693 자연재해위험개선지구 | 주소 목록뿐(좌표 없음) → 미사용 | — |
| OA-1167 하천 수위 | 최신값만 제공(과거 없음) → 보정 불가, 미사용 | — |

### 10.3 v0.3 판정 로직
1. 강우: 기상청 AWS + 서울시 강우량계 10분 → 건물 위치 IDW(p=2) → 4요소 점수 R (가중치 로지스틱 회귀 재추정: 개구부 0.028·하수관 0.098·강우 0.858·지형 0.016)
2. 건물 경계 θᵢ = 100·(z* − g₀ − g₂·logit pᵢ)/g₁ (g₀ −6.999, g₁ 13.129, g₂ 0.773, z* −2.55; pᵢ = 정적 취약성 GBM, 침수예상도·펌프장·불투수율 특성 추가)
3. **자치구 결합(AND)**: 건물이 속한 자치구의 서울시 강우량계 중 하나라도 침수예보 기준(1h 55mm 또는 15분 20mm 초과)을 최근 3시간 안에 넘으면 G=1.
   경고 이상 = G=1 이고 R ≥ θᵢ + 15 (개구부 초과·급상승 override 포함). G=0이면 최대 '주의'. 강우계 자료가 없으면 G 미적용(v0.2처럼).
   - 근거: 공식 기준은 "어디(구)"를, 건물 모델은 "어느 반지하"를 가려낸다. 둘을 곱하면 구 밖 오경보와 구 안 저위험 건물 경보가 함께 줄어든다.
   - +15는 **보정 기간(2010~2022)만으로** "POD가 서울시 침수경보의 보정기간 POD(0.915) 이상인 가장 작은 경보 규모"로 정함(→ +15, 보정 POD 0.916)
4. 예보(10~60분): 강우계 관측 + 기상청 초단기예보로 G와 R을 미래 시점마다 다시 계산 → 사전 경보

### 10.4 시험 결과 (2023~2025 사건 18개, 건물×사건 270,871행, 침수 949동, 비침수는 표본 가중)
| 방식 | 경보 비율 | POD(적중률) | CSI | 피해 전 경보 | 선행 중앙값 | 오경보 동수/적중 1동 |
|---|---|---|---|---|---|---|
| 서울시 침수예보 (강우계 재현, 구 단위) | 16.2% | 0.940 | 0.0011 | 76% | 40분 | 898 |
| 서울시 침수경보 (50mm+3h 90mm / 72mm) | 4.46% | 0.777 | 0.0033 | 71% | 20분 | 299 |
| Jang(2015) 자치구 임계 갱신 (온라인) | 32.8% | 0.973 | 0.0006 | 81% | 40분 | 1756 |
| v0.2 (운영 중이던 모델) | 7.4% | 0.873 | 0.0023 | 74% | 20분 | 442 |
| **v0.3 (채택: 강우계 추가 + 공공데이터 특성 + 침수예보 AND, +15)** | **4.21%** | **0.881** | **0.0040** | 67% | 20분 | **248** |
| v0.3 같은 방식, 경계 −15 (침수예보와 같은 POD 수준) | 12.3% | 0.936 | 0.0015 | 76% | 40분 | 684 |

- 서울시 침수경보 대비 v0.3: 경보 6% 적게 내면서 적중률 +10%p, CSI +21%, 오경보 −17%. 피해 전 경보는 −5%p (선행 중앙값은 같음)
- 서울시 침수예보 대비 (경계 −15): 경보 24% 적게, 적중률·피해 전 경보·선행시간 거의 같음(−0.4%p·0·0), CSI +36%
- 순위 지표(시험 PR-AUC): v0.2 0.0127 → 공공데이터 특성만 0.0151 → 강우계까지 0.0175 (+38%)
- 자치구 단위(Jang 식 (2)–(4), 구×사건 450개): Jang 적중률 0.75·오경보율 0.26·CSI 0.25 / 침수예보(AWS 보간 근사) 0.35·0.07·0.225
- SWMM 원식(exact): 시험 PR-AUC 0.0084→0.0083(점수), 0.0127→0.0114(결합) — **개선 없음 → 기본값 `exact: false`** (원식 구현은 남겨 둠)
- 한계: 경보 비율·POD는 침수흔적도(신고 기반) 정답 기준. 도로수위계 15cm 조건은 과거 자료가 없어 공식 기준 재현에서 빠짐(공식 체계의 적중률을 약간 낮게 볼 수 있음). 2022-08-08 같은 극한 사건은 보정 기간에 있어 시험엔 없다

### 10.5 재현
```
.venv\Scripts\python -m src.calibration.seoul_gauges            # 강우계 → data/raw/rainfall/10min_seoul_gauge
.venv\Scripts\python -m src.calibration.static_extra            # 침수예상도·펌프장·불투수율 → static_extra.parquet
set FLOOD_RAIN_NET=aws+seoul& set FLOOD_EXTRA_FEATS=1& .venv\Scripts\python -m src.calibration.official_compare dense
set FLOOD_EXTRA_FEATS=1& .venv\Scripts\python -m src.calibration.official_compare rules gauge_rules jang extra compare2
```
결과: `data/calibration/seoul/improve/official_compare.json`, `static_prior_v03.parquet`

## 11. 맑은 날 '주의' 표시 수정 (2026-10-12)
- 문제: 건물별 경계 조정 Δ(§7, §10.3)를 20/40/70 모든 등급 경계에 더해, 취약 건물 1,486동의 '주의' 경계가 2점 이하로 내려갔다.
  비가 0mm여도 지형 점수(가중치 0.016 → 최대 약 1.6점)만으로 주의가 떴다 (2026-10-12 11:30 실시간: 주의 1,393동, 강우 0mm).
  Δ는 '경고' 경계(40점)에 대해서만 보정·검증했으므로 주의 경계에 그대로 쓰는 것은 검증되지 않은 가정이었다.
- 수정 1 (`risk_model.apply_watch_min`, settings `watch_min`): 등급(주의 이상)은 그 시점에 하나라도 있을 때만 —
  60분 강우 ≥ 3mm(기상청 강수강도 '보통 비' 하한), 하수관 이용률 ≥ 0.7(하수관 점수가 오르기 시작하는 값), 개구부 초과 > 0.
  경고 이상은 이미 자치구 침수예보 기준(55mm/h 등)이 필요해 §10.4 시험 결과는 바뀌지 않는다. 2022-08-08 재생 20:40 결과도 동일(경고 39·위험 11,484).
- 수정 2 (settings `vulnerable`): 평상시 취약 건물 = 정적 취약성 p_static 상위 10%(신림동 반지하 1,153동) → 등급 색과 별개로 지도에 보라 테두리, 상세에 '평상시 취약' 표시.

## 12. 팀원 프로토타입 원칙 반영 (2026-10-14)
다른 팀원이 같은 주제로 먼저 만든 프로토타입에서 정리한 원칙(바깥 수위 ≠ 실내 수위, 공간 사슬 모델, 입력 이상치 의심,
임의 상한 금지, 조용한 대체 금지, 판정 로직 한 곳, 좌표 왕복 검사, Revit 동기화)을 이 시스템 자료·알고리즘에 맞게 반영.

### 12.1 실내 침수: 유입량 누적 + 공간 사슬 (`src/engine/indoor.py`)
- 바깥(도로)은 물이 흘러 지나가는 곳, 반지하는 빠져나갈 곳이 없는 곳 → 실내 수위를 바깥 수위와 같게 두지 않고
  입구를 넘는 유입량(m³/s)을 시간 적분한다. 바깥 수심은 기존 SWMM 지표 계산(§10) 결과를 그대로 입력으로 쓴다.
- 공간 모델: 노드(공간유형·저류공간여부·연결대상·진입점 none/surface/sewer·문턱·폭·차수판·체크밸브·바닥높이·면적·넘침높이) 하나의 구조.
  창문·출입구·계단실·바닥배수구·세대가 모두 같은 노드이고, 종류는 이름표일 뿐 계산에 쓰지 않는다.
- 지표수 입구: 사각 위어 Q = Cw·L·h^1.5 (Cw = 1.84 m^0.5/s, SWMM 5 위어 기본 3.33 ft^0.5/s),
  실내 수면이 문턱보다 높아지면 잠긴 위어 보정 (Villemonte 1947) Q ×= (1 − (h_d/h_u)^1.5)^0.385
  → 실내 수면이 바깥 수면에 닿으면 유입이 저절로 멈춘다 (인위적 상한 없음). 한 단계 안의 양해법 초과도 같은 물리 조건으로 막는다.
- 하수 역류 입구: Q = CdA·√(2g·Δh), 하수 수면 = −관 위 흙두께 + (U − 1)·H_crit, 체크밸브 있으면 0.
- 저류 노드가 넘침 높이까지 차면 넘친 물이 다음 노드로. 이어진 공간이 가득 차면 다음 공간 수면이 입구 뒤 수면이 된다.
- 건물별 실제 공간망: `data/manual/spaces.json` (gid 기준). 지금은 시범 419-1(출입구 → 계단실 → 세대, 창문 → 세대) 1동.
  나머지는 가정 공간망 = 대표 입구(가장 낮은 문턱) → 반지하 한 칸. **가정값(화면에 '가정' 표시)**: 면적 = 건물 외곽 × 0.8,
  바닥 = 지면 −1.2m, 천장 2.4m, 입구 폭 1.0m(개구부 입력에 폭이 있으면 그 값). 바닥배수구 역류는 체크밸브 자료가 없어 가정 공간망에서 끔(`sewer_drain: false`).
- 검사(`tests/test_indoor.py`): 바깥 15cm(문턱 위 5cm)가 2시간 이어지면 실내가 바깥보다 깊어지되 바깥 수면을 넘지 않음, 질량 보존,
  차수판·체크밸브·자료 없음, 사슬 넘침, 고리·끊긴 입구 거부.
- 2022-08-08 419-1 재생: 20:30 바깥 15cm → 실내 95cm, 21:00 바깥 53cm → 실내 173cm(실내 수면 = 바깥 수면).

### 12.2 시험 (`src/calibration/indoor_eval.py`, 결과 `data/calibration/seoul/improve/indoor_eval.json`)
v0.3과 같은 표본·경계·자치구 AND에서 '경고 강제 조건'만 바꿈. 먼저 다시 계산한 t_excess가 v0.3 표와 100% 같음을 확인(같은 입력).

| 경고 강제 조건 | 경보 비율 | 적중률 | CSI | 피해 전 경보 |
|---|---|---|---|---|
| v0.3: 바깥 물이 문턱을 넘는 순간 | 4.21% | 0.881 | 0.0040 | 66.7% |
| 실내 1cm 이상 | 4.19% | 0.880 | 0.0040 | 66.2% |
| 실내 10cm 이상 | 4.16% | 0.880 | 0.0041 | 65.7% |
| 실내 30cm 이상 | 4.12% | 0.880 | 0.0041 | 65.4% |

- 차이가 거의 없다: v0.3 경보는 대부분 강우 점수(가중치 0.858)로 정해지고, 침수된 건물 절반 이상은 모델 바깥 수심이 문턱(평가 표본은 실측이 없어 전부 0.10m)을 넘지 않아 실내 값이 0.
- → **등급 판정은 기존 방식 유지(`indoor.grade: false`)**, 실내 수위는 화면 참고값. 실측 문턱·실내 치수가 쌓이면 다시 시험.

### 12.3 입력 이상치 점검 (`src/engine/qc.py`, settings `qc`)
- 강우계: 음수, 10분 40mm 이상, 주변 강우계 중앙값 ≤1mm인데 혼자 10mm 이상(10배 초과), 0 아닌 같은 값 6번 연속.
  하수관: 0 미만 또는 3×만관 초과, 5분 안에 0.5m 넘게 튀었다가 되돌아옴.
- 값을 고치거나 빼지 않는다. 화면(웹 왼쪽 '입력 자료 확인 필요', Streamlit 사이드바)에 띄우고 처리 방침은 사람이 정한다.
- 2022-08-08 재생: 20:40~22:10 신림P 10분 40mm 이상이 '기록적 강우이거나 오류'로 표시됨 (그날은 실제 기록적 호우 — 확인용 표시가 의도대로 동작). 실시간(2026-10-14) 표시 0건.

### 12.4 임의 상한 점검 (바꾸지 않고 보고)
| 상한 | 어디 | 판단 |
|---|---|---|
| `sewer.pred_cap_ratio` 1.5 | 하수관 수위 예측(ARX) 0 ~ 1.5×만관 | 물리 값에 건 유일한 인위 상한. 시험(§10.4)은 실측 수위를 써서 영향 없음, 실시간 예보에만 작용. 물리 근거로 바꾼다면 '하수 수면 ≤ 지면' = 만관 + 관 위 흙두께 — **사용자 확인 후** |
| `rain.h_cap` 1.5 | v0 강우 위험도(`rules.rain_hazard`) | v0.3 판정에서 쓰지 않음 (예전 지수의 설정) |
| 경계 θ 10~95, Δ ±55 | 점수(0~100) 척도 | 물리량이 아닌 점수 범위 — 해당 없음 |
| 경사 0.5~20% | SWMM 입력 | 출력 상한이 아니라 Manning 식 입력 범위 (경사 0이면 흐름 0) |
| 실내 천장 높이 | 실내 저류 | 실제 공간 부피 — 물리 제한 |

### 12.5 작업 습관 반영
- 조용한 대체 금지: 웹 왼쪽·Streamlit 사이드바에 자료 출처(서버 직접 수집 / GitHub Actions 수집분과 그 이유 / 둘 다 실패) 표시.
  Streamlit은 직접 수집이 다시 되면 '대체 자료' 표시를 지움(예전엔 한 번 대체되면 계속 남았음).
- 판정 로직 한 곳: 공개 웹 static-adapter.js의 판정 상수(반경·주의 최소 조건·신뢰도 경계·시점·자치구 기준 문구)를 config.json(엔진 설정)에서 읽음.
  `tests/test_static_parity.py`가 Node로 static-adapter.js를 돌려 엔진 판정 근거 문구와 같은지 비교(내보낸 parity.json 표본).
  이 검사가 처음 돌자마자 이미 있던 불일치 두 가지를 찾았다:
  ① 반올림 방식 차이 — 서버는 원값을 짝수 반올림, 공개 웹은 이미 반올림된 값을 다시 Math.round (예: 30분 강도 104 vs 105mm/h, 물깊이 0 vs 1cm)
     → 서버도 공개 웹이 받는 자릿수로 맞춘 뒤 0.5 올림(`forecast._r`)으로 통일.
  ② '강우도 하수관도 없으면 판정 불가'를 건물마다가 아니라 '계산하는 건물 전부'에 없을 때만 적용 — 한 동만 계산하는 상세 화면과
     전체 계산(지도·공개 웹)의 결과가 달랐다(재생 끝 무렵 수위계 없는 건물) → 건물마다 판정 불가로 수정(`risk_model.compute`).
- 좌표 왕복 검사 `tests/test_coords_roundtrip.py`: WGS84 ↔ EPSG:5186, 건물 기준 m ↔ Revit 피트, 교환 파일 export → ingest.

### 12.6 Revit 2027 애드인 (`revit-addin/`, `src/revit/`)
- 연결 고리 = 웹_ID = 건물 고유 ID(gid, 건물통합정보 A1). 배열 순서(bid)는 쓰지 않음.
- 웹 → Revit: `python -m src.revit.sync export 419-1 out\revit` → Revit [침수위험] 탭 '가져오기'.
  외곽은 네이티브 벽, 공간망 노드는 즉석 상자 패밀리(미터법 일반 모델 템플릿, DirectShape 안 씀) + 공유 매개변수 18개.
  LoadFamily는 트랜잭션 밖, 배치는 짧은 트랜잭션. 같은 웹_ID의 이전 결과(Comments = WebImport)를 먼저 지움. 열린 프로젝트가 없으면 새 문서를 임시 저장 후 다시 열어 창을 띄움.
- Revit → 웹: '내보내기' → 교환 파일 → `python -m src.revit.sync ingest <파일>` 이 엔진 규칙(indoor.build)으로 검사 후 spaces.json 그 건물 항목을 통째 교체.
  쓰기 가능한 웹 DB(Firestore 등)가 아직 없어 파일로 주고받는다 — DB가 생기면 ingest만 DB 쓰기로 바꾸면 된다.
- 빌드·배포: `powershell -ExecutionPolicy Bypass -File revit-addin\deploy.ps1` — Revit 꺼짐 확인, RevitVersion 2027 명시 빌드,
  %APPDATA%\Autodesk\Revit\Addins\2027\ 로 복사, .addin 경로·해시·명령 클래스 포함 여부 확인. 로그 %APPDATA%\SillimFlood\logs\.

### 12.6.1 Revit → 웹 반영을 판정까지 연결 (2026-10-21)
- 등급 판정 연결: spaces.json에 지표수 입구가 있는 건물은 그 입구들 중 가장 낮은 문턱·폭·차수판을 개구부 값으로 쓴다
  (`forecast.set_openings`). 이전에는 Revit 값이 실내 수위(참고값)에만 쓰였고 '물이 문턱을 넘음' 판정·등급은 기존 개구부 자료만 썼다.
  개구부 출처 표시: spaces(공간망 입력, 신뢰도 100) / spaces_assumed(문턱이 가정값, 40).
- 재시작 없이 반영: 서버가 20초마다 spaces.json 수정 시각을 확인해 바뀌면 다시 읽고 실시간 재판정·재생 재계산 (`main._watch_spaces`).
- 외곽선: Revit에서 고친 외곽선은 `revit_footprint_local_m`으로 기록만 한다 (판정은 공공 건물 외곽선 유지).
- 확인: tests/test_revit_engine_link.py (문턱 → 등급용 값, 가정값 표시, 재시작 없는 반영). 실행 중 서버에서 419-1 출입구 문턱 0 → 0.30m
  ingest 후 20초 안에 반영, 2022-08-08 20:40 개구부 초과 27.6cm → 13.6cm(가장 낮은 입구가 창문 14cm로 바뀜), 원복 후 되돌아옴.
- Revit 2027 실제 왕복 시험 (2026-10-21): 가져오기 → 벽 10개·노드 4개(매개변수 값이 웹 자료와 일치, Revit MCP로 확인)
  → 창문 문턱 140 → 300mm 수정 → 내보내기 → ingest → 실행 중 서버가 재시작 없이 반영(창문 문턱 0.30, 출처 'Revit 내보내기',
  실내 수위 재계산) → 원래 spaces.json으로 복원.
  처음 시도는 '패밀리를 읽지 못함'으로 실패: doc.LoadFamily(경로)를 트랜잭션 밖에서 부르면 Revit 2027은 예외 없이 false만 돌려줌
  → 열린 패밀리 문서에서 familyDoc.LoadFamily(프로젝트) (대체: 트랜잭션 안에서 doc.LoadFamily)로 수정 (`FamilyFactory.CreateAndLoad`).

### 12.6.2 Revit 관리 화면 (지형·등고선·건물 매스·등급 색)
- 현장 파일: `python -m src.revit.site 419-1 outevit --radius 500 [--replay 16]` → `site_419-1_500m.json`
  (대시보드와 같은 90m DEM을 15m 격자로 보간한 지형점, 2m 등고선(10m 계곡선), 반경 안 건물 외곽선·높이·지반고,
  판정 서버의 현재 등급·점수·유입 예상·평상시 취약, 수위계). 원점 = 중심 건물(건물 1동 교환 파일과 같은 자리).
- Revit [침수위험] → [관리 화면] 패널
  · 관리 화면 만들기: Toposolid 지형, 등고선 모델 선(선 스타일 SF 등고선/계곡선), 건물 매스(DirectShape 일반 모델 — 수천 동 맥락용),
    매개변수(지번·반지하여부·침수등급·위험점수·유입예상분·평상시취약·건물번호·자료버전·등급기준), 등급 색 뷰 필터(웹과 같은 색,
    평상시 취약 = 보라 굵은 테두리), 3D 뷰 2개(조감·위에서), 반지하 위험 일람표(점수 높은 순)
  · 등급 갱신: 판정 서버 /api/risk·/api/state에서 실시간 또는 2022-08-08 재생 등급을 받아 매개변수만 고침(형상 그대로).
    서버 건물 총수가 다르면 거부(배열 번호 어긋남 방지).
- 시험: tests/test_revit_site.py (원뿔 지형 등고선이 닫힌 고리, 서버 없이도 지형·건물 내보내기). 등고선은 격자점이 등고선 높이와
  같을 때 끊기던 경우를 고침.

### 12.7 이번에 하지 않은 것 (자료·계정 필요)
- 지형 따라 흐름 추적(1m DEM·재보정 필요), 웹 3D 편집 화면, 쓰기 가능한 웹 DB·관리자 로그인(계정 생성은 사용자),
  건축물대장 층별개요 API(공공데이터포털 활용신청 필요), 정보공개청구(차수판·역류방지기 설치 현황, 도로 침수 수위계 기록).
- 침수흔적도 침수심은 이미 모든 침수 기록(28,261건)에 있고 바깥 수심 오차(depth_mae)로 쓰는 중 — 값은 0.3m·0.5m 같은 구간값이라 실내 수위 검증에는 못 씀.
