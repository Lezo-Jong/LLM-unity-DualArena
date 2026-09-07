using System;
using System.Collections.Generic;
using AIvsPlayer.Combat;
using AIvsPlayer.Core;
using AIvsPlayer.GameState;
using UnityEngine;

namespace AIvsPlayer.AI
{
    /// <summary>
    /// Agent 루프의 오케스트레이터.
    ///   Observe(Perception) → Remember → Understand/Reason(Brain) → Decide
    ///   → Act(ActionExecutor) → Feedback(ActionOutcome) → Observe again
    ///
    /// [아키텍처상 역할]
    /// 이 클래스는 '무엇을 할지'를 절대 스스로 정하지 않는다. 판단은 전부 IAgentBrain에 있다.
    /// 대신 (a) 언제 물어볼지 (b) 응답이 늦을 때 뭘 할지 (c) 응답이 실패하면 누구에게 물을지
    /// (d) 급박할 때 판단을 기다리지 않고 반응할지 — 이 네 가지 '시간 관리'를 담당한다.
    /// 제약 9번(API 지연이 게임을 막지 않을 것)이 사실상 이 클래스 하나로 해결된다.
    ///
    /// [지연 은폐 전략]
    /// LLM 응답이 300~1500ms 걸려도 게임은 멈추면 안 되므로,
    ///   1. 결정에는 TTL이 있어 이전 전략이 계속 수행된다.
    ///   2. TTL이 끝났는데 응답이 아직이면 'bridge' 행동(간격 유지)으로 시간을 번다.
    ///   3. bridge는 DecisionSource.Fallback으로 기록되어 나중에
    ///      "LLM이 실제로 통제한 시간 비율"을 정량화할 수 있다.
    /// </summary>
    [RequireComponent(typeof(Combatant))]
    [RequireComponent(typeof(PerceptionSystem))]
    [RequireComponent(typeof(ActionExecutor))]
    public class AIAgentController : MonoBehaviour
    {
        [Header("Brains (must implement IAgentBrain)")]
        [Tooltip("주 의사결정자. RuleBasedBrain 또는 LLMBrain 컴포넌트를 드래그.")]
        [SerializeField] private MonoBehaviour primaryBrainComponent;
        [Tooltip("주 Brain이 실패/타임아웃할 때 쓰는 대체. 보통 RuleBasedBrain.")]
        [SerializeField] private MonoBehaviour fallbackBrainComponent;

        [Header("Decision timing")]
        [Tooltip("결정 요청 최소 간격(초). LLM 호출 빈도 상한이자 비용 통제 수단.")]
        [SerializeField] private float minDecisionInterval = 0.25f;
        [Tooltip("응답 대기 중 수행할 다리(bridge) 행동의 길이")]
        [SerializeField] private float bridgeDuration = 0.35f;

        [Header("Prefetch — LLM 통제 비율을 결정하는 핵심 설정")]
        [Tooltip("현재 결정이 끝나기 전에 다음 결정을 미리 요청한다.\n\n" +
                 "이게 없으면 '결정 종료 → 요청 → 응답 대기' 사이의 지연만큼 매번 " +
                 "bridge 행동이 끼어들어, 지연이 1초면 전체 시간의 절반 이상을 " +
                 "Fallback이 차지하게 된다. 그러면 '생성형 AI 에이전트'라고 부를 수 없다.\n\n" +
                 "미리 요청해 두면 응답이 현재 결정 종료 시점에 맞춰 도착하므로 " +
                 "빈틈 없이 LLM 결정만으로 이어진다.")]
        [SerializeField] private bool enablePrefetch = true;

        [Tooltip("측정된 실제 지연에 맞춰 선행 시간을 자동 조정한다. " +
                 "GPU 부하에 따라 지연이 변하므로 고정값보다 안정적이다.")]
        [SerializeField] private bool autoPrefetchLead = true;

        [Tooltip("autoPrefetchLead가 꺼져 있을 때 쓰는 고정 선행 시간(초). " +
                 "LLM의 p50 지연과 비슷하게 잡는다.")]
        [SerializeField] private float prefetchLeadSeconds = 0.8f;

