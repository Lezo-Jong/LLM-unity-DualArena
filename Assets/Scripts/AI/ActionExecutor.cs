using AIvsPlayer.Combat;
using AIvsPlayer.Core;
using AIvsPlayer.GameState;
using UnityEngine;

namespace AIvsPlayer.AI
{
    /// <summary>
    /// 상위 명령(AgentActionType) → 프레임 단위 실행.
    ///
    /// [아키텍처상 역할 — 제약 3번의 집행자]
    /// LLM이 "ATTACK" 한 단어를 말하면, 접근·조준·타이밍·애니메이션·판정은
    /// 전부 이 클래스와 CombatController가 처리한다. LLM은 프레임 제어에
    /// 절대 관여하지 않는다.
    ///
    /// 또 하나의 역할은 Feedback 수집이다. 실행 중 발생한 피격/명중/회피 이벤트를
    /// 모아 ActionOutcome을 만든다. 이것이 루프의 마지막 화살표(Feedback → Observe)다.
    ///
    /// 실행 종료 조건:
    ///   - OneShot(Attack/Dodge): 실제 전투 동작이 끝나면 종료
    ///   - Sustained(Chase/Block/Strafe...): durationSec(TTL) 경과 시 종료
    /// TTL이 있기 때문에 LLM 응답이 늦어도 에이전트는 '마지막 전략을 계속 수행'하며
    /// 게임이 멈추지 않는다.
    /// </summary>
    [RequireComponent(typeof(Combatant))]
    public class ActionExecutor : MonoBehaviour
    {
        [Header("Spacing")]
        [Tooltip("Chase가 멈추는 거리 (사거리 안쪽으로 파고들지 않게)")]
        [SerializeField] private float chaseStopDistance = 1.7f;
        [Tooltip("MaintainDistance의 기본 목표 거리")]
        [SerializeField] private float defaultKeepDistance = 3.2f;
        [Tooltip("목표 거리 허용 오차(밴드). 좁으면 덜덜 떨린다.")]
        [SerializeField] private float keepDistanceBand = 0.5f;
        [Tooltip("아레나 경계 이 거리 안이면 Retreat를 Strafe로 자동 대체")]
        [SerializeField] private float edgeSafetyMargin = 1.5f;

        [Header("Safety")]
        [Tooltip("OneShot(공격/회피) 강제 종료까지의 최소 시간. " +
                 "실제 예산은 CombatStats에서 계산한 동작 길이와 비교해 더 큰 값을 쓴다.")]
        [SerializeField] private float oneShotTimeout = 2.0f;

        [Tooltip("사거리 밖에서 시작해 접근하는 데 허용할 여유 시간.\n\n" +
                 "이 값이 부족하면 '접근 → 공격' 도중에 결정이 끊기고, " +
                 "다음 결정이 또 공격을 시도하지만 아직 후딜 중이라 실패하는 루프가 생긴다. " +
                 "겉으로는 'AI가 공격을 안 한다'로 보인다.")]
        [SerializeField] private float approachAllowance = 1.2f;

        private Combatant _self;
        private CharacterMotor _motor;
        private CombatController _combat;
        private CombatStats _stats;

        [Tooltip("실행 도중 그 행동이 선택지에서 빠지면 결정을 조기 종료한다.\n\n" +
                 "결정은 최대 1.5초까지 유지되는데 그 사이에 세계가 변한다. " +
                 "관측된 예: RETREAT를 실행하는 중에 교착 타이머가 5초를 넘겨 " +
                 "RETREAT가 선택지에서 빠졌는데도 1초 넘게 계속 물러난 경우.\n\n" +
                 "다른 행동으로 몰래 바꾸지 않고 '조기 종료'만 시킨다 — " +
                 "그러면 상위 계층이 새 결정을 요청하고, 결과는 interrupted로 정직하게 남는다.")]
        [SerializeField] private bool invalidateWhenUnavailable = true;

        [Tooltip("선택지에서 빠진 뒤 이 시간만큼은 참는다. 경계에서 깜빡이는 값 때문에 " +
                 "결정이 매 프레임 끊기는 것을 막는다.")]
        [SerializeField] private float unavailableGraceSec = 0.25f;

