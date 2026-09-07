using AIvsPlayer.Core;
using UnityEngine;

namespace AIvsPlayer.GameState
{
    /// <summary>
    /// 세계의 '객관적 사실'을 계산해 GameStateSnapshot의 물리/수치 필드를 채운다.
    ///
    /// [아키텍처상 역할]
    /// Player → Unity Game State 단계. 여기서 나온 값 이외에는 그 어떤 상위 계층도
    /// 게임 상태를 알 수 없다. Perception은 이 결과를 '에이전트 시점으로 가공'만 한다.
    ///
    /// 중요한 설계 원칙: 여기서는 GC 할당을 만들지 않는다(스냅샷 객체를 재사용).
    /// 10Hz로 매치 내내 도는 코드라 프레임 스파이크가 실험 데이터를 오염시킬 수 있다.
    /// </summary>
    public class GameStateManager : MonoBehaviour
    {
        public static GameStateManager Instance { get; private set; }

        [Header("Arena")]
        [SerializeField] private Transform arenaCenter;
        [SerializeField] private float arenaRadius = 12f;

        [Header("Participants")]
        [SerializeField] private Combatant player;
        [SerializeField] private Combatant agent;

        public Combatant Player => player;
        public Combatant Agent => agent;
        public float ArenaRadius => arenaRadius;
        public Vector3 ArenaCenter => arenaCenter != null ? arenaCenter.position : Vector3.zero;
        public int Tick { get; private set; }
        public float MatchTime { get; private set; }

        // closingSpeed 계산용 (프레임 간 거리 변화)
        private float _prevDistance = -1f;
        private float _closingSpeed;

        // 교착 감지. 이벤트를 연결하는 대신 HP 변화를 감시한다 —
        // 어느 쪽이 때렸든 '교전이 일어났다'는 사실만 필요하기 때문이다.
        private float _lastExchangeTime;
        private float _prevPlayerHp = -1f;
        private float _prevAgentHp = -1f;

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(this); return; }
            Instance = this;
        }

        private void OnDestroy() { if (Instance == this) Instance = null; }

        private void Start()
        {
            BindOpponents();

            // 보이지 않는 벽이 1차 방어. 없으면 만든다.
            if (FindWall() == null)
            {
                gameObject.AddComponent<ArenaWall>();
                Debug.Log("[GameStateManager] ArenaWall을 추가했습니다 (바닥 밖 추락 방지).");
            }
        }

        private ArenaWall FindWall() => GetComponent<ArenaWall>();

        public void BindOpponents()
        {
            if (player != null) player.Opponent = agent;
            if (agent != null) agent.Opponent = player;

            // 예전에 만든 씬에는 ArenaConfinement가 없어서 바닥 밖으로 떨어졌다.
            // '사용자가 컴포넌트를 손으로 붙여야만 고쳐지는 버그'는 반드시 재발한다.
            // 여기서 보장하면 씬을 언제 만들었든 동일하게 동작한다.
            EnsureConfinement(player);
            EnsureConfinement(agent);
        }

        private static void EnsureConfinement(Combatant c)
        {
            if (c == null) return;
            if (c.GetComponent<ArenaConfinement>() != null) return;
            c.gameObject.AddComponent<ArenaConfinement>();
            Debug.Log($"[GameStateManager] {c.name}에 ArenaConfinement를 추가했습니다 (예전 씬 호환).");
        }

        /// <summary>런타임에 Agent를 교체(Rule ↔ LLM)할 때 사용. 실험 조건 전환용.</summary>
        public void SetAgent(Combatant newAgent)
        {
            agent = newAgent;
            BindOpponents();
        }

        public void ResetState()
        {
            Tick = 0;
            MatchTime = 0f;
            _prevDistance = -1f;
            _closingSpeed = 0f;
            _lastExchangeTime = Time.time;
            _prevPlayerHp = -1f;
            _prevAgentHp = -1f;
        }

        private void Update()
        {
            MatchTime += Time.deltaTime;

            if (player == null || agent == null) return;

            float d = PlanarDistance(player.Position, agent.Position);
            if (_prevDistance >= 0f && Time.deltaTime > 0f)
            {
                // +면 가까워지는 중
                float raw = (_prevDistance - d) / Time.deltaTime;
                _closingSpeed = Mathf.Lerp(_closingSpeed, raw, 0.35f); // 노이즈 완화
            }
            _prevDistance = d;

            float ph = player.Health.Current;
            float ah = agent.Health.Current;
            if (_prevPlayerHp >= 0f && (ph < _prevPlayerHp || ah < _prevAgentHp))
                _lastExchangeTime = Time.time;
            _prevPlayerHp = ph;
            _prevAgentHp = ah;
        }

        /// <summary>
        /// self 관점의 객관적 상태를 into에 채운다. 새 객체를 만들지 않는다.
        /// </summary>
        public void FillObjectiveState(Combatant self, Combatant opponent, GameStateSnapshot into)
        {
            Tick++;
            into.tick = Tick;
            into.matchTime = MatchTime;

            into.selfHp = self.Health.Current;
            into.selfHpMax = self.Health.Max;
            into.selfStamina01 = self.Combat.StaminaNormalized;
            into.selfAction = self.CurrentAction;
            into.selfCanAttack = self.Combat.CanAttack;
            into.selfCanDodge = self.Combat.CanDodge;

            into.opponentHp = opponent.Health.Current;
            into.opponentHpMax = opponent.Health.Max;
            into.opponentStamina01 = opponent.Combat.StaminaNormalized;
            into.opponentAction = opponent.CurrentAction;

            Vector3 toOpp = opponent.Position - self.Position;
            toOpp.y = 0f;
            into.distance = toOpp.magnitude;

            Vector3 flatDir = toOpp.sqrMagnitude > 1e-4f ? toOpp.normalized : self.Forward;
            into.bearingToOpponent = Vector3.SignedAngle(self.Forward, flatDir, Vector3.up);
            into.opponentFacingDot = Vector3.Dot(opponent.Forward, -flatDir);
            into.closingSpeed = _closingSpeed;

            into.distanceToArenaEdge = Mathf.Max(
                0f, arenaRadius - PlanarDistance(self.Position, ArenaCenter));

            into.inAttackRange = into.distance <= self.Combat.Stats.attackRange;
            into.secondsSinceLastExchange = Time.time - _lastExchangeTime;
            into.hpAdvantage =
                (self.Health.Normalized - opponent.Health.Normalized);
        }

        public static float PlanarDistance(Vector3 a, Vector3 b)
        {
            a.y = 0f; b.y = 0f;
            return Vector3.Distance(a, b);
        }

        private void OnDrawGizmos()
        {
            Gizmos.color = new Color(0.3f, 0.7f, 1f, 0.5f);
            Vector3 c = arenaCenter != null ? arenaCenter.position : transform.position;
            const int seg = 48;
            Vector3 prev = c + new Vector3(arenaRadius, 0f, 0f);
            for (int i = 1; i <= seg; i++)
            {
                float a = i / (float)seg * Mathf.PI * 2f;
                Vector3 next = c + new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)) * arenaRadius;
                Gizmos.DrawLine(prev, next);
                prev = next;
            }
        }
    }
}
