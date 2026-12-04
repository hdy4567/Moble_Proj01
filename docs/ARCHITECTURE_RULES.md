# Moble Tactical Air Radar — 아키텍처 및 구현 규약 (v2.1)

## 1. 경계 및 아키텍처 규약 (최우선 원칙)
1. **Fast Loop(RL) ↔ Slow Loop(Gemma) 완전 분리**
   - Fast Loop(C# WPF, `100ms` 주기)는 Slow Loop(Gemma 추론 지연·장애·재시작)에 **절대 블로킹되지 않는다**.
   - 두 루프는 비동기 텔레메트리 스냅샷 브리지(`/telemetry`, `/params`)로만 통신한다.
2. **제어권 제한**
   - Gemma(Chatbot)는 항공기 직접 조종(`Heading`/`Speed` 직접 제어)을 하지 않는다.
   - **읽기 전용 조회**와 **검증된 파라미터(`safety_km`, `mode`) 변경**만 허용한다.

---

## 2. RL (강화학습 충돌 회피) 규약
1. **고정 입출력 계약**
   - 입력: `RTree` 기반 최근접 `K=5`대 정규화 상대 벡터 + 자함 상태 (`OBS_DIM=28`, `float32`).
   - 출력: `(Δheading, Δspeed)` (`ACT_DIM=2`)를 물리 한계치(`±15°`, `±10 m/s`)로 클램핑한다.
2. **안전 인터락 우선 (Hard Interlock)**
   - 현재 거리 또는 60초 내 예측 CPA가 `safety_km` 미만이면 **RL 출력을 즉시 무시**하고 결정론적 규칙 기반 회피를 강제한다.
3. **로컬 런타임 & 폴백 규약**
   - Python(`Gymnasium + PPO`)에서 학습 후 `assets/models/avoidance_policy.onnx`로 추출한다.
   - C#(`Microsoft.ML.OnnxRuntime`)에서 1회 추론 `5ms` 이내로 실행하며, 로드/추론 실패 시 즉시 규칙 기반 회피로 폴백한다.
4. **정량 검증 규약**
   - 고정 시드 시뮬레이션(`100회`)에서 **규칙 단독 vs RL+인터락**의 충돌률, 평균 우회 거리, p95 추론 시간(`< 5ms`)을 비교 기록한다.

---

## 3. Slow Loop: Gemma 기반 상태머신 + RAG + 도구 선택 규약
1. **로컬 Gemma 런타임 & 비동기 규약**
   - 로컬 Gemma 모델(가설정: `Ollama` 기반 `gemma3:4b` 또는 `gemma2:9b`)을 `httpx.AsyncClient`로 비동기 호출한다.
   - 부팅 시 모델 목록 스캔을 금지하고 설정에 **명시적 모델 ID**와 **호출 타임아웃(15s)**을 고정한다.
2. **명시적 상태머신 (State Machine) 규약**
   - `INIT` → 입력 검증 및 텔레메트리/시간 컨텍스트 수집
   - `RAG_RETRIEVE` → `SQLite + sqlite-vec`에서 유사도 임계값 통과 청크만 추출
   - `TOOL_SELECT` → Gemma가 화이트리스트 도구 중 1개 선택 (또는 `NO_TOOL` 전이)
   - `TOOL_EXECUTE` → 인자 검증 후 도구 실행 (**최대 전이 3회 제한**, 초과 시 강제 `RESPOND` 전이)
   - `RESPOND` → `Pydantic` 스키마(`ControllerResponse`)에 맞춘 최종 JSON 생성 (정규식 파싱 금지)
   - `FAIL_SAFE` → 로컬 모델 장애·타임아웃·스키마 불일치 시 HTTP `502`/`503` 및 안전 안내 반환 (`except: pass` / HTTP 200 은폐 금지)
3. **Function Calling 화이트리스트 & 안전 규약**
   - 허용 도구 4종만 노출: `get_nearby_aircraft`, `get_flight_heading_and_eta`, `get_cpa_risk_alerts`, `set_avoidance_params`
   - `set_avoidance_params`는 `1.0 <= safety_km <= 50.0`, `mode ∈ {auto, rule_only, rl_assisted}` 검증 후에만 반영한다.
4. **RAG (`SQLite + sqlite-vec`) 규약**
   - 운항 매뉴얼·규정은 사전 임베딩해 DB에 저장한다(질의 시마다 문서 재임베딩 금지).
   - 유사도 임계값(`MIN_SIMILARITY_THRESHOLD`)을 통과한 청크만 컨텍스트로 주입한다.

---

## 4. 공통 코드·서버·PR 품질 규약
1. **경로·보안 고정**: `Path(__file__).resolve()` 및 `AppContext.BaseDirectory` 기준 절대 경로만 사용, 비밀키 커밋 금지, `requirements.txt`·`.gitignore` 최신 유지.
2. **서버 경계**: HTTP 진입점은 프로젝트 합의에 따라 Python(`FastAPI`) 또는 C#(`HttpListener`/ASP.NET) 중 단일 주체로 명확히 고정한다.
3. **테스트 게이트**: `pytest`(상태머신 전이·최대 3회 루프 제한·Pydantic 스키마·도구 범위 검증·RAG 임계값·Gemma 장애 모킹 502/503·RL 회귀) 및 `dotnet build` 통과 필수.

---

## 5. 확정 스택 (Locked Stack)
| 항목 | 확정 스택 | 비고 |
| :--- | :--- | :--- |
| **RL 알고리즘** | `PPO` (`stable-baselines3`, `MlpPolicy [64, 64]`) | `avoidance_policy.onnx` 추출 및 C# `OnnxRuntime` `<5ms` 검증 완료 |
| **로컬 Gemma 서빙** | `Ollama` (`gemma3:4b`, JSON Schema 출력) | `httpx.AsyncClient` 비동기 호출 (`127.0.0.1:11434`) |
| **임베딩 모델** | `nomic-embed-text` (Ollama 로컬) | `SQLite + sqlite-vec` 사전 임베딩 저장 |
| **HTTP 진입점** | Python `FastAPI` (`/chat`) + C# `HttpListener` (`/telemetry`, `/params`) | Slow Loop와 Fast Loop 완전 분리 |
