using System.Collections.Generic;
using AIvsPlayer.Combat;
using AIvsPlayer.Core;
using UnityEngine;

namespace AIvsPlayer.GameState
{
    /// <summary>
    /// 전투 참가자 1명을 대표하는 파사드(facade).
    ///
    /// [아키텍처상 역할]
    /// Perception이 Player의 내부 스크립트나 AI의 내부 스크립트를 직접 들여다보지 않게 한다.
    /// Player든 Rule Agent든 LLM Agent든 "Combatant"로만 관찰되므로
    /// 관찰 채널이 완전히 대칭이 된다 → 실험에서 정보 비대칭이라는 교란변수를 제거.
    ///
    /// 또한 자신의 '관찰 가능한 행동'을 매 프레임 판정하고 짧은 히스토리를 유지한다.
    /// 이것이 Short-Term Memory의 1차 소스이며, 대량 로그 학습(제약 1번)과는 무관한
    /// 휘발성 링버퍼다.
    /// </summary>
    [RequireComponent(typeof(Health))]
    [RequireComponent(typeof(CharacterMotor))]
    [RequireComponent(typeof(CombatController))]
    public class Combatant : MonoBehaviour
    {
        public enum Side { Player, AgentA, AgentB }

        [SerializeField] private Side side = Side.Player;
        [SerializeField] private string displayName = "Combatant";
        [Tooltip("행동 히스토리 링버퍼 크기 (Short-Term Memory)")]
        [SerializeField] private int actionHistorySize = 10;
        [Tooltip("이동으로 간주할 최소 속도")]
        [SerializeField] private float movementEpsilon = 0.35f;

        public Side WhichSide => side;
        public string DisplayName => displayName;
        public Health Health { get; private set; }
        public CharacterMotor Motor { get; private set; }
        public CombatController Combat { get; private set; }
        public Combatant Opponent { get; set; }

        public ObservedAction CurrentAction { get; private set; } = ObservedAction.Idle;
        /// <summary>오래된 것 → 최신 순서의 행동 전이 기록.</summary>
        public IReadOnlyList<ObservedAction> ActionHistory => _history;

        private readonly List<ObservedAction> _history = new List<ObservedAction>();
        private ObservedAction _lastRecorded = ObservedAction.Idle;

        public Vector3 Position => transform.position;
        public Vector3 Forward => transform.forward;
        public bool IsAlive => !Health.IsDead;

        private void Awake()
        {
            Health = GetComponent<Health>();
            Motor = GetComponent<CharacterMotor>();
            Combat = GetComponent<CombatController>();
        }

        private void OnEnable() => Health.OnReset += ClearHistory;
        private void OnDisable() => Health.OnReset -= ClearHistory;

        public void ClearHistory()
        {
            _history.Clear();
            _lastRecorded = ObservedAction.Idle;
            CurrentAction = ObservedAction.Idle;
        }

        private void LateUpdate()
        {
            CurrentAction = EvaluateObservedAction();

            // 상태가 '바뀐 순간'만 기록한다.
            // 프레임마다 쌓으면 그것은 곧 대량 로그가 되고(제약 1번 위반 소지),
            // 의미 단위 시퀀스도 아니게 된다.
            if (CurrentAction != _lastRecorded)
            {
                _lastRecorded = CurrentAction;
                _history.Add(CurrentAction);
                if (_history.Count > actionHistorySize) _history.RemoveAt(0);
            }
        }

        private ObservedAction EvaluateObservedAction()
        {
            if (!IsAlive) return ObservedAction.Dead;

            switch (Combat.Phase)
            {
                case CombatPhase.AttackWindup: return ObservedAction.AttackWindup;
                case CombatPhase.AttackActive: return ObservedAction.Attack;
                case CombatPhase.AttackRecovery: return ObservedAction.AttackRecovery;
                case CombatPhase.Dodge: return ObservedAction.Dodge;
                case CombatPhase.Block: return ObservedAction.Block;
                case CombatPhase.Hitstun:
                case CombatPhase.GuardBroken: return ObservedAction.Stunned;
            }

            Vector3 v = Motor.PlanarVelocity;
            if (v.magnitude < movementEpsilon) return ObservedAction.Idle;
            if (Opponent == null) return ObservedAction.Approach;

            Vector3 toOpponent = Opponent.Position - Position;
            toOpponent.y = 0f;
            if (toOpponent.sqrMagnitude < 1e-4f) return ObservedAction.Idle;

            float radial = Vector3.Dot(v.normalized, toOpponent.normalized);
            if (radial > 0.45f) return ObservedAction.Approach;
            if (radial < -0.45f) return ObservedAction.Retreat;
            return ObservedAction.Strafe;
        }

        /// <summary>최근 n개 행동을 문자열로. Perception/프롬프트가 사용한다.</summary>
        public void FillRecentActions(List<string> buffer, int count)
        {
            buffer.Clear();
            int start = Mathf.Max(0, _history.Count - count);
            for (int i = start; i < _history.Count; i++)
                buffer.Add(_history[i].ToString());
        }
    }
}
