# Generative AI Game Agent in Unity — 시스템 설계서

**프로젝트**: AI vs Player (Unity 3D, 1v1 근접 전투 아레나)
**목표**: 사전 수집 로그 기반 행동 예측이 아니라, 생성형 AI가 **상황을 해석하고 전략을 선택**하는
Perception → Context → Reasoning → Decision → Action → Feedback 순환형 게임 에이전트
**최종 지향**: Human-AI Interaction 실험이 가능한 연구용 프로토타입

---

## 0. 이 설계를 관통하는 3개의 원칙

설계 전체가 아래 세 문장에서 파생된다. 판단이 애매할 때는 여기로 돌아오면 된다.

### 원칙 1 — LLM은 '무엇을'만 정하고, Unity가 '어떻게'를 전부 책임진다

LLM이 내리는 명령의 최소 단위는 `ATTACK`, `DODGE_LEFT` 같은 **전술 단어 하나**다.
접근·조준·타이밍·애니메이션·충돌·판정은 100% C#이 처리한다.
이 경계선이 무너지는 순간 (a) 지연 때문에 게임이 못 굴러가고 (b) 환각이 물리로 새어 들어오고
(c) 실험에서 "LLM 덕분에 좋아진 것"과 "그냥 코드가 좋아진 것"을 구분할 수 없게 된다.

### 원칙 2 — LLM이 볼 수 있는 세계는 `GameStateSnapshot` 하나뿐이다

LLM은 Unity 씬을 모른다. Transform도, Collider도 모른다.
오직 Perception이 만들어 준 구조화된 스냅샷만 본다. 그 안에 없는 사실은 존재하지 않는다.
그리고 출력은 `AgentActionType` enum이라는 **폐집합**으로 제한된다.
→ 환각은 "일어나면 처리하는 것"이 아니라 **일어날 수 없게 만드는 것**이다.

### 원칙 3 — 세 개의 시간 축을 분리한다 (이 프로젝트의 핵심 아이디어)

LLM을 실시간 게임에 넣을 때 대부분의 실패는 "하나의 LLM에게 모든 주기를 맡겨서" 생긴다.
이 프로젝트는 의사결정을 **주기가 다른 세 층**으로 쪼갠다.

| 계층 | 주기 | 담당 | 구현 |
|---|---|---|---|
| **L0 반사 (Reflex)** | 프레임 (~60Hz) | 눈앞의 위협에 대한 즉각 반응 | C# `AIAgentController.TryReflex` (실험 시 기본 OFF) |
| **L1 전술 (Tactical)** | 0.3 ~ 1.0초 | 지금 무슨 행동을 할 것인가 | `IAgentBrain` (Rule 또는 소형·저지연 LLM) |
| **L2 전략 (Strategic Reflection)** | 5 ~ 10초 / 라운드 종료 | 상대는 어떤 사람인가, 어떤 판을 짤 것인가 | LLM(대형). 결과를 L1 프롬프트에 주입 |

L2가 이 설계의 승부처다.
"플레이어가 회피 직후 반드시 반격한다" 같은 **의미적 해석**은 실시간으로 뽑을 필요가 없다.
느리게, 가끔, 깊게 생각해서 짧은 문장 몇 개(`playerModel`, `planHint`)로 만들어 두면
L1은 그 문장을 참고해 빠르게 결정할 수 있다.

> 이 구조는 동시에 세 가지 제약을 한 번에 만족시킨다.
> 지연(제약 9) → L1은 짧게, L2는 비동기로.
> 비용 → 대형 모델 호출이 라운드당 10회 내외로 줄어든다.
> 연구 가치(제약 10) → "맥락 이해(L2)를 제거하면 무슨 일이 벌어지는가"가 **그대로 실험 조건(ablation)이 된다.**

---

## 1. 전체 시스템 아키텍처

### 1-1. 데이터 흐름

```
 ┌──────────────────────────────────────────────────────────────────────┐
 │  PLAYER (사람)                                                        │
 │    PlayerInputController → CharacterMotor / CombatController         │
 └───────────────────────────────┬──────────────────────────────────────┘
                                 │ 물리적 행동 (위치·공격·회피)
                                 ▼
 ┌──────────────────────────────────────────────────────────────────────┐
 │  ① UNITY GAME STATE                          GameStateManager        │
 │     세계의 객관적 사실: 위치, 거리, HP, 스태미나, 전투 phase, 아레나  │
 └───────────────────────────────┬──────────────────────────────────────┘
                                 ▼
 ┌──────────────────────────────────────────────────────────────────────┐
 │  ② PERCEPTION                                PerceptionSystem        │
 │     · 시야/거리 필터 (전지적 AI 방지)                                 │
 │     · 수치 → 전술적 의미로 승격                                       │
 │         distance 1.8 + opponent=AttackWindup  ⇒  incomingAttack=true │
 │     · availableActions 를 '지금 가능한 것'으로만 축소                  │
 └───────────────────────────────┬──────────────────────────────────────┘
                                 ▼
 ┌──────────────────────────────────────────────────────────────────────┐
 │  ③ MEMORY                                    MemoryManager (Phase 5) │
 │     Short-Term : 최근 N개 교전(exchange) 링버퍼                       │
 │     Working    : 상대 모델 (L2가 갱신하는 3~5문장의 신념)             │
 │     Episodic   : 라운드 종료 요약 (다음 라운드 시작 시 1회 주입)      │
 │     ※ 대량 로그를 학습에 쓰지 않는다. 전부 휘발성·요약형.             │
 └───────────────────────────────┬──────────────────────────────────────┘
                                 ▼
 ┌──────────────────────────────────────────────────────────────────────┐
 │  ④ CONTEXT BUILDER                           ContextBuilder (Ph.4)   │
 │     스냅샷 + 메모리 + 직전 결과 → 토큰 예산 안의 프롬프트로 압축      │
 │     "모든 것을 넣는 것"이 아니라 "판단에 필요한 것만 남기는" 계층      │
 └───────────────────────────────┬──────────────────────────────────────┘
                                 ▼
 ┌──────────────────────────────────────────────────────────────────────┐
 │  ⑤ GENERATIVE AI / REASONING & DECISION                              │
 │     L1 TacticalBrain  (LLMBrain + LLMClient)  0.3~1.0s               │
 │     L2 StrategicBrain (ReflectionService)     5~10s, 비동기          │
 │        → playerModel / planHint 문자열을 L1에 주입                    │
 └───────────────────────────────┬──────────────────────────────────────┘
                                 ▼ AgentDecision (구조화 JSON)
 ┌──────────────────────────────────────────────────────────────────────┐
 │  ⑥ VALIDATION & FALLBACK        DecisionValidator / FallbackBrain    │
 │     스키마 검증 → enum 파싱 → availableActions 포함 여부 검사         │
 │     실패/타임아웃 ⇒ RuleBasedBrain 이 즉시 대체                       │
 └───────────────────────────────┬──────────────────────────────────────┘
                                 ▼
 ┌──────────────────────────────────────────────────────────────────────┐
 │  ⑦ ACTION EXECUTION                          ActionExecutor          │
 │     ATTACK 한 단어 → 접근 → 조준 → TryAttack() → 프레임 단위 실행     │
 │     TTL 동안 유지, OneShot은 동작 종료 시 완료                        │
 └───────────────────────────────┬──────────────────────────────────────┘
                                 ▼
 ┌──────────────────────────────────────────────────────────────────────┐
 │  ⑧ GAME ENVIRONMENT     CharacterMotor / CombatController / Health   │
 └───────────────────────────────┬──────────────────────────────────────┘
                                 ▼
 ┌──────────────────────────────────────────────────────────────────────┐
 │  ⑨ FEEDBACK                                  ActionOutcome           │
 │     "DODGE_BACK: evaded, dist 1.9→4.1"  ← 한 줄로 압축               │
 │     → Brain.OnOutcome() → 다음 프롬프트 / Memory / EpisodeLogger      │
 └───────────────────────────────┬──────────────────────────────────────┘
                                 └────────► ① 로 순환
```

### 1-2. 모듈별 책임 요약

| 모듈 | 한 문장 책임 | 절대 하지 않는 것 |
|---|---|---|
| GameStateManager | 세계의 객관적 사실 계산 | 판단, 해석 |
| PerceptionSystem | 사실 → 에이전트 시점의 '상황' | 행동 선택 |
| MemoryManager | 과거를 짧은 요약으로 유지 | 대량 로그 저장, 학습 |
| ContextBuilder | 프롬프트 조립·토큰 예산 관리 | 게임 상태 창작 |
| LLMClient | HTTP·타임아웃·재시도·파싱 | 게임 로직 |
| LLMBrain (L1) | 스냅샷 → AgentDecision | 프레임 제어 |
| ReflectionService (L2) | 상대 모델·전략 힌트 생성 | 즉시 행동 지시 |
| DecisionValidator | 스키마·enum·가용성 검증 | 값 창작 (실패 시 null 반환) |
| AIAgentController | 언제 묻고, 늦으면 뭘 하고, 실패하면 누구에게 물을지 | '무엇을 할지' 결정 |
| ActionExecutor | 전술 단어 → 프레임 실행 + 결과 수집 | 전략 판단 |
| CombatController | 판정·무적·스태미나 | 목표 선택 |

---

## 2. Unity 프로젝트 구조

