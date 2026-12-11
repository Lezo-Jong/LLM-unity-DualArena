# LLM-unity-DualArena

소형 로컬 LLM(qwen2.5:3b)을 Unity 1대1 근접전투의 **실시간 의사결정자**로 쓰고,
그 판단이 실제로 좋아지는지를 **통제 실험**으로 측정한 연구용 프로토타입.

> 결론부터: 실시간으로 돌리는 것은 됐다(결정 833ms, 형식 오류 0%).
> 판단의 질은 규칙 베이스라인을 넘지 못했고,
> **프롬프트에 무엇을 넣느냐가 행동을 유의하게 바꾸지만 성과로는 이어지지 않았다.**

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/dissociation-dark.png">
  <img alt="행동 지표와 성과 지표의 해리" src="docs/dissociation-light.png">
</picture>

정보를 더 또렷하게 줄수록 에이전트는 확실한 공격 기회를 더 많이 거절했다(48%→77%).
그런데 실제로 가한 피해는 그 순서를 따르지 않았다.
**행동 지표의 개선을 성과로 읽으면 안 된다** — 이 프로젝트에서 가장 값비싸게 배운 것이다.

---

## 1. 왜 다시 만들었는가 — 전작이 답하지 못한 질문

> **2026-12 추가:** 아래 표는 이 프로젝트를 시작할 때(2026-09)의 전작 코드를 설명합니다. 전작은 이후 추론 결과가 NPC 행동에 연결되도록 다시 만들었고, 93.47%는 평가 방식의 문제로 철회했습니다. 최신 내용은 [전작 README](https://github.com/Lezo-Jong/Unity-AI-NPC-System)를 보세요.

앞선 프로젝트 [Unity-AI-NPC-System](https://github.com/Lezo-Jong/Unity-AI-NPC-System)은
`플레이어 로그 → 데이터셋 → PyTorch 학습 → ONNX → Barracuda 추론` 파이프라인을 만들고
테스트 정확도 93.47%를 얻었다. 그 코드를 다시 읽으면서 발견한 것은 다음 세 가지다.

| | 전작에서 실제로 일어난 일 | 왜 문제인가 |
|---|---|---|
| **NPC의 행동을 정한 것** | `EnemyAI.DoRandomAction()` 의 `Random.Range(0, 6)` | 거리 조건 외에는 균등 난수다. 의사결정이라 부를 수 있는 절차가 없다 |
| **학습된 모델의 출력** | `EnemyMLController`가 매 프레임 `Predict()`를 호출하지만, 입력은 **한 번도 채워지지 않는 19차원 0 배열**이고 출력은 `Debug.Log`로만 나간다. `EnemyAI`는 이 클래스를 참조하지 않는다 | **학습 결과가 행동에 도달하는 경로가 없다.** 추론 파이프라인은 게임과 분리되어 돌고 있었다 |
| **93.47%의 의미** | 플레이어 다음 행동을 맞히는 **오프라인 분류 정확도** | 게임 안에서 무엇이 좋아졌는지는 측정되지 않았다. 정확도가 올라도 NPC는 여전히 난수로 움직인다 |

이건 실수라기보다 **질문 설정의 문제**였다.
"플레이어의 다음 행동을 얼마나 잘 맞히는가"는 답하기 쉽지만,
"그래서 NPC가 더 잘 싸우는가"와는 다른 질문이다.

그래서 이번 프로젝트는 **처음부터 로그 기반 지도학습을 금지**하고 시작했다.
`Player Log → Dataset → Model Training → Behavior Prediction` 경로는 존재하지 않는다.
로그는 오직 디버깅·평가·분석용이며, **로그가 모델이 되어 행동을 결정하는 일은 없다.**
대신 LLM이 매 순간의 상황을 해석해 전략과 행동을 고르고,
그 선택이 실제로 실행되며, 그 결과가 다시 측정된다.

### 전작 대비 무엇이 달라졌는가

| 축 | Unity-AI-NPC-System (전작) | 이 프로젝트 |
|---|---|---|
| 의사결정 주체 | `Random.Range(0,6)` | LLM이 **전략 + 행동 + 지속시간**을 생성. `IAgentBrain` 하나만 갈아끼우면 규칙 뇌로 전환 |
| 추론→행동 연결 | 없음 (출력이 `Debug.Log`에서 끝남) | 출력이 `ActionExecutor`를 통해 실행되고, 무효한 결정은 게이트에서 차단·**계측** |
| 상대(자극) | 사람 플레이어 | `ScriptedOpponent` — AI 상태를 **참조하지 않는** 외생 자극. 고정 시드로 블록 순서 셔플 |
| 평가 지표 | 오프라인 분류 정확도 1개 | 행동 지표(전략 엔트로피·유지율·기회 포착) + **성과 지표(분당 피해량)**, 라운드 단위 순열검정 |
| 실험 설계 | 조건 개념 없음 | 5개 조건(A / B / B⁻ / B⁺ / B⁺ᵒ), 조건당 독립 반복 2회, 조건 라벨이 로그에 기록됨 |
| 재현성 | 하드코딩된 절대경로, 시드 없음 | `Application.persistentDataPath`, 고정 시드, 분석 스크립트 동봉, 원본 로그 `data/` 포함 |
| 실패 처리 | 없음 (매 프레임 동기 추론) | 프리페치 + 지연 EMA + 서킷 브레이커 + 폴백 뇌. **게임은 절대 멈추지 않는다** |
| 외부 의존성 | PyTorch, ONNX, Barracuda | **없음.** JSON 파서까지 직접 구현(`MiniJson`) |

---

## 2. 무엇을 측정했는가

사람이 플레이한 로그로는 인과를 말할 수 없다 — 플레이어의 행동이 AI의 행동에 반응하기 때문이다.
그래서 플레이어 자리를 대본 상대가 대신한다.

- **`ScriptedOpponent`** — `AttackSpam / Circle / Passive / GuardAdvance` 블록을 20초씩,
  라운드마다 고정 시드로 셔플. **AI 상태를 한 번도 참조하지 않는다.**
- **조작한 변수는 딱 하나** — 프롬프트의 `recent_player_actions` 항목의 유무와 형태.
  모델·온도(0.4)·행동공간·게이팅·자극 일정은 전부 고정.

| 조건 | 프롬프트에 들어간 것 |
|---|---|
| **A** | (규칙 기반 뇌 — 베이스라인) |
| **B** | `["Attack","AttackRecovery","Attack","AttackWindup","Attack","Idle"]` |
| **B⁻** | (제거) |
| **B⁺** | `"last 6: 5 attacking, 1 neutral"` |
| **B⁺ᵒ** | `"last 6: 3 attacking, 2 openings, 1 neutral"` — 같은 관측, **라벨만 다름** |

총 4,816개 결정, 80라운드. 결정은 자기상관이 심하므로 카이제곱 대신
**라운드를 교환 가능 단위로 한 순열검정**을 썼다.

---

## 3. 결과 요약

| 지표 | A (규칙) | B⁻ | B | B⁺ | B⁺ᵒ |
|---|---|---|---|---|---|
| 결정 수 | 575 | 940 | 1,017 | 1,315 | 969 |
| 최빈 전략 비율 | **27%** | 37.4% | 54.6% | 47.6% | 43.6% |
| CHASE 비율 | — | **36.8%** | 19.6% | 22.7% | 28.4% |
| 빈틈인데 방어 선택 | **24%** | 48.1% | 60.4% | 76.9% | 76.3% |
| 가한 피해 | — | 40.8/분 | **64.9/분** | 58.3/분 | 56.8/분 |

*A와 B 계열은 전략 라벨 어휘가 다르므로(규칙 뇌는 `guard_incoming` 등을 사용)
행동·기회 지표만 직접 비교했다. 전략 엔트로피는 A 1.845 > B 1.528로 규칙 쪽이 높다.*

**① 패턴 정보는 무시되지 않았다. 해롭게 쓰이고 있었다.**
`recent_player_actions` 한 항목만 제거하자 전략 분포가 유의하게 달라졌다
(TVD = 0.218, p < 0.0001). 방어 편향이 줄고 접근이 늘었다.

**② 요약해서 주면 더 나빠졌다 — 가설이 반증되었다.**
"반복되는 `Attack` 문자열이 위협 강도로 읽혔을 것"이라 보고 같은 사실을 한 줄로 압축해
줬더니(B⁺), 편향이 줄기는커녕 심해졌다. 기회 거절률이 정보의 명시성에 따라
**단조 증가**했다: 없음 48% → 원시 배열 60% → 개수로 명시 77% (p = 0.0001).
> 압축은 신호를 약화시키지 않는다. 증폭시킨다.

**③ 이름을 바꾸는 것으로는 되돌릴 수 없었다.**
후딜(`AttackRecovery`)은 위협이 아니라 **기회**인데 B⁺의 요약은 그것을 `attacking`으로
세고 있었다. 같은 관측을 `openings`로 다시 이름 붙였더니(B⁺ᵒ, 결정의 67.8%에서 실제로
다른 문장이 들어감) — 기회 거절률 76.9% → **76.3%, p = 0.94.** 완전한 귀무였고,
네 번의 독립 실행이 76~77%에 붙어 있는 **재현성 있는 귀무**였다.
→ 편향을 만든 것은 항목의 *이름*이 아니라 **집계된 형태 그 자체**다.

**④ 그리고 행동 지표와 성과 지표는 방향이 어긋났다.**
행동 지표 전반에서 가장 좋아 보였던 B⁻가 **가한 피해는 유의하게 가장 적었다**
(−24.1/분 vs B, p = 0.001). 자세가 공세적으로 바뀐 것과 실제로 더 때린 것은 다른 일이었다.
이 실험에서 프롬프트 조작으로 실제 성과가 개선된 조건은 하나도 없다.

**⑤ 환각은 프롬프트가 아니라 구조로 사라졌다.**
행동 폐집합 → 상황별 가용 행동 좁히기 → 전략 좁히기 → **전략 내부의 가용 행동을 맵으로 전달**.
결과: 형식 오류 0/1,496, 목록에 없는 행동 0건, 목록에 없는 전략 0/4,241.
> 프롬프트로 부탁하지 말고, 선택지에서 제거한다.

자세한 것은 [`RESULTS.md`](RESULTS.md) (8장 + 부록), 설계 근거는 [`DESIGN.md`](DESIGN.md).

---

## 4. 아키텍처

```
                        ┌──────────────── L2 전략 반성 (5~10초) ── 미구현(이음새만)
                        │
PerceptionSystem ──▶ GameStateSnapshot ──▶ IAgentBrain ──▶ AgentAction ──▶ ActionExecutor
   (Unity가 해석)        (LLM이 보는 유일한 세계)   │           (폐집합 enum)      (프레임 단위 실행)
                                              ├── RuleBasedBrain   (조건 A)
                                              └── LLMBrain         (조건 B 계열)
                                                     │
                                              ContextBuilder → PromptTemplates → LLMClient(Ollama)
                                                     │
                                              DecisionValidator (요청 시점 = 계측)
                                              RejectIfStale     (실행 시점 = 집행)
```

설계를 관통하는 세 원칙:

1. **LLM은 '무엇을'만 정하고 Unity가 '어떻게'를 전부 책임진다.**
   LLM 명령의 최소 단위는 `ATTACK` 같은 전술 단어 하나. 조준·타이밍·충돌 판정은 100% C#.
2. **LLM이 볼 수 있는 세계는 `GameStateSnapshot` 하나뿐이다.**
   여기서 내보내지 않은 사실은 모델에게 존재하지 않는다. 출력은 `AgentActionType` 폐집합.
3. **세 개의 시간 축을 분리한다.** L0 반사(프레임) / L1 전술(0.3~1초, LLM) / L2 전략(5~10초).

지연 대응: 프리페치, 지연 EMA에 맞춘 행동 지속시간 조절, 브리지 행동(`bridge_hold`),
서킷 브레이커, 폴백 뇌. **API가 느리거나 죽어도 게임은 멈추지 않는다.**

---

## 5. 재현 방법

### 실험 재현 (Unity 없이 — 로그만으로)

원본 로그가 `data/episodes/`에 들어 있다. 파이썬 표준 라이브러리만 있으면 된다.

```bash
# 조건 간 비교 (TVD·거절률·성과 지표, 라운드 단위 순열검정)
python3 Tools/compare_conditions.py data/episodes --perm 20000

# 조건 내 적응성 분석 (전략 유지, 조건부 MI, 블록 효과, 탐침 검정)
python3 Tools/analyze_adaptation.py data/episodes

# README 그림 다시 그리기 (matplotlib 필요)
python3 Tools/make_figure.py docs
```

`compare_conditions.py`가 README·RESULTS.md의 모든 수치를 그대로 출력한다.

### Unity에서 실행

이 저장소는 **Unity 프로젝트 전체**다. 클론해서 Unity Hub에 추가하면 열린다.
(`Library/`는 커밋되어 있지 않다 — 처음 열 때 Unity가 다시 만들며, 몇 분 걸린다.)

1. **Unity 6.2**로 프로젝트를 연다
2. 메뉴 `AIvsPlayer ▸ Build Sandbox Scene` — 아레나·플레이어·에이전트·HUD가 자동 생성된다
3. LLM 백엔드: [Ollama](https://ollama.com) 설치 후 `ollama pull qwen2.5:3b`
4. `Assets/Create ▸ AIvsPlayer ▸ LLM Settings`로 설정 에셋 생성
   (`endpoint = http://localhost:11434/v1/chat/completions`, `model = qwen2.5:3b`, `temperature = 0.4`)
5. 메뉴 `AIvsPlayer ▸ Switch Agent to Generative Brain (B)` / `... Rule Brain (A)`로 조건 전환
6. 조건 B 계열 세부 조작은 `Agent ▸ LLM Brain` 인스펙터의 Ablation 항목
   (`Include Memory` / `Summarize Memory` / `Separate Openings`)

로그는 `Application.persistentDataPath/episodes/`에 JSONL로 쌓이고,
파일명과 `round_start` 레코드에 조건 라벨이 함께 기록된다.

> **보안 주의:** `LLMSettings.apiKey`를 채운 채로 빌드하면 실행 파일에서 키가 추출된다.
> 배포용 빌드에서는 로컬 프록시를 두고 키는 서버에만 둘 것. Ollama 로컬 사용 시엔 키가 필요 없다.

---

## 6. 한계 (읽고 나서 이 저장소를 평가해 주기 바란다)

1. **모델 1종·크기 1종.** qwen2.5:3b 단일. 관측된 방어 편향이 이 모델의 특성인지
   3B급의 특성인지 구분되지 않는다.
2. **온도 1값 고정.** 0.4만 사용. 행동 다양성 지표의 직접 교란변수다.
3. **성과 지표의 검정력이 낮다.** 유의했던 것은 '가한 피해'뿐이고,
   순피해·승수는 실행 간 분산이 조건 간 분산보다 커서 분리되지 않았다(조건당 독립 실행 2회).
4. **핵심 지표에 노출 교란이 있다.** '빈틈 거절률'은 순수한 선택 지표가 아니다 —
   빈틈 발생 시점의 사거리 안 비율이 조건별로 14~38%로 다르다. 사거리로 통제하면
   순서는 유지되지만 표본이 조건당 11~35개로 얇다.
5. **주관 평가가 없다.** '지능적으로 보이는가'는 측정하지 않았다. 행동 지표에서
   규칙 AI가 우세했지만 **사람이 느끼는 인상은 다를 수 있고, 그 격차가 다음 질문이다.**
6. **L2 전략 반성(Phase 5~6) 미구현.** 설계와 이음새만 있다. 다만 절제 실험 결과는
   우선순위가 '기억을 더 주는 것'이 아님을 시사한다.
7. **방법론적 한계 — 이 프로젝트에서 가장 오래 붙잡았던 문제.**
   상태 표현이 history로 포화되어 있으면, 관찰 로그만으로는
   *'현재 상태에 대한 반응'*과 *'누적 패턴에 대한 적응'*을 분리할 수 없다.
   서로 다른 네 개의 검정이 모두 이 문제로 실패했고, 정보 채널을 직접 절제하는
   설계로만 해결되었다. 경위는 `RESULTS.md` 6장에 실패한 시도까지 그대로 남겨 두었다.

---

## 7. 저장소 구성

| 경로 | 내용 |
|---|---|
| `RESULTS.md` | 실험 결과 전문 (설계 → 결과 → 방법론 논의 → 한계 → 후속 연구) |
| `DESIGN.md` | 시스템 설계서 12장 (원칙, 계층, 환각 방지, 지연 대응) |
| `Assets/Scripts/AI/` | `IAgentBrain`, `AIAgentController`, `PerceptionSystem`, `ActionExecutor`, `RuleBasedBrain` |
| `Assets/Scripts/LLM/` | `LLMBrain`, `ContextBuilder`, `GameStateSerializer`, `DecisionValidator`, `MiniJson` |
| `Assets/Scripts/Research/` | `ScriptedOpponent`(외생 자극), `EpisodeLogger`, `AgentDebugHUD` |
| `Assets/Scripts/Editor/` | `SceneBootstrapper`(씬 자동 생성), `LLMTestWindow`, `EpisodeLogTools` |
| `ProjectSettings/`, `Packages/` | Unity 프로젝트 설정 — 클론한 쪽에서 같은 환경으로 열리게 하는 부분 |
| `Tools/compare_conditions.py` | 조건 간 비교 — 순열검정, TVD, 성과 지표 |
| `Tools/analyze_adaptation.py` | 조건 내 적응성 분석 — 조건부 MI, 블록 효과, 탐침 검정 |
| `data/episodes/` | 실험 원본 로그 (JSONL, 10개 실행) |

---

## 관련 저장소

- [Unity-AI-NPC-System](https://github.com/Lezo-Jong/Unity-AI-NPC-System) — 전작.
  로그 기반 지도학습 파이프라인. 1장에서 무엇이 문제였는지 다룬다.

## 라이선스

코드는 MIT. `Assets/` 안에 외부에서 가져온 모델·애니메이션·사운드가 포함되어 있다면
그 부분은 각자의 원 라이선스를 따른다.
