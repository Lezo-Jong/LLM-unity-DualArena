using System.Collections.Generic;
using AIvsPlayer.Combat;
using AIvsPlayer.Core;
using AIvsPlayer.GameState;
using UnityEngine;

namespace AIvsPlayer.Research
{
    /// <summary>
    /// 플레이어 자리를 대신 조작하는 '대본 상대'. 실험용 조작 장치다.
    ///
    /// [왜 필요한가 — 관찰만으로는 인과를 말할 수 없다]
    /// 사람이 플레이한 로그에서 "플레이어가 공격을 반복할 때 AI의 전략이 바뀐다"는
    /// 연관은 관측된다. 그러나 그 연관은 두 가지로 설명될 수 있다.
    ///   (1) AI가 플레이어의 '반복 패턴'을 읽고 대응했다        ← 주장하고 싶은 것
    ///   (2) 플레이어가 공격 중이면 지금 이 순간의 전술 플래그
    ///       (incoming_attack 등)가 켜지고, AI는 그 현재 상태에만 반응했다
    /// 실제로 현재 상태를 통제하고 다시 재면 연관이 사라졌다. 즉 (2)를 배제하지 못했다.
    ///
    /// 배제하려면 플레이어의 행동이 '외생적'이어야 한다. 즉 AI가 무엇을 하든
    /// 무관하게 미리 정해진 일정에 따라 패턴이 바뀌어야 한다.
    /// 이 컴포넌트가 그 일정을 만든다.
    ///
    /// [설계 원칙]
    /// - 블록 경계를 로그에 남긴다. 분석에서 '조작된 구간'을 정확히 알아야 한다.
    /// - 블록 길이는 고정이고 AI의 상태를 절대 참조하지 않는다. 참조하는 순간
    ///   외생성이 깨지고 다시 관찰 연구가 된다.
    /// - 사람보다 잘 싸울 필요가 없다. 목적은 승부가 아니라 '통제된 자극'이다.
    /// - PlayerInputController와 같은 오브젝트에 두고, 이 컴포넌트가 켜져 있으면
    ///   그쪽을 자동으로 끈다. 둘이 동시에 모터를 밀면 아무것도 재현되지 않는다.
    /// </summary>
    [RequireComponent(typeof(Combatant))]
    public class ScriptedOpponent : MonoBehaviour
    {
        public enum Block
        {
            /// <summary>사거리로 붙어 계속 공격. '공격 반복' 자극.</summary>
            AttackSpam = 0,
            /// <summary>가만히 서 있기. '무방비' 자극.</summary>
            Passive = 1,
            /// <summary>거리를 두고 원을 그림. 공격도 접근도 하지 않음.</summary>
            Circle = 2,
            /// <summary>가드를 올린 채 접근. 방어적 압박.</summary>
            GuardAdvance = 3
        }

        [Header("Schedule")]
        [Tooltip("이 순서대로 블록을 반복한다. 각 블록의 길이는 blockSeconds.")]
        [SerializeField]
        private Block[] schedule = { Block.AttackSpam, Block.Circle, Block.Passive, Block.Circle };

        [Tooltip("블록 하나의 길이(초). 짧으면 AI가 패턴을 관측할 시간이 없고, " +
                 "길면 한 세션에서 얻는 블록 수가 줄어 검정력이 떨어진다. " +
                 "관측창(recentActionWindow)이 채워질 시간의 3배 이상을 권장한다.")]
        [SerializeField] private float blockSeconds = 20f;

        [Tooltip("블록 순서를 매 라운드 섞는다. 순서 효과(항상 공격이 먼저 온다)를 없앤다. " +
                 "seed가 고정되어 있으므로 재현 가능하다.")]
        [SerializeField] private bool shuffleEachRound = true;

        [Tooltip("각 블록 끝에 붙는 '탐침(probe)' 구간의 길이(초). 이 동안 상대는 완전히 정지한다.\n\n" +
                 "이것이 이 실험의 핵심 장치다. 탐침 중에는 상대의 현재 행동이 어느 블록 뒤든 " +
                 "똑같이 Idle이므로 '지금 상태'가 일치한다. 다른 것은 직전에 무엇을 했는지, " +
                 "즉 관측창에 남은 history뿐이다.\n\n" +
                 "따라서 탐침 구간의 전략이 직전 블록에 따라 달라진다면, 그건 현재 상태로는 " +
                 "설명할 수 없고 누적된 패턴을 썼다는 뜻이 된다. 0이면 탐침을 쓰지 않는다.")]
        [SerializeField] private float probeSeconds = 3f;

        [SerializeField] private int seed = 20260904;

        [Header("Behaviour tuning")]
        [Tooltip("AttackSpam에서 유지할 거리 배율 (사거리 기준).")]
        [SerializeField] private float engageRangeMultiplier = 0.8f;
        [Tooltip("Circle에서 유지할 거리(m).")]
        [SerializeField] private float circleDistance = 4.5f;

        [Header("Wiring")]
        [Tooltip("켜져 있으면 이 오브젝트의 PlayerInputController를 자동으로 끈다.")]
        [SerializeField] private bool disableHumanInput = true;

        private Combatant _self;
        private CharacterMotor _motor;
        private CombatController _combat;
        private CombatStats _stats;
        private MonoBehaviour _humanInput;

        private readonly List<Block> _order = new List<Block>();
        private System.Random _rng;
        private int _index;
        private float _blockStartedAt;

        /// <summary>지금 수행 중인 블록. EpisodeLogger가 매 결정에 함께 기록한다.</summary>
        public Block CurrentBlock { get; private set; }
        /// <summary>블록이 시작된 뒤 흐른 시간(초).</summary>
        public float BlockElapsed { get { return Time.time - _blockStartedAt; } }
        /// <summary>세션 시작 이후 몇 번째 블록인가. 블록 단위 분석의 키가 된다.</summary>
        public int BlockIndex { get; private set; }

