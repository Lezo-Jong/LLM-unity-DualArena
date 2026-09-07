using System;
using System.Collections;
using UnityEngine;

namespace AIvsPlayer.Combat
{
    public enum CombatPhase
    {
        Ready,
        AttackWindup,   // 선딜 - 상대가 '읽을 수 있는' 구간
        AttackActive,   // 판정 발생
        AttackRecovery, // 후딜 - 상대의 '기회(opening)'
        Dodge,
        Block,
        Hitstun,
        GuardBroken,
        Dead
    }

    public enum HitResult { Miss, Hit, Blocked, Evaded }

    /// <summary>
    /// 근접 전투 상태 기계. Player와 AI가 동일하게 사용한다.
    ///
    /// [아키텍처상 역할]
    /// 1) Low-Level Execution: LLM/Brain이 내린 ATTACK, DODGE_LEFT, BLOCK 같은
    ///    상위 명령을 실제 판정/무적/스태미나로 변환한다.
    /// 2) Feedback 소스: OnAttackResolved / OnDamaged 이벤트가
    ///    Agent 루프의 Feedback 단계(ActionOutcome)를 만든다.
    ///
    /// 여기서 중요한 설계는 'Windup - Active - Recovery' 3단 구조다.
    /// 후딜이 존재해야만 "상대 공격 후 빈틈을 노린다" 같은 전략이
    /// 실제로 의미를 갖게 되고, LLM의 상황 해석이 성능 차이를 만들 수 있다.
    /// </summary>
    [RequireComponent(typeof(CharacterMotor))]
    [RequireComponent(typeof(Health))]
    public class CombatController : MonoBehaviour
    {
        [SerializeField] private CombatStats stats;
        [Tooltip("공격 판정의 기준점. 비우면 transform 사용")]
        [SerializeField] private Transform attackOrigin;
        [Tooltip("상대 Combatant가 속한 Layer")]
        [SerializeField] private LayerMask targetMask = ~0;

        private CharacterMotor _motor;
        private Health _health;
        private Coroutine _actionRoutine;

        private float _stamina;
        private float _staminaBlockedUntil;
        private float _attackReadyAt;
        private float _dodgeReadyAt;
        private bool _blockRequested;

        public CombatStats Stats => stats;
        public CombatPhase Phase { get; private set; } = CombatPhase.Ready;
        public float Stamina => _stamina;
        public float StaminaNormalized => stats != null ? _stamina / stats.maxStamina : 0f;
        public bool IsInvulnerable { get; private set; }
        public bool IsBlocking => Phase == CombatPhase.Block;
        public bool IsBusy => Phase != CombatPhase.Ready && Phase != CombatPhase.Block;
        public bool CanAct => Phase == CombatPhase.Ready || Phase == CombatPhase.Block;
        public bool CanAttack => CanAct && Time.time >= _attackReadyAt && _stamina >= stats.attackStaminaCost;
        public bool CanDodge => CanAct && Time.time >= _dodgeReadyAt && _stamina >= stats.dodgeStaminaCost;

        // ── 쿨타임 노출 (UI용) ──
        // 플레이어가 "왜 회피가 안 나가는지"를 알 수 없으면 조작을 학습할 수 없다.
        // 쿨타임인지 스태미나 부족인지도 구분해서 보여줘야 한다.

        public float DodgeCooldownRemaining { get { return Mathf.Max(0f, _dodgeReadyAt - Time.time); } }
        public float AttackCooldownRemaining { get { return Mathf.Max(0f, _attackReadyAt - Time.time); } }

        /// <summary>0 = 방금 썼음, 1 = 준비 완료. UI 게이지용.</summary>
        public float DodgeCooldownNormalized
        {
            get
            {
                if (stats == null || stats.dodgeCooldown <= 0f) return 1f;
                return 1f - Mathf.Clamp01(DodgeCooldownRemaining / stats.dodgeCooldown);
            }
        }

        public float AttackCooldownNormalized
        {
            get
            {
                if (stats == null || stats.attackCooldown <= 0f) return 1f;
                return 1f - Mathf.Clamp01(AttackCooldownRemaining / stats.attackCooldown);
            }
        }

        /// <summary>쿨타임은 끝났는데 스태미나가 모자란 상태인지.</summary>
        public bool DodgeBlockedByStamina
        {
            get { return stats != null && Time.time >= _dodgeReadyAt && _stamina < stats.dodgeStaminaCost; }
        }

        public bool AttackBlockedByStamina
        {
            get { return stats != null && Time.time >= _attackReadyAt && _stamina < stats.attackStaminaCost; }
        }

        /// <summary>공격이 어떤 결과로 끝났는지(빗나감/명중/막힘/회피당함).</summary>
        public event Action<HitResult, CombatController> OnAttackResolved;
        public event Action<CombatPhase> OnPhaseChanged;
        public event Action OnAttackStarted;
        /// <summary>(피해량, 가해자)</summary>
        public event Action<float, CombatController> OnDamagedBy;
        public event Action<CombatController> OnEvadedAttack;
        public event Action<CombatController> OnBlockedAttack;
        public event Action OnGuardBroken;