```
Assets/
├── Scripts/
│   ├── Core/                     # 계층 간 '계약' — 순수 C#, Unity 의존 최소
│   │   ├── AgentAction.cs        # AgentActionType, AgentDecision, ActionOutcome, DecisionSource
│   │   ├── ActionCatalog.cs      # 행동 메타데이터 (OneShot 여부, 기본 TTL, 프롬프트 설명)
│   │   └── GameStateSnapshot.cs  # LLM이 볼 수 있는 세계의 전부
│   │
│   ├── Combat/                   # Low-Level Execution
│   │   ├── CombatStats.cs        # ScriptableObject — 실험의 통제변수 저장소
│   │   ├── Health.cs
│   │   ├── CharacterMotor.cs     # CharacterController 래퍼 (Player/AI 공용)
│   │   └── CombatController.cs   # Windup-Active-Recovery 상태기계, 무적/가드/스태미나
│   │
│   ├── Player/
│   │   └── PlayerInputController.cs   # 록온 방식 (카메라 숙련도를 통제)
│   │
│   ├── GameState/
│   │   ├── Combatant.cs          # 전투 참가자 파사드 + 관찰 가능 행동 히스토리
│   │   ├── GameStateManager.cs   # 객관적 상태 계산 + 아레나
│   │   └── MatchManager.cs       # 라운드(에피소드) 수명주기, 조건 라벨
│   │
│   ├── AI/
│   │   ├── IAgentBrain.cs        # ★ Rule / LLM 교체 지점
│   │   ├── PerceptionSystem.cs
│   │   ├── ActionExecutor.cs
│   │   ├── AIAgentController.cs  # 루프 오케스트레이션 + 지연 은폐 + 반사층
│   │   └── RuleBasedBrain.cs     # Agent A(대조군) 겸 Fallback
│   │
│   ├── Memory/                   # Phase 5
│   │   ├── MemoryManager.cs      # IMemorySource 구현
│   │   ├── ExchangeRecord.cs     # '교전' 단위 (프레임 아님)
│   │   └── OpponentModel.cs      # L2가 갱신하는 신념 상태
│   │
│   ├── LLM/                      # Phase 4
│   │   ├── ILLMProvider.cs       # OpenAI 호환 인터페이스 (Ollama/vLLM도 동일)
│   │   ├── OpenAICompatibleClient.cs
│   │   ├── LLMRequestQueue.cs    # 중복 요청 방지 · 최신 요청만 유지
│   │   ├── PromptTemplates.cs    # System / User 템플릿 (에셋으로 분리 권장)
│   │   ├── ContextBuilder.cs
│   │   ├── DecisionSchema.cs     # JSON Schema + 응답 DTO
│   │   ├── DecisionValidator.cs
│   │   ├── LLMBrain.cs           # L1
│   │   └── ReflectionService.cs  # L2
│   │
│   └── Research/
│       ├── EpisodeLogger.cs      # 분석 전용 JSONL (학습용 아님)
│       ├── AgentDebugHUD.cs      # 결정 출처·지연을 눈으로 확인
│       └── ExperimentRunner.cs   # Phase 8: 조건 배정/카운터밸런싱
│
├── Prefabs/
│   ├── Player.prefab
│   ├── Agent_RuleBased.prefab        # Agent A
│   ├── Agent_Generative.prefab       # Agent B (Brain만 다름)
│   └── Arena.prefab
│
├── ScriptableObjects/
│   ├── CombatStats_Shared.asset      # ★ Player/A/B가 전부 이 한 장을 공유
│   └── LLMSettings_Default.asset     # 모델명, 온도, 타임아웃, 엔드포인트
│
├── Scenes/
│   ├── 01_CombatSandbox.unity        # Phase 1 검증용
│   ├── 02_RuleAgent.unity            # Phase 2
│   ├── 03_GenerativeAgent.unity      # Phase 4~6
│   └── 04_Experiment.unity           # Phase 8 (조건 전환·로깅 포함)
│
└── StreamingAssets/
    └── prompts/                      # 프롬프트를 빌드 후에도 수정 가능하게
        ├── tactical_system.txt
        └── reflection_system.txt
```

**설계 포인트 2가지**

- `Core/`는 Unity 타입 의존을 최소화한다. 그래야 나중에 Edit Mode 테스트로
  "이 스냅샷이 들어오면 Rule Brain은 이 결정을 내려야 한다"를 자동 검증할 수 있다.
- 프롬프트를 `StreamingAssets`에 두면 **빌드된 실험용 실행 파일에서도 프롬프트를 고칠 수 있다.**
  실험 중 프롬프트 수정 때문에 매번 리빌드하는 사고를 막아 준다.

---

## 3. 핵심 C# 클래스 설계

### 3-1. 클래스 관계도

```
                       ┌────────────────────┐
                       │  GameStateManager  │  (객관적 사실)
                       └─────────┬──────────┘
                                 │ FillObjectiveState()
                       ┌─────────▼──────────┐
   Combatant(self) ───►│  PerceptionSystem  │◄─── IMemorySource (MemoryManager)
   Combatant(opp)  ───►└─────────┬──────────┘
                                 │ GameStateSnapshot (재사용 인스턴스)
                       ┌─────────▼──────────┐
                       │  AIAgentController │  ← 시간 관리자
                       └──┬───────────┬─────┘
             RequestDecision│           │Begin/Tick/Complete
                  ┌────────▼───┐   ┌───▼────────────┐
                  │ IAgentBrain│   │ ActionExecutor │
                  └────┬───┬───┘   └───┬────────────┘
                       │   │           │
        ┌──────────────┘   └──────┐    │ SetMoveCommand / TryAttack / SetBlock
        │                         │    ▼
┌───────▼────────┐      ┌─────────▼──┐ ┌──────────────────────────┐
│ RuleBasedBrain │      │  LLMBrain  │ │ CharacterMotor           │
│ (Agent A/Fallb)│      │  (Agent B) │ │ CombatController / Health│
└────────────────┘      └─────┬──────┘ └───────────┬──────────────┘
                              │                    │ 이벤트
                    ┌─────────▼──────────┐         │
                    │ ContextBuilder     │         ▼
                    │ LLMClient          │   ActionOutcome ──► Brain.OnOutcome()
                    │ DecisionValidator  │                 └─► EpisodeLogger
                    │ ReflectionService  │
                    └────────────────────┘
```

### 3-2. 클래스별 책임 (요청하신 9개 컴포넌트 기준)

| 클래스 | 책임 | 핵심 API | 주의점 |
|---|---|---|---|
| **AIAgentController** | 루프 오케스트레이션. **언제 묻고 / 늦으면 뭘 하고 / 실패하면 누구에게 묻고 / 급하면 안 묻는지** | `Update()`, `SwapBrain()`, `ResetAgent()` | 여기서 절대 전술을 결정하지 않는다. bridge 행동은 '이득'이 아니라 '무해'해야 한다 |
| **GameStateManager** | 세계의 객관적 사실 | `FillObjectiveState(self, opp, into)` | 스냅샷 객체를 재사용해 GC 스파이크 방지 |
| **PerceptionSystem** | 사실 → 상황. 시야 제약, 전술 플래그, 가용 행동 축소 | `Capture(prevAction, lastOutcome)` | Rule/LLM이 **동일하게** 사용해야 실험이 성립 |
| **MemoryManager** (Ph.5) | 교전 단위 단기기억 + 상대 모델 | `RecordExchange()`, `FillHighlights()`, `Summarize()` | 프레임 로그 금지. 링버퍼 8~12개 |
| **ContextBuilder** (Ph.4) | 프롬프트 조립·토큰 예산 | `BuildTactical()`, `BuildReflection()` | 넣는 게 아니라 **버리는** 계층 |
| **LLMClient** (Ph.4) | HTTP·타임아웃·재시도·취소·파싱 | `RequestAsync(req, ct)` | 게임 로직 0줄 |
| **DecisionManager = LLMBrain + DecisionValidator** (Ph.4) | 스냅샷→결정, 검증, 캐시 | `RequestDecision(obs, cb)` | 검증 실패 시 **값을 지어내지 말고 null** |
| **ActionExecutor** | 전술 단어 → 프레임 실행, 결과 수집 | `Begin/Tick/Complete` | 벽에 몰린 후퇴 등 '물리적 상식'은 여기서 보정 |
| **FallbackController = RuleBasedBrain + AIAgentController의 bridge** | 무응답·오류·급박 상황 대응 | `TryReflex()`, `StartBridge()` | Fallback 비율을 반드시 로깅 |

### 3-3. 지금 구현된 것과 아직 아닌 것

- **구현 완료 (첨부 .cs 18개, 컴파일 검증 통과)**
  Core 3, Combat 4, Player 1, GameState 3, AI 5, Research 2
- **Phase 4 이후 추가** — `Memory/`, `LLM/` 폴더 전체.
  단, `PerceptionSystem.Memory` (IMemorySource) 와 `IAgentBrain` 이라는 **이음새를 미리 뚫어 두었으므로**
  기존 코드를 수정하지 않고 컴포넌트만 추가하면 된다.

---

## 4. LLM Prompt 설계

### 4-1. 설계 방침

1. **System Prompt는 '규칙과 물리'만, User Prompt는 '이번 순간의 사실'만.**
   System은 캐시가 잘 먹히도록 절대 바꾸지 않는다(비용·지연 감소).
2. **금지어 규칙보다 구조적 제약이 강하다.** "상상하지 마"라고 쓰는 것보다
   `available_actions`에 없는 값을 스키마가 거부하게 만드는 편이 확실하다.
3. **출력을 짧게.** 자유 서술이 길수록 지연·비용·불안정성이 모두 증가한다.
   `observation` 은 12단어 이내로 강제한다.

### 4-2. L1 Tactical — System Prompt

```text
You are the decision module of a melee combat agent in a 3D arena game.
You choose ONE high-level tactical action per call. The game engine handles all
movement, aiming, timing, animation and hit detection. You never control frames.

## GROUNDING CONTRACT (critical)
- The JSON state given in the user message is the ONLY thing that exists.
- Never invent entities, abilities, items, terrain, or opponent intentions
  that are not derivable from that state.
- If the state is ambiguous, choose a safe action. Do not speculate in `observation`.

## COMBAT PHYSICS (fixed facts about this game)
- An attack has three stages: windup (~0.35s) -> active (~0.12s) -> recovery (~0.45s).
- During your own recovery you cannot defend. The same is true for the opponent:
  `opponent_action = ATTACK_RECOVERY` is the single best moment to punish.
- Dodging grants brief invulnerability but costs stamina.
- Blocking absorbs most frontal damage but drains stamina; at 0 stamina your guard breaks
  and you are helpless for ~1.1s.
- Backpedaling is slower than advancing. Retreating near the arena edge traps you.

## ACTION SPACE
You must pick exactly one action from `available_actions`.
{{ACTION_CATALOG}}

## HOW TO DECIDE
1. Read the immediate threat: is `incoming_attack` true? Is `opening_available` true?
2. Read the pattern: what has the opponent repeated in `recent_opponent_actions`?
3. Read the resources: your stamina and hp versus theirs.
4. Prefer a plan that exploits the opponent's repeated behavior over a generically safe one.
5. Vary your approach when the same tactic has failed twice in a row.

## OUTPUT
Return ONLY a JSON object matching the given schema. No prose, no markdown fence.
`observation` must be <= 12 words and describe only what the state shows.
`duration_sec` is how long to commit to this action before re-deciding (0.3 - 1.5).
```

`{{ACTION_CATALOG}}` 는 `ActionCatalog.ToPromptCatalog()`가 런타임에 채운다.
→ 코드의 enum과 프롬프트가 **구조적으로 절대 어긋날 수 없다.**

### 4-3. L1 Tactical — User Prompt (매 호출)

```text
## STRATEGIC READ (updated every ~8s by the reflection module)
player_model: {{PLAYER_MODEL}}
plan_hint: {{PLAN_HINT}}

## LAST ACTION RESULT
{{LAST_OUTCOME}}

## CURRENT STATE
{{STATE_JSON}}

Choose one action.
```

