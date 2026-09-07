using UnityEngine;

namespace AIvsPlayer.GameState
{
    /// <summary>
    /// 아레나 둘레에 보이지 않는 물리 벽을 세운다.
    ///
    /// [왜 ArenaConfinement가 있는데 또 필요한가]
    /// ArenaConfinement는 각 전투자에 붙어서 매 프레임 위치를 안쪽으로 되미는 '보정'이다.
    /// 컴포넌트가 붙어 있어야만 동작하므로, 예전에 만든 씬이나 나중에 손으로 추가한
    /// 오브젝트에는 적용되지 않는다. 실제로 그래서 바닥 밖으로 떨어지는 현상이 남아 있었다.
    ///
    /// 벽은 오브젝트가 아니라 '공간'에 속한다. 콜라이더는 CharacterController가
    /// 자동으로 밀려나므로, 누가 언제 씬에 들어오든 예외 없이 막힌다.
    /// 두 장치는 경쟁하지 않는다 — 벽이 1차 방어, 보정이 최후의 안전장치다.
    ///
    /// [연구상 의미]
    /// 경계는 장식이 아니다. LLM 프롬프트가 "경계 근처에서 후퇴하면 갇힌다"고
    /// 알려 주고 있으므로, 경계가 실재하지 않으면 그 지시는 거짓이 되고
    /// 모델의 판단 근거가 무너진다. 물리적으로 존재해야 관측값과 지시가 일치한다.
    /// </summary>
    [DefaultExecutionOrder(-50)]
    public class ArenaWall : MonoBehaviour
    {
        [Tooltip("비우면 GameStateManager의 아레나 설정을 따른다.")]
        [SerializeField] private Transform overrideCenter;
        [SerializeField] private float overrideRadius = -1f;

        [Tooltip("원을 몇 개의 판자로 근사할지. 24면 반지름 12m에서 오차 약 5cm.")]
        [SerializeField, Range(8, 64)] private int segments = 24;

        [Tooltip("벽 높이. 캡슐 키(2m)보다 충분히 높아야 한다.")]
        [SerializeField] private float height = 4f;

        [Tooltip("벽 두께. 얇으면 빠른 이동에서 뚫릴 수 있다.")]
        [SerializeField] private float thickness = 1f;

        [Tooltip("씬에서 벽을 눈으로 확인하고 싶을 때만 켠다. 실험에서는 꺼 둘 것.")]
        [SerializeField] private bool visualize = false;

        private Transform _root;

        [Tooltip("아레나 아래에 바닥 콜라이더가 없으면 자동으로 만든다.\n\n" +
                 "바닥이 없으면 캡슐이 계속 떨어지고, ArenaConfinement의 낙하 복구가 " +
                 "중심으로 되돌려 놓으면 또 떨어진다 — 추락과 복귀가 무한 반복된다. " +
                 "증상은 요란하지만 원인은 '바닥에 Collider가 없다' 하나뿐이다.")]
        [SerializeField] private bool ensureFloor = true;

        private void Start()
        {
            if (ensureFloor) EnsureFloor();
            Build();
        }

        /// <summary>
        /// 아레나 중심 아래로 광선을 쏴 바닥이 실제로 있는지 확인하고, 없으면 만든다.
        ///
        /// 눈에 보이는 Plane이 있어도 Collider가 없거나 다른 레이어로 옮겨졌으면
        /// 캡슐은 그대로 통과한다. 그래서 '보이는가'가 아니라 '물리적으로 받치는가'를 묻는다.
        /// </summary>
        private void EnsureFloor()
        {
            Vector3 center;
            float radius;
            if (!ResolveArena(out center, out radius)) return;

            Vector3 from = center + Vector3.up * 5f;
            RaycastHit hit;
            if (Physics.Raycast(from, Vector3.down, out hit, 30f)) return;   // 바닥 있음

            var floor = new GameObject("ArenaFloor (generated)");
            floor.transform.SetParent(transform, false);
            floor.transform.position = new Vector3(center.x, center.y - 0.5f, center.z);
            var box = floor.AddComponent<BoxCollider>();
            box.size = new Vector3(radius * 4f, 1f, radius * 4f);

            Debug.LogWarning(
                "[ArenaWall] 아레나 아래에 바닥 Collider가 없어 자동으로 만들었습니다.\n" +
                "  원래 바닥(Ground)이 삭제되었거나 Collider가 꺼져 있을 수 있습니다.\n" +
                "  씬을 다시 만들려면 메뉴의 AIvsPlayer > Build Sandbox Scene 을 쓰세요.", this);
        }

