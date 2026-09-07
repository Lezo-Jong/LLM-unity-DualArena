using System;
using AIvsPlayer.AI;
using AIvsPlayer.Core;
using AIvsPlayer.GameState;
using UnityEngine;

namespace AIvsPlayer.LLM
{
    /// <summary>
    /// Agent B — 생성형 AI 의사결정자 (L1 Tactical).
    ///
    /// [아키텍처상 역할]
    /// RuleBasedBrain과 완전히 교체 가능한 IAgentBrain 구현. 입력(GameStateSnapshot)도
    /// 출력(AgentDecision)도 실행 계층(ActionExecutor)도 동일하고, 오직 '판단 방식'만 다르다.
    /// 실험의 독립변수가 이 파일 하나에 격리되어 있다는 뜻이다.
    ///
    /// [비동기 계약]
    /// RequestDecision은 즉시 반환하고 콜백은 수백 ms 뒤에 온다.
    /// 그동안 AIAgentController가 bridge 행동으로 시간을 벌기 때문에 게임은 멈추지 않는다.
    /// 실패·타임아웃·서킷오픈은 전부 onDecision(null)로 통일되고,
    /// 그 순간 컨트롤러가 RuleBasedBrain으로 넘긴다.
    ///
    /// [ablation 스위치]
    /// includeMemory / includeStrategicContext 를 끄면 조건 B⁻가 된다.
    /// 프리팹을 복제하고 이 두 체크박스만 해제하면 실험 조건이 하나 완성된다.
    /// </summary>
    public class LLMBrain : MonoBehaviour, IAgentBrain
    {
        [Header("Identity")]
        [Tooltip("로그에 남는 조건 라벨. 모델을 바꾸면 여기도 바꿀 것. 예: qwen2.5_7b_ctx_v1")]
        [SerializeField] private string brainId = "llm_v1";

        [Header("Wiring")]
        [SerializeField] private LLMClient client;

        [Header("Ablation (조건 B / B⁻ 전환)")]
        [Tooltip("★ 조건 B⁻(절제)를 만드는 스위치.\n\n" +
                 "끄면 프롬프트에서 recent_player_actions(최근 상대 행동열)가 사라진다. " +
                 "나머지는 전부 동일하다 — 같은 지각, 같은 행동공간, 같은 모델, 같은 자극.\n\n" +
                 "이것이 '패턴 정보'를 직접 조작하는 유일한 방법이다. 상대의 행동을 아무리 " +
                 "정교하게 대본화해도 opponent_passive_seconds나 seconds_since_last_hit 같은 " +
                 "파생 상태가 history를 담고 있어서, 관찰만으로는 '현재 상태 반응'과 " +
                 "'패턴 적응'을 가를 수 없다. 에이전트가 보는 것을 바꿔야 갈라진다.")]
        [SerializeField] private bool includeMemory = true;

        [Tooltip("★ 조건 B⁺를 만드는 스위치. includeMemory가 켜져 있을 때만 의미가 있다.\n\n" +
                 "최근 상대 행동열을 원시 배열이 아니라 한 줄 요약으로 보낸다.\n" +
                 "  끔: [\"Attack\",\"AttackRecovery\",\"Attack\",\"AttackWindup\",\"Attack\",\"Idle\"]\n" +
                 "  켬: \"last 6: 4 attacking, 1 neutral\"\n\n" +
                 "사실 내용은 같고 토큰은 절반 이하이며, 'Attack' 토큰의 반복이 사라진다.\n\n" +
                 "【왜 이 조건이 필요한가】 B(원시)와 B⁻(제거)를 비교한 결과 패턴 정보를 빼자 " +
                 "방어 편향이 줄고 공세가 늘었다(p<0.0001). 모델이 그 정보를 무시한 게 아니라 " +
                 "해롭게 쓰고 있었다는 뜻이다. 그렇다면 남는 질문은 '줄 것인가'가 아니라 " +
                 "'어떤 형태로 줄 것인가'이며, 이 스위치가 그 질문을 검정한다.")]
        [SerializeField] private bool summarizeMemory = false;