        [Tooltip("결정의 지속시간이 실측 지연보다 짧아지지 않게 한다.\n\n" +
                 "응답에 1.2초가 걸리는데 0.5초짜리 결정을 내리면, 프리페치를 걸어도 " +
                 "다음 응답이 제때 도착할 수 없다. '결정 주기는 응답 지연보다 짧을 수 없다'는 " +
                 "물리적 제약을 코드가 강제하는 것이다.\n\n" +
                 "끄면 LLM이 요청한 duration을 그대로 쓰지만 bridge 구간이 늘어난다.")]
        [SerializeField] private bool matchDurationToLatency = true;

        [Header("Reflex layer (공통 반사 신경)")]
        [Tooltip("연구 기본값은 OFF. 두 에이전트의 '반응속도'가 아니라 '판단'만 비교하기 위함. " +
                 "게임 체감을 위해 켤 경우 반드시 Agent A/B 모두 동일하게 설정할 것.")]
        [SerializeField] private bool enableReflexLayer = false;
        [SerializeField] private float reflexCooldown = 0.8f;

        private Combatant _self;
        private PerceptionSystem _perception;
        private ActionExecutor _executor;
        private CharacterMotor _motor;

        private IAgentBrain _brain;
        private IAgentBrain _fallback;

        private AgentDecision _queuedDecision;
        private ActionOutcome _lastOutcome;
        private AgentActionType _lastAction = AgentActionType.Idle;
        private string _lastStrategy;

        private int _requestId;
        private bool _awaitingResponse;
        private float _requestSentAt;

        // 요청 시점의 상황을 얼려 두었다가 응답에 붙인다. 프리페치 때문에 응답이
        // 도착한 시점의 상태는 모델이 본 상태와 다르므로, 여기서 고정하지 않으면
        // 로그의 '패턴'과 '전략'이 서로 다른 순간의 것이 되어 분석이 무의미해진다.
        //
        // 스냅샷과 달리 이 객체는 재사용하지 않고 요청마다 새로 만든다. 결정 객체가
        // HUD와 로거에 남아 계속 참조되므로, 재사용하면 지난 결정의 맥락이
        // 조용히 덮어써진다. 초당 1~4회 할당이라 비용은 무시할 수준이다.
        private DecisionContext _pendingContext;
        private float _nextDecisionAllowedAt;
        private float _nextReflexAllowedAt;

        // 지연 EMA와 통제 시간 누적 — Phase 4 완료 기준을 실시간으로 확인하기 위한 것.
        private float _latencyEmaMs;
        private float _llmControlledTime;
        private float _totalControlledTime;

        /// <summary>실제 관측된 결정 지연의 지수이동평균(ms).</summary>
        public float LatencyEmaMs { get { return _latencyEmaMs; } }

        /// <summary>
        /// 도착했을 때 이미 실행 불가가 된 결정의 수. 검증 실패와는 다른 범주다 —
        /// 모델이 틀린 게 아니라 세계가 그 사이에 변한 것이다.
        /// 이 값이 크면 프리페치 선행 시간이 상황 변화 속도보다 길다는 뜻이며,
        /// 근본 해결은 프롬프트가 아니라 지연 자체를 줄이는 것이다.
        /// </summary>
        public int StaleDecisionCount { get; private set; }
        public AgentActionType LastStaleAction { get; private set; }

        /// <summary>
        /// LLM이 실제로 에이전트를 통제한 시간 비율 (0~1).
        /// 설계서 9-1의 핵심 지표. 이게 낮으면 관측된 행동의 상당 부분이
        /// LLM이 아니라 Fallback 규칙의 결과이므로, 논문에서 반드시 보고해야 한다.
        /// </summary>
        public float LlmControlRatio
        {
            get { return _totalControlledTime > 0.01f ? _llmControlledTime / _totalControlledTime : 0f; }
        }

        /// <summary>지금 적용 중인 프리페치 선행 시간(초).</summary>
        public float PrefetchLead
        {
            get
            {
                if (autoPrefetchLead && _latencyEmaMs > 1f)
                    return Mathf.Clamp(_latencyEmaMs / 1000f * 1.15f, 0.15f, 1.5f);
                return prefetchLeadSeconds;
            }
        }

        /// <summary>결정이 실제로 실행되기 시작한 순간. EpisodeLogger/HUD가 구독한다.</summary>
        public event Action<AgentDecision> OnDecisionApplied;
        /// <summary>하나의 결정이 끝나고 결과가 확정된 순간.</summary>
        public event Action<ActionOutcome> OnOutcomeProduced;

