using AIvsPlayer.Combat;
using AIvsPlayer.Core;
using AIvsPlayer.GameState;
using UnityEngine;

namespace AIvsPlayer.Research
{
    /// <summary>
    /// 액션 RPG 스타일 전투 UI — 화면 하단 중앙 액션바 + 상단 적 체력바.
    ///
    /// [AgentDebugHUD와의 차이]
    /// AgentDebugHUD는 AI의 내부 판단(전략·지연·통제 비율)을 드러내므로
    /// 실험 중에는 반드시 꺼야 한다. 그걸 보면 참가자가 AI를 '설명'으로 판단하게 되어
    /// 지각된 지능성 측정이 오염된다.
    /// 반대로 이 CombatHUD는 참가자에게 **켜 두어야 하는** 정보다.
    /// 자기 자원과 쿨타임을 모르면 조작을 학습할 수 없고,
    /// 조작을 못 하면 AI의 전략 변화도 지각하지 못한다.
    ///
    /// 스프라이트 에셋 없이 1x1 텍스처를 색만 바꿔 그린다.
    /// </summary>
    public class CombatHUD : MonoBehaviour
    {
        [SerializeField] private GameStateManager gameState;
        [SerializeField] private bool visible = true;
        [Tooltip("사거리 표시. 플레이어가 '왜 안 맞았는지'를 알아야 거리 감각이 생긴다.")]
        [SerializeField] private bool showRangeIndicator = true;

        [Header("Layout")]
        [SerializeField] private float barWidth = 520f;
        [SerializeField] private float bottomMargin = 24f;

        // 팔레트
        private static readonly Color HpColor = new Color(0.42f, 0.85f, 0.45f);
        private static readonly Color HpLowColor = new Color(0.95f, 0.35f, 0.30f);
        private static readonly Color StaminaColor = new Color(0.42f, 0.72f, 1f);
        private static readonly Color EnemyHpColor = new Color(0.93f, 0.38f, 0.35f);
        private static readonly Color TrackColor = new Color(0.10f, 0.10f, 0.12f, 0.92f);
        private static readonly Color PanelColor = new Color(0f, 0f, 0f, 0.55f);
        private static readonly Color ReadyTint = new Color(1f, 1f, 1f, 0.95f);
        private static readonly Color CooldownTint = new Color(0.35f, 0.35f, 0.40f, 0.95f);
        private static readonly Color NoStaminaTint = new Color(0.65f, 0.45f, 0.20f, 0.95f);

        private Texture2D _pixel;
        private GUIStyle _label;
        private GUIStyle _small;
        private GUIStyle _center;
        private GUIStyle _big;

        private void Awake()
        {
            _pixel = new Texture2D(1, 1);
            _pixel.SetPixel(0, 0, Color.white);
            _pixel.Apply();
        }

        private void Update()
        {
            if (InputCompat.ToggleCombatHudPressed) visible = !visible;
        }

        private void EnsureStyles()
        {
            if (_label != null) return;
            _label = new GUIStyle(GUI.skin.label) { fontSize = 13, richText = true };
            _small = new GUIStyle(GUI.skin.label) { fontSize = 11, richText = true };
            _center = new GUIStyle(GUI.skin.label)
            { fontSize = 12, richText = true, alignment = TextAnchor.MiddleCenter };
            _big = new GUIStyle(GUI.skin.label)
            { fontSize = 18, richText = true, alignment = TextAnchor.MiddleCenter };
        }

        private void OnGUI()
        {
            if (!visible) return;
            if (gameState == null) gameState = GameStateManager.Instance;
            if (gameState == null || gameState.Player == null || gameState.Agent == null) return;

            EnsureStyles();

            Combatant player = gameState.Player;
            Combatant agent = gameState.Agent;

            DrawEnemyBar(agent);
            DrawRangeIndicator(player, agent);
            DrawActionBar(player);
        }

        // ── 상단: 적 체력 ──

        private void DrawEnemyBar(Combatant agent)
        {
            float w = 420f;
            float x = (Screen.width - w) * 0.5f;

            GUI.Label(new Rect(x, 14f, w, 18f),
                $"<b>ENEMY</b>  {agent.Health.Current:0} / {agent.Health.Max:0}", _center);

            DrawBar(new Rect(x, 34f, w, 14f), agent.Health.Normalized, EnemyHpColor);
            DrawBar(new Rect(x, 50f, w, 5f), agent.Combat.StaminaNormalized, StaminaColor);

            // 적의 현재 단계 — 특히 '빈틈'은 글자로도 알려줘야 반격을 학습한다.
            GUI.Label(new Rect(x, 58f, w, 18f), PhaseLabel(agent.Combat.Phase), _center);
        }

        // ── 중앙: 사거리 ──

        private void DrawRangeIndicator(Combatant player, Combatant agent)
        {
            if (!showRangeIndicator) return;

            float distance = GameStateManager.PlanarDistance(player.Position, agent.Position);
            float range = player.Combat.Stats.attackRange;
            bool inRange = distance <= range;

            float y = Screen.height - bottomMargin - 132f;
            string text = inRange
                ? $"<color=#7CFC8A><b>사거리 안</b></color>   {distance:0.0}m / {range:0.0}m"
                : $"<color=#FF9A6A>사거리 밖</color>   {distance:0.0}m / {range:0.0}m";

            GUI.Label(new Rect((Screen.width - barWidth) * 0.5f, y, barWidth, 24f), text, _big);
        }

        // ── 하단: 액션바 ──

