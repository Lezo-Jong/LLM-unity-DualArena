using System;
using System.Collections.Generic;
using UnityEngine;

namespace AIvsPlayer.Core
{
    /// <summary>외부에서 '관찰 가능한' 행동 라벨. 내부 코루틴 상태가 아니라 상대가 볼 수 있는 것만.</summary>
    public enum ObservedAction
    {
        Idle = 0,
        Approach = 1,
        Retreat = 2,
        Strafe = 3,
        AttackWindup = 4,   // "공격을 준비 중" — 반응 가능한 신호
        Attack = 5,
        AttackRecovery = 6, // "빈틈" — 반격 기회
        Block = 7,
        Dodge = 8,
        Stunned = 9,
        Dead = 10
    }

    /// <summary>
    /// Agent가 한 번의 결정을 내릴 때 볼 수 있는 세계의 전부.
    ///
    /// [아키텍처상 역할 — 제약 7번(환각 방지)의 실체]
    /// LLM에게 전달되는 정보는 오직 이 객체에서만 생성된다. LLM은 여기에 없는
    /// 사실(예: "상대가 마법을 쓰려 한다")을 만들어낼 수 없고, 만들어내더라도
    /// action 필드가 AgentActionType enum으로 제한되므로 시스템에 침투하지 못한다.
    ///
    /// self/opponent 로 이름을 잡은 이유: Agent A vs Agent B (AI끼리) 대전도
    /// 같은 코드로 돌려야 실험 설계가 확장되기 때문이다.
    /// LLM 프롬프트로 직렬화될 때는 ai_hp / player_hp 형태로 이름이 바뀐다.
    /// </summary>
    [Serializable]
    public class GameStateSnapshot
    {
        [Header("Meta")]
        public int tick;
        public float matchTime;

        [Header("Self")]
        public float selfHp;
        public float selfHpMax;
        public float selfStamina01;
        public ObservedAction selfAction;
        public AgentActionType selfPreviousAction;
        /// <summary>직전에 채택한 전략 라벨. 일관성 유지의 기준점이 된다.</summary>
        public string selfPreviousStrategy;
        public bool selfCanAttack;
        public bool selfCanDodge;

        [Header("Opponent")]
        public float opponentHp;
        public float opponentHpMax;
        public float opponentStamina01;
        public ObservedAction opponentAction;

        [Header("Spatial")]
        public float distance;
        /// <summary>자기 정면 기준 상대의 각도(-180~180, +는 오른쪽).</summary>
        public float bearingToOpponent;
        /// <summary>상대가 나를 정면에 두고 있는 정도(1=정면, -1=등짐).</summary>
        public float opponentFacingDot;
        /// <summary>+면 상대가 다가오는 중, -면 멀어지는 중 (m/s).</summary>
        public float closingSpeed;
        /// <summary>아레나 경계까지 남은 거리. 낮으면 후퇴 전략이 위험해진다.</summary>
        public float distanceToArenaEdge;
        /// <summary>
        /// 마지막으로 한쪽이 피해를 입은 뒤 지난 시간(초).
        /// 교착 상태를 감지하는 유일한 신호다. 이게 없으면 '서로 눈치만 보는' 국면에서
        /// 아무 상태 변화가 없어 에이전트가 영원히 대기하게 된다.
        /// </summary>
        public float secondsSinceLastExchange;
        /// <summary>
        /// 상대가 위협을 만들지 않은 채 지난 시간(초). 가만히 서 있거나 다가오지도 않는 상태.
        /// '교착'과 다르다 — 교착은 둘 다 소극적인 것이고, 이건 상대만 무방비인 것이다.
        /// 무방비한 상대는 공짜 데미지이므로 기다릴 이유가 없다.
        /// </summary>
        public float opponentPassiveSeconds;
        /// <summary>Perception의 시야 제약을 통과했는지. false면 Search가 유효 행동이 된다.</summary>
        public bool opponentVisible = true;

        [Header("Derived Tactical Flags")]
        /// <summary>상대 공격이 나에게 닿을 수 있는 선딜 구간 — 즉시 반응이 필요.</summary>
        public bool incomingAttack;
        /// <summary>상대 후딜 등으로 반격이 유리한 창이 열림.</summary>
        public bool openingAvailable;
        public bool inAttackRange;
        public bool selfLowHp;
        public bool opponentLowHp;
        /// <summary>
        /// 체력 우위 (-1 ~ +1). 음수면 지고 있다는 뜻이다.
        ///
        /// 라운드는 시간 초과 시 체력 비율로 판정되므로, 지고 있는 쪽에게 시간은 적이다.
        /// 이 값이 없으면 에이전트는 '체력이 낮으니 물러난다'는 국소적으로만 옳은 판단을
        /// 반복하다 판정패한다. 소극성의 대가를 알려주는 필드다.
        /// </summary>
        public float hpAdvantage;

        [Header("Memory (Short-Term)")]
        /// <summary>최근 상대 행동 시퀀스 (오래된 것 → 최신).</summary>
        public List<string> recentOpponentActions = new List<string>();
        /// <summary>최근 내 행동 시퀀스.</summary>
        public List<string> recentSelfActions = new List<string>();
        /// <summary>Memory 계층이 요약한 패턴 문장. 예: "opponent attacked 4 of last 5 exchanges"</summary>
        public List<string> memoryHighlights = new List<string>();
        /// <summary>직전 행동의 실제 결과 한 줄.</summary>
        public string lastOutcome;

        [Header("Constraint")]
        /// <summary>지금 이 순간 실제로 실행 가능한 행동만 담긴다 (스태미나/쿨다운 반영).</summary>
        public List<AgentActionType> availableActions = new List<AgentActionType>();

        /// <summary>
        /// 지금 실제로 수행 가능한 전략만 담긴다 — availableActions에서 파생된다.
        ///
        /// [왜 전략도 좁혀야 하는가 — 실제로 겪은 실패]
        /// 행동만 좁히고 전략은 9개를 항상 열어 두었더니, 사거리 안에서 CHASE를 뺀 순간
        /// 모델이 aggressive_chase(= CHASE로만 수행되는 전략)를 계속 골랐고,
        /// 그 결과 매번 UnavailableAction으로 검증 실패 → Fallback으로 떨어졌다.
        /// 수행할 수단이 하나도 없는 전략을 선택지에 남겨 두는 것은 함정을 놓는 것과 같다.
        /// </summary>
        public List<string> availableStrategies = new List<string>();

        public void Clear()
        {
            recentOpponentActions.Clear();
            recentSelfActions.Clear();
            memoryHighlights.Clear();
            availableActions.Clear();
            availableStrategies.Clear();
            lastOutcome = null;
        }
    }
}
