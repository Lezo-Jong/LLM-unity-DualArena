using UnityEngine;

namespace AIvsPlayer.Combat
{
    /// <summary>
    /// Low-Level Execution 계층의 이동 담당.
    ///
    /// [아키텍처상 역할]
    /// 제약 3/4번("LLM은 프레임 단위 제어를 하지 않는다", "실제 실행은 Unity가 한다")의
    /// 물리적 경계선이 바로 이 클래스다. LLM도, RuleBasedBrain도 이 클래스를
    /// 직접 호출하지 않는다. 오직 ActionExecutor 만이 호출한다.
    ///
    /// Player와 AI가 같은 Motor를 공유하므로 이동 물리는 실험상 완전히 통제된다.
    /// 호출자는 매 프레임 SetMoveCommand()를 호출해야 한다(미호출 = 정지가 아님).
    /// 실행 순서를 뒤로 밀어 컨트롤러들의 명령이 항상 먼저 들어오게 한다.
    /// </summary>
    [DefaultExecutionOrder(100)]
    [RequireComponent(typeof(CharacterController))]
    public class CharacterMotor : MonoBehaviour
    {
        [Header("Physics")]
        [SerializeField] private float gravity = -25f;
        [SerializeField] private float rotationSpeedDeg = 900f;
        [SerializeField] private float acceleration = 45f;

        private CharacterController _cc;
        private Vector3 _moveCommand;      // 이번 프레임 목표 속도 (world, planar)
        private Vector3 _currentPlanar;    // 가속 적용된 실제 속도
        private Vector3 _impulseVelocity;  // 대시/넉백
        private float _impulseTimer;
        private float _verticalVelocity;

        /// <summary>수평 속도(외력 포함). Perception이 '접근 속도' 계산에 사용한다.</summary>
        public Vector3 PlanarVelocity => _currentPlanar + _impulseVelocity;
        public float Speed => PlanarVelocity.magnitude;
        public bool HasImpulse => _impulseTimer > 0f;

        /// <summary>히트스턴/가드브레이크 중 이동 봉쇄. CombatController가 제어한다.</summary>
        public bool MovementLocked { get; set; }

        private void Awake() => _cc = GetComponent<CharacterController>();

        /// <param name="worldDir">정규화 여부 무관. y는 무시된다.</param>
        public void SetMoveCommand(Vector3 worldDir, float speed)
        {
            worldDir.y = 0f;
            _moveCommand = worldDir.sqrMagnitude > 1e-4f
                ? worldDir.normalized * speed
                : Vector3.zero;
        }

        public void Stop() => _moveCommand = Vector3.zero;

        public void FacePoint(Vector3 worldPoint, float dt)
        {
            Vector3 dir = worldPoint - transform.position;
            dir.y = 0f;
            FaceDirection(dir, dt);
        }

        public void FaceDirection(Vector3 worldDir, float dt)
        {
            worldDir.y = 0f;
            if (worldDir.sqrMagnitude < 1e-4f) return;
            Quaternion target = Quaternion.LookRotation(worldDir.normalized, Vector3.up);
            transform.rotation = Quaternion.RotateTowards(
                transform.rotation, target, rotationSpeedDeg * dt);
        }

        /// <summary>회피 대시/넉백처럼 입력과 무관하게 밀어내는 속도.</summary>
        public void AddImpulse(Vector3 velocity, float duration)
        {
            velocity.y = 0f;
            _impulseVelocity = velocity;
            _impulseTimer = duration;
        }

        public void ClearImpulse()
        {
            _impulseVelocity = Vector3.zero;
            _impulseTimer = 0f;
        }

        public void Teleport(Vector3 position, Quaternion rotation)
        {
            _cc.enabled = false;
            transform.SetPositionAndRotation(position, rotation);
            _cc.enabled = true;
            _currentPlanar = Vector3.zero;
            _verticalVelocity = 0f;
            ClearImpulse();
            Stop();
        }

        private void Update()
        {
            float dt = Time.deltaTime;

            Vector3 target = MovementLocked ? Vector3.zero : _moveCommand;
            _currentPlanar = Vector3.MoveTowards(_currentPlanar, target, acceleration * dt);

            if (_impulseTimer > 0f)
            {
                _impulseTimer -= dt;
                if (_impulseTimer <= 0f) _impulseVelocity = Vector3.zero;
            }

            if (_cc.isGrounded && _verticalVelocity < 0f) _verticalVelocity = -2f;
            _verticalVelocity += gravity * dt;

            Vector3 motion = (_currentPlanar + _impulseVelocity) * dt;
            motion.y = _verticalVelocity * dt;
            _cc.Move(motion);

            // 다음 프레임에 명령이 안 오면 정지하도록 소비형(consume) 처리.
            _moveCommand = Vector3.zero;
        }
    }
}