        private void DrawActionBar(Combatant player)
        {
            CombatController combat = player.Combat;
            float w = barWidth;
            float x = (Screen.width - w) * 0.5f;
            float h = 104f;
            float y = Screen.height - bottomMargin - h;

            Fill(new Rect(x - 10f, y - 8f, w + 20f, h + 16f), PanelColor);

            // HP
            float hp01 = player.Health.Normalized;
            GUI.Label(new Rect(x, y, 60f, 18f), "<b>HP</b>", _label);
            DrawBar(new Rect(x + 36f, y + 3f, w - 36f, 16f), hp01,
                hp01 <= 0.35f ? HpLowColor : HpColor);
            GUI.Label(new Rect(x + 36f, y + 2f, w - 42f, 18f),
                $"<b>{player.Health.Current:0} / {player.Health.Max:0}</b>", RightAligned());

            // 스태미나
            float st01 = combat.StaminaNormalized;
            GUI.Label(new Rect(x, y + 24f, 60f, 18f), "<b>STA</b>", _label);
            DrawBar(new Rect(x + 36f, y + 27f, w - 36f, 10f), st01, StaminaColor);

            // 스킬 슬롯 3개
            float slotY = y + 46f;
            float slotW = 152f;
            float gap = 10f;
            float startX = x + (w - (slotW * 3f + gap * 2f)) * 0.5f;

            DrawSkillSlot(new Rect(startX, slotY, slotW, 46f),
                "LMB", "공격",
                combat.AttackCooldownNormalized,
                combat.AttackCooldownRemaining,
                combat.CanAttack,
                combat.AttackBlockedByStamina);

            DrawSkillSlot(new Rect(startX + slotW + gap, slotY, slotW, 46f),
                "RMB", "가드",
                1f, 0f,
                combat.Phase == CombatPhase.Ready || combat.IsBlocking,
                false,
                combat.IsBlocking);

            DrawSkillSlot(new Rect(startX + (slotW + gap) * 2f, slotY, slotW, 46f),
                "SPACE", "회피",
                combat.DodgeCooldownNormalized,
                combat.DodgeCooldownRemaining,
                combat.CanDodge,
                combat.DodgeBlockedByStamina);
        }

        /// <summary>
        /// 쿨타임 슬롯. RPG처럼 어두워졌다가 차오르고, 남은 초를 숫자로 보여준다.
        /// '스태미나 부족'과 '쿨타임'을 색으로 구분하는 것이 중요하다 —
        /// 둘을 뭉치면 플레이어는 왜 안 나가는지 영영 알 수 없다.
        /// </summary>
        private void DrawSkillSlot(Rect r, string key, string label,
            float cooldown01, float remaining, bool ready, bool blockedByStamina, bool active = false)
        {
            Fill(r, TrackColor);

            Color tint = active ? new Color(0.35f, 0.55f, 1f, 0.95f)
                       : blockedByStamina ? NoStaminaTint
                       : ready ? ReadyTint
                       : CooldownTint;

            // 쿨타임 진행을 왼쪽부터 차오르게
            Fill(new Rect(r.x, r.y, r.width * Mathf.Clamp01(cooldown01), r.height),
                new Color(tint.r, tint.g, tint.b, ready || active ? 0.35f : 0.20f));

            string state =
                active ? "<color=#9FC6FF>사용 중</color>"
                : blockedByStamina ? "<color=#FFC078>스태미나 부족</color>"
                : remaining > 0.01f ? $"<color=#B0B0B8>{remaining:0.0}s</color>"
                : "<color=#7CFC8A>준비</color>";

            GUI.Label(new Rect(r.x, r.y + 4f, r.width, 18f),
                $"<b>[{key}]</b> {label}", _center);
            GUI.Label(new Rect(r.x, r.y + 24f, r.width, 16f), state, _center);
        }

        // ── 그리기 유틸 ──

        private void Fill(Rect r, Color c)
        {
            Color prev = GUI.color;
            GUI.color = c;
            GUI.DrawTexture(r, _pixel);
            GUI.color = prev;
        }

        private void DrawBar(Rect r, float normalized, Color fill)
        {
            Fill(r, TrackColor);
            float f = Mathf.Clamp01(normalized);
            if (f > 0f) Fill(new Rect(r.x, r.y, r.width * f, r.height), fill);
        }

        private GUIStyle RightAligned()
        {
            if (_smallRight == null)
                _smallRight = new GUIStyle(GUI.skin.label)
                { fontSize = 12, richText = true, alignment = TextAnchor.MiddleRight };
            return _smallRight;
        }
        private GUIStyle _smallRight;

        private static string PhaseLabel(CombatPhase phase)
        {
            switch (phase)
            {
                case CombatPhase.AttackWindup: return "<color=#FFD479>공격 준비</color>";
                case CombatPhase.AttackActive: return "<color=#FFFFFF>공격!</color>";
                case CombatPhase.AttackRecovery: return "<color=#9AE6A0><b>빈틈 — 반격 기회</b></color>";
                case CombatPhase.Dodge: return "<color=#5BE7E7>회피 (무적)</color>";
                case CombatPhase.Block: return "<color=#6699FF>가드</color>";
                case CombatPhase.Hitstun: return "<color=#FF7A7A>경직</color>";
                case CombatPhase.GuardBroken: return "<color=#FF6ADF><b>가드 브레이크!</b></color>";
                case CombatPhase.Dead: return "<color=#666666>쓰러짐</color>";
                default: return "<color=#9A9AA0>대기</color>";
            }
        }
    }
}