        public IAgentBrain Brain => _brain;
        public AgentDecision CurrentDecision => _executor.CurrentDecision;

        // ── 활성 에이전트 레지스트리 ──
        // FindObjectsByType/FindObjectsOfType은 Unity 버전마다 시그니처가 바뀌고(6.2에서 deprecated)
        // 씬 전체를 훑기 때문에 라운드 리셋마다 호출하기에 적합하지 않다.
        // 에이전트가 스스로 등록/해제하면 버전 의존성이 사라지고 O(1)이 된다.
        private static readonly List<AIAgentController> ActiveList = new List<AIAgentController>();
        public static IReadOnlyList<AIAgentController> ActiveAgents => ActiveList;

        private void Awake()
        {
            _self = GetComponent<Combatant>();
            _perception = GetComponent<PerceptionSystem>();
            _executor = GetComponent<ActionExecutor>();
            _motor = GetComponent<CharacterMotor>();

            _brain = primaryBrainComponent as IAgentBrain;
            _fallback = fallbackBrainComponent as IAgentBrain;

            if (_brain == null)
                Debug.LogError($"[AIAgentController] primaryBrain이 IAgentBrain이 아닙니다: {name}", this);
        }

        private void OnEnable()
        {
            if (!ActiveList.Contains(this)) ActiveList.Add(this);
        }

        private void OnDisable()
        {
            ActiveList.Remove(this);
        }

        private void Start()
        {
            var opponent = _self.Opponent ?? GameStateManager.Instance?.Player;
            _perception.Initialize(opponent);
            _brain?.Initialize(_self, opponent);
            _fallback?.Initialize(_self, opponent);
        }

        /// <summary>실험 조건 전환(Rule ↔ LLM)을 런타임에 수행.</summary>
        public void SwapBrain(IAgentBrain newBrain)
        {
            _brain = newBrain;
            _brain.Initialize(_self, _self.Opponent);
            ResetAgent();
        }

        public void ResetAgent()
        {
            _executor.Complete(null, interrupted: true);
            _queuedDecision = null;
            _lastOutcome = null;
            _lastAction = AgentActionType.Idle;
            _lastStrategy = null;
            _requestId++;              // 진행 중인 비동기 응답을 무효화
            _awaitingResponse = false;
            _nextDecisionAllowedAt = 0f;
            _nextReflexAllowedAt = 0f;
            // 라운드마다 통제 비율을 새로 잰다. 라운드 간 누적은 분석에서 로그로 합친다.
            _llmControlledTime = 0f;
            _totalControlledTime = 0f;
            StaleDecisionCount = 0;
            _perception.ResetPerception();
            _brain?.ResetBrain();
            _fallback?.ResetBrain();
        }

        private void Update()
        {
            if (!_self.IsAlive)
            {
                _motor.Stop();
                return;
            }

            float dt = Time.deltaTime;

            // ── 1. Observe ──
            GameStateSnapshot obs = _perception.Capture(_lastAction, _lastStrategy, _lastOutcome);

            // ── 2. Act (진행 중 결정 실행) ──
            if (_executor.IsRunning) _executor.Tick(dt, obs);

            // ── 3. Reflex: 판단을 기다릴 수 없는 순간 ──
            if (TryReflex(obs, out AgentDecision reflex))
            {
                ApplyDecision(reflex, obs, interruptCurrent: true);
                return;
            }

            // ── 4. 도착한 결정을 반영 ──
            if (_queuedDecision != null && CanSwapNow())
            {
                var decision = _queuedDecision;
                _queuedDecision = null;
                ApplyDecision(decision, obs, interruptCurrent: IsBridge(_executor.CurrentDecision));
                return;
            }

            // ── 4.5 프리페치: 현재 결정이 끝나기 전에 다음 결정을 미리 요청 ──
            // 요청만 보내고 실행 중인 결정은 그대로 둔다. 응답은 _queuedDecision에 쌓였다가
            // 현재 결정이 끝나는 순간 ④에서 교체된다 → bridge 구간이 사라진다.
            if (enablePrefetch &&
                _queuedDecision == null &&
                _executor.IsRunning && !_executor.IsComplete &&
                !IsBridge(_executor.CurrentDecision) &&
                _executor.Remaining <= PrefetchLead)
            {
                TrySendRequest(obs);
            }

            // ── 5. 현재 결정이 끝났으면 다음 결정 요청 ──
            if (!_executor.IsRunning || _executor.IsComplete)
            {
                FinalizeCurrent(obs, interrupted: false);
                RequestDecision(obs);
            }
        }

