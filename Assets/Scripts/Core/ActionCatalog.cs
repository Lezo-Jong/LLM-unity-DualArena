using System;
using System.Collections.Generic;

namespace AIvsPlayer.Core
{
    /// <summary>
    /// 행동의 '의미'를 한 곳에 모은 카탈로그.
    ///
    /// [아키텍처상 역할]
    /// LLM 프롬프트에 넣을 행동 설명, 실행 특성(1회성/지속형), 기본 지속시간을
    /// enum과 함께 관리한다. 이 파일이 있어야 프롬프트와 실행 코드가 어긋나지 않는다.
    /// (프롬프트에 "Parry"라고 써놓고 Executor에는 구현이 없는 사고를 구조적으로 방지)
    /// </summary>
    public static class ActionCatalog
    {
        public readonly struct Spec
        {
            public readonly AgentActionType Action;
            /// <summary>true면 1회 발동 후 즉시 종료(공격/회피). false면 TTL 동안 유지.</summary>
            public readonly bool OneShot;
            public readonly float DefaultDuration;
            /// <summary>LLM에게 제공할 영어 설명. 짧고 모호하지 않게 유지한다.</summary>
            public readonly string Description;

            public Spec(AgentActionType action, bool oneShot, float duration, string description)
            {
                Action = action; OneShot = oneShot;
                DefaultDuration = duration; Description = description;
            }
        }

        private static readonly Dictionary<AgentActionType, Spec> Specs = new Dictionary<AgentActionType, Spec>()
        {
            { AgentActionType.Idle,             new Spec(AgentActionType.Idle, false, 0.5f,
                "Stand still and observe. Use only to regain stamina at a safe distance.") },
            { AgentActionType.Chase,            new Spec(AgentActionType.Chase, false, 1.0f,
                "Close the gap toward the opponent until inside attack range.") },
            { AgentActionType.Retreat,          new Spec(AgentActionType.Retreat, false, 0.8f,
                "Back away from the opponent while still facing them.") },
            { AgentActionType.MaintainDistance, new Spec(AgentActionType.MaintainDistance, false, 1.2f,
                "Hold a target distance, stepping in or out as the opponent moves.") },
            { AgentActionType.StrafeLeft,       new Spec(AgentActionType.StrafeLeft, false, 0.8f,
                "Circle around the opponent to their right side, keeping current distance.") },
            { AgentActionType.StrafeRight,      new Spec(AgentActionType.StrafeRight, false, 0.8f,
                "Circle around the opponent to their left side, keeping current distance.") },
            { AgentActionType.DodgeLeft,        new Spec(AgentActionType.DodgeLeft, true, 0.4f,
                "Quick sidestep left with brief invulnerability. Costs stamina.") },
            { AgentActionType.DodgeRight,       new Spec(AgentActionType.DodgeRight, true, 0.4f,
                "Quick sidestep right with brief invulnerability. Costs stamina.") },
            { AgentActionType.DodgeBack,        new Spec(AgentActionType.DodgeBack, true, 0.4f,
                "Quick backstep with brief invulnerability. Costs stamina.") },
            { AgentActionType.Attack,           new Spec(AgentActionType.Attack, true, 0.9f,
                "Swing at the opponent. Has a windup and a long recovery that can be punished.") },
            { AgentActionType.Block,            new Spec(AgentActionType.Block, false, 0.9f,
                "Raise guard. Absorbs most frontal damage but drains stamina; breaks if stamina runs out.") },
            { AgentActionType.Search,           new Spec(AgentActionType.Search, false, 1.0f,
                "Rotate and move to reacquire the opponent when they are not visible.") }
        };

        public static Spec Get(AgentActionType action) => Specs[action];

        public static bool IsOneShot(AgentActionType action) => Specs[action].OneShot;

        public static float DefaultDuration(AgentActionType action) => Specs[action].DefaultDuration;

        /// <summary>LLM이 반환한 문자열을 안전하게 파싱. 실패 시 false → Fallback 처리.</summary>
        public static bool TryParse(string raw, out AgentActionType action)
        {
            action = AgentActionType.Idle;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string key = raw.Trim().Replace("_", string.Empty).Replace(" ", string.Empty);
            return Enum.TryParse(key, ignoreCase: true, out action) && Specs.ContainsKey(action);
        }

        /// <summary>프롬프트용 스키마 문자열. 예: "ATTACK - Swing at the opponent..."</summary>
        public static string ToPromptCatalog(IReadOnlyList<AgentActionType> allowed)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < allowed.Count; i++)
            {
                var spec = Specs[allowed[i]];
                sb.Append("- ").Append(ToWireName(allowed[i])).Append(": ")
                  .Append(spec.Description).Append('\n');
            }
            return sb.ToString();
        }

        /// <summary>enum → 프로토콜 문자열(ATTACK, DODGE_LEFT ...)</summary>
        public static string ToWireName(AgentActionType action)
        {
            string s = action.ToString();
            var sb = new System.Text.StringBuilder(s.Length + 4);
            for (int i = 0; i < s.Length; i++)
            {
                if (i > 0 && char.IsUpper(s[i])) sb.Append('_');
                sb.Append(char.ToUpperInvariant(s[i]));
            }
            return sb.ToString();
        }
    }
}