`{{STATE_JSON}}` 예시 (`GameStateSnapshot` → 직렬화, 요청하신 키 이름으로 매핑):

```json
{
  "tick": 412,
  "ai_hp": 62, "ai_hp_max": 100, "ai_stamina": 0.41,
  "player_hp": 78, "player_hp_max": 100, "player_stamina": 0.66,
  "distance": 2.1,
  "bearing_to_player": -8.4,
  "closing_speed": 1.9,
  "distance_to_arena_edge": 3.2,
  "player_action": "ATTACK_WINDUP",
  "ai_previous_action": "STRAFE_RIGHT",
  "incoming_attack": true,
  "opening_available": false,
  "in_attack_range": true,
  "ai_low_hp": false,
  "player_low_hp": false,
  "recent_player_actions": ["APPROACH","ATTACK","ATTACK_RECOVERY","APPROACH","ATTACK_WINDUP"],
  "memory_highlights": [
    "player attacked in 4 of the last 5 exchanges",
    "player always steps forward before attacking"
  ],
  "available_actions": ["IDLE","CHASE","RETREAT","MAINTAIN_DISTANCE","STRAFE_LEFT",
                        "STRAFE_RIGHT","BLOCK","DODGE_LEFT","DODGE_RIGHT","DODGE_BACK"]
}
```

> `available_actions`에 `ATTACK`이 없는 것에 주목.
> 이 시점에 쿨다운/스태미나상 공격이 불가능하기 때문에 Perception이 아예 제거했다.
> LLM은 "공격하고 싶었는데 못 했다"는 상황 자체를 겪지 않는다.

### 4-4. 응답 스키마 (OpenAI 호환 Structured Outputs)

```json
{
  "type": "json_schema",
  "json_schema": {
    "name": "tactical_decision",
    "strict": true,
    "schema": {
      "type": "object",
      "additionalProperties": false,
      "required": ["observation","strategy","action","duration_sec","reason"],
      "properties": {
        "observation": { "type": "string", "maxLength": 90 },
        "strategy": {
          "type": "string",
          "enum": ["punish_recovery","bait_and_counter","evade_and_counter",
                   "pressure","aggressive_chase","defensive_spacing",
                   "recover_stamina","reposition","finish_pressure"]
        },
        "action": {
          "type": "string",
          "enum": ["IDLE","CHASE","RETREAT","MAINTAIN_DISTANCE","STRAFE_LEFT",
                   "STRAFE_RIGHT","DODGE_LEFT","DODGE_RIGHT","DODGE_BACK",
                   "ATTACK","BLOCK","SEARCH"]
        },
        "duration_sec": { "type": "number", "minimum": 0.3, "maximum": 1.5 },
        "target_distance": { "type": "number", "minimum": 0, "maximum": 8 },
        "reason": { "type": "string", "maxLength": 120 }
      }
    }
  }
}
```

**`strategy`도 enum으로 닫은 이유**: 자유 문자열이면 매번 다른 라벨이 나와
"전략 전환 빈도", "행동 다양성" 같은 지표를 집계할 수 없다.
연구 지표를 먼저 정하고 스키마를 거기에 맞춘 것이다.

`action`의 enum은 그 순간의 `available_actions`로 **런타임에 좁혀서 보낸다**(스키마 동적 생성).
스키마 · 프롬프트 · 검증기 3중 방어가 된다.

### 4-5. L2 Strategic Reflection — System Prompt

```text
You analyse a 1v1 melee match and produce a short strategic read of the human player.
You do NOT choose actions. You describe patterns and propose a plan in plain language.

Input: a compressed history of the last ~10 exchanges (each = one attack/defence trade).
Output JSON:
  player_model : 1-3 short factual sentences about repeated player behavior.
                 Only claim what the history supports. Say "insufficient evidence" if unsure.
  plan_hint    : ONE sentence telling the tactical module what to prioritise next.
  confidence   : 0-1.
Never mention information that is not in the history.
```

호출 시점: 8초마다 1회 + 라운드 종료 시 1회.
결과는 `OpponentModel`에 저장되어 L1 프롬프트 상단 2줄로 들어간다.
**L2가 지연되어도 게임에는 아무 영향이 없다** (오래된 read를 계속 쓰면 그만).

### 4-6. 예시 응답

```json
{
  "observation": "Player winds up again after stepping in",
  "strategy": "bait_and_counter",
  "action": "BLOCK",
  "duration_sec": 0.6,
  "target_distance": 0,
  "reason": "Player commits to a swing each approach; absorb it and punish recovery."
}
```

Unity가 하는 일: `Block()` 을 0.6초 유지 → 다음 `Capture()`에서
`opening_available=true`가 보이면 다음 결정에서 `ATTACK`이 나온다.
**"막고 → 기다리고 → 반격"이라는 시퀀스가 LLM의 한 번의 명령이 아니라
LLM ↔ 환경의 왕복으로 만들어진다.** 이것이 Agent 루프의 본질이다.

---

## 5. Agent 의사결정 루프

### 5-1. 의사코드 (실제 `AIAgentController.Update()`와 1:1 대응)

```
매 프레임:
  if (죽음) → 정지

  ① OBSERVE   obs = perception.Capture(lastAction, lastOutcome)
              └ Remember: obs.recentOpponentActions / memoryHighlights 가 여기서 채워짐

  ② ACT       if (executor 실행 중) executor.Tick(dt, obs)      ← 이전 결정을 계속 수행

  ③ REFLEX    if (반사층 ON && obs.incomingAttack && 현재 행동이 방어적이지 않음)
                 → 즉시 DODGE_BACK / BLOCK 로 교체하고 return
                 (source = Reflex 로 기록되어 나중에 분리 분석 가능)

  ④ SWAP      if (도착한 결정이 있고 && (실행 중이 아님 || 완료됨 || 현재가 bridge))
                 → 이전 결정 Finalize(=Feedback 생성) → 새 결정 Begin

  ⑤ DECIDE    if (실행 중이 아님 || 완료됨)
                 Finalize → RequestDecision(obs)
                   ├ 스로틀/중복 요청이면          → bridge 행동 (MAINTAIN_DISTANCE)
                   ├ 동기 Brain(Rule)이면          → 그 자리에서 Begin
                   └ 비동기 Brain(LLM)이면         → bridge 로 시간 벌기, 응답 오면 ④에서 교체
```

### 5-2. 각 단계의 대응 클래스

| 루프 단계 | 클래스 | 시간 |
|---|---|---|
| Observe | `PerceptionSystem.Capture` | 매 프레임 |
| Remember | `Combatant.ActionHistory` + `MemoryManager` | 상태 전이 시 |
| Understand | ContextBuilder + L1 System Prompt | 요청 시 |
| Reason | LLM (L1) / L2의 playerModel | 0.3~1.5s |
| Decide | `DecisionValidator` 통과한 `AgentDecision` | — |
| Act | `ActionExecutor.Tick` | 매 프레임, TTL 동안 |
| Feedback | `ActionExecutor.Complete` → `ActionOutcome` → `Brain.OnOutcome` | 결정 종료 시 |

### 5-3. 왜 '결정'이 루프의 단위인가

프레임 단위로 LLM에 묻는 구조는 애초에 불가능하고, 반대로 라운드 단위로 묻는 구조는
상호작용이 안 된다. 그래서 이 설계의 단위는 **결정(decision)** 이며,
결정에는 TTL이 있고, 종료 시 정확히 하나의 `ActionOutcome`이 생긴다.

이 1:1 대응 덕분에 로그가 곧 분석 단위가 된다.
`decision` 라인 수 = 판단 횟수, `outcome` 라인 = 그 판단의 결과.
평가 지표(9장)가 전부 이 두 줄에서 계산된다.

---

## 6. Unity ↔ LLM 통신

### 6-1. 전체 방침

- **UnityWebRequest + async/await** (`UniTask` 권장, 없으면 커스텀 awaiter).
  코루틴도 가능하지만 취소·타임아웃·예외 처리를 async가 훨씬 깔끔하게 한다.
- **Newtonsoft.Json (com.unity.nuget.newtonsoft-json)** 사용.
  `JsonUtility`는 Dictionary/중첩 배열/nullable을 못 다뤄 프롬프트 조립에 부적합하다.
- **API 키를 클라이언트에 넣지 않는다.** 실험 빌드를 배포하는 순간 키가 유출된다.
  로컬 프록시(FastAPI 30줄)나 Ollama 로컬 엔드포인트를 사용한다.

### 6-2. 클라이언트 골격 (Phase 4에 이 형태로 구현)

```csharp
// Assets/Scripts/LLM/ILLMProvider.cs
public interface ILLMProvider
{
    Task<string> CompleteAsync(LLMRequest request, CancellationToken ct);
}

// Assets/Scripts/LLM/OpenAICompatibleClient.cs  (요지)
public class OpenAICompatibleClient : ILLMProvider
{
    private readonly LLMSettings _s;   // endpoint, model, temperature, timeoutMs, maxRetries

    public async Task<string> CompleteAsync(LLMRequest req, CancellationToken ct)
    {
        Exception last = null;
        for (int attempt = 0; attempt <= _s.maxRetries; attempt++)
        {
            using var www = new UnityWebRequest(_s.endpoint, "POST");
            byte[] body = Encoding.UTF8.GetBytes(BuildBody(req));
            www.uploadHandler   = new UploadHandlerRaw(body);
            www.downloadHandler = new DownloadHandlerBuffer();
            www.SetRequestHeader("Content-Type", "application/json");
            if (!string.IsNullOrEmpty(_s.apiKey))
                www.SetRequestHeader("Authorization", $"Bearer {_s.apiKey}");
            www.timeout = Mathf.CeilToInt(_s.timeoutMs / 1000f);

            var op = www.SendWebRequest();
            while (!op.isDone)
            {
                if (ct.IsCancellationRequested) { www.Abort(); ct.ThrowIfCancellationRequested(); }
                await Task.Yield();               // 메인 스레드를 막지 않는다
            }

            if (www.result == UnityWebRequest.Result.Success)
                return ExtractContent(www.downloadHandler.text);

            last = new Exception($"{www.responseCode} {www.error}");

            bool retryable = www.responseCode == 429 || www.responseCode >= 500 ||
                             www.result == UnityWebRequest.Result.ConnectionError;
            if (!retryable) break;

            // 지수 백오프 + 지터. 단, 게임 한 판보다 길게 기다리지 않는다.
            float delay = Mathf.Min(0.15f * Mathf.Pow(2, attempt) + UnityEngine.Random.value * 0.1f, 1.0f);
            await Task.Delay(TimeSpan.FromSeconds(delay), ct);
        }
        throw last ?? new Exception("LLM request failed");
    }
}
```

