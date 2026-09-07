using System;
using System.Collections;
using AIvsPlayer.Core;
using AIvsPlayer.GameState;
using UnityEngine;

namespace AIvsPlayer.AI
{
    /// <summary>
    /// Agent A — 베이스라인 의사결정자 (우선순위 기반 규칙 + 소량의 확률적 변주).
    ///
    /// [아키텍처상 역할]
    /// 1) 실험의 대조군. 따라서 '허수아비'여서는 안 된다. 약한 베이스라인과 비교해
    ///    "LLM이 더 낫다"고 말하는 것은 연구적으로 무의미하므로, 여기서는
    ///    숙련된 개발자가 짤 법한 수준의 견고한 규칙을 구현한다.
    /// 2) LLM Agent의 Fallback. LLM이 죽어도 게임은 이 뇌로 계속 돌아간다.
    ///
    /// [의도적으로 하지 않는 것]
    /// 상대의 '패턴'을 해석하지 않는다. 규칙 AI는 현재 상태의 함수일 뿐이다.
    /// 반복 패턴 인식·의미적 맥락 해석은 LLM Agent의 차별점으로 남겨둔다.
    /// 이것이 두 조건의 이론적 대비점(contrast)이다.
    ///
    /// [재현성]
    /// System.Random을 seed로 고정한다. 같은 seed·같은 입력이면 같은 결정이 나오므로
    /// 실험 재현과 디버깅이 가능하다 (UnityEngine.Random은 전역 상태라 쓰지 않는다).
    /// </summary>
    public class RuleBasedBrain : MonoBehaviour, IAgentBrain
    {
        [Header("Identity")]
        [SerializeField] private string brainId = "rule_v1";
        [SerializeField] private int seed = 1234;

        [Header("Engagement distances")]
        [SerializeField] private float engageDistance = 2.0f;
        [SerializeField] private float keepDistance = 3.2f;
        [SerializeField] private float disengageDistance = 6.0f;

        [Header("Thresholds")]
        [SerializeField, Range(0f, 1f)] private float lowStamina = 0.3f;
        [SerializeField, Range(0f, 1f)] private float lowHp = 0.35f;
        [Tooltip("빈틈을 봤을 때 반격을 시도할 확률 (1.0이면 기계적으로 완벽)")]
        [SerializeField, Range(0f, 1f)] private float punishProbability = 0.85f;
        [Tooltip("위협 감지 시 회피 대신 방어를 고를 확률")]
        [SerializeField, Range(0f, 1f)] private float blockOverDodgeProbability = 0.35f;

        [Tooltip("아무도 피해를 입지 않은 채 이 시간이 지나면 먼저 교전을 강제한다. " +
                 "LLM 프롬프트의 값과 반드시 동일하게 유지할 것 — 다르면 교란변수가 된다.")]
        [SerializeField] private float stalemateSeconds = 5f;

        [Tooltip("상대가 이 시간 이상 무방비면 즉시 공세로 전환. " +
                 "PerceptionSystem의 passiveOpponentSeconds와 같은 값을 유지할 것.")]
        [SerializeField] private float passiveOpponentSeconds = 1.2f;

        [Tooltip("연속 공격 허용 횟수. 낮으면 소극적으로 보이고, 높으면 스태미나가 먼저 바닥난다.")]
        [SerializeField] private int maxConsecutiveAttacks = 3;

        [Header("Fairness control")]
        [Tooltip("LLM Agent와 응답 지연을 맞추기 위한 인위적 지연(ms). " +
                 "0이면 즉시 응답. 실험에서 '지연'을 통제변수로 만들 때 사용.")]
        [SerializeField] private float simulatedLatencyMs = 0f;

        private System.Random _rng;
        private Combatant _self;
        private Combatant _opponent;
        private int _strafeDir = 1;
        private int _consecutiveAttacks;

        public string BrainId => brainId;
        public DecisionSource Source => DecisionSource.Rule;
        public bool IsBusy { get; private set; }

        private void Awake() => _rng = new System.Random(seed);

        public void Initialize(Combatant self, Combatant opponent)
        {
            _self = self;
            _opponent = opponent;
            if (_rng == null) _rng = new System.Random(seed);
        }

        public void ResetBrain()
        {
            _rng = new System.Random(seed);
            _strafeDir = 1;
            _consecutiveAttacks = 0;
            IsBusy = false;
            StopAllCoroutines();
        }

        public void RequestDecision(GameStateSnapshot obs, Action<AgentDecision> onDecision)
        {
            if (simulatedLatencyMs <= 0f)
            {
                onDecision(Decide(obs));
                return;
            }
            IsBusy = true;
            StartCoroutine(DelayedDecision(obs, onDecision));
        }

        private IEnumerator DelayedDecision(GameStateSnapshot obs, Action<AgentDecision> onDecision)
        {
            // 스냅샷은 재사용 객체이므로 지연 후에는 '그때의' 상태가 아님에 유의.
            // 규칙 브레인은 최신 상태로 판단하는 편이 자연스러워 그대로 사용한다.
            yield return new WaitForSeconds(simulatedLatencyMs / 1000f);
            IsBusy = false;
            onDecision(Decide(obs));
        }

        public void OnOutcome(ActionOutcome outcome)
        {
            if (outcome == null) return;
            if (outcome.action == AgentActionType.Attack) _consecutiveAttacks++;
            else _consecutiveAttacks = 0;
        }