        /// <summary>반지름을 런타임에 바꿨을 때 다시 세운다.</summary>
        public void Rebuild() => Build();

        private void Build()
        {
            Vector3 center;
            float radius;
            if (!ResolveArena(out center, out radius))
            {
                Debug.LogWarning("[ArenaWall] 아레나 설정을 찾지 못해 벽을 세우지 못했습니다. " +
                                 "GameStateManager가 씬에 있는지 확인하세요.", this);
                return;
            }

            if (_root != null) Destroy(_root.gameObject);

            var rootGo = new GameObject("ArenaWall (generated)");
            _root = rootGo.transform;
            _root.SetParent(transform, false);
            _root.position = center;

            // 판자의 안쪽 면이 정확히 radius에 오도록 중심을 바깥으로 반 두께만큼 민다.
            // 이렇게 해야 시각적 링(반지름 radius)과 실제로 막히는 위치가 일치한다.
            float ringRadius = radius + thickness * 0.5f;
            float segWidth = 2f * radius * Mathf.Tan(Mathf.PI / segments) + thickness;

            for (int i = 0; i < segments; i++)
            {
                float a = i / (float)segments * Mathf.PI * 2f;
                var go = new GameObject("Seg" + i);
                go.transform.SetParent(_root, false);
                go.transform.localPosition =
                    new Vector3(Mathf.Cos(a) * ringRadius, height * 0.5f, Mathf.Sin(a) * ringRadius);
                go.transform.localRotation = Quaternion.Euler(0f, -a * Mathf.Rad2Deg, 0f);

                var box = go.AddComponent<BoxCollider>();
                box.size = new Vector3(thickness, height, segWidth);

                if (visualize)
                {
                    var vis = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    Destroy(vis.GetComponent<BoxCollider>());   // 콜라이더는 위의 것 하나만
                    vis.transform.SetParent(go.transform, false);
                    vis.transform.localScale = box.size;
                }
            }

            Debug.Log($"[ArenaWall] 반지름 {radius:0.0}m, {segments}면 벽 생성 완료.");
        }

        private bool ResolveArena(out Vector3 center, out float radius)
        {
            if (overrideRadius > 0f)
            {
                center = overrideCenter != null ? overrideCenter.position : transform.position;
                radius = overrideRadius;
                return true;
            }

            GameStateManager gsm = GameStateManager.Instance;
            if (gsm == null) { center = Vector3.zero; radius = 0f; return false; }

            center = gsm.ArenaCenter;
            radius = gsm.ArenaRadius;
            return radius > 0f;
        }

        private void OnDrawGizmosSelected()
        {
            Vector3 c;
            float r;
            if (!ResolveArena(out c, out r)) return;
            Gizmos.color = new Color(1f, 0.5f, 0.2f, 0.8f);
            const int seg = 48;
            Vector3 prev = c + new Vector3(r, 0f, 0f);
            for (int i = 1; i <= seg; i++)
            {
                float a = i / (float)seg * Mathf.PI * 2f;
                Vector3 next = c + new Vector3(Mathf.Cos(a) * r, 0f, Mathf.Sin(a) * r);
                Gizmos.DrawLine(prev, next);
                Gizmos.DrawLine(prev, prev + Vector3.up * height);
                prev = next;
            }
        }
    }
}
