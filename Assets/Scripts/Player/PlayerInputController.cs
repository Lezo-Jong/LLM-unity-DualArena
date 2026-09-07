using AIvsPlayer.Combat;
using AIvsPlayer.Core;
using AIvsPlayer.GameState;
using UnityEngine;

namespace AIvsPlayer.PlayerSide
{
    /// <summary>
    /// 플레이어 입력 → CharacterMotor / CombatController.
    ///
    /// [아키텍처상 역할]
    /// AIAgentController + ActionExecutor 와 정확히 대칭되는 위치에 있다.
    /// 즉 "무엇을 할지 정하는 층(사람의 뇌 / LLM)"과
    /// "그것을 실행하는 층(Motor+Combat)"이 양쪽 모두에서 분리되어 있다.
    /// 덕분에 Player와 AI의 물리적 행동 가능성이 완전히 동일해진다.
    ///
    /// 록온(lock-on) 방식: 항상 상대를 바라보므로 카메라 조작 숙련도가
    /// 실험 결과를 오염시키는 것을 막는다(통제변수).
    ///
    /// 입력은 InputCompat 을 통해서만 읽는다 — Legacy Input Manager와
    /// New Input System 어느 쪽 설정이든 동일하게 동작한다.
    ///
    /// 조작: WASD 이동 / 좌클릭 공격 / 우클릭 가드 / Space 회피
    /// </summary>
    [RequireComponent(typeof(Combatant))]
    public class PlayerInputController : MonoBehaviour
    {
        [Header("Camera-relative movement")]
        [Tooltip("비우면 Camera.main 사용. 카메라 기준으로 WASD를 해석한다.")]
        [SerializeField] private Transform cameraTransform;

        [Header("Debug")]
        [Tooltip("시작 시 어떤 입력 백엔드가 쓰이는지 콘솔에 출력")]
        [SerializeField] private bool logInputBackend = true;

        private Combatant _self;
        private CharacterMotor _motor;
        private CombatController _combat;
        private CombatStats _stats;

        private void Awake()
        {
            _self = GetComponent<Combatant>();
            _motor = GetComponent<CharacterMotor>();
            _combat = GetComponent<CombatController>();
            _stats = _combat.Stats;
            if (cameraTransform == null && Camera.main != null)
                cameraTransform = Camera.main.transform;
        }

        private void Start()
        {
            if (logInputBackend)
                Debug.Log($"[PlayerInput] backend = {InputCompat.Backend}");
        }

        private void Update()
        {
            if (!_self.IsAlive) return;

            Vector3 worldDir = ToWorldDirection(ReadMoveInput());

            // 1) 항상 상대를 바라본다 (lock-on)
            if (_self.Opponent != null)
                _motor.FacePoint(_self.Opponent.Position, Time.deltaTime);

            // 2) 전투 입력이 이동보다 우선
            if (InputCompat.DodgePressed)
            {
                Vector3 dodgeDir = worldDir.sqrMagnitude > 0.01f ? worldDir : -transform.forward;
                if (_combat.TryDodge(dodgeDir)) return;
            }

            if (InputCompat.AttackPressed && _combat.TryAttack()) return;

            _combat.SetBlock(InputCompat.BlockHeld);

            // 3) 이동 (방향별 속도 배율은 AI의 ActionExecutor와 동일한 규칙)
            float speed = _stats.moveSpeed * _combat.MoveSpeedMultiplier * DirectionalMultiplier(worldDir);
            _motor.SetMoveCommand(worldDir, speed);
        }

        private Vector3 ReadMoveInput()
        {
            Vector2 move = InputCompat.Move;
            Vector3 raw = new Vector3(move.x, 0f, move.y);
            return raw.sqrMagnitude > 1f ? raw.normalized : raw;
        }

        private Vector3 ToWorldDirection(Vector3 input)
        {
            if (cameraTransform == null) return input;
            Vector3 fwd = cameraTransform.forward; fwd.y = 0f; fwd.Normalize();
            Vector3 right = cameraTransform.right; right.y = 0f; right.Normalize();
            return fwd * input.z + right * input.x;
        }

        /// <summary>후퇴/횡이동 페널티. AI의 ActionExecutor와 같은 값을 쓴다.</summary>
        private float DirectionalMultiplier(Vector3 worldDir)
        {
            if (worldDir.sqrMagnitude < 1e-4f) return 1f;
            float dot = Vector3.Dot(worldDir.normalized, transform.forward);
            if (dot > 0.5f) return 1f;
            if (dot < -0.5f) return _stats.backpedalMultiplier;
            return _stats.strafeMultiplier;
        }
    }
}