        [Tooltip("★ 조건 B⁺ᵒ. summarizeMemory가 켜져 있을 때만 의미가 있다.\n\n" +
                 "요약에서 후딜(AttackRecovery)과 경직(Stunned)을 attacking에서 떼어 " +
                 "openings로 따로 센다.\n" +
                 "  끔: \"last 6: 5 attacking, 1 neutral\"\n" +
                 "  켬: \"last 6: 3 attacking, 2 openings, 1 neutral\"\n\n" +
                 "【왜】 후딜은 전투 규칙상 위협이 아니라 기회다. 상대가 방어할 수 없는 " +
                 "유일한 순간이고 System 프롬프트도 그렇게 명시하고 있다. 그런데 기본 요약은 " +
                 "그것을 attacking으로 세어 기회를 위협으로 이름 붙여 보고하고 있었다.\n\n" +
                 "개수도 순서도 그대로이고 바뀌는 것은 라벨뿐이다. 행동이 달라진다면 " +
                 "원인은 정보량이 아니라 '무엇으로 불렀는가'에 있다.")]
        [SerializeField] private bool separateOpenings = false;
        [Tooltip("L2가 만든 player_model / plan_hint를 포함한다. 끄면 조건 B⁻.")]
        [SerializeField] private bool includeStrategicContext = true;
        [Tooltip("직전 행동의 결과를 프롬프트에 포함한다 (Feedback 루프).")]
        [SerializeField] private bool includeLastOutcome = true;

        private ContextBuilder _context;
        private string _systemPrompt;
        private Combatant _self;
        private Combatant _opponent;

        // 요청 시점의 가용 행동을 보존하기 위한 뷰.
        // GameStateSnapshot은 매 프레임 갱신되는 '재사용 객체'라서,
        // 응답이 도착할 때쯤이면 내용이 이미 바뀌어 있다.
        // 검증은 반드시 "모델에게 보여준 그 시점"의 목록으로 해야
        // 환각 여부를 정확히 판정할 수 있다.
        private readonly GameStateSnapshot _validationView = new GameStateSnapshot();

        public string BrainId { get { return brainId; } }
        public DecisionSource Source { get { return DecisionSource.LLM; } }
        public bool IsBusy { get { return client != null && client.IsBusy; } }

        // ── 관측 지표 (HUD / 로깅용) ──
        public int RequestCount { get; private set; }
        public int SuccessCount { get; private set; }
        public int ValidationFailCount { get; private set; }
        /// <summary>전략과 행동이 논리적으로 어긋난 횟수. 교정하지 않고 세기만 한다.</summary>
        public int IncoherentCount { get; private set; }

        /// <summary>
        /// 제시되지 않은 전략 라벨을 낸 횟수. 행동 쪽의 UnavailableAction에 대응하는
        /// 전략 쪽 지표이며, 이쪽은 거부하지 않으므로 실패 카운터가 아니라 품질 카운터다.
        /// </summary>
        public int OffMenuStrategyCount { get; private set; }

        /// <summary>지금 쓰는 모델 이름. 로그에 남겨야 조건이 섞인 세션을 나중에 갈라낼 수 있다.</summary>
        public string ModelName
        {
            get { return client != null && client.Settings != null ? client.Settings.model : null; }
        }

        /// <summary>
        /// 출력 모드. 설정을 바꾸면 지연도 판단 품질도 달라지므로, 이걸 로그에 남기지 않으면
        /// 나중에 "이 라운드는 어떤 조건이었나"를 복원할 수 없다.
        /// </summary>
        public string OutputMode
        {
            get
            {
                if (client == null || client.Settings == null) return null;
                string spec = client.Settings.minimalOutput ? "minimal"
                            : client.Settings.compactOutput ? "compact" : "verbose";
                spec += client.Settings.leanSystemPrompt ? "+lean" : "+full";
                // 절제 조건(B⁻)을 반드시 남긴다. 이게 없으면 나중에 B와 B⁻를 갈라낼 수 없고,
                // 갈라내지 못하면 두 조건을 비교하려던 실험 자체가 성립하지 않는다.
                if (!includeMemory) spec += "+nomem";
                else if (summarizeMemory) spec += separateOpenings ? "+summem_opn" : "+summem";
                if (!includeStrategicContext) spec += "+noctx";
                return spec;
            }
        }
        public int TransportFailCount { get; private set; }
        public DecisionValidator.Failure LastFailure { get; private set; }
        public float LastLatencyMs { get; private set; }
        public int LastPromptTokens { get { return _context != null ? _context.LastPromptTokensEstimate : 0; } }
        public bool CircuitOpen { get { return client != null && client.CircuitOpen; } }