### 6-3. 중복 요청 방지와 최신성

```csharp
// LLMRequestQueue: "가장 최근 요청 1건만 유효" 정책
private CancellationTokenSource _cts;
private int _generation;

public async void Request(GameStateSnapshot obs, Action<AgentDecision> cb)
{
    if (IsBusy) return;                       // ① 실행 중 중복 요청 차단
    _cts?.Cancel(); _cts = new CancellationTokenSource();
    int gen = ++_generation;
    IsBusy = true;
    try
    {
        string raw = await _provider.CompleteAsync(_builder.BuildTactical(obs), _cts.Token);
        if (gen != _generation) return;       // ② 뒤늦게 온 응답은 폐기 (stale)
        cb(_validator.Validate(raw, obs));    // ③ 검증 실패 시 null → 호출자가 Fallback
    }
    catch (OperationCanceledException) { /* 라운드 리셋 등 */ }
    catch (Exception e) { Debug.LogWarning($"[LLM] {e.Message}"); cb(null); }
    finally { if (gen == _generation) IsBusy = false; }
}
```

`AIAgentController` 쪽에도 `_requestId` 세대 번호가 이미 있어 **이중으로** 스테일 응답을 막는다.

### 6-4. 검증기 (환각의 마지막 방벽)

```csharp
public AgentDecision Validate(string rawJson, GameStateSnapshot obs)
{
    if (string.IsNullOrWhiteSpace(rawJson)) return null;
    rawJson = StripCodeFence(rawJson);                       // ```json 방어
    if (!TryDeserialize(rawJson, out DecisionDto dto)) return null;
    if (!ActionCatalog.TryParse(dto.action, out var action)) return null;
    if (!obs.availableActions.Contains(action)) return null; // ★ 가장 중요한 한 줄
    return new AgentDecision {
        action = action,
        strategy = string.IsNullOrEmpty(dto.strategy) ? "unspecified" : dto.strategy,
        durationSec = Mathf.Clamp(dto.duration_sec, 0.3f, 1.5f),
        targetDistance = Mathf.Clamp(dto.target_distance, 0f, 8f),
        observation = Truncate(dto.observation, 90),
        reason = Truncate(dto.reason, 120),
        source = DecisionSource.LLM
    };
}
```

**검증 실패 시 값을 보정하지 않고 `null`을 반환한다.**
"대충 고쳐서 쓰기"를 허용하면 LLM 품질 문제가 로그에서 사라져 버려
"우리 에이전트는 잘 동작한다"는 착각을 만든다. 실패는 실패로 세야 한다.

### 6-5. 장애 대응 매트릭스

| 상황 | 감지 | 대응 | 로그 |
|---|---|---|---|
| 응답 지연 | TTL 만료 | bridge 행동 (MAINTAIN_DISTANCE) | `source=Fallback` |
| 타임아웃 | `www.timeout` | 재시도 없이 즉시 Fallback | `source=Fallback` |
| 429 / 5xx | responseCode | 지수 백오프 재시도 (최대 2회, 총 1초 이내) | `retry_count` |
| JSON 파싱 실패 | 검증기 | Fallback | `invalid_json` |
| enum 밖 행동 | 검증기 | Fallback | `invalid_action` |
| 불가능한 행동 | `availableActions` 미포함 | Fallback | `unavailable_action` |
| 서버 완전 다운 | 연속 실패 3회 | `SwapBrain(RuleBasedBrain)` 후 30초 뒤 복귀 시도 | `llm_circuit_open` |

마지막 행이 **서킷 브레이커**다. 이게 없으면 서버가 죽었을 때 매 결정마다
타임아웃을 기다리며 에이전트가 계속 bridge만 하는 상태가 된다.

### 6-6. 지연 예산

| 구간 | 목표 |
|---|---|
| Perception + Context 조립 | < 2 ms |
| L1 LLM 왕복 | 300 ~ 800 ms (소형 모델 / 로컬 Ollama면 100~300ms) |
| 검증 + 적용 | < 1 ms |
| **체감 결정 주기** | **0.4 ~ 1.0 s** |

전투 한 번의 교전(선딜 0.35 + 후딜 0.45 ≈ 0.8초)과 같은 스케일이므로
**LLM이 교전 1회당 1번 판단하는 리듬**이 된다. 전투 파라미터(`CombatStats`)를
이 지연에 맞춰 설계한 것이지, 그 반대가 아니다.
→ 지연이 큰 모델을 쓸 거라면 `attackWindup/Recovery`를 늘려 리듬을 맞춘다.

---

## 7. LLM의 판단과 Unity 실행의 분리

### 7-1. 경계선

```
LLM이 말할 수 있는 전부:   ATTACK · DODGE_LEFT · DODGE_RIGHT · DODGE_BACK · BLOCK
                          CHASE · RETREAT · STRAFE_LEFT · STRAFE_RIGHT
                          MAINTAIN_DISTANCE · SEARCH · IDLE
                          (+ strategy, duration_sec, target_distance)

Unity가 전부 책임지는 것:  경로·가속·회전·애니메이션 전이·무적 프레임 타이밍
                          충돌·판정 각도·데미지 계산·스태미나·가드 브레이크
                          벽 회피·거리 밴드 유지·공격 사거리 진입
