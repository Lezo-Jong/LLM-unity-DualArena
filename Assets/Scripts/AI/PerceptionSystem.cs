using System.Collections.Generic;
using AIvsPlayer.Core;
using AIvsPlayer.GameState;
using UnityEngine;

namespace AIvsPlayer.AI
{
    /// <summary>
    /// GameStateManager의 객관적 사실 → '이 에이전트가 인지한 상황'으로 변환.
    ///
    /// [아키텍처상 역할 — Perception 단계]
    /// 1) 시야/거리 제약을 적용한다 (전지적 AI 방지).
    /// 2) 원시 수치를 '전술적 의미'로 승격시킨다.
    ///    distance=1.8, opponentAction=AttackWindup  →  incomingAttack = true
    ///    이 승격이 없으면 LLM이 매번 숫자에서 위험도를 재발명해야 하고,
    ///    그 과정에서 환각과 판단 흔들림이 발생한다.
    /// 3) availableActions를 '지금 실제로 가능한 것'으로만 좁힌다.
    ///    → LLM이 스태미나 없는데 DODGE를 고르는 종류의 오류를 원천 차단.
    ///
    /// 중요: 이 계층은 Rule Agent와 LLM Agent가 똑같이 사용한다.
    /// 지각 능력을 동일하게 맞춰야 '판단력'만 비교할 수 있다.
    /// </summary>
    [RequireComponent(typeof(Combatant))]
    public class PerceptionSystem : MonoBehaviour
    {
        [Header("Sensing")]
        [Tooltip("체크 해제 시 전지적 관찰(연구 기본값). 체크 시 시야각/거리 제약 적용.")]
        [SerializeField] private bool useFieldOfView = false;
        [SerializeField] private float fieldOfViewDegrees = 180f;
        [SerializeField] private float maxSightRange = 25f;
        [Tooltip("시야가 끊긴 뒤 마지막 위치를 기억하는 시간")]
        [SerializeField] private float memoryOfLastSeenSec = 2.5f;

        [Header("Tactical thresholds")]
        [Tooltip("이 값 이하 HP 비율이면 low_hp 플래그")]
        [SerializeField, Range(0f, 1f)] private float lowHpThreshold = 0.35f;
        [Tooltip("상대 공격 선딜을 '위협'으로 볼 거리 배율 (상대 사거리 기준)")]
        [SerializeField] private float threatRangeMultiplier = 1.35f;
        [Tooltip("반격 기회로 볼 거리 배율 (내 사거리 기준)")]
        [SerializeField] private float punishRangeMultiplier = 1.8f;

        [Header("Stalemate pressure")]
        [Tooltip("아무도 피해를 입지 않은 채 이 시간이 지나면 소극적 행동(IDLE/RETREAT/" +
                 "MAINTAIN_DISTANCE)을 선택지에서 제거한다.\n\n" +
                 "프롬프트로 '적극적으로 하라'고 부탁하는 것보다 확실하다. " +
                 "소형 모델은 긴 지시문의 뒤쪽 규칙을 잘 따르지 않지만, " +
                 "available_actions에 없는 행동은 애초에 고를 수가 없다.\n\n" +
                 "★ RuleBasedBrain의 stalemateSeconds와 반드시 같은 값으로 유지할 것.")]
        [SerializeField] private float stalemateSeconds = 5f;

        [Tooltip("이 시간을 넘기면 횡이동까지 제거해 접근만 남긴다. 단계적 압박.")]
        [SerializeField] private float hardStalemateSeconds = 10f;

        [Tooltip("상대가 이 시간 이상 무방비(정지·비접근·비공격)면 즉시 공세로 전환한다.\n\n" +
                 "교착 타이머와 별개다. 교착은 '둘 다 소극적'이지만 이건 '상대만 무방비'이고, " +
                 "그건 기다릴 이유가 없는 공짜 기회다. 짧게 잡아야 한다.")]
        [SerializeField] private float passiveOpponentSeconds = 1.2f;

        [Header("Memory window")]
        [Tooltip("프롬프트/규칙에 넘길 최근 행동 개수. 크게 잡으면 토큰만 늘고 판단은 흐려진다.")]
        [SerializeField] private int recentActionWindow = 6;