        // ── 결정 요청/수신 ──

        /// <summary>
        /// 요청만 보낸다. 실행 중인 결정에는 손대지 않는다.
        /// 프리페치와 일반 요청이 공유하는 경로.
        /// </summary>
        private bool TrySendRequest(GameStateSnapshot obs)
        {
            if (_brain == null) return false;
            if (Time.time < _nextDecisionAllowedAt) return false;
            if (_awaitingResponse || _brain.IsBusy) return false;

            _requestId++;
            int id = _requestId;
            _awaitingResponse = true;
            _requestSentAt = Time.time;
            _nextDecisionAllowedAt = Time.time + minDecisionInterval;

            // 콜백보다 먼저 채워야 한다 — 규칙 Brain은 아래 호출 안에서 동기적으로 응답한다.
            _pendingContext = new DecisionContext();
            _pendingContext.CopyFrom(obs);

            // 동기 Brain(Rule)은 이 호출 안에서 콜백을 실행한다 → _queuedDecision이 즉시 채워짐.
            // 그래도 교체는 현재 결정이 끝난 뒤에만 일어나므로(CanSwapNow) 안전하다.
            _brain.RequestDecision(obs, d => HandleDecision(id, d));
            return true;
        }

        private void RequestDecision(GameStateSnapshot obs)
        {
            TrySendRequest(obs);

            if (_queuedDecision != null)
            {
                // 동기 Brain 또는 프리페치로 이미 도착해 있던 결정
                var decision = _queuedDecision;
                _queuedDecision = null;
                ApplyDecision(decision, obs, interruptCurrent: false);
            }
            else
            {
                // 비동기 응답 대기 중 → 시간을 벌 다리 행동
                StartBridge(obs);
            }
        }

        private void HandleDecision(int id, AgentDecision decision)
        {
            if (id != _requestId) return;   // 이미 무효화된 요청(리셋/중복)
            _awaitingResponse = false;

            if (decision == null)
            {
                // Brain 실패 → Fallback에게 즉시 물어본다 (제약 9번: 응답 실패 처리)
                _fallback?.RequestDecision(_perception.Current, d =>
                {
                    if (d != null) { d.source = DecisionSource.Fallback; d.context = _pendingContext; }
                    _queuedDecision = d ?? DefaultSafeDecision();
                });
                if (_queuedDecision == null) _queuedDecision = DefaultSafeDecision();
                return;
            }

            decision.latencyMs = (Time.time - _requestSentAt) * 1000f;
            decision.context = _pendingContext;

            // 프리페치 선행 시간을 실제 지연에 맞춰 따라가게 한다.
            // GPU 부하(렌더링과의 경합)에 따라 지연이 실시간으로 변하므로 고정값은 위험하다.
            _latencyEmaMs = _latencyEmaMs <= 0f
                ? decision.latencyMs
                : Mathf.Lerp(_latencyEmaMs, decision.latencyMs, 0.3f);

            _queuedDecision = decision;
        }

        private void ApplyDecision(AgentDecision decision, GameStateSnapshot obs, bool interruptCurrent)
        {
            if (_executor.IsRunning) FinalizeCurrent(obs, interruptCurrent);

            decision = RejectIfStale(decision, obs);

            if (decision.durationSec <= 0.01f)
                decision.durationSec = ActionCatalog.DefaultDuration(decision.action);

            // 지속형 행동의 TTL이 응답 지연보다 짧으면 프리페치가 제때 도착할 수 없다.
            // 1회성(공격/회피)은 애니메이션 길이가 곧 지속시간이므로 건드리지 않는다.
            if (matchDurationToLatency && enablePrefetch &&
                decision.source == DecisionSource.LLM &&
                !ActionCatalog.IsOneShot(decision.action))
            {
                decision.durationSec = Mathf.Max(decision.durationSec, PrefetchLead);
            }

            // LLMBrain만 tick을 채운다. 규칙·fallback·bridge 결정이 tick=0으로 기록되면
            // 로그를 시계열로 정렬할 수 없으므로 여기서 보정한다.
            if (decision.tick == 0)
                decision.tick = decision.context != null ? decision.context.tick : obs.tick;

            _lastAction = decision.action;

            // ai_previous_strategy는 '주 뇌가 마지막으로 세운 계획'이어야 한다.
            //
            // [왜 Fallback을 빼야 하는가]
            // 조건 B에서 Fallback 결정은 RuleBasedBrain이 고른 것이다. 그걸 그대로
            // 기록하면 다음 요청에서 LLM에게 "너의 이전 전략은 X였다"라고 말하게 되는데,
            // X는 LLM이 고른 적 없는 전략이다. 그러면 모델은 자기가 세우지도 않은 계획에서
            // '벗어나는' 결정을 하게 되고, 그게 전환으로 집계되어 churn이 부풀려진다.
            //
            // HUD·분석 스크립트의 전환율 통계도 같은 기준(LLM 또는 Rule만)을 쓰므로,
            // 여기서 기준이 어긋나면 프롬프트가 보는 세계와 지표가 세는 세계가 달라진다.
            if (decision.source == DecisionSource.LLM || decision.source == DecisionSource.Rule)
                _lastStrategy = decision.strategy;
            _executor.Begin(decision, obs);
            OnDecisionApplied?.Invoke(decision);
        }