```

### 7-2. 구체적 변환 예 (실제 `ActionExecutor` 동작)

| LLM 출력 | Unity 실행 |
|---|---|
| `ATTACK` | 사거리 밖이면 `SetMoveCommand(toOpponent)` → 사거리 진입 시 `Stop()` → `TryAttack()` → windup/active/recovery 코루틴 → `OnAttackResolved(Hit/Blocked/Evaded)` |
| `DODGE_LEFT` | `TryDodge(-transform.right)` → 스태미나 차감 → 무적 5~60% 구간 → `AddImpulse` 대시 → 쿨다운 |
| `MAINTAIN_DISTANCE, target=3.5` | 거리 > 4.0 접근 / < 3.0 후퇴 / 그 사이 정지, 항상 상대 주시 |
| `RETREAT` (벽 근처) | **아레나 경계 1.5m 이내면 자동으로 STRAFE로 대체** ← 물리적 상식은 코드가 보장 |
| `STRAFE_RIGHT` | 접선 벡터 + 반경 보정으로 원운동 (거리 유지하며 각 만들기) |

마지막 두 줄이 중요하다. **"벽에 몰렸는데 계속 뒤로 가는 바보 같은 AI"를 프롬프트로 고치려 하면 안 된다.**
그건 판단이 아니라 물리 상식이고, 코드가 보장해야 안정적이다.
LLM에게는 "왜 지금 물러나야 하는가"만 맡긴다.

### 7-3. 이 분리가 연구에서 갖는 의미

실행 계층이 두 에이전트에서 **완전히 동일한 코드**이므로,
Agent A와 Agent B의 성능/체감 차이는 오직 `IAgentBrain` 한 곳에서 나온다.
즉 **독립변수의 조작 지점이 코드 상에서 물리적으로 한 파일에 격리되어 있다.**
이것은 실험 설계에서 매우 강한 내적 타당도 근거가 된다.

---

## 8. Rule-Based AI vs Generative AI Agent 비교 구조

### 8-1. 조건 설계 (3조건 권장)

| 조건 | Brain | L2 Reflection | Memory | 목적 |
|---|---|---|---|---|
| **A** | `RuleBasedBrain` | — | — | 베이스라인 |
| **B** | `LLMBrain` | ON | ON | 완전한 생성형 에이전트 |
| **B⁻** (ablation) | `LLMBrain` | **OFF** | **OFF** (현재 프레임만) | "맥락 이해"의 기여분 분리 |

A vs B만 비교하면 "LLM이 좋더라"까지밖에 못 말한다.
**B⁻를 넣어야 "좋아진 이유가 맥락 이해·기억 때문"이라고 말할 수 있고**,
그것이 곧 연구 질문("상황 맥락 이해가 상호작용 경험에 미치는 영향")과 정확히 일치한다.

### 8-2. Prefab 구성

세 조건의 프리팹은 **컴포넌트 하나만 다르다.**

```
Agent_*.prefab
├── CharacterController
├── Health              (CombatStats_Shared)   ← 동일
├── CharacterMotor                             ← 동일
├── CombatController    (CombatStats_Shared)   ← 동일
├── Combatant           (side = AgentA/AgentB) ← 동일
├── PerceptionSystem    (동일 설정)             ← 동일
├── ActionExecutor      (동일 설정)             ← 동일
├── AIAgentController
│     primaryBrain  = ★ RuleBasedBrain / LLMBrain
│     fallbackBrain = RuleBasedBrain (공통)
│     minDecisionInterval / enableReflexLayer  ← 동일
└── ★ RuleBasedBrain  또는  LLMBrain(+ContextBuilder, LLMClient)
```

### 8-3. 통제해야 할 변인

| 범주 | 통제 항목 | 구현상 보장 방법 |
|---|---|---|
| **능력** | HP, 데미지, 사거리, 이동속도, 회피거리, 스태미나 | `CombatStats_Shared.asset` **한 장**을 Player·A·B가 공유 |
| **지각** | 시야각, 사거리, 관측 노이즈, 메모리 윈도우 | `PerceptionSystem` 인스펙터 값 동일. 프리팹 variant로 강제 |
| **행동 공간** | 사용 가능한 행동 12종 | `AgentActionType` 단일 enum |
| **실행** | 이동·공격 실행 로직 | `ActionExecutor` 동일 코드·동일 파라미터 |
| **의사결정 주기** | 결정 빈도 | `minDecisionInterval` 동일 |
| **반응 지연** ★ | Rule은 0ms, LLM은 500ms → **교란변수** | `RuleBasedBrain.simulatedLatencyMs` 로 LLM 실측 평균에 맞춤 |
| **반사 능력** ★ | 반사층이 켜져 있으면 판단 차이가 가려짐 | `enableReflexLayer` 두 조건 동일 (실험 기본값 OFF) |
| **난이도 적응** | 동적 난이도 조절 금지 | 구현하지 않음 |
| **환경** | 아레나 크기, 시작 위치, 라운드 길이 | `MatchManager.Spawn` 고정 |
| **순서** | 학습 효과·피로 | 라틴방격 카운터밸런싱 + 조건 간 2분 휴식 |
| **기대 효과** | "AI가 똑똑하다"는 사전 정보 | 조건 라벨 은폐(맹검). HUD OFF. 조건명은 "Agent 1/2/3" |
| **플레이 숙련** | 조작 미숙 | 본 실험 전 2분 튜토리얼 + 연습 라운드 1회(분석 제외) |

★ 표시 두 개가 초보 연구에서 가장 자주 놓치는 항목이다.
LLM은 느리다 → 사람이 "느리다"를 "생각이 깊다"로도, "멍청하다"로도 해석할 수 있다.
지연을 통제하지 않으면 **무엇을 측정한 것인지 알 수 없는 실험**이 된다.

### 8-4. 승패는 종속변수가 아니다

강한 AI를 만드는 것이 목표가 아니므로(제약 5), **승률은 오히려 통제 대상**에 가깝다.
승률이 조건 간에 크게 차이 나면 "지능적으로 느꼈다"가 "이겨서 좋았다/져서 싫었다"와
교락(confound)된다. 파일럿에서 승률을 40~60% 대역으로 맞추도록
`CombatStats`나 규칙 파라미터를 조정한 뒤 본 실험에 들어가는 것을 권한다.

---

## 9. 연구 평가 방법

### 9-1. 행동 로그 기반 객관 지표 (EpisodeLogger의 `decision`/`outcome` 라인에서 계산)

| 지표 | 정의 | 계산식 |
|---|---|---|
| **행동 다양성** | 행동 분포의 엔트로피 | H = −Σ p(a) log p(a), a ∈ 12행동. 정규화 H/log(12) |
| **전략 다양성** | strategy 라벨 분포 엔트로피 | 위와 동일 (strategy enum 9종) |
| **행동 시퀀스 다양성** | 반복적 패턴 정도 | distinct 3-gram 수 / 전체 3-gram 수 |
| **적응성 (핵심)** | 플레이어 스타일에 따른 반응 변화 | Δ = P(방어군 \| 플레이어 공격적) − P(방어군 \| 플레이어 소극적). 클수록 적응적 |
| **패턴 대응 지연** | 플레이어가 같은 행동 반복 시작 → AI가 대응 전략으로 바꾸기까지 | 교전 횟수 (median) |
| **의사결정 일관성** | 유사 상태에서 유사 결정을 하는가 | 상태를 (거리, hp비, 스태미나, 상대행동)로 k-means 군집화 후, 군집 내 행동 엔트로피. 낮을수록 일관 |
| **비합리 결정률** | 명백히 나쁜 선택 비율 | 예: `incoming_attack=true`인데 `ATTACK` 선택한 비율 |
| **근거-행동 정합성** | reason과 action이 일치하는가 | LLM-as-judge 또는 2인 코더 수동 코딩, Cohen's κ 보고 |
| **LLM 통제 비율** ★ | 실제로 LLM이 정한 시간 비율 | Σ(source=LLM 결정 duration) / 총 라운드 시간 |
| **Fallback률 / 평균 지연** | 시스템 건전성 | source 분포, latency_ms 분포 (p50/p95) |

★ **LLM 통제 비율은 반드시 보고해야 한다.**
이게 40%라면 "생성형 에이전트의 효과"라고 주장한 것의 절반 이상이
사실은 Fallback 규칙의 효과다. 리뷰어가 가장 먼저 물어볼 지점이다.

### 9-1-1. 적응성을 '관찰'에서 '수치'로 — `Tools/analyze_adaptation.py`

위 표의 **적응성**은 이 연구의 핵심 주장이면서 동시에 가장 반박당하기 쉬운 지점이다.
문제는 이것이다:

> 전략을 자주 바꾸는 에이전트는, 플레이어가 무엇을 하든 '반응한 것처럼' 보인다.

플레이 중에 "플레이어가 공격을 반복하니까 전략이 바뀌더라"를 눈으로 확인하는 것은
가설의 출발점이지 근거가 아니다. 근거가 되려면 두 값을 비교해야 한다.

- 기저 전환율 `P(전략 전환)`
- 조건부 전환율 `P(전략 전환 | 플레이어가 공격을 반복 중)`

두 값이 같으면 그 에이전트는 반응한 것이 아니라 그냥 자주 바뀌는 것이다.

이를 위해 `decision` 로그에 **결정이 조건으로 삼은 상황**(`DecisionContext`)을 함께 남긴다.
`opp_attack_ratio`, `prev_strategy`, `distance`, `in_range`, `hp_advantage` 등이며,
**요청 시점**에 얼려서 붙인다 — 프리페치 때문에 결정이 적용되는 시점의 상태는
모델이 실제로 본 상태가 아니기 때문이다. 이 구분을 빠뜨리면 로그의 '패턴'과 '전략'이
서로 다른 순간의 것이 되어 분석 전체가 무의미해진다.

**유의성 검정에 카이제곱을 쓰지 않는다.** 결정들은 독립 표본이 아니다. 인접 결정은
강하게 상관되어 있고(한 전략이 여러 결정에 걸쳐 유지된다), 플레이어의 공격 패턴도
구간을 이루며 이어진다. 독립을 가정하는 카이제곱은 이런 자기상관 계열에서 p값을
심하게 과소평가한다. 대신 **순환 이동(circular shift) 순열검정**을 쓴다. 두 계열의
내부 시간 구조는 그대로 두고 서로의 정렬만 깨뜨리므로,
"이 정도 연관은 우연히도 나오는가"에 대한 정직한 귀무분포가 된다.

```
python Tools/analyze_adaptation.py <episodes 폴더> --threshold 0.5
```

출력에서 반드시 함께 읽어야 할 두 가지:

1. **전략 유지 구간의 중앙값이 1이면**, 검정 결과가 유의하더라도 그건 적응이 아니라
   동요(churn)다. 이 경우 유지 시간을 먼저 고쳐야 하며, 논문에도 함께 보고해야 한다.
2. **LLM 통제 비율이 70% 미만이면**, 관측된 적응의 상당 부분이 Fallback 규칙의
   결과일 수 있다. 적응성 수치는 항상 통제 비율과 나란히 제시한다.

그리고 이 검정이 말해 주는 것은 **연관이지 인과가 아니다.** 인과를 주장하려면
플레이어 행동을 실험자가 조작하는 조건(예: 스크립트된 봇이 30초간 공격만 반복)이
필요하다. 조건 B(생성형)와 조건 A(규칙)에 같은 조작을 가하고 Δ를 비교하는 것이
가장 깔끔한 설계다 — 규칙 에이전트는 설계상 패턴을 해석하지 않으므로
Δ_A ≈ 0 이 예측되고, 그것이 바로 대비점이다.

### 9-2. 주관 지표 (검증된 척도 사용 권장)

| 구성개념 | 척도 |
|---|---|
| 지각된 지능성 | **Godspeed** Perceived Intelligence 하위척도 (5문항, 의미변별) |
| 자연스러움 / 의인화 | Godspeed Anthropomorphism, Animacy |
| 플레이어 경험 | **PXI (Player Experience Inventory)** 또는 **GEQ** 핵심모듈 |
| 몰입·재미 | **IMI** Interest/Enjoyment 하위척도 |
| 예측 가능성 | 자체 문항 3~4개 (예: "상대의 다음 행동을 예상할 수 있었다") 5점 리커트 |
| 공정감 | 자체 문항 (승패 교락 확인용 공변량) |
| 자유 응답 | "상대가 당신에게 맞춰 전략을 바꿨다고 느낀 순간이 있었나요?" |

### 9-3. HCI 실험 설계안

**연구 질문**
RQ1. 생성형 AI 기반 의사결정은 플레이어가 지각하는 AI의 지능성·자연스러움을 변화시키는가?
RQ2. 그 변화는 '맥락 이해와 기억' 때문인가(B vs B⁻), 아니면 단순한 행동 다양성 때문인가?
RQ3. AI의 객관적 적응성(로그 지표)과 플레이어의 주관적 지각은 상관되는가?

**설계**: 피험자 내(within-subject) 3조건, 라틴방격 카운터밸런싱, 맹검
**표본**: 파일럿 8명 → 본 실험 24~36명 (3조건 반복측정, 중간 효과크기 f=0.25 기준 α=.05, 1−β=.80 → 약 28명)
**절차**: 사전설문(게임 경험) → 튜토리얼 2분 → 연습 1라운드(분석 제외) → [조건 X 3라운드 → 설문] ×3 → 사후 인터뷰 10분

| 변인 | 내용 |
|---|---|
| **독립변수 (조작)** | Agent 유형: A(Rule) / B(Generative full) / B⁻(Generative, no context·no memory) |
| **종속변수 (주관)** | 지각된 지능성, 자연스러움, 예측가능성, 몰입, 재미, 선호도 |
| **종속변수 (객관)** | 행동 엔트로피, 적응성 Δ, 패턴 대응 지연, 일관성, 비합리 결정률 |
| **통제변수** | 8-3 표 전체 (능력치, 지각, 실행, 결정주기, **응답지연**, **반사층**, 아레나, 순서, 승률 대역) |
| **공변량** | 게임 숙련도(사전설문), 라운드 승패, 플레이어 공격성(로그에서 산출) |
| **분석** | 반복측정 ANOVA (또는 정규성 위배 시 Friedman), 사후 Bonferroni. RQ3는 Spearman 상관. 승패는 공변량(ANCOVA) |

**추가로 강력한 분석 한 가지**
피험자별로 "플레이어 공격성 지수"를 로그에서 계산하고,
그것과 "AI의 방어적 행동 비율"의 **개인 내 상관**을 조건별로 비교한다.
B에서만 이 상관이 유의하게 나타난다면, 그것이 곧
**"AI가 이 사람에게 맞춰 변했다"는 정량적 증거**다. 설문보다 설득력이 높다.

### 9-4. 확장 경로

- 반복 플레이에서의 전략 변화 → 라운드 인덱스를 요인으로 추가한 2-way RM-ANOVA
- Embodied AI / XR → Perception 계층만 교체(시야·근접성·시선)하고 상위는 그대로 재사용
- Explainable Agent → LLM의 `reason`을 플레이어에게 노출하는 조건 추가
  ("설명이 지각된 지능성에 미치는 영향")

---

## 10. 구현 우선순위 (Phase 1 → 8)

> 원칙: **매 Phase가 끝날 때마다 반드시 Unity에서 플레이 가능해야 한다.**
> "다 만들고 나서 돌려보기"는 이런 시스템에서 거의 항상 실패한다.

### Phase 1 — 기본 전투 시스템 ✅ (코드 제공 완료)

- **목표**: 사람 둘이 붙어도 재미있을 만큼의 전투 리듬을 먼저 만든다
- **스크립트**: `CombatStats`, `Health`, `CharacterMotor`, `CombatController`, `Combatant`, `PlayerInputController`, `GameStateManager`, `MatchManager`
- **순서**: CombatStats 에셋 생성 → Player 프리팹(Motor+Health+Combat+Combatant+Input) → 더미 표적 → 공격 판정 확인 → 회피 무적 확인 → 가드/가드브레이크 확인 → MatchManager 라운드 리셋
- **완료 기준**
  - [ ] 공격의 선딜/후딜이 눈에 보이고, 후딜 중에는 방어가 불가능하다
  - [ ] 회피 무적으로 공격을 흘릴 수 있다 (`OnEvadedAttack` 로그 확인)
  - [ ] 스태미나가 바닥나면 가드가 깨진다
  - [ ] 죽으면 라운드가 리셋되고 상태가 완전히 초기화된다
  - **★ 가장 중요**: 후딜(0.45s)이 "반격할 만한 빈틈"으로 체감되는가.
    이게 안 되면 LLM이 아무리 똑똑해도 보여줄 무대가 없다. 여기서 충분히 튜닝할 것.

### Phase 2 — Rule-Based AI ✅ (코드 제공 완료)

- **목표**: Agent A 완성 + **모든 상위 계층이 꽂힐 배관 완성**
- **스크립트**: `AgentAction`, `ActionCatalog`, `GameStateSnapshot`, `IAgentBrain`, `PerceptionSystem`, `ActionExecutor`, `AIAgentController`, `RuleBasedBrain`, `AgentDebugHUD`
- **순서**: enum/계약 정의 → Perception → Executor(행동 1개씩 검증) → Controller 루프 → RuleBasedBrain → HUD로 결정 흐름 확인
- **완료 기준**
  - [ ] AI가 접근·공격·회피·가드·이격을 상황에 따라 수행한다
  - [ ] HUD에 결정(strategy/action/source)이 실시간으로 흐른다
  - [ ] 사람이 상대해서 "이길 수는 있는데 만만하지는 않다" 수준
  - [ ] `ActionExecutor`가 12개 행동을 전부 정상 실행한다 (하나씩 강제 주입해 확인)

> **왜 GameState/Perception이 Phase 3이 아니라 여기 들어왔는가**
> 원래 계획은 Phase 3이었지만, Rule AI를 `GameStateSnapshot` 없이 만들면
> 나중에 LLM Agent와 **입력이 달라져 실험 통제가 깨진다.**
> 그래서 Rule AI도 처음부터 LLM과 똑같은 스냅샷만 보도록 설계했다.
> Phase 3은 이제 "확장·검증"이 된다. 아래 참조.

### Phase 3 — Game State / Perception 심화

- **목표**: 스냅샷이 LLM에게 넘길 만큼 정확하고 충분한지 검증
- **작업**
  - `incomingAttack` / `openingAvailable` 플래그의 정밀도·재현율 측정
    (수동 라벨링 30건 vs 자동 플래그 비교 — 여기가 부정확하면 LLM이 아무리 똑똑해도 소용없다)
  - 시야 제약(`useFieldOfView`) 켜고 `SEARCH` 동작 검증
  - `GameStateSnapshot` → JSON 직렬화기 작성 + 토큰 수 측정 (목표 400 토큰 이하)
  - Edit Mode 테스트: "이 스냅샷이면 Rule Brain은 반드시 X를 반환한다" 10케이스
- **완료 기준**
  - [ ] 스냅샷 JSON을 사람이 읽고 상황을 정확히 재구성할 수 있다
  - [ ] 1회 직렬화 < 0.5ms, < 400 토큰
  - [ ] 자동 플래그와 수동 라벨의 일치율 > 90%

### Phase 4 — LLM 연결 (L1 Tactical)

- **목표**: LLM이 실제로 행동을 정하고, 죽어도 게임은 안 죽는다
- **스크립트**: `LLMSettings`(SO), `ILLMProvider`, `OpenAICompatibleClient`, `PromptTemplates`, `ContextBuilder`(메모리 없는 버전), `DecisionSchema`, `DecisionValidator`, `LLMRequestQueue`, `LLMBrain`
- **순서**
  1. 로컬 프록시/Ollama로 엔드포인트 먼저 확보 (키를 클라이언트에 넣지 않는다)
  2. 에디터 전용 테스트 창에서 **게임 없이** 프롬프트→응답 왕복부터 확인
  3. Validator를 먼저 작성 (잘못된 응답을 일부러 넣어 6종 실패 케이스 통과 확인)
  4. `LLMBrain`을 `AIAgentController.primaryBrain`에 연결, fallback은 RuleBasedBrain
  5. 지연·실패를 인위적으로 주입해(200ms/1500ms/타임아웃/500오류) bridge 동작 확인
- **완료 기준**
  - [ ] LLM이 정한 행동으로 AI가 싸운다 (HUD의 source가 LLM)
  - [ ] 네트워크 케이블을 뽑아도 게임이 끊기지 않고 Rule로 계속 싸운다
  - [ ] 잘못된 JSON·불가능한 행동이 100% 차단된다
  - [ ] p95 지연 < 1.2s, LLM 통제 비율 > 70%
  - **★ 이 시점에서 반드시 확인**: LLM 없이(항상 Fallback) 돌렸을 때와
    체감 차이가 있는가? 없다면 프롬프트나 상태 표현이 부족한 것이지
    "LLM이 원래 그런 것"이 아니다.

### Phase 5 — Memory

- **목표**: 현재 프레임이 아니라 '최근 상호작용'을 근거로 판단
- **스크립트**: `ExchangeRecord`, `MemoryManager`(IMemorySource), `OpponentModel`
- **설계**
  - 기록 단위는 프레임이 아니라 **교전(exchange)**: 한쪽이 공격을 시작해 결과가 확정될 때까지
  - 링버퍼 8~12개. 그 이상은 토큰만 먹고 판단을 흐린다
  - `FillHighlights()`가 만드는 문장은 **집계된 사실**만:
    "player attacked in 4 of last 5 exchanges", "player dodged left 3 times in a row",
    "your BLOCK failed twice against this player"
- **완료 기준**
  - [ ] 플레이어가 같은 공격을 5번 반복하면 highlights에 그 사실이 뜬다
  - [ ] highlights 유무에 따라 LLM의 선택이 실제로 달라진다 (A/B로 30회 비교)
  - [ ] 메모리 관련 추가 토큰 < 120

### Phase 6 — Context-aware Decision Making (L2 Reflection)

- **목표**: 같은 상태에서도 맥락에 따라 다른 전략이 나오는 단계 (예시 4의 구현)
- **스크립트**: `ReflectionService`, `ContextBuilder` 확장(playerModel/planHint 주입)
- **순서**: 8초 주기 비동기 호출 → OpponentModel 갱신 → L1 프롬프트 상단 2줄 주입 → 라운드 종료 시 1회 요약
- **완료 기준**
  - [ ] **동일한 (거리, HP, 상대행동) 상태에서 서로 다른 전략이 관측된다** ← 핵심
  - [ ] playerModel 문장이 실제 플레이 패턴과 일치한다 (수동 검수 20건 중 15건 이상)
  - [ ] L2 호출이 지연되거나 실패해도 L1은 정상 동작한다
  - [ ] 라운드 2가 라운드 1과 전략 분포가 다르다 (χ² 검정)

### Phase 7 — Fallback / 안정화

- **목표**: 실험 참가자 앞에서 30분 연속으로 돌려도 안 깨진다
- **작업**
  - 서킷 브레이커(연속 실패 3회 → Rule 전환 → 30초 후 복귀)
  - 결정 캐싱: 스냅샷을 (거리 구간 × HP 구간 × 상대행동)으로 이산화해 해시, 5초 내 동일 상황이면 재사용
  - 토큰/비용 카운터, 요청률 상한
  - 라운드 리셋 시 진행 중 요청 취소 확인 (`_requestId` 세대 무효화)
  - 30분 연속 자동 플레이 (AI vs AI) 부하 테스트, 메모리 릭 확인
- **완료 기준**
  - [ ] 30분 무중단, GC Alloc 프레임당 < 1KB
  - [ ] 예외 발생 0건, Fallback률 < 10%
  - [ ] 라운드 간 상태 오염 없음 (라운드 1의 메모리가 라운드 2에 새지 않음)

### Phase 8 — 비교 실험

- **목표**: A / B / B⁻ 조건을 같은 빌드에서 전환하며 데이터 수집
- **스크립트**: `ExperimentRunner`(조건 순서 배정, 참가자 ID, 로그 파일 분리), 분석용 Python 노트북
- **작업**
  - `CombatStats_Shared` 공유 검증 (프리팹 3개가 같은 에셋을 참조하는지 자동 검사)
  - `RuleBasedBrain.simulatedLatencyMs` = Phase 4에서 측정한 LLM 평균 지연으로 설정
  - `enableReflexLayer` 세 조건 동일 확인
  - 파일럿 8명 → 승률 40~60% 대역으로 파라미터 조정 → 본 실험
  - JSONL → pandas 분석 파이프라인 (9-1 지표 자동 산출)
- **완료 기준**
  - [ ] 조건 전환이 재시작 없이 동작하고, 로그가 조건별로 분리 저장된다
  - [ ] 자동 검사 스크립트가 통제변인 위반을 0건으로 보고한다
  - [ ] 9-1의 지표가 로그에서 자동 계산된다
  - [ ] 파일럿 데이터로 예상 효과 크기를 산출했다

---

## 11. Unity 셋업 가이드 (Phase 1~2를 지금 바로 실행)

### 11-1. 환경

- Unity **2022.3 LTS ~ Unity 6.x** (버전 의존 API를 쓰지 않으므로 별도 설정 불필요)
- **Input 설정은 건드릴 필요 없다.** `InputCompat`이 Legacy Input Manager와
  New Input System 양쪽을 `#if ENABLE_INPUT_SYSTEM`으로 흡수한다.
  New Input System 쪽은 `.inputactions` 에셋 없이 저수준 디바이스 API만 쓰므로
  참가자 PC마다 에셋 임포트 상태가 달라질 여지도 없다.
  실행 시 콘솔의 `[PlayerInput] backend = ...` 로 어느 쪽이 쓰이는지 확인할 수 있다.