        private void Awake()
        {
            // client를 먼저 확보해야 EnsureContext가 settings의 compactOutput을 읽을 수 있다.
            if (client == null) client = GetComponent<LLMClient>();
            if (client == null)
                Debug.LogError($"[LLMBrain] LLMClient가 없습니다: {name}", this);
            EnsureContext();
        }

        private void EnsureContext()
        {
            if (_context == null)
            {
                _context = new ContextBuilder
                {
                    includeMemory = includeMemory,
                    summarizeMemory = summarizeMemory,
                    separateOpenings = separateOpenings,
                    includeStrategicContext = includeStrategicContext,
                    includeLastOutcome = includeLastOutcome
                };
            }

            // 출력 길이는 지연을 좌우하므로 설정이 바뀌면 System 프롬프트를 다시 만든다.
            bool hasSettings = client != null && client.Settings != null;
            bool compact = hasSettings ? client.Settings.compactOutput : true;
            bool minimal = hasSettings && client.Settings.minimalOutput;
            bool lean = hasSettings && client.Settings.leanSystemPrompt;

            if (_systemPrompt == null ||
                _context.compactOutput != compact ||
                _context.minimalOutput != minimal ||
                _context.leanSystemPrompt != lean)
            {
                _context.compactOutput = compact;
                _context.minimalOutput = minimal;
                _context.leanSystemPrompt = lean;
                // 캐시는 lean 여부를 키로 갖지 않으므로, 모드를 바꿀 때는 비워야
                // 이전 모드의 원문이 그대로 재사용되는 일을 막을 수 있다.
                PromptTemplates.ClearCache();
                _systemPrompt = _context.BuildSystemPrompt();
            }
        }

        public void Initialize(Combatant self, Combatant opponent)
        {
            _self = self;
            _opponent = opponent;
            EnsureContext();
        }

        public void ResetBrain()
        {
            if (client != null) client.AbortAll();
            LastFailure = DecisionValidator.Failure.None;
        }

        /// <summary>Phase 6의 ReflectionService가 호출한다. 없으면 그냥 비어 있는 채로 동작한다.</summary>
        public void SetStrategicRead(string playerModel, string planHint)
        {
            EnsureContext();
            _context.PlayerModel = playerModel;
            _context.PlanHint = planHint;
        }

        public void RequestDecision(GameStateSnapshot observation, Action<AgentDecision> onDecision)
        {
            EnsureContext();

            if (client == null || client.Settings == null)
            {
                onDecision(null);
                return;
            }

            // 요청 시점의 가용 행동·전략을 복사해 둔다 (위 주석 참조)
            _validationView.availableActions.Clear();
            _validationView.availableActions.AddRange(observation.availableActions);
            _validationView.availableStrategies.Clear();
            _validationView.availableStrategies.AddRange(observation.availableStrategies);
            int requestTick = observation.tick;

            string userPrompt = _context.BuildUserPrompt(observation);
            string schema = client.Settings.structuredOutput == StructuredOutputMode.JsonSchema
                ? _context.BuildSchema(observation)
                : null;

            RequestCount++;
            bool sent = client.Send(_systemPrompt, userPrompt, schema,
                response => HandleResponse(response, requestTick, onDecision));

            // 이미 요청이 진행 중이거나 서킷이 열려 있으면 Send가 즉시 false/콜백을 낸다.
            if (!sent && !client.IsBusy)
            {
                // Send 내부에서 콜백이 이미 불렸다면 여기서 또 부르면 안 된다.
                // client.Send는 실패 시 콜백을 호출하므로 추가 처리는 하지 않는다.
            }
        }

