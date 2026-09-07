using System.Collections.Generic;
using System.Text;
using AIvsPlayer.Core;

namespace AIvsPlayer.LLM
{
    /// <summary>
    /// GameStateSnapshot → 프롬프트용 JSON (Phase 3 산출물).
    ///
    /// [아키텍처상 역할 — 원칙 2의 집행자]
    /// LLM이 세계에 대해 알 수 있는 유일한 통로. 여기서 내보내지 않은 사실은
    /// 모델 입장에서 존재하지 않는다.
    ///
    /// [설계 원칙: 넣는 게 아니라 버리는 계층]
    /// 필드를 추가할 때마다 토큰이 늘고 지연이 늘고 판단이 흐려진다.
    /// 새 필드를 넣기 전에 항상 물어야 한다 — "이게 없으면 다른 행동을 고를 상황이 있는가?"
    /// 없다면 넣지 않는다. 예산은 400 토큰이다.
    ///
    /// 내부 이름(self/opponent)을 여기서 ai_/player_로 바꾼다.
    /// 코드는 AI끼리 대전도 지원해야 하지만, 프롬프트는 사람이 읽기 쉬운 편이 낫기 때문이다.
    /// </summary>
    public static class GameStateSerializer
    {
        private static readonly StringBuilder Buffer = new StringBuilder(1024);

        public static string ToPromptJson(GameStateSnapshot s, bool includeMemory = true)
        {
            return ToPromptJson(s, includeMemory, false);
        }

        /// <summary>
        /// summarizeMemory=true면 최근 행동열을 원시 배열 대신 한 줄 요약으로 보낸다(조건 B⁺).
        /// 사실 내용은 같고 토큰은 절반 이하이며, 'Attack' 토큰의 반복이 사라진다 —
        /// 그 반복이 방어 편향의 원인이라는 가설을 검정하기 위한 조작이다.
        /// </summary>
        public static string ToPromptJson(GameStateSnapshot s, bool includeMemory, bool summarizeMemory)
        {
            return ToPromptJson(s, includeMemory, summarizeMemory, false);
        }

        public static string ToPromptJson(GameStateSnapshot s, bool includeMemory,
            bool summarizeMemory, bool separateOpenings)
        {
            Buffer.Length = 0;
            var sb = Buffer;

            sb.Append('{');

            // ── 자원 ──
            Field(sb, "ai_hp", s.selfHp);
            Field(sb, "ai_hp_max", s.selfHpMax);
            Field(sb, "ai_stamina", s.selfStamina01);
            Field(sb, "player_hp", s.opponentHp);
            Field(sb, "player_hp_max", s.opponentHpMax);
            Field(sb, "player_stamina", s.opponentStamina01);

            // ── 공간 ──
            Field(sb, "distance", s.distance);
            Field(sb, "closing_speed", s.closingSpeed);
            Field(sb, "distance_to_arena_edge", s.distanceToArenaEdge);
            Field(sb, "seconds_since_last_hit", s.secondsSinceLastExchange);
            Field(sb, "player_passive_seconds", s.opponentPassiveSeconds);

            // ── 행동 ──
            Field(sb, "player_action", s.opponentAction.ToString());
            Field(sb, "ai_previous_action", ActionCatalog.ToWireName(s.selfPreviousAction));
            if (!string.IsNullOrEmpty(s.selfPreviousStrategy))
                Field(sb, "ai_previous_strategy", s.selfPreviousStrategy);

            // ── 전술 플래그 (Perception이 이미 해석해 준 것) ──
            Field(sb, "incoming_attack", s.incomingAttack);
            Field(sb, "opening_available", s.openingAvailable);
            Field(sb, "in_attack_range", s.inAttackRange);
            Field(sb, "ai_low_hp", s.selfLowHp);
            Field(sb, "player_low_hp", s.opponentLowHp);
            Field(sb, "hp_advantage", s.hpAdvantage);

            // ── 단기 기억 ──
            if (includeMemory)
            {
                if (summarizeMemory)
                {
                    string summary = MemorySummary.Summarize(s.recentOpponentActions, separateOpenings);
                    if (summary != null) Field(sb, "player_pattern", summary);
                }
                else
                {
                    StringArray(sb, "recent_player_actions", s.recentOpponentActions);
                }
                if (s.memoryHighlights.Count > 0)
                    StringArray(sb, "memory_highlights", s.memoryHighlights);
            }

            // ── 제약 (마지막에 두어 모델이 가장 최근에 읽게 한다) ──
            // 전략을 행동보다 먼저 둔다. 출력 순서도 strategy → action 이므로
            // 읽는 순서와 생성하는 순서를 맞춰 준다.
            //
            // 이름 목록이 아니라 '전략 → 지금 가능한 그 전략의 행동들' 맵을 보낸다.
            // 그래야 "전략은 가능한데 그 안에서 고른 행동은 불가능한" 조합이
            // 입력에 표현조차 되지 않는다.
            sb.Append("\"available_strategies\":");
            StrategyCatalog.AppendAvailableMap(sb, s.availableActions, s);
            sb.Append(',');

            sb.Append("\"available_actions\":[");
            for (int i = 0; i < s.availableActions.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(ActionCatalog.ToWireName(s.availableActions[i])).Append('"');
            }
            sb.Append("]}");

            return sb.ToString();
        }

        /// <summary>
        /// 대략적인 토큰 수. 정확할 필요는 없고 "예산을 넘었는지" 감시용이다.
        /// 영문 JSON은 보통 문자 3~4개당 1토큰.
        /// </summary>
        public static int EstimateTokens(string text)
        {
            return string.IsNullOrEmpty(text) ? 0 : text.Length / 3;
        }

        private static void Field(StringBuilder sb, string key, float value)
        {
            sb.Append('"').Append(key).Append("\":").Append(MiniJson.Num(value)).Append(',');
        }

        private static void Field(StringBuilder sb, string key, bool value)
        {
            sb.Append('"').Append(key).Append("\":").Append(value ? "true" : "false").Append(',');
        }

        private static void Field(StringBuilder sb, string key, string value)
        {
            sb.Append('"').Append(key).Append("\":\"").Append(MiniJson.Escape(value)).Append("\",");
        }

        private static void StringArray(StringBuilder sb, string key, List<string> values)
        {
            sb.Append('"').Append(key).Append("\":[");
            for (int i = 0; i < values.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(MiniJson.Escape(values[i])).Append('"');
            }
            sb.Append("],");
        }
    }
}