        private Combatant _self;
        private Combatant _opponent;
        private readonly GameStateSnapshot _snapshot = new GameStateSnapshot();
        private float _lastSeenTime = -999f;
        private float _opponentActiveTime;

        /// <summary>Phase 5에서 MemoryManager가 여기에 주입된다. null이어도 동작한다.</summary>
        public IMemorySource Memory { get; set; }

        /// <summary>마지막으로 캡처된 관찰. 매 프레임 재사용되는 단일 인스턴스다.</summary>
        public GameStateSnapshot Current => _snapshot;

        private void Awake() => _self = GetComponent<Combatant>();

        public void Initialize(Combatant opponent) => _opponent = opponent;

        /// <summary>
        /// 관찰 1회. AIAgentController가 결정 주기마다 호출한다.
        /// GC 할당을 피하기 위해 동일 스냅샷 객체를 갱신한다.
        /// </summary>
        public GameStateSnapshot Capture(AgentActionType previousAction, string previousStrategy, ActionOutcome lastOutcome)
        {
            if (_opponent == null && _self != null) _opponent = _self.Opponent;
            var gsm = GameStateManager.Instance;
            if (gsm == null || _opponent == null) return _snapshot;

            gsm.FillObjectiveState(_self, _opponent, _snapshot);

            // ── 1. 시야 제약 ──
            _snapshot.opponentVisible = EvaluateVisibility(_snapshot);

            // ── 2. 파생 전술 플래그 ──
            var oppStats = _opponent.Combat.Stats;
            var selfStats = _self.Combat.Stats;

            _snapshot.incomingAttack =
                _snapshot.opponentVisible &&
                (_snapshot.opponentAction == ObservedAction.AttackWindup ||
                 _snapshot.opponentAction == ObservedAction.Attack) &&
                _snapshot.distance <= oppStats.attackRange * threatRangeMultiplier;

            _snapshot.openingAvailable =
                _snapshot.opponentVisible &&
                (_snapshot.opponentAction == ObservedAction.AttackRecovery ||
                 _snapshot.opponentAction == ObservedAction.Stunned) &&
                _snapshot.distance <= selfStats.attackRange * punishRangeMultiplier;

            _snapshot.selfLowHp = _snapshot.selfHp / Mathf.Max(1f, _snapshot.selfHpMax) <= lowHpThreshold;
            _snapshot.opponentLowHp = _snapshot.opponentHp / Mathf.Max(1f, _snapshot.opponentHpMax) <= lowHpThreshold;

            // 상대가 '위협'을 만들고 있는가. 공격·접근 어느 쪽도 아니면 무방비로 본다.
            bool opponentThreatening =
                _snapshot.opponentAction == ObservedAction.AttackWindup ||
                _snapshot.opponentAction == ObservedAction.Attack ||
                _snapshot.opponentAction == ObservedAction.AttackRecovery ||
                _snapshot.opponentAction == ObservedAction.Approach ||
                _snapshot.closingSpeed > 0.4f;
            if (opponentThreatening) _opponentActiveTime = Time.time;
            _snapshot.opponentPassiveSeconds = Time.time - _opponentActiveTime;

            _snapshot.selfPreviousAction = previousAction;
            _snapshot.selfPreviousStrategy = previousStrategy;
            _snapshot.lastOutcome = lastOutcome?.ToFeedbackLine();

            // ── 3. Short-Term Memory ──
            _opponent.FillRecentActions(_snapshot.recentOpponentActions, recentActionWindow);
            _self.FillRecentActions(_snapshot.recentSelfActions, recentActionWindow);

            _snapshot.memoryHighlights.Clear();
            Memory?.FillHighlights(_snapshot.memoryHighlights);

            // ── 4. 실행 가능 행동 제한 ──
            BuildAvailableActions(_snapshot);

            // 전략은 행동에서 파생된다. 수행할 수단이 하나도 없는 전략을 열어 두면
            // 모델이 그것을 고르는 순간 반드시 실행 불가 행동으로 이어진다.
            LLM.StrategyCatalog.BuildAvailable(
                _snapshot.availableActions, _snapshot, _snapshot.availableStrategies);

            return _snapshot;
        }

        private bool EvaluateVisibility(GameStateSnapshot s)
        {
            if (!useFieldOfView) return true;

            bool inCone = Mathf.Abs(s.bearingToOpponent) <= fieldOfViewDegrees * 0.5f;
            bool inRange = s.distance <= maxSightRange;
            if (inCone && inRange)
            {
                _lastSeenTime = Time.time;
                return true;
            }
            return Time.time - _lastSeenTime <= memoryOfLastSeenSec;
        }