        /// <summary>
        /// 도착한 결정이 '지금도' 실행 가능한지 마지막으로 확인한다.
        ///
        /// [왜 검증기만으로는 부족한가 — 실제로 관측된 실패]
        ///   요청 시점 : dist 3.3m, 사거리 밖 → available에 CHASE 있음
        ///   1.4초 후  : dist 1.2m, 사거리 안 → CHASE는 이미 목록에서 빠짐
        /// 그 사이에 LLM이 CHASE를 반환한다. DecisionValidator는 '요청 시점의' 목록으로
        /// 검사하므로 이걸 통과시킨다 — 그게 맞다. 모델은 자기가 본 세계에서
        /// 올바른 판단을 했고, 잘못된 판단으로 기록하면 측정이 왜곡된다.
        ///
        /// 하지만 실행은 지금 일어난다. 사거리 안에서 CHASE는 '가만히 서 있기'이므로
        /// 그대로 실행하면 1.5초를 통째로 버린다. 즉 이건 모델의 오류가 아니라
        /// '낡은 결정'이며, 검증 실패와는 다른 범주로 세어야 한다.
        ///
        /// 대응은 조용한 교정이 아니라 교체다. 낡은 결정은 버리고 Fallback에게 다시 묻되,
        /// source를 Fallback으로 남겨 LLM 통제 비율에서 정직하게 빠지게 한다.
        /// </summary>
        /// <summary>
        /// 도착 시점에 이 행동이 '실행해도 아무 일도 일어나지 않는' 상태인가.
        ///
        /// [처음에 너무 넓게 잡았다 — 대본 상대가 드러낸 것]
        /// 처음에는 "지금 available_actions에 없으면 낡은 결정"으로 판정했다.
        /// 사람이 상대일 때는 괜찮았지만, 자극이 빠르게 바뀌는 대본 상대에서는
        /// LLM 응답의 57%가 이 관문에서 버려졌고 통제 비율이 18%까지 떨어졌다.
        ///
        /// 원인은 판정 기준이 목적과 어긋난 데 있었다. available_actions는 '요청 시점에
        /// 모델이 고를 수 있는 것'을 정하는 목록이고, 그 강제는 DecisionValidator가 이미 했다.
        /// 실행 시점에 다시 물어야 할 것은 훨씬 좁다 — "지금 실행하면 아무 일도 안 일어나는가".
        ///
        /// 쿨다운으로 ATTACK이 목록에서 빠진 경우는 여기에 해당하지 않는다.
        /// 실행 계층이 쿨다운이 끝날 때까지 기다렸다가 치기 때문이다. 반면 사거리 안에서의
        /// CHASE는 실행 계층이 즉시 멈추므로 지속시간을 통째로 버린다. 그것만 막으면 된다.
        /// </summary>
        private static bool WouldBeNoOp(AgentActionType action, GameStateSnapshot obs)
        {
            // 사거리 안에서 접근은 '가만히 서 있기'와 같다. 이 관문을 만든 원래 이유다.
            if (action == AgentActionType.Chase && obs.inAttackRange) return true;

            // 상대가 보이는데 탐색하는 것도 아무것도 낳지 않는다.
            if (action == AgentActionType.Search && obs.opponentVisible) return true;

            return false;
        }