        /// <summary>우선순위 사다리. 위에서 걸리는 규칙이 곧 그 순간의 전략이다.</summary>
        private AgentDecision Decide(GameStateSnapshot s)
        {
            // 0. 상대를 잃음
            if (!s.opponentVisible)
                return Make(AgentActionType.Search, "reacquire", 1.0f, "opponent not visible");

            float selfHp01 = s.selfHp / Mathf.Max(1f, s.selfHpMax);

            // 1. 눈앞의 위협 — 가장 높은 우선순위
            if (s.incomingAttack)
            {
                if (s.selfCanDodge && Roll() > blockOverDodgeProbability)
                    return Make(PickDodge(s), "evade_incoming", 0.4f, "opponent attack detected in range");
                return Make(AgentActionType.Block, "guard_incoming", 0.5f, "opponent attack detected, guarding");
            }

            // 2. 상대의 빈틈 — 확실한 이득
            if (s.openingAvailable && s.selfCanAttack && Roll() < punishProbability)
                return Make(AgentActionType.Attack, "punish_recovery", 0.9f, "opponent is recovering");

            // 3. 자원 고갈 — 물러나서 회복
            if (s.selfStamina01 < lowStamina && s.distance < keepDistance)
                return Make(AgentActionType.Retreat, "recover_stamina", 0.8f, "stamina low, creating space");

            // 4. 체력 열세 — '모드 전환'이 아니라 '짧은 회복'이어야 한다.
            //    영구 후퇴는 시간 초과 시 체력 비율 판정으로 확정 패배다.
            //    스태미나까지 부족할 때만, 그리고 붙어 있을 때만 잠깐 뺀다.
            if (selfHp01 < lowHp && !s.opponentLowHp &&
                s.selfStamina01 < 0.6f && s.distance < keepDistance)
                return Make(AgentActionType.Retreat, "recover_stamina", 0.7f, "hp low, buying recovery time");

            // 5. 상대 체력 열세 — 압박
            if (s.opponentLowHp && s.selfStamina01 > lowStamina)
            {
                if (s.distance > engageDistance)
                    return Make(AgentActionType.Chase, "finish_pressure", 0.8f, "opponent hp low, closing in");
                if (s.selfCanAttack)
                    return Make(AgentActionType.Attack, "finish_pressure", 0.9f, "opponent hp low, attacking");
            }

            // 5.5 상대가 무방비 — 공짜 기회이므로 즉시 파고든다.
            //     LLM 쪽에도 같은 규칙을 넣었다. 한쪽만 있으면 실험이 오염된다.
            if (s.opponentPassiveSeconds > passiveOpponentSeconds && s.selfStamina01 > lowStamina)
            {
                if (s.distance > engageDistance)
                    return Make(AgentActionType.Chase, "aggressive_chase", 0.8f, "opponent is passive, closing in");
                if (s.selfCanAttack)
                    return Make(AgentActionType.Attack, "pressure", 0.9f, "opponent is defenceless");
            }

            // 6. 교착 타개 — 아무도 안 때린 지 오래면 먼저 붙는다.
            //    LLM Agent에도 같은 압력을 넣었으므로 여기에도 반드시 있어야 한다.
            //    한쪽만 교착을 깨면 그건 판단력 차이가 아니라 '설정 차이'가 되어 실험을 오염시킨다.
            if (s.secondsSinceLastExchange > stalemateSeconds && s.selfStamina01 > lowStamina)
            {
                if (s.distance > engageDistance)
                    return Make(AgentActionType.Chase, "aggressive_chase", 0.9f, "stalemate, forcing engagement");
                if (s.selfCanAttack)
                    return Make(AgentActionType.Attack, "pressure", 0.9f, "stalemate, committing");
            }

            // 7. 거리 조정
            if (s.distance > disengageDistance)
                return Make(AgentActionType.Chase, "close_gap", 1.0f, "too far to threaten");


            // 7. 사거리 안 — 공격 (단, 무한 연타는 막는다)
            if (s.distance <= engageDistance && s.selfCanAttack && _consecutiveAttacks < maxConsecutiveAttacks)
                return Make(AgentActionType.Attack, "pressure", 0.9f, "in range and ready");

            // 8. 기본 운영 — 소극적 배회를 기본값으로 두지 않는다.
            //    사거리 안이면 공격, 밖이면 접근. 횡이동은 '공격할 수 없을 때'만.
            if (s.distance > engageDistance)
                return Make(AgentActionType.Chase, "pressure", 0.8f, "closing to attack range");

            if (s.selfCanAttack)
                return Make(AgentActionType.Attack, "pressure", 0.9f, "in range, attacking");

            // 사거리 안인데 공격 불가(쿨다운/스태미나) → 각을 만들며 대기
            if (Roll() < 0.5f) _strafeDir = -_strafeDir;
            return Make(_strafeDir > 0 ? AgentActionType.StrafeRight : AgentActionType.StrafeLeft,
                "reposition", 0.6f, "waiting for attack window", keepDistance);
        }

        private AgentActionType PickDodge(GameStateSnapshot s)
        {
            // 뒤로 빼면 다시 붙어야 하므로, 벽이 가까우면 옆으로 피한다.
            if (s.distanceToArenaEdge < 2f)
                return Roll() < 0.5f ? AgentActionType.DodgeLeft : AgentActionType.DodgeRight;
            float r = Roll();
            if (r < 0.45f) return AgentActionType.DodgeBack;
            return r < 0.725f ? AgentActionType.DodgeLeft : AgentActionType.DodgeRight;
        }

        private float Roll() => (float)_rng.NextDouble();

        private AgentDecision Make(AgentActionType action, string strategy, float duration,
            string reason, float targetDistance = 0f)
        {
            return new AgentDecision
            {
                action = action,
                strategy = strategy,
                durationSec = duration,
                reason = reason,
                targetDistance = targetDistance,
                confidence = 1f,
                source = DecisionSource.Rule,
                observation = null
            };
        }
    }
}