- 스크립트를 `Assets/Scripts/` 아래 폴더 구조 그대로 복사

### 11-2. 씬 구성 — 자동 (권장)

스크립트를 넣고 컴파일이 끝나면 상단 메뉴에

**`AIvsPlayer` → `Build Sandbox Scene (Phase 1-2)`**

가 생긴다. 이걸 누르면 아래 11-3의 모든 단계가 한 번에 처리된다.

- `Fighter` 레이어 자동 생성
- `Assets/ScriptableObjects/CombatStats_Shared.asset` 자동 생성 (Player·Agent 공유)
- Ground / ArenaCenter / Spawn 2개 / 카메라 / 조명
- Player (파란색) + Agent_RuleBased (빨간색), 정면 표식 큐브 포함
- Managers (GameStateManager, MatchManager, EpisodeLogger, AgentDebugHUD)
- **인스펙터 참조 30여 개 전부 자동 연결**

> 이건 편의 기능이 아니라 **재현성 장치**다. 실험 조건마다 사람이 손으로 씬을 만들면
> "씬 세팅 차이"가 교란변수가 된다. 씬 구성을 코드로 고정하면 그 변수가 사라진다.
> Phase 8에서 조건별 씬을 만들 때 이 스크립트를 복제해 쓰면 된다.

