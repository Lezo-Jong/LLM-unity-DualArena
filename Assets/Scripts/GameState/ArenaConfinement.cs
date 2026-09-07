using UnityEngine;

namespace AIvsPlayer.GameState
{
    /// <summary>
    /// 전투자를 아레나 원 안에 가둔다.
    ///
    /// [왜 필요한가]
    /// 지금까지 arenaRadius는 `distanceToArenaEdge` 관측값으로만 쓰였고,
    /// 실제로 이동을 막는 것은 아무것도 없었다. 그래서 후퇴하다 보면 바닥 밖으로 떨어진다.
    ///
    /// 이건 단순 버그가 아니라 실험 타당도 문제이기도 하다.
    /// 아레나 경계는 "후퇴가 언제나 안전하지는 않다"는 전술적 긴장을 만드는 장치이고,
    /// LLM 프롬프트에도 "경계 근처에서 후퇴하면 갇힌다"고 알려 주고 있다.
    /// 경계가 실재하지 않으면 그 지시는 거짓말이 되고, 모델의 판단 근거가 무너진다.
    ///
    /// CharacterController를 쓰므로 transform을 직접 옮기지 않고 Move()로 되민다.
    /// 직접 대입하면 컨트롤러 내부 상태와 어긋나 떨림이 생긴다.
    /// CharacterMotor(실행 순서 100)가 이동을 끝낸 뒤에 보정해야 하므로 200으로 둔다.
    /// </summary>
    [DefaultExecutionOrder(200)]
    [RequireComponent(typeof(CharacterController))]
    public class ArenaConfinement : MonoBehaviour
    {
        [Tooltip("비우면 GameStateManager의 아레나 설정을 따른다.")]
        [SerializeField] private Transform overrideCenter;
        [SerializeField] private float overrideRadius = -1f;

        [Tooltip("경계 안쪽 여유. 캡슐 반지름만큼 빼 두면 시각적으로 딱 맞는다.")]
        [SerializeField] private float skin = 0.4f;

        [Tooltip("이 높이 아래로 떨어지면 아레나 중심으로 되돌린다. 최후의 안전장치.")]
        [SerializeField] private float killY = -5f;

        private CharacterController _cc;
        private int _respawnCount;
        private float _firstRespawnAt;
        private bool _warned;

        private void Awake() => _cc = GetComponent<CharacterController>();

        private void LateUpdate()
        {
            Vector3 center;
            float radius;
            if (!ResolveArena(out center, out radius)) return;

            Vector3 pos = transform.position;

            // 낙하 복구
            if (pos.y < killY)
            {
                _cc.enabled = false;
                transform.position = new Vector3(center.x, 1.5f, center.z);
                _cc.enabled = true;

                // 복구가 반복된다는 것은 되돌려 놓은 자리에도 바닥이 없다는 뜻이다.
                // 조용히 반복하면 '추락 → 중앙 → 추락'만 보이고 원인은 끝내 안 보인다.
                if (_respawnCount == 0) _firstRespawnAt = Time.time;
                _respawnCount++;
                if (!_warned && _respawnCount >= 3 && Time.time - _firstRespawnAt < 5f)
                {
                    _warned = true;
                    Debug.LogError(
                        $"[ArenaConfinement] {name}이(가) 5초 안에 {_respawnCount}번 추락했습니다.\n" +
                        "  아레나 중심 아래에 바닥 Collider가 없습니다. 눈에 보이는 바닥이 있어도 " +
                        "Collider가 꺼져 있거나 삭제되었을 수 있습니다.\n" +
                        "  GameStateManager의 ArenaWall이 자동 복구를 시도하며, " +
                        "그래도 안 되면 메뉴의 AIvsPlayer > Build Sandbox Scene 으로 씬을 다시 만드세요.", this);
                }
                return;
            }

            Vector3 flat = new Vector3(pos.x - center.x, 0f, pos.z - center.z);
            float limit = Mathf.Max(0.5f, radius - skin);
            float dist = flat.magnitude;
            if (dist <= limit) return;

            // 초과분만큼 안쪽으로 되민다. Move()를 쓰면 컨트롤러 상태가 유지된다.
            Vector3 correction = flat.normalized * (limit - dist);
            correction.y = 0f;
            _cc.Move(correction);
        }

        private bool ResolveArena(out Vector3 center, out float radius)
        {
            if (overrideCenter != null && overrideRadius > 0f)
            {
                center = overrideCenter.position;
                radius = overrideRadius;
                return true;
            }

            GameStateManager gsm = GameStateManager.Instance;
            if (gsm == null)
            {
                center = Vector3.zero;
                radius = 0f;
                return false;
            }

            center = gsm.ArenaCenter;
            radius = gsm.ArenaRadius;
            return radius > 0f;
        }
    }
}
