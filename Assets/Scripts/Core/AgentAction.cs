using System;
using System.Collections.Generic;

namespace AIvsPlayer.Core
{
    /// <summary>
    /// LLM과 Unity 사이의 '유일한 계약'.
    ///
    /// [아키텍처상 역할 — 환각 방지의 핵심]
    /// LLM은 자유 텍스트로 무엇이든 말할 수 있지만, 이 enum에 없는 것은
    /// 시스템에 절대 들어올 수 없다. Unity가 실행 가능한 행동의 폐집합(closed set)이며
    /// 동시에 프롬프트의 available_actions 목록이자 JSON Schema의 enum이 된다.
    /// 새 행동을 추가할 때는 반드시 (1) 이 enum (2) ActionExecutor의 실행 코드
    /// (3) ActionCatalog의 설명문 — 세 곳을 함께 수정한다.
    /// </summary>
    public enum AgentActionType
    {
        Idle = 0,
        Chase = 1,              // 상대에게 접근
        Retreat = 2,            // 뒤로 물러남
        MaintainDistance = 3,   // 선호 거리 밴드 유지
        StrafeLeft = 4,
        StrafeRight = 5,
        DodgeLeft = 6,
        DodgeRight = 7,
        DodgeBack = 8,
        Attack = 9,
        Block = 10,
        Search = 11             // 상대를 놓쳤을 때 탐색
    }

    /// <summary>결정을 누가 내렸는가. 연구 분석 시 LLM 개입 비율을 측정하는 데 쓰인다.</summary>
    public enum DecisionSource
    {
        Rule,       // Rule-Based Agent(A)
        LLM,        // Generative Agent(B)의 정상 응답
        Cache,      // 이전 LLM 결정 재사용
        Fallback,   // LLM 실패/타임아웃 → 규칙 대체
        Reflex      // 반사 계층(공통) 강제 개입
    }

    /// <summary>
    /// Brain이 반환하는 구조화된 결정. LLM의 JSON 응답이 그대로 매핑되는 형태이며,
    /// RuleBasedBrain도 동일한 타입을 반환한다 → 두 에이전트가 완전히 교체 가능.
    /// </summary>
    [Serializable]
    public class AgentDecision
    {
        /// <summary>LLM이 인식한 상황 요약(자연어). 실행에는 쓰이지 않고 로깅/해석용.</summary>
        public string observation;
        /// <summary>상위 전략 라벨. 예: "evade_and_counter", "bait_and_punish"</summary>
        public string strategy;
        /// <summary>실제 실행 명령. 이것만이 Unity를 움직인다.</summary>
        public AgentActionType action;
        /// <summary>이 결정을 유지할 시간(초). 지속형 행동의 TTL.</summary>
        public float durationSec = 0.8f;
        /// <summary>MaintainDistance 등에서 사용할 목표 거리(m). 0이면 기본값.</summary>
        public float targetDistance;
        public string reason;
        public float confidence = 1f;

        // 런타임 메타데이터 (LLM이 채우지 않음)
        public DecisionSource source = DecisionSource.Rule;
        public int tick;
        public float latencyMs;

        /// <summary>
        /// 이 결정이 '무엇을 보고' 내려졌는지. 요청 시점에 채워진다.
        /// 실행 시점이 아니라 요청 시점이어야 하는 이유는 프리페치 때문이다 —
        /// 결정이 적용될 때의 상태는 모델이 본 상태가 아니다.
        /// </summary>
        public DecisionContext context;

        /// <summary>
        /// 모델이 available_strategies에 없는 전략 라벨을 냈는가.
        ///
        /// [왜 따로 세는가]
        /// 행동(action)은 폐집합으로 강제되지만 전략(strategy)은 그렇지 않다.
        /// 전략은 실행에 쓰이지 않으므로 거부하면 멀쩡한 행동까지 버리게 되고,
        /// 그렇다고 조용히 고치면 LLM이 하지 않은 판단을 LLM의 것으로 기록하게 된다.
        /// 그래서 거부도 교정도 하지 않고 '센다'.
        ///
        /// 이 값이 중요한 이유는 적응성 분석의 대상이 바로 전략 라벨이기 때문이다.
        /// 모델이 제시된 목록을 무시하고 있다면, 전략 기반 지표 전체가 오염된 것이다.
        /// </summary>
        public bool strategyOffMenu;

        public AgentDecision Clone() => (AgentDecision)MemberwiseClone();

        public static AgentDecision Simple(AgentActionType action, string strategy,
            float duration, DecisionSource source, string reason = null)
        {
            return new AgentDecision
            {
                action = action,
                strategy = strategy,
                durationSec = duration,
                source = source,
                reason = reason
            };
        }

        public override string ToString() =>
            $"[{source}] {strategy}/{action} ({durationSec:0.00}s) :: {reason}";
    }