새 씬(File → New Scene → Basic)에서 실행하는 것을 권장한다.
실행 후 **Play → F1**로 HUD를 켜면 결정 흐름이 보인다.

### 11-3. 씬 구성 순서 — 수동 (자동 생성이 실패하거나 구조를 이해하고 싶을 때)

1. **Layer 생성**: `Fighter` 레이어 추가
2. **CombatStats 에셋**: `Assets/ScriptableObjects/` 우클릭 → Create → AIvsPlayer → Combat Stats
   → 이름 `CombatStats_Shared` (★ 이 한 장만 만들고 모두가 공유)
3. **Arena**: Plane (Scale 5,1,5) + 빈 오브젝트 `ArenaCenter`
4. **Player 오브젝트** (Capsule, Layer = Fighter)
   - `CharacterController`
   - `CharacterMotor`
   - `Health` (stats = CombatStats_Shared)
   - `CombatController` (stats = Shared, attackOrigin = 자기 자신 또는 앞쪽 빈 오브젝트, targetMask = **Fighter**)
   - `Combatant` (side = Player)
   - `PlayerInputController`
5. **Agent 오브젝트** (Capsule, Layer = Fighter) — 4번과 동일 + 아래 추가
   - `PerceptionSystem`
   - `ActionExecutor`
   - `RuleBasedBrain`
   - `AIAgentController` (primaryBrain = RuleBasedBrain, fallbackBrain = 같은 RuleBasedBrain)
   - `Combatant` (side = AgentA)
6. **Managers** 빈 오브젝트
   - `GameStateManager` (arenaCenter, player, agent 할당, arenaRadius = 12)
   - `MatchManager` (gameState/player/agent/spawn 할당, conditionLabel = `A_rule`)
   - `EpisodeLogger` (match, agentController 할당)
   - `AgentDebugHUD` (agentController, perception, match 할당)
7. **Spawn**: 빈 오브젝트 2개를 서로 6m 떨어뜨려 배치 → MatchManager.Spawn에 할당
8. **카메라**: Agent와 Player 중간을 비추는 고정 카메라 또는 간단한 추적 카메라

### 11-4. 조작

| 키 | 동작 |
|---|---|
| WASD | 이동 (항상 상대를 바라봄 = 록온) |
| 마우스 좌클릭 | 공격 |
| 마우스 우클릭 | 가드 (홀드) |
| Space | 회피 (이동 방향으로, 없으면 뒤로) |
| F1 | 디버그 HUD 토글 |

### 11-5. 첫 실행 시 확인할 것

1. HUD에 `DECISION [Rule] strategy/action`이 계속 흐르는가
2. 가만히 서 있으면 AI가 접근해 공격하는가
3. 공격 직후(후딜) AI가 반격당하는 그림이 나오는가
4. `Application.persistentDataPath/episodes/` 에 `.jsonl`이 쌓이는가

> **튜닝 팁**: 처음에는 `attackRecovery`를 0.6~0.7로 크게 잡아 빈틈을 과장해 보라.
> 전략이 눈에 보이기 시작하면 그때 줄인다.

---

## 11-6. Phase 4 실행 가이드 — 로컬 Ollama 연결

### 1) Ollama 준비 (Unity 밖)

**Windows 설치** — 셋 중 하나 (Windows 10 이상 필요)

```powershell
# 방법 A: PowerShell 한 줄 (권장)
irm https://ollama.com/install.ps1 | iex

# 방법 B: winget
winget install Ollama.Ollama

# 방법 C: https://ollama.com/download/windows 에서 OllamaSetup.exe 내려받아 실행
```

설치 후 **PowerShell 창을 반드시 새로 열 것.** 기존 창은 PATH를 갱신하지 않아
계속 `CommandNotFoundException`이 난다.

```powershell
ollama --version           # 설치 확인
ollama pull qwen2.5:7b     # 모델 다운로드 (약 4.7GB)
ollama list                # 모델명이 정확히 'qwen2.5:7b' 인지 확인 (태그까지)
irm http://localhost:11434/api/tags   # 서버 응답 확인
```

> **Windows에서는 `ollama serve`를 치지 않는다.** 설치 시 백그라운드 서비스로
> 등록되어 트레이에서 이미 떠 있다. 굳이 실행하면
> "address already in use" 오류가 나는데, 이건 실패가 아니라
> **이미 정상 동작 중이라는 뜻**이다. macOS/Linux에서만 수동 실행이 필요하다.
>
> PowerShell의 `curl`은 `Invoke-WebRequest`의 별칭이라 리눅스 예제와 동작이 다르다.
> 위처럼 `irm`(Invoke-RestMethod)을 쓰는 편이 깔끔하다.

**★ 콜드 스타트 함정 — 반드시 읽을 것**

모델을 처음 호출할 때는 4.7GB를 메모리(VRAM)에 올리는 시간이 포함되어
**첫 요청만 5~20초**가 걸린다. `timeoutMs`가 2500이므로 첫 테스트는 거의 확실히
타임아웃으로 뜨고, 이것을 "연결 실패"로 오해하기 쉽다. 실제로는 정상이다.

```powershell
# 테스트 전에 모델을 미리 메모리에 올린다
irm -Method Post http://localhost:11434/api/generate -ContentType 'application/json' `
  -Body '{"model":"qwen2.5:7b","prompt":"hi","stream":false}'
```

Ollama는 마지막 사용 후 기본 5분이 지나면 모델을 언로드한다. 실험 세션 중
참가자 대기 시간에 언로드되면 그 라운드만 콜드 스타트를 맞아
**지연 데이터가 오염된다.** 실험 전에는 반드시 상주시킬 것.

```powershell
# 모델을 계속 메모리에 유지 (실험 세션에서는 필수)
[Environment]::SetEnvironmentVariable("OLLAMA_KEEP_ALIVE", "-1", "User")
# 설정 후 Ollama를 트레이에서 종료했다가 다시 실행
```

> 이 항목은 편의 문제가 아니라 **측정 타당도 문제**다. 콜드 스타트 한 번이
> p95 지연을 통째로 왜곡하고, 9-1의 'LLM 통제 비율' 지표도 함께 무너뜨린다.
> 로그 분석 시 라운드 첫 결정의 `latency_ms`가 이상치인지 항상 확인할 것.

**모델 선택은 지연 예산으로 결정한다.** 품질이 아니라.
전투 한 교전이 약 0.8초이므로, p95 지연이 그보다 크면 에이전트가 계속
bridge 행동만 하게 되고 "LLM이 통제한 시간 비율"이 무너진다.

| 모델 | 대략적 지연 | 판단 |
|---|---|---|
| `qwen2.5:3b` | 100~250ms | 리듬은 최고. 지시 따르기가 약해 검증 실패율을 꼭 확인 |
| `qwen2.5:7b` | 250~600ms | **권장 출발점.** 리듬과 품질의 균형 |
| `llama3.1:8b` | 300~700ms | 대안. 영어 추론이 안정적 |
| 14B 이상 | 1s+ | L1에는 부적합. Phase 6의 L2(전략 반성)에 쓸 것 |

> GPU가 없으면 3b로 시작하고, `attackWindup/Recovery`를 늘려 전투 리듬을
> 모델 속도에 맞추는 것도 정당한 선택이다. 실험에서 두 조건이 같은 값을
> 쓰기만 하면 통제는 유지된다.

### 2) 왕복부터 확정한다 (게임 실행 전)

메뉴 **`AIvsPlayer` → `LLM Test Window`**

1. `Create → AIvsPlayer → LLM Settings` 로 에셋을 만들고 창에 지정
   (`Switch Agent to Generative Brain`을 먼저 눌렀다면 이미 만들어져 있다)
2. 샘플 상태는 설계서 예시 1(플레이어가 공격적으로 접근)과 동일하다
3. **요청 보내기** → 검증 결과 확인

**이 단계에서 확인할 것**은 "응답이 왔다"가 아니라 **모델이 상황을 읽었는가**다.
샘플 상태는 `incoming_attack=true`, `available_actions`에 `ATTACK` 없음이다.

| 결과 | 해석 | 조치 |
|---|---|---|
| `BLOCK` / `DODGE_*` | 위협을 인식했다 | 통과 |
| `RETREAT` / `MAINTAIN_DISTANCE` | 보수적이지만 합리적 | 통과 |
| `CHASE` / `IDLE` | 상황 해석 실패 | 프롬프트의 COMBAT PHYSICS 강화 또는 모델 교체 |
| 검증 실패 | 콘솔의 처방 문구를 볼 것 | 아래 표 참조 |

### 3) 게임에 붙이기

메뉴 **`AIvsPlayer` → `Switch Agent to Generative Brain (B)`**

`LLMClient` + `LLMBrain`이 Agent에 붙고, `primaryBrain`이 LLM으로,
`fallbackBrain`은 `RuleBasedBrain`으로 자동 연결된다.
`MatchManager.conditionLabel`도 `B_llm`으로 바뀌어 로그가 조건별로 분리된다.
되돌리려면 `Switch Agent to Rule Brain (A)`.

Play → **F1** → HUD 맨 아래 줄:

```
LLM 47/52 (90%) 380ms tok~310
```

각각 성공/요청, 성공률, 마지막 지연, 프롬프트 토큰 추정치다.

### 4) Phase 4 완료 기준 확인

- [ ] HUD의 `DECISION` 줄 출처가 대부분 `LLM` (Fallback이 아님)
- [ ] **LLM 통제 비율 > 70%** — 이게 낮으면 "LLM 에이전트"라고 부를 수 없다
- [ ] p95 지연 < 1.2s
- [ ] 검증 실패율 < 10%
- [ ] `ollama serve`를 **끄고도** 게임이 끊기지 않고 Rule로 계속 싸운다
      (서킷 브레이커가 열리며 콘솔에 안내가 뜬다)
- [ ] **★ LLM을 끈 상태(항상 Fallback)와 켠 상태의 체감 차이가 있는가**
      없다면 프롬프트나 상태 표현이 부족한 것이지 "LLM이 원래 그런 것"이 아니다

### 5) 검증 실패 유형별 처방

콘솔에 실패 유형과 처방이 함께 찍힌다. 유형별 의미는 다음과 같다.

| 유형 | 의미 | 처방 |
|---|---|---|
| `TruncatedJson` | 응답이 잘림 | `maxTokens` 200 → 300 |
| `NoJsonObject` | 형식 지시를 통째로 무시 | `structuredOutput = JsonObject` 확인, 모델 교체 |
| `ParseError` | 문법 깨짐 | `temperature` 낮추기 |
| `MissingAction` | action 필드 누락 | 프롬프트 OUTPUT 절 강조 |
| `UnknownAction` | **진짜 환각** | ACTION SPACE 목록 점검 |
| `UnavailableAction` | 불가능한 행동 선택 | `JsonSchema` 모드로 전환 |
| `EmptyContent` | 본문 없음 | 모델명 오타 확인 |

> `UnknownAction`과 `UnavailableAction`의 발생률은 그냥 버그가 아니라
> **보고할 만한 관측치**다. "구조화 출력 강제 수준에 따른 환각률"은
> 그 자체로 하나의 결과 표가 된다.

---

## 12. 자주 빠지는 함정 (미리 적어 둠)

| 함정 | 왜 위험한가 | 이 설계의 대응 |
|---|---|---|
| LLM에게 프레임 제어를 맡김 | 지연으로 게임이 성립 안 됨 | ActionExecutor 경계 |
| 프롬프트로 물리 상식을 가르치려 함 | 불안정하고 비용만 듦 | 벽 회피·거리 유지는 코드가 보장 |
| Fallback 비율을 안 봄 | LLM 효과를 착각 | source 로깅 + HUD + 통제 비율 지표 |
| Rule AI를 일부러 약하게 만듦 | 비교가 무의미해짐 | RuleBasedBrain을 견고하게 설계 |
| 지연을 통제 안 함 | 무엇을 측정했는지 알 수 없음 | `simulatedLatencyMs` |
| 반사층을 켠 채로 비교 | 판단 차이가 가려짐 | 실험 기본값 OFF, 두 조건 동일 |
| 프레임 단위 로그 저장 | 제약 1번에 저촉, 용량 폭발 | 결정/교전 단위 로깅 |
| 스냅샷에 정보를 계속 추가 | 토큰↑, 판단 품질↓ | 400 토큰 예산 + Perception이 '버리는' 역할 |
| 승률로 성공을 판단 | 연구 목표와 불일치 | 승률은 통제·공변량 |
| **행동만 좁히고 전략은 안 좁힘** | 수행 수단이 없는 전략을 계속 골라 매번 검증 실패 → Fallback | `availableStrategies`를 `availableActions`에서 파생 |
| **적응성 통계에 Fallback을 포함** | 두 뇌를 번갈아 본 것이 '전환'으로 집계돼 신호가 지워짐 | 주 뇌(LLM/Rule)의 결정만 집계 |

### 12-1. 선택지를 좁히는 원칙은 계층을 가리지 않는다

이 프로젝트에서 같은 실패가 두 번, 서로 다른 계층에서 반복됐다.

1. **행동 계층** — 사거리 안에서 `CHASE`를 남겨 뒀더니, 실행 계층이 그걸 '정지'로
   처리해서 무한 대기가 됐다. → 사거리 안에서는 `CHASE`를 목록에서 제거.
2. **전략 계층** — 그런데 `aggressive_chase` 같은 전략은 계속 열려 있었다.
   모델은 그 전략을 고르고 그에 맞는 `CHASE`를 반환했고, 매번 `UnavailableAction`으로
   검증 실패해 Fallback으로 떨어졌다. → 전략도 행동에서 파생시켜 좁힘.

두 번 모두 원인은 하나다. **모델에게 고를 수 없는 것을 보여준 것.**
그리고 두 번 모두 해법은 프롬프트 문장이 아니라 목록의 축소였다.

> 수행할 수단이 하나도 없는 선택지를 남겨 두는 것은, 안내가 아니라 함정을 놓는 것이다.

### 12-2. 검증은 '요청 시점', 실행은 '지금' — 낡은 결정(stale decision)

세 번을 고친 뒤에도 사거리 안에서 `CHASE`가 실행되는 장면이 남아 있었다. 이번엔
원인이 달랐다.

```
요청 시점 : dist 3.3m, 사거리 밖 → available_actions에 CHASE 있음
   ↓ 1.4초 (LLM 응답 지연)