        private AgentDecision _decision;
        private ActionOutcome _outcome;
        private float _elapsed;
        private float _unavailableFor;

        /// <summary>실행 도중 무효가 되어 조기 종료된 결정의 수. 낡은 결정의 또 다른 얼굴이다.</summary>
        public int InvalidatedCount { get; private set; }
        private bool _oneShotTriggered;
        private bool _oneShotObservedBusy;
        private int _strafeSign = 1;

        /// <summary>
        /// OneShot 행동에 허용할 실제 시간. 전투 파라미터에서 파생시킨다.
        ///
        /// [왜 상수로 두면 안 되는가]
        /// attackWindup을 0.35 → 1.0으로 늘리는 순간 공격 1회가 1.82초가 되어
        /// 고정값 2.0초를 접근 시간과 함께 넘겨 버린다. 그러면 공격이 끝나기 전에
        /// 결정이 끊기고, 다음 결정이 또 공격을 시도하다 후딜에 막혀 실패하는
        /// 루프에 빠진다. 전투 리듬을 모델 속도에 맞춰 튜닝하는 것이 이 프로젝트의
        /// 기본 전략이므로, 실행 계층이 그 튜닝을 따라갈 수 있어야 한다.
        /// </summary>
        private float OneShotBudget
        {
            get
            {
                if (_stats == null) return oneShotTimeout;
                float attackCycle = _stats.attackWindup + _stats.attackActive + _stats.attackRecovery;
                float dodgeCycle = _stats.dodgeDuration;
                float longest = Mathf.Max(attackCycle, dodgeCycle) + approachAllowance;
                return Mathf.Max(oneShotTimeout, longest);
            }
        }

        public bool IsRunning => _decision != null;
        public AgentDecision CurrentDecision => _decision;
        public bool IsComplete { get; private set; } = true;

        /// <summary>
        /// 현재 결정이 끝나기까지 남은 시간(초).
        /// AIAgentController가 '다음 결정을 미리 요청할 시점'을 판단하는 데 쓴다.
        /// OneShot(공격/회피)은 애니메이션이 도는 동안 요청해도 되므로 0을 반환한다.
        /// </summary>
        public float Remaining
        {
            get
            {
                if (_decision == null) return 0f;
                if (ActionCatalog.IsOneShot(_decision.action)) return 0f;
                float ttl = _decision.durationSec > 0.01f
                    ? _decision.durationSec
                    : ActionCatalog.DefaultDuration(_decision.action);
                return Mathf.Max(0f, ttl - _elapsed);
            }
        }
        public AgentActionType LastAction { get; private set; } = AgentActionType.Idle;

        private void Awake()
        {
            _self = GetComponent<Combatant>();
            _motor = GetComponent<CharacterMotor>();
            _combat = GetComponent<CombatController>();
            _stats = _combat.Stats;
        }

        private void OnEnable()
        {
            _combat.OnAttackResolved += HandleAttackResolved;
            _combat.OnDamagedBy += HandleDamaged;
            _combat.OnEvadedAttack += HandleEvaded;
            _combat.OnBlockedAttack += HandleBlocked;
        }

        private void OnDisable()
        {
            _combat.OnAttackResolved -= HandleAttackResolved;
            _combat.OnDamagedBy -= HandleDamaged;
            _combat.OnEvadedAttack -= HandleEvaded;
            _combat.OnBlockedAttack -= HandleBlocked;
        }

        // ── 수명주기 ──

        public void Begin(AgentDecision decision, GameStateSnapshot obs)
        {
            CancelSustainedState();

            _decision = decision;
            LastAction = decision.action;
            _elapsed = 0f;
            _unavailableFor = 0f;
            _oneShotTriggered = false;
            _oneShotObservedBusy = false;
            IsComplete = false;

            _outcome = new ActionOutcome
            {
                tick = obs.tick,
                action = decision.action,
                strategy = decision.strategy,
                source = decision.source,
                distanceBefore = obs.distance
            };
        }