    /// <summary>
    /// 하나의 결정이 조건으로 삼은 상황의 압축본.
    ///
    /// [왜 필요한가 — 연구 관점]
    /// 기존 로그는 "언제 어떤 전략을 골랐는가"만 남겼다. 그것만으로는
    /// "플레이어가 근접 공격을 반복했더니 전략이 바뀌었다"를 주장할 수 없다.
    /// 전략이 자주 바뀌는 에이전트는 무엇을 하든 가끔 패턴과 겹쳐 보이기 때문이다.
    /// 인과를 말하려면 결정과 '그때의 플레이어 패턴'이 같은 레코드에 있어야 하고,
    /// 그래야 조건부 전환율을 기저 전환율과 비교할 수 있다.
    ///
    /// [학습용이 아님 — 제약 1번]
    /// 이 값은 기록되기만 한다. 어떤 코드도 이걸 되읽어 행동을 결정하지 않는다.
    /// </summary>
    [Serializable]
    public class DecisionContext
    {
        public int tick;
        public float distance;
        public bool inAttackRange;
        public bool incomingAttack;
        public bool openingAvailable;
        public float selfStamina01;
        public float hpAdvantage;
        public float opponentPassiveSeconds;
        public float secondsSinceLastExchange;

        /// <summary>직전 결정의 전략. 전환 여부 판정의 기준선.</summary>
        public string previousStrategy;

        /// <summary>최근 상대 행동열. 예: "Approach,Attack,AttackRecovery,Attack"</summary>
        public string opponentPattern;

        /// <summary>
        /// 최근 관측창에서 상대가 공격 동작에 쓴 비율(0~1).
        /// "플레이어가 근접 공격을 반복하는가"를 하나의 연속 변수로 만든 것 —
        /// 적응성 분석의 독립변수가 된다.
        /// </summary>
        public float opponentAttackRatio;

        public int availableCount;

        /// <summary>
        /// 제시된 전략 개수. '유지율이 높다'는 주장의 우연 기준선을 계산하려면 반드시 필요하다 —
        /// 선택지가 5개면 무작위로 골라도 20%는 유지된 것처럼 보이기 때문이다.
        /// </summary>
        public int strategyCount;

        public void CopyFrom(GameStateSnapshot s)
        {
            tick = s.tick;
            distance = s.distance;
            inAttackRange = s.inAttackRange;
            incomingAttack = s.incomingAttack;
            openingAvailable = s.openingAvailable;
            selfStamina01 = s.selfStamina01;
            hpAdvantage = s.hpAdvantage;
            opponentPassiveSeconds = s.opponentPassiveSeconds;
            secondsSinceLastExchange = s.secondsSinceLastExchange;
            previousStrategy = s.selfPreviousStrategy;

            var recent = s.recentOpponentActions;
            opponentPattern = recent.Count > 0 ? string.Join(",", recent.ToArray()) : "";

            int attacks = 0;
            for (int i = 0; i < recent.Count; i++)
                if (IsAttackAction(recent[i])) attacks++;
            opponentAttackRatio = recent.Count > 0 ? attacks / (float)recent.Count : 0f;

            availableCount = s.availableActions.Count;
            strategyCount = s.availableStrategies.Count;
        }

        /// <summary>
        /// 선딜·타격·후딜을 모두 '공격 시도'로 센다. 한 번의 공격이 세 단계로
        /// 관측되므로 타격 프레임만 세면 공격 빈도가 심하게 과소평가된다.
        /// </summary>
        private static bool IsAttackAction(string a)
        {
            return a == "Attack" || a == "AttackWindup" || a == "AttackRecovery";
        }
    }

    /// <summary>
    /// Agent 루프의 Feedback 단계. 실행된 행동이 실제로 어떤 결과를 냈는지 기록해
    /// (1) 다음 프롬프트의 짧은 피드백 문장으로 쓰이고
    /// (2) 평가 지표(적응성, 일관성) 산출의 원자료가 된다.
    /// </summary>
    [Serializable]
    public class ActionOutcome
    {
        public int tick;
        public AgentActionType action;
        public string strategy;
        public DecisionSource source;

        public bool completed;         // TTL을 채우고 정상 종료
        public bool interrupted;       // 반사 계층/피격으로 중단

        public float damageDealt;
        public float damageTaken;
        public bool evadedAttack;      // 무적 프레임으로 회피 성공
        public bool blockedAttack;
        public bool attackWhiffed;

        public float distanceBefore;
        public float distanceAfter;
        public float durationSec;

        /// <summary>LLM 프롬프트에 넣을 한 줄 요약. 토큰을 아끼기 위해 극도로 압축한다.</summary>
        public string ToFeedbackLine()
        {
            var parts = new List<string>(4);
            if (damageDealt > 0f) parts.Add($"dealt {damageDealt:0}");
            if (damageTaken > 0f) parts.Add($"took {damageTaken:0}");
            if (evadedAttack) parts.Add("evaded");
            if (blockedAttack) parts.Add("blocked");
            if (attackWhiffed) parts.Add("whiffed");
            if (interrupted) parts.Add("interrupted");
            if (parts.Count == 0) parts.Add("no contact");
            return $"{action}: {string.Join(", ", parts)} (dist {distanceBefore:0.0}->{distanceAfter:0.0})";
        }
    }
}