        private AgentDecision RejectIfStale(AgentDecision decision, GameStateSnapshot obs)
        {
            if (decision == null) return DefaultSafeDecision();
            if (IsBridge(decision)) return decision;
            if (decision.source == DecisionSource.Reflex) return decision;
            if (obs == null || obs.availableActions.Count == 0) return decision;
            if (!WouldBeNoOp(decision.action, obs)) return decision;

            StaleDecisionCount++;
            LastStaleAction = decision.action;

            AgentDecision replacement = null;
            if (_fallback != null && !_fallback.IsBusy)
                _fallback.RequestDecision(obs, d => replacement = d);

            // 동기 Brain이 아니면 replacement가 아직 null일 수 있다 → 안전한 기본값.
            if (replacement == null) return DefaultSafeDecision();

            replacement.source = DecisionSource.Fallback;
            replacement.context = decision.context;
            replacement.reason = "stale: " + ActionCatalog.ToWireName(decision.action) +
                                 " would be a no-op now";
            return replacement;
        }

        private void FinalizeCurrent(GameStateSnapshot obs, bool interrupted)
        {
            var outcome = _executor.Complete(obs, interrupted);
            if (outcome == null) return;

            // LLM 통제 비율 누적. Reflex는 두 조건에 공통이므로 분모에서 제외한다.
            if (outcome.source != DecisionSource.Reflex)
            {
                _totalControlledTime += outcome.durationSec;
                if (outcome.source == DecisionSource.LLM || outcome.source == DecisionSource.Rule)
                    _llmControlledTime += outcome.durationSec;
            }

            _lastOutcome = outcome;
            _brain?.OnOutcome(outcome);
            OnOutcomeProduced?.Invoke(outcome);
        }

        // ── 다리(bridge) 행동: 응답 대기 중의 안전한 기본 행동 ──

        private void StartBridge(GameStateSnapshot obs)
        {
            if (_executor.IsRunning && !_executor.IsComplete) return;

            var bridge = AgentDecision.Simple(
                ChooseBridgeAction(obs), "bridge_hold", bridgeDuration,
                DecisionSource.Fallback, "waiting for decision");
            ApplyDecision(bridge, obs, interruptCurrent: false);
        }

        /// <summary>
        /// 다리 행동은 '유리해지려는' 행동이 아니라 '손해보지 않는' 행동이어야 한다.
        /// 여기서 공격을 넣으면 LLM 없이도 강해져 실험이 오염된다.
        /// </summary>
        private AgentActionType ChooseBridgeAction(GameStateSnapshot obs)
        {
            if (!obs.opponentVisible) return AgentActionType.Search;
            if (obs.incomingAttack && obs.selfCanDodge) return AgentActionType.DodgeBack;
            return AgentActionType.MaintainDistance;
        }

        private static bool IsBridge(AgentDecision d) => d != null && d.strategy == "bridge_hold";

        private bool CanSwapNow()
        {
            if (!_executor.IsRunning) return true;
            if (_executor.IsComplete) return true;
            // 다리 행동은 언제든 실제 결정으로 교체 가능 (지연 은폐의 핵심)
            return IsBridge(_executor.CurrentDecision);
        }

        private static AgentDecision DefaultSafeDecision() =>
            AgentDecision.Simple(AgentActionType.MaintainDistance, "safe_default",
                0.6f, DecisionSource.Fallback, "no brain response");

        // ── 반사 계층 ──

        private bool TryReflex(GameStateSnapshot obs, out AgentDecision decision)
        {
            decision = null;
            if (!enableReflexLayer) return false;
            if (!obs.incomingAttack) return false;
            if (Time.time < _nextReflexAllowedAt) return false;

            var current = _executor.CurrentDecision?.action;
            if (current == AgentActionType.Block ||
                current == AgentActionType.DodgeBack ||
                current == AgentActionType.DodgeLeft ||
                current == AgentActionType.DodgeRight) return false;

            decision = obs.selfCanDodge
                ? AgentDecision.Simple(AgentActionType.DodgeBack, "reflex_evade", 0.4f,
                    DecisionSource.Reflex, "incoming attack within reaction window")
                : AgentDecision.Simple(AgentActionType.Block, "reflex_guard", 0.5f,
                    DecisionSource.Reflex, "incoming attack, no stamina to dodge");

            _nextReflexAllowedAt = Time.time + reflexCooldown;
            return true;
        }
    }
}