        private Vector3 AttackOrigin => attackOrigin != null ? attackOrigin.position : transform.position;

        private void Awake()
        {
            _motor = GetComponent<CharacterMotor>();
            _health = GetComponent<Health>();
            if (stats == null) Debug.LogError($"[CombatController] CombatStats 미할당: {name}", this);
            _stamina = stats != null ? stats.maxStamina : 100f;

            // "공격했는데 안 맞는다"의 원인 대부분이 이 두 가지다.
            // 조용히 빗나가면 원인을 찾는 데 몇 시간이 걸리므로 시작 시 크게 경고한다.
            if (targetMask.value == 0)
                Debug.LogError($"[CombatController] {name}: targetMask가 Nothing입니다. " +
                               "어떤 레이어도 때릴 수 없습니다. Inspector에서 상대의 Layer(Fighter)를 지정하세요.", this);
            if (attackOrigin == null)
                Debug.LogWarning($"[CombatController] {name}: attackOrigin 미지정 — 캐릭터 중심에서 판정합니다. " +
                                 "앞쪽 빈 오브젝트를 지정하면 사거리 체감이 정확해집니다.", this);
        }

        private void OnEnable()
        {
            _health.OnDied += HandleDeath;
            _health.OnReset += ResetCombat;
        }

        private void OnDisable()
        {
            _health.OnDied -= HandleDeath;
            _health.OnReset -= ResetCombat;
        }

        public void ResetCombat()
        {
            if (_actionRoutine != null) StopCoroutine(_actionRoutine);
            _actionRoutine = null;
            _stamina = stats.maxStamina;
            _attackReadyAt = 0f;
            _dodgeReadyAt = 0f;
            IsInvulnerable = false;
            _blockRequested = false;
            _motor.MovementLocked = false;
            SetPhase(CombatPhase.Ready);
        }

        // ── 상위 계층이 호출하는 API (ActionExecutor / PlayerInputController) ──

        public bool TryAttack()
        {
            if (!CanAttack) return false;
            _blockRequested = false;
            StartAction(AttackRoutine());
            return true;
        }

        /// <param name="worldDir">회피 방향. 0이면 뒤로 회피.</param>
        public bool TryDodge(Vector3 worldDir)
        {
            if (!CanDodge) return false;
            worldDir.y = 0f;
            if (worldDir.sqrMagnitude < 1e-4f) worldDir = -transform.forward;
            _blockRequested = false;
            StartAction(DodgeRoutine(worldDir.normalized));
            return true;
        }

        /// <summary>가드는 '유지' 행동이므로 매 프레임 호출한다.</summary>
        public void SetBlock(bool wantBlock)
        {
            _blockRequested = wantBlock;

            if (wantBlock && Phase == CombatPhase.Ready)
                SetPhase(CombatPhase.Block);
            else if (!wantBlock && Phase == CombatPhase.Block)
                SetPhase(CombatPhase.Ready);
        }

        /// <summary>블록 중 이동 속도 배율 등, 실행 계층이 참조할 배율.</summary>
        public float MoveSpeedMultiplier =>
            Phase == CombatPhase.Block ? stats.blockMoveSpeedMultiplier :
            Phase == CombatPhase.Ready ? 1f : 0f;

        // ── 피격 처리 ──

        /// <summary>공격자가 호출한다. 방어/무적/피격 판정을 여기서 확정한다.</summary>
        public HitResult ReceiveAttack(CombatController attacker, float damage)
        {
            if (_health.IsDead) return HitResult.Miss;

            if (IsInvulnerable)
            {
                OnEvadedAttack?.Invoke(attacker);
                return HitResult.Evaded;
            }

            if (Phase == CombatPhase.Block && IsWithinBlockArc(attacker.transform.position))
            {
                float chip = damage * (1f - stats.blockDamageReduction);
                _health.ApplyDamage(chip);
                SpendStamina(stats.blockStaminaCostPerHit);
                OnBlockedAttack?.Invoke(attacker);

                if (_stamina <= 0f) StartAction(GuardBreakRoutine());
                return HitResult.Blocked;
            }

            _health.ApplyDamage(damage);
            OnDamagedBy?.Invoke(damage, attacker);

            if (!_health.IsDead)
            {
                Vector3 away = transform.position - attacker.transform.position;
                away.y = 0f;
                if (away.sqrMagnitude > 1e-4f)
                    _motor.AddImpulse(away.normalized * stats.knockbackSpeed, stats.knockbackDuration);
                StartAction(HitstunRoutine());
            }
            return HitResult.Hit;
        }

        // ── 내부 루틴 ──

        private void StartAction(IEnumerator routine)
        {
            if (_actionRoutine != null) StopCoroutine(_actionRoutine);
            IsInvulnerable = false;
            _motor.MovementLocked = false;
            _actionRoutine = StartCoroutine(routine);
        }