        /// <summary>매 프레임 호출. 결정이 끝나면 IsComplete가 true가 된다.</summary>
        public void Tick(float dt, GameStateSnapshot obs)
        {
            if (_decision == null || !_self.IsAlive) return;

            _elapsed += dt;

            // 실행 중 무효화 검사.
            // 1회성(공격·회피)은 제외한다 — 공격을 시작한 순간 selfCanAttack이 false가 되므로
            // 여기에 걸리면 모든 공격이 스스로를 취소하게 된다.
            // 목록 이탈이 아니라 '무동작'만 끊는다. 목록은 요청 시점의 선택 제약이고,
            // 실행 중에 물어야 할 것은 "지금 이걸 계속해도 아무 일이 없는가"뿐이다.
            bool noOpNow =
                (_decision.action == AgentActionType.Chase && obs != null && obs.inAttackRange) ||
                (_decision.action == AgentActionType.Search && obs != null && obs.opponentVisible);

            if (invalidateWhenUnavailable && !ActionCatalog.IsOneShot(_decision.action) && noOpNow)
            {
                _unavailableFor += dt;
                if (_unavailableFor >= unavailableGraceSec)
                {
                    InvalidatedCount++;
                    IsComplete = true;
                    _motor.Stop();
                    return;
                }
            }
            else _unavailableFor = 0f;

            Vector3 toOpp = ToOpponentFlat(out float dist);
            bool faceTarget = _decision.action != AgentActionType.Search;
            if (faceTarget && _self.Opponent != null)
                _motor.FacePoint(_self.Opponent.Position, dt);

            switch (_decision.action)
            {
                case AgentActionType.Idle: ExecIdle(); break;
                case AgentActionType.Chase: ExecChase(toOpp, dist); break;
                case AgentActionType.Retreat: ExecRetreat(toOpp, obs); break;
                case AgentActionType.MaintainDistance: ExecMaintain(toOpp, dist); break;
                case AgentActionType.StrafeLeft: ExecStrafe(toOpp, dist, -1); break;
                case AgentActionType.StrafeRight: ExecStrafe(toOpp, dist, +1); break;
                case AgentActionType.Block: ExecBlock(); break;
                case AgentActionType.Search: ExecSearch(dt); break;
                case AgentActionType.Attack: ExecAttack(toOpp, dist); break;
                case AgentActionType.DodgeLeft: ExecDodge(-transform.right); break;
                case AgentActionType.DodgeRight: ExecDodge(transform.right); break;
                case AgentActionType.DodgeBack: ExecDodge(-transform.forward); break;
            }

            EvaluateCompletion();
        }

        /// <summary>결정을 종료하고 Feedback을 회수한다. 호출 후 실행기는 비활성 상태가 된다.</summary>
        public ActionOutcome Complete(GameStateSnapshot obs, bool interrupted)
        {
            if (_decision == null) return null;

            CancelSustainedState();

            _outcome.completed = !interrupted;
            _outcome.interrupted = interrupted;
            _outcome.distanceAfter = obs != null ? obs.distance : _outcome.distanceBefore;
            _outcome.durationSec = _elapsed;

            var result = _outcome;
            _decision = null;
            _outcome = null;
            IsComplete = true;
            return result;
        }

        // ── 개별 행동 실행 ──

        private void ExecIdle() => _motor.Stop();

        private void ExecChase(Vector3 toOpp, float dist)
        {
            // 정지 거리는 사거리에서 파생시킨다. 상수로 두면 CombatStats를 튜닝했을 때
            // '사거리 밖에서 멈추는' 또는 '너무 파고드는' 상태가 조용히 생긴다.
            float stop = Mathf.Min(chaseStopDistance, _stats.attackRange * 0.8f);
            if (dist <= stop) { _motor.Stop(); return; }
            Move(toOpp, 1f);
        }

        private void ExecRetreat(Vector3 toOpp, GameStateSnapshot obs)
        {
            // 벽에 몰린 상태에서의 후퇴는 자살행위 → 옆으로 돈다.
            // 이런 '물리적 상식'은 LLM에게 맡기지 않고 실행 계층이 보장한다.
            if (obs.distanceToArenaEdge <= edgeSafetyMargin)
            {
                ExecStrafe(toOpp, obs.distance, _strafeSign);
                return;
            }
            Move(-toOpp, _stats.backpedalMultiplier);
        }

