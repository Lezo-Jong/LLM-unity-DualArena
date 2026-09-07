using UnityEngine;

namespace AIvsPlayer.Combat
{
    /// <summary>
    /// 전투 파라미터 전체를 담는 ScriptableObject.
    ///
    /// [아키텍처상 역할]
    /// 연구 실험에서 "Agent A(Rule) vs Agent B(LLM)"를 비교하려면 두 에이전트의
    /// 물리적 능력치가 완전히 동일해야 한다. 능력치를 프리팹이나 스크립트에
    /// 흩어 놓으면 통제가 불가능해지므로, 단 하나의 CombatStats 에셋을
    /// Player / AgentA / AgentB 가 "공유"하도록 강제한다.
    /// 즉 이 파일은 실험의 '통제변수 저장소'다.
    /// </summary>
    [CreateAssetMenu(fileName = "CombatStats", menuName = "AIvsPlayer/Combat Stats")]
    public class CombatStats : ScriptableObject
    {
        [Header("Vitals")]
        public float maxHp = 100f;
        public float maxStamina = 100f;
        public float staminaRegenPerSec = 18f;
        [Tooltip("행동 직후 스태미나 재생이 멈추는 시간")]
        public float staminaRegenDelay = 0.6f;

        [Header("Locomotion")]
        public float moveSpeed = 3.6f;
        [Tooltip("후퇴/횡이동 시 속도 배율 (전진보다 느려야 거리 관리가 전략이 된다)")]
        public float backpedalMultiplier = 0.6f;
        public float strafeMultiplier = 0.8f;

        [Header("Attack")]
        public float attackDamage = 12f;
        public float attackRange = 2.2f;
        [Tooltip("공격 판정 부채꼴의 전체 각도(도)")]
        public float attackArcDegrees = 100f;
        [Tooltip("공격 선딜 - 이 구간이 있어야 상대가 '읽고' 반응할 수 있다")]
        public float attackWindup = 0.35f;
        public float attackActive = 0.12f;
        [Tooltip("공격 후딜 - AI가 노려야 할 '빈틈(opening)'의 실체")]
        public float attackRecovery = 0.45f;
        public float attackCooldown = 0.15f;
        public float attackStaminaCost = 20f;

        [Header("Dodge")]
        public float dodgeDistance = 3.2f;
        public float dodgeDuration = 0.32f;
        [Tooltip("무적 시작 시점 (dodgeDuration 기준 정규화 0~1)")]
        [Range(0f, 1f)] public float iFrameStart = 0.05f;
        [Range(0f, 1f)] public float iFrameEnd = 0.6f;
        public float dodgeCooldown = 0.55f;
        public float dodgeStaminaCost = 25f;

        [Header("Block")]
        [Range(0f, 1f)] public float blockDamageReduction = 0.85f;
        [Tooltip("막을 수 있는 정면 각도(도). 뒤에서 맞으면 가드 무시")]
        public float blockArcDegrees = 140f;
        public float blockStaminaCostPerHit = 30f;
        public float blockMoveSpeedMultiplier = 0.45f;
        [Tooltip("가드 브레이크 시 무방비 시간")]
        public float guardBreakStun = 1.1f;

        [Header("Reaction")]
        public float hitstunDuration = 0.4f;
        public float knockbackSpeed = 4.0f;
        public float knockbackDuration = 0.12f;
    }
}