도착 시점 : dist 1.2m, 사거리 안 → CHASE는 이미 목록에 없음
```

`DecisionValidator`는 **요청 시점의** 목록으로 검사하므로 이 응답을 통과시킨다.
그리고 그게 맞다 — 모델은 자기가 본 세계에서 올바른 판단을 했고, 이걸 검증 실패로
기록하면 "모델이 틀렸다"는 잘못된 측정이 된다.

하지만 실행은 지금 일어난다. 그래서 두 개의 서로 다른 관문이 필요하다.

| 관문 | 기준 시점 | 목적 | 실패했을 때의 의미 |
|---|---|---|---|
| `DecisionValidator` | 요청 시점 | **측정** — 모델이 옳게 판단했는가 | 모델의 오류 (환각·형식 위반) |
| `RejectIfStale` | 실행 시점 | **집행** — 지금도 실행 가능한가 | 세계가 변함 (모델 무죄) |

둘을 하나로 합치려는 유혹이 크지만 합치면 안 된다. 실행 시점 기준으로 검증하면
모델의 정확도가 실제보다 낮게 기록되고, 요청 시점만 보면 무의미한 행동이 실행된다.
**분리해서 각각 세는 것**이 유일하게 정직한 답이다.

`StaleDecisionCount`가 크다면 그건 프롬프트 문제가 아니다. **프리페치 선행 시간이
상황 변화 속도보다 길다**는 뜻이고, 근본 해결은 지연 자체를 줄이는 것뿐이다.
결정의 나이(`PrefetchLead`)가 공격 선딜(`attackWindup`)보다 크면,
에이전트는 구조적으로 반응할 수 없다 — 프롬프트를 아무리 고쳐도 그렇다.

소형 모델은 긴 지시문의 뒤쪽 규칙을 잘 지키지 않는다. "그건 지금 하면 안 된다"고
쓰는 것보다 목록에서 빼는 편이 언제나 확실하다. 새로운 제약을 추가할 때는 항상
물어야 한다 — **"이 제약 때문에 무의미해지는 상위 개념이 있는가?"**

---

## 부록 A. 제공된 스크립트 목록 (29개, 컴파일 + 단위 테스트 검증 완료)

> **검증 내역**
> - C# 7.3(구버전 Unity 호환) 기준 전체 29개 파일 컴파일, 오류 0건
> - Legacy Input / New Input System 두 경로 각각 컴파일 확인
> - `MiniJson` 단위 테스트 25종 통과 (실제 Ollama 응답 형태, 코드펜스,
>   문자열 안 중괄호, 유니코드, 지수표기, 잘린 응답, 없는 키 체이닝 등)
> - 검증 파이프라인 단위 테스트 25종 통과 (직렬화·토큰예산·정상응답 3종·
>   실패 7종·정규화 4종)

```
Core/InputCompat.cs            Legacy ↔ New Input System 호환 계층 (의도 단위 입력)
Core/AgentAction.cs            AgentActionType(12), AgentDecision, ActionOutcome, DecisionSource
Core/ActionCatalog.cs          OneShot 여부·기본 TTL·프롬프트 설명·enum↔wire 이름 변환
Core/GameStateSnapshot.cs      ObservedAction(11), 스냅샷 전체 필드

Combat/CombatStats.cs          실험 통제변수 저장소 (ScriptableObject)
Combat/Health.cs
Combat/CharacterMotor.cs       Player/AI 공용 이동 (물리 동일성 보장)
Combat/CombatController.cs     Windup-Active-Recovery, 무적, 가드, 스태미나, 가드브레이크

Player/PlayerInputController.cs 록온 조작

GameState/Combatant.cs         참가자 파사드 + 관찰 가능 행동 히스토리(링버퍼)
GameState/GameStateManager.cs  객관적 상태 계산, 아레나, GC-free 스냅샷
GameState/MatchManager.cs      라운드 수명주기, 조건 라벨

AI/IAgentBrain.cs              ★ Rule ↔ LLM 교체 지점
AI/PerceptionSystem.cs         시야 필터, 전술 플래그, availableActions 축소, IMemorySource 훅
AI/ActionExecutor.cs           전술 단어 → 프레임 실행 + Feedback 수집
AI/AIAgentController.cs        루프 오케스트레이션, bridge 지연 은폐, 반사층, Fallback 라우팅
AI/RuleBasedBrain.cs           Agent A(대조군) 겸 Fallback, seed 고정 재현성, 지연 시뮬레이션

Research/EpisodeLogger.cs      JSONL (분석 전용, 학습 아님)
Research/AgentDebugHUD.cs      결정 출처·지연 실시간 확인

LLM/MiniJson.cs                의존성 0의 JSON 파서 (Unity 비의존 → 단위 테스트 가능)
LLM/LLMSettings.cs             엔드포인트·모델·온도·지연예산·서킷브레이커 (조건 정의 에셋)
LLM/LLMClient.cs               HTTP·타임아웃·재시도·취소·서킷브레이커 (게임 로직 0줄)
LLM/GameStateSerializer.cs     스냅샷 → 프롬프트 JSON (self/opponent → ai_/player_)
LLM/PromptTemplates.cs         System 프롬프트 (StreamingAssets 오버라이드 지원)
LLM/ContextBuilder.cs          프롬프트 조립 + 동적 JSON Schema + ablation 스위치
LLM/DecisionValidator.cs       7종 실패 분류. 절대 값을 지어내지 않는다
LLM/LLMBrain.cs                Agent B. IAgentBrain 구현, 실패 유형별 처방 로그

Editor/SceneBootstrapper.cs    메뉴 한 번으로 씬 전체 자동 구성 + 조건 A/B 전환
Editor/LLMTestWindow.cs        게임 실행 없이 LLM 왕복 검증
```

## 부록 B. 다음 턴에 이어서 만들 것 (Phase 5~6)

1. `ExchangeRecord` / `MemoryManager` — 교전 단위 링버퍼, `IMemorySource` 구현
   (이음새는 `PerceptionSystem.Memory`에 이미 뚫려 있음)
2. `OpponentModel` — L2가 갱신하는 신념 상태
3. `ReflectionService` — 8초 주기 비동기 L2 호출, `LLMBrain.SetStrategicRead()` 주입
   (호출 지점도 이미 마련되어 있음)
4. 조건 B⁻ 프리팹 자동 생성 메뉴 (ablation)
5. JSONL → pandas 분석 노트북 (9-1의 지표 자동 산출)