        private void ExecMaintain(Vector3 toOpp, float dist)
        {
            float target = _decision.targetDistance > 0.1f ? _decision.targetDistance : defaultKeepDistance;
            if (dist > target + keepDistanceBand) Move(toOpp, 1f);
            else if (dist < target - keepDistanceBand) Move(-toOpp, _stats.backpedalMultiplier);
            else _motor.Stop();
        }

        private void ExecStrafe(Vector3 toOpp, float dist, int sign)
        {
            _strafeSign = sign;
            Vector3 tangent = Vector3.Cross(Vector3.up, toOpp).normalized * sign;
            // 원운동 중 거리 유지를 위한 반경 보정
            float target = _decision.targetDistance > 0.1f ? _decision.targetDistance : defaultKeepDistance;
            Vector3 radial = toOpp.normalized * Mathf.Clamp((dist - target) * 0.5f, -1f, 1f);
            Move(tangent + radial, _stats.strafeMultiplier);
        }

        private void ExecBlock()
        {
            _combat.SetBlock(true);
            _motor.Stop();
        }

        private void ExecSearch(float dt)
        {
            transform.Rotate(Vector3.up, 90f * dt, Space.World);
            _motor.Stop();
        }

        private void ExecAttack(Vector3 toOpp, float dist)
        {
            if (_oneShotTriggered) return;

            // 사거리 밖이면 먼저 붙는다. LLM이 거리를 계산할 필요가 없다.
            if (dist > _stats.attackRange * 0.9f)
            {
                Move(toOpp, 1f);
                return;
            }
            _motor.Stop();
            if (_combat.TryAttack()) _oneShotTriggered = true;
        }

        private void ExecDodge(Vector3 dir)
        {
            if (_oneShotTriggered) return;
            if (_combat.TryDodge(dir)) _oneShotTriggered = true;
        }

        private void Move(Vector3 worldDir, float multiplier)
        {
            float speed = _stats.moveSpeed * multiplier * _combat.MoveSpeedMultiplier;
            _motor.SetMoveCommand(worldDir, speed);
        }

        // ── 종료 판정 ──

        private void EvaluateCompletion()
        {
            bool oneShot = ActionCatalog.IsOneShot(_decision.action);

            if (oneShot)
            {
                if (_oneShotTriggered)
                {
                    if (_combat.IsBusy) _oneShotObservedBusy = true;
                    else if (_oneShotObservedBusy) IsComplete = true; // 동작이 끝났다
                }
                if (_elapsed >= oneShotTimeout) IsComplete = true;    // 발동조차 못한 경우
                return;
            }

            float ttl = _decision.durationSec > 0.01f
                ? _decision.durationSec
                : ActionCatalog.DefaultDuration(_decision.action);
            if (_elapsed >= ttl) IsComplete = true;
        }

        private void CancelSustainedState()
        {
            if (_combat.IsBlocking) _combat.SetBlock(false);
            _motor.Stop();
        }

        private Vector3 ToOpponentFlat(out float distance)
        {
            distance = 0f;
            if (_self.Opponent == null) return transform.forward;
            Vector3 to = _self.Opponent.Position - transform.position;
            to.y = 0f;
            distance = to.magnitude;
            return distance > 1e-4f ? to / distance : transform.forward;
        }

        // ── Feedback 수집 ──

        private void HandleAttackResolved(HitResult result, CombatController victim)
        {
            if (_outcome == null) return;
            switch (result)
            {
                case HitResult.Hit: _outcome.damageDealt += _stats.attackDamage; break;
                case HitResult.Blocked: _outcome.damageDealt += _stats.attackDamage * (1f - _stats.blockDamageReduction); break;
                case HitResult.Miss:
                case HitResult.Evaded: _outcome.attackWhiffed = true; break;
            }
        }

        private void HandleDamaged(float amount, CombatController source)
        {
            if (_outcome == null) return;
            _outcome.damageTaken += amount;
        }

        private void HandleEvaded(CombatController attacker)
        {
            if (_outcome == null) return;
            _outcome.evadedAttack = true;
        }

        private void HandleBlocked(CombatController attacker)
        {
            if (_outcome == null) return;
            _outcome.blockedAttack = true;
        }
    }
}