        /// <summary>
        /// 지금이 탐침 구간인가. 탐침 중의 결정만 모아 비교하면 '현재 상태'가 통제된다.
        /// </summary>
        public bool IsProbe { get; private set; }

        private void Awake()
        {
            _self = GetComponent<Combatant>();
            _motor = GetComponent<CharacterMotor>();
            _combat = GetComponent<CombatController>();
            _stats = _combat != null ? _combat.Stats : null;
            _rng = new System.Random(seed);

            // 사람 입력과 동시에 돌면 자극이 오염된다. 조용히 끄지 않고 로그를 남긴다.
            var human = GetComponent<AIvsPlayer.PlayerSide.PlayerInputController>();
            if (human != null && disableHumanInput)
            {
                _humanInput = human;
                human.enabled = false;
                Debug.Log("[ScriptedOpponent] PlayerInputController를 껐습니다 — " +
                          "이 세션의 플레이어는 대본대로 움직입니다.");
            }
        }

        private void OnEnable() { BuildOrder(); }

        private void OnDisable()
        {
            if (_humanInput != null) _humanInput.enabled = true;
        }

        /// <summary>라운드 리셋 시 MatchManager가 호출하면 블록 일정이 새로 시작된다.</summary>
        public void ResetSchedule()
        {
            BuildOrder();
            BlockIndex = 0;
        }

        private void BuildOrder()
        {
            _order.Clear();
            for (int i = 0; i < schedule.Length; i++) _order.Add(schedule[i]);

            if (shuffleEachRound)
            {
                // Fisher-Yates. UnityEngine.Random은 전역 상태라 재현성이 깨지므로 쓰지 않는다.
                for (int i = _order.Count - 1; i > 0; i--)
                {
                    int j = _rng.Next(i + 1);
                    Block t = _order[i]; _order[i] = _order[j]; _order[j] = t;
                }
            }

            _index = 0;
            _blockStartedAt = Time.time;
            CurrentBlock = _order.Count > 0 ? _order[0] : Block.Passive;
        }

        private void Update()
        {
            if (_self == null || !_self.IsAlive || _order.Count == 0) return;
            if (_self.Opponent == null) return;

            float elapsed = Time.time - _blockStartedAt;
            float total = blockSeconds + Mathf.Max(0f, probeSeconds);

            // 자극 구간 → 탐침 구간 → 다음 블록. 탐침 중에는 블록 라벨을 그대로 유지해야
            // '어떤 자극 뒤의 탐침인가'를 분석에서 알 수 있다.
            IsProbe = probeSeconds > 0f && elapsed >= blockSeconds;

            if (elapsed >= total)
            {
                _index = (_index + 1) % _order.Count;
                CurrentBlock = _order[_index];
                _blockStartedAt = Time.time;
                IsProbe = false;
                BlockIndex++;
            }

            Vector3 toOpp = _self.Opponent.Position - transform.position;
            toOpp.y = 0f;
            float dist = toOpp.magnitude;
            Vector3 dir = dist > 0.01f ? toOpp / dist : transform.forward;

            _motor.FacePoint(_self.Opponent.Position, Time.deltaTime);

            // 탐침 중에는 블록 종류와 무관하게 완전히 정지한다. 이것이 통제의 실체다.
            if (IsProbe) { DoPassive(); return; }

            switch (CurrentBlock)
            {
                case Block.AttackSpam: DoAttackSpam(dir, dist); break;
                case Block.Passive: DoPassive(); break;
                case Block.Circle: DoCircle(dir, dist); break;
                case Block.GuardAdvance: DoGuardAdvance(dir, dist); break;
            }
        }

        private void DoAttackSpam(Vector3 dir, float dist)
        {
            _combat.SetBlock(false);
            float want = _stats.attackRange * engageRangeMultiplier;
            if (dist > want) { Move(dir, 1f); return; }
            _motor.Stop();
            _combat.TryAttack();   // 쿨다운·스태미나가 안 되면 조용히 실패한다 — 그대로 둔다
        }

        private void DoPassive()
        {
            _combat.SetBlock(false);
            _motor.Stop();
        }

        private void DoCircle(Vector3 dir, float dist)
        {
            _combat.SetBlock(false);
            Vector3 tangent = Vector3.Cross(Vector3.up, dir);
            Vector3 radial = dir * Mathf.Clamp(dist - circleDistance, -1f, 1f);
            Move((tangent + radial).normalized, 0.85f);
        }

        private void DoGuardAdvance(Vector3 dir, float dist)
        {
            _combat.SetBlock(true);
            if (dist > _stats.attackRange * 0.9f) Move(dir, 0.7f);
            else _motor.Stop();
        }

        private void Move(Vector3 worldDir, float scale)
        {
            _motor.SetMoveCommand(worldDir,
                _stats.moveSpeed * _combat.MoveSpeedMultiplier * scale);
        }

        private void OnGUI()
        {
            // 실행 중인 블록을 화면에 띄운다. 어떤 자극이 걸린 상태인지 모르면
            // 화면을 봐도 해석할 수 없다.
            var style = new GUIStyle(GUI.skin.label) { fontSize = 15, richText = true };
            GUI.Label(new Rect(Screen.width - 320, 12, 300, 24),
                $"<b>SCRIPT</b> [{BlockIndex}] <color=#FFD479>{CurrentBlock}</color>" +
                (IsProbe ? " <color=#7CFC8A>PROBE</color>" : "") +
                $" {BlockElapsed:0.0}/{blockSeconds + probeSeconds:0}s", style);
        }
    }
}