        private IEnumerator AttackRoutine()
        {
            SpendStamina(stats.attackStaminaCost);
            OnAttackStarted?.Invoke();

            SetPhase(CombatPhase.AttackWindup);
            _motor.MovementLocked = true;
            yield return new WaitForSeconds(stats.attackWindup);

            SetPhase(CombatPhase.AttackActive);
            HitResult result = HitResult.Miss;
            CombatController victim = null;
            float t = 0f;
            while (t < stats.attackActive)
            {
                if (result == HitResult.Miss && TryResolveHit(out result, out victim))
                {
                    // 한 번의 스윙은 한 번만 판정
                }
                t += Time.deltaTime;
                yield return null;
            }
            OnAttackResolved?.Invoke(result, victim);

            SetPhase(CombatPhase.AttackRecovery);
            yield return new WaitForSeconds(stats.attackRecovery);

            _motor.MovementLocked = false;
            _attackReadyAt = Time.time + stats.attackCooldown;
            EndAction();
        }

        private bool TryResolveHit(out HitResult result, out CombatController victim)
        {
            result = HitResult.Miss;
            victim = null;

            Collider[] hits = Physics.OverlapSphere(
                AttackOrigin, stats.attackRange, targetMask, QueryTriggerInteraction.Ignore);

            for (int i = 0; i < hits.Length; i++)
            {
                var other = hits[i].GetComponentInParent<CombatController>();
                if (other == null || other == this) continue;

                Vector3 to = other.transform.position - transform.position;
                to.y = 0f;
                if (Vector3.Angle(transform.forward, to) > stats.attackArcDegrees * 0.5f) continue;

                victim = other;
                result = other.ReceiveAttack(this, stats.attackDamage);
                return true;
            }
            return false;
        }

        private IEnumerator DodgeRoutine(Vector3 dir)
        {
            SpendStamina(stats.dodgeStaminaCost);
            SetPhase(CombatPhase.Dodge);
            _motor.MovementLocked = true;

            float speed = stats.dodgeDistance / Mathf.Max(0.01f, stats.dodgeDuration);
            _motor.AddImpulse(dir * speed, stats.dodgeDuration);

            float iStart = stats.dodgeDuration * stats.iFrameStart;
            float iEnd = stats.dodgeDuration * stats.iFrameEnd;
            float t = 0f;
            while (t < stats.dodgeDuration)
            {
                IsInvulnerable = t >= iStart && t <= iEnd;
                t += Time.deltaTime;
                yield return null;
            }

            IsInvulnerable = false;
            _motor.MovementLocked = false;
            _dodgeReadyAt = Time.time + stats.dodgeCooldown;
            EndAction();
        }

        private IEnumerator HitstunRoutine()
        {
            SetPhase(CombatPhase.Hitstun);
            _motor.MovementLocked = true;
            yield return new WaitForSeconds(stats.hitstunDuration);
            _motor.MovementLocked = false;
            EndAction();
        }

        private IEnumerator GuardBreakRoutine()
        {
            OnGuardBroken?.Invoke();
            SetPhase(CombatPhase.GuardBroken);
            _motor.MovementLocked = true;
            _blockRequested = false;
            yield return new WaitForSeconds(stats.guardBreakStun);
            _motor.MovementLocked = false;
            EndAction();
        }

        private void EndAction()
        {
            _actionRoutine = null;
            SetPhase(_blockRequested ? CombatPhase.Block : CombatPhase.Ready);
        }

        private void HandleDeath()
        {
            if (_actionRoutine != null) StopCoroutine(_actionRoutine);
            _actionRoutine = null;
            IsInvulnerable = false;
            _motor.MovementLocked = true;
            _motor.Stop();
            SetPhase(CombatPhase.Dead);
        }

        private void SetPhase(CombatPhase next)
        {
            if (Phase == next) return;
            Phase = next;
            OnPhaseChanged?.Invoke(next);
        }

        private bool IsWithinBlockArc(Vector3 attackerPos)
        {
            Vector3 to = attackerPos - transform.position;
            to.y = 0f;
            return Vector3.Angle(transform.forward, to) <= stats.blockArcDegrees * 0.5f;
        }

        private void SpendStamina(float amount)
        {
            _stamina = Mathf.Max(0f, _stamina - amount);
            _staminaBlockedUntil = Time.time + stats.staminaRegenDelay;
        }

        private void Update()
        {
            if (Phase == CombatPhase.Dead) return;

            if (Time.time >= _staminaBlockedUntil && _stamina < stats.maxStamina)
                _stamina = Mathf.Min(stats.maxStamina, _stamina + stats.staminaRegenPerSec * Time.deltaTime);
        }

        private void OnDrawGizmosSelected()
        {
            if (stats == null) return;
            Gizmos.color = new Color(1f, 0.4f, 0.2f, 0.35f);
            Gizmos.DrawWireSphere(AttackOrigin, stats.attackRange);
        }
    }
}