        private void HandleResponse(LLMResponse response, int requestTick,
            Action<AgentDecision> onDecision)
        {
            LastLatencyMs = response.latencyMs;

            if (!response.ok)
            {
                TransportFailCount++;
                onDecision(null);      // → AIAgentController가 Fallback으로 넘긴다
                return;
            }

            DecisionValidator.Failure failure;
            string detail;
            AgentDecision decision = DecisionValidator.Validate(
                response.content, _validationView, out failure, out detail);

            LastFailure = failure;

            if (decision == null)
            {
                ValidationFailCount++;
                if (client.Settings.logValidationFailures)
                    Debug.LogWarning($"[LLMBrain] 검증 실패 [{failure}] {detail}\n{Hint(failure)}");
                onDecision(null);
                return;
            }

            SuccessCount++;

            // 요청 시점에 제시했던 전략 목록에 있었는가.
            // 없다면 모델이 메뉴를 무시한 것이다 — 거부하지 않고 세기만 한다.
            if (_validationView.availableStrategies.Count > 0 &&
                !string.IsNullOrEmpty(decision.strategy) &&
                decision.strategy != "unspecified" &&
                !_validationView.availableStrategies.Contains(decision.strategy))
            {
                decision.strategyOffMenu = true;
                OffMenuStrategyCount++;
            }

            // 전략↔행동 불일치는 '실패'가 아니라 '품질 지표'다.
            // 여기서 행동을 몰래 고치면 LLM이 하지 않은 판단을 LLM의 것으로 기록하게 된다.
            if (!StrategyCatalog.IsCoherent(decision.strategy, decision.action))
            {
                IncoherentCount++;
                if (client.Settings.logValidationFailures)
                    Debug.LogWarning($"[LLMBrain] 전략↔행동 불일치: {decision.strategy} " +
                                     $"→ {ActionCatalog.ToWireName(decision.action)}\n" +
                                     "→ 잦으면 temperature를 낮추거나 더 큰 모델을 쓰세요.");
            }

            decision.tick = requestTick;
            decision.latencyMs = response.latencyMs;
            onDecision(decision);
        }

        public void OnOutcome(ActionOutcome outcome)
        {
            // L1은 결과를 직접 저장하지 않는다.
            // Feedback은 이미 PerceptionSystem이 snapshot.lastOutcome 으로 넣어 주고,
            // 장기적인 해석은 Phase 6의 L2(ReflectionService)가 담당한다.
            // 여기에 상태를 쌓기 시작하면 "로그 기반 학습"과 경계가 흐려진다(제약 1번).
        }

        /// <summary>
        /// 실패 유형별 처방. 검증 실패는 원인이 제각각인데 로그가 "실패"만 남기면
        /// 프롬프트를 엉뚱하게 고치게 된다. 진단과 처방을 붙여서 남긴다.
        /// </summary>
        private static string Hint(DecisionValidator.Failure failure)
        {
            switch (failure)
            {
                case DecisionValidator.Failure.TruncatedJson:
                    return "→ 응답이 잘렸습니다. LLMSettings의 maxTokens를 올리세요 (200 → 300).";
                case DecisionValidator.Failure.NoJsonObject:
                    return "→ 모델이 형식 지시를 무시했습니다. structuredOutput을 JsonObject로 두거나 " +
                           "instruction-following이 더 좋은 모델을 쓰세요.";
                case DecisionValidator.Failure.UnknownAction:
                    return "→ 진짜 환각입니다. System 프롬프트의 ACTION SPACE 목록을 확인하세요.";
                case DecisionValidator.Failure.UnavailableAction:
                    return "→ 지금 실행할 수 없는 행동을 골랐습니다 (스태미나·쿨다운, 또는 " +
                           "이미 사거리 안이라 CHASE가 무의미한 경우).\n" +
                           "   같은 행동에 실패가 몰린다면, 그 행동을 쓰는 전략이 " +
                           "available_strategies에 남아 있는지 먼저 확인하세요 — " +
                           "수행 수단이 없는 전략을 열어 두면 모델은 계속 그 함정에 빠집니다.\n" +
                           "   JsonSchema 모드로 두면 생성 단계에서 원천 차단됩니다.";
                case DecisionValidator.Failure.MissingAction:
                case DecisionValidator.Failure.ParseError:
                    return "→ 출력 형식이 불안정합니다. temperature를 낮춰 보세요.";
                default:
                    return "";
            }
        }

        /// <summary>HUD 한 줄 요약.</summary>
        public string StatusLine()
        {
            if (client == null) return "no client";
            float successRate = RequestCount > 0 ? (float)SuccessCount / RequestCount * 100f : 0f;
            return $"LLM {SuccessCount}/{RequestCount} ({successRate:0}%) mismatch {IncoherentCount} " +
                   $"offmenu {OffMenuStrategyCount} " +
                   $"{LastLatencyMs:0}ms  tok~{LastPromptTokens}" +
                   (CircuitOpen ? "  [CIRCUIT OPEN]" : "") +
                   (LastFailure != DecisionValidator.Failure.None ? $"  last:{LastFailure}" : "");
        }
    }
}