        /// <summary>
        /// "지금 실제로 가능한 행동"만 남긴다. LLM 프롬프트의 available_actions가 되고
        /// JSON Schema의 enum으로도 쓰여 이중으로 환각을 막는다.
        /// </summary>
        private void BuildAvailableActions(GameStateSnapshot s)
        {
            List<AgentActionType> list = s.availableActions;
            list.Clear();

            if (!s.opponentVisible)
            {
                list.Add(AgentActionType.Search);
                list.Add(AgentActionType.Idle);
                return;
            }

            // 교착 압박: 소극적 선택지를 단계적으로 제거한다.
            // 체력이나 스태미나가 낮으면 물러설 권리를 남겨 둔다 — 그건 소극이 아니라 판단이다.
            // 저체력은 '공세를 포기할 이유'가 아니다. 영구 후퇴는 시간 초과 판정패로 직결된다.
            // 스태미나만이 물러설 실질적 이유이며, 지고 있다면 오히려 교전을 강제해야 한다.
            bool losing = s.hpAdvantage < -0.1f;
            bool canAffordAggression = s.selfStamina01 > 0.3f && (!s.selfLowHp || losing);

            // 상대가 무방비면 교착 타이머를 기다리지 않는다. 지금이 기회다.
            bool opponentOpen = canAffordAggression && s.opponentPassiveSeconds > passiveOpponentSeconds;

            bool stalled = opponentOpen ||
                (canAffordAggression && s.secondsSinceLastExchange > stalemateSeconds);
            bool hardStalled = canAffordAggression &&
                (s.secondsSinceLastExchange > hardStalemateSeconds ||
                 s.opponentPassiveSeconds > passiveOpponentSeconds * 2f);

            if (!stalled)
            {
                list.Add(AgentActionType.Idle);
                list.Add(AgentActionType.Retreat);
                list.Add(AgentActionType.MaintainDistance);
            }

            // ★ 이미 사거리 안이면 CHASE는 무의미하다.
            //   실행 계층은 사거리 안에서 CHASE를 받으면 그냥 멈춘다(= 아무것도 안 함).
            //   그런데 모델은 'aggressive_chase' 전략과 짝이 맞는다는 이유로 이걸 계속 골랐고,
            //   결과적으로 붙어 있으면서 1.5초씩 정지하는 무한 대기가 발생했다.
            //   '실행해도 아무 일도 일어나지 않는 행동'은 불가능한 행동과 똑같이 취급한다.
            if (!s.inAttackRange) list.Add(AgentActionType.Chase);

            if (s.selfCanAttack) list.Add(AgentActionType.Attack);

            // 위협이 있으면 방어는 항상 유효하다. 교착 중 허공에 가드하는 것만 막는다.
            if (!stalled || s.incomingAttack) list.Add(AgentActionType.Block);

            // 횡이동: 사거리 안에서는 각을 만드는 의미가 있으므로 강한 교착에서도 남긴다.
            if (!hardStalled || s.inAttackRange)
            {
                list.Add(AgentActionType.StrafeLeft);
                list.Add(AgentActionType.StrafeRight);
            }

            if (s.selfCanDodge)
            {
                list.Add(AgentActionType.DodgeLeft);
                list.Add(AgentActionType.DodgeRight);
                list.Add(AgentActionType.DodgeBack);
            }

            // 안전장치: 가지치기가 겹쳐 아무것도 남지 않는 상황을 방지한다.
            if (list.Count == 0) list.Add(AgentActionType.Idle);
        }

        public void ResetPerception()
        {
            _lastSeenTime = -999f;
            _opponentActiveTime = Time.time;
            _snapshot.Clear();
        }
    }

    /// <summary>
    /// Phase 5(MemoryManager)를 위한 이음새(seam).
    /// Phase 2~4에서는 구현체가 없어도 전체 파이프라인이 그대로 동작한다.
    /// </summary>
    public interface IMemorySource
    {
        /// <summary>"opponent attacked in 4 of last 5 exchanges" 같은 요약 문장을 채운다.</summary>
        void FillHighlights(List<string> buffer);
    }
}
