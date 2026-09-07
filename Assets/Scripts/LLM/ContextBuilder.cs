using System.Collections.Generic;
using System.Text;
using AIvsPlayer.Core;

namespace AIvsPlayer.LLM
{
    /// <summary>
    /// 스냅샷 + 메모리 + 전략 읽기 → 실제로 전송할 프롬프트.
    ///
    /// [아키텍처상 역할]
    /// "무엇을 보여줄 것인가"를 결정하는 유일한 지점. 그래서 이 클래스가
    /// 실험의 조작 레버이기도 하다.
    ///   includeStrategicContext = false, includeMemory = false  →  조건 B⁻
    ///   둘 다 true                                              →  조건 B
    /// 조건 간에 달라지는 것이 딱 이 두 불리언뿐이므로, 관측된 차이를
    /// '맥락 이해와 기억' 탓으로 돌릴 수 있는 근거가 된다.
    ///
    /// MonoBehaviour가 아닌 이유: 씬에 붙일 필요가 없고, 에디터 테스트 창이나
    /// 단위 테스트에서 그냥 new 해서 쓸 수 있어야 하기 때문이다.
    /// </summary>
    public class ContextBuilder
    {
        /// <summary>L2(ReflectionService)가 갱신하는 상대 모델. Phase 6 전까지는 null.</summary>
        public string PlayerModel;
        /// <summary>L2가 제시한 이번 국면의 우선순위 한 문장.</summary>
        public string PlanHint;

        /// <summary>조건 B⁻ 만들기: 전략 읽기를 프롬프트에서 제거.</summary>
        public bool includeStrategicContext = true;
        /// <summary>조건 B⁻ 만들기: 최근 행동·기억 요약을 제거(현재 프레임만).</summary>
        public bool includeMemory = true;

        /// <summary>
        /// 조건 B⁺: 최근 행동열을 원시 배열이 아니라 한 줄 요약으로 보낸다.
        /// includeMemory가 false면 이 값은 무의미하다(애초에 아무것도 안 보낸다).
        /// </summary>
        public bool summarizeMemory = false;

        /// <summary>
        /// 조건 B⁺ᵒ: 요약에서 후딜·경직을 attacking이 아니라 openings로 따로 센다.
        /// summarizeMemory가 켜져 있을 때만 의미가 있다.
        /// </summary>
        public bool separateOpenings = false;
        /// <summary>직전 행동의 결과를 프롬프트에 포함(Feedback 루프).</summary>
        public bool includeLastOutcome = true;

        /// <summary>
        /// 출력 토큰을 줄여 지연을 낮춘다. 실시간 전투의 기본값.
        /// 이 루프의 지연은 출력 토큰 수가 지배하므로, 여기가 가장 효과가 큰 레버다.
        /// </summary>
        public bool compactOutput = true;

        /// <summary>
        /// strategy와 action 두 필드만 생성시킨다 (약 12토큰). compactOutput보다 우선한다.
        /// 지연이 전투 리듬보다 길어졌을 때 코드 쪽에서 쓸 수 있는 가장 큰 레버다.
        /// </summary>
        public bool minimalOutput = false;

        /// <summary>
        /// 축약 System 프롬프트를 쓴다. 소형 모델에서는 지시문이 짧을수록 잘 따른다.
        /// 구조(available_actions/strategies)가 이미 집행하는 규칙을 산문으로 반복하지 않는다.
        /// </summary>
        public bool leanSystemPrompt = false;

        public int LastPromptChars { get; private set; }
        public int LastPromptTokensEstimate { get; private set; }

        private readonly StringBuilder _sb = new StringBuilder(1024);
        private readonly List<AgentActionType> _catalogScratch = new List<AgentActionType>();

        /// <summary>
        /// System 프롬프트. available_actions가 매 호출 달라지므로 카탈로그도 달라지는데,
        /// 그러면 프리픽스 캐시가 깨진다. 그래서 카탈로그는 '전체 행동'으로 고정하고,
        /// 실제 제약은 User 프롬프트의 available_actions와 스키마로 건다.
        /// </summary>
        public string BuildSystemPrompt()
        {
            _catalogScratch.Clear();
            for (int i = 0; i <= (int)AgentActionType.Search; i++)
                _catalogScratch.Add((AgentActionType)i);

            return PromptTemplates.LoadTacticalSystem(leanSystemPrompt)
                .Replace(PromptTemplates.ActionCatalogToken,
                         ActionCatalog.ToPromptCatalog(_catalogScratch))
                .Replace(PromptTemplates.StrategyTableToken, StrategyCatalog.ToPromptTable())
                .Replace(PromptTemplates.OutputSpecToken,
                         minimalOutput ? PromptTemplates.OutputSpecMinimal
                       : compactOutput ? PromptTemplates.OutputSpecCompact
                                       : PromptTemplates.OutputSpecVerbose);
        }

        public string BuildUserPrompt(GameStateSnapshot s)
        {
            _sb.Length = 0;

            if (includeStrategicContext &&
                (!string.IsNullOrEmpty(PlayerModel) || !string.IsNullOrEmpty(PlanHint)))
            {
                _sb.Append("## STRATEGIC READ\n");
                if (!string.IsNullOrEmpty(PlayerModel))
                    _sb.Append("player_model: ").Append(PlayerModel).Append('\n');
                if (!string.IsNullOrEmpty(PlanHint))
                    _sb.Append("plan_hint: ").Append(PlanHint).Append('\n');
                _sb.Append('\n');
            }

            if (includeLastOutcome && !string.IsNullOrEmpty(s.lastOutcome))
            {
                _sb.Append("## LAST ACTION RESULT\n").Append(s.lastOutcome).Append("\n\n");
            }

            _sb.Append("## CURRENT STATE\n");
            _sb.Append(GameStateSerializer.ToPromptJson(s, includeMemory, summarizeMemory, separateOpenings));
            _sb.Append("\n\nPick a key of available_strategies, then one action from that key's list.");

            string result = _sb.ToString();
            LastPromptChars = result.Length;
            LastPromptTokensEstimate = GameStateSerializer.EstimateTokens(result);
            return result;
        }

        /// <summary>
        /// 그 순간 실행 가능한 행동만 담은 response_format(json_schema).
        /// 프롬프트·검증기와 더불어 환각을 막는 세 번째 방벽이다.
        /// StructuredOutputMode.JsonSchema 일 때만 쓰인다.
        /// </summary>
        public string BuildSchema(GameStateSnapshot s)
        {
            List<AgentActionType> availableActions = s.availableActions;
            List<string> availableStrategies =
                s.availableStrategies.Count > 0 ? s.availableStrategies : null;

            _sb.Length = 0;
            _sb.Append("{\"type\":\"json_schema\",\"json_schema\":{");
            _sb.Append("\"name\":\"tactical_decision\",\"strict\":true,\"schema\":{");
            _sb.Append("\"type\":\"object\",\"additionalProperties\":false,");
            _sb.Append(minimalOutput
                ? "\"required\":[\"strategy\",\"action\"],"
                : compactOutput
                ? "\"required\":[\"strategy\",\"action\",\"duration_sec\",\"reason\"],"
                : "\"required\":[\"observation\",\"strategy\",\"action\",\"duration_sec\",\"target_distance\",\"reason\"],");
            _sb.Append("\"properties\":{");
            if (!compactOutput && !minimalOutput) _sb.Append("\"observation\":{\"type\":\"string\"},");

            // 전략도 행동과 같은 방식으로 좁힌다. 스키마 단계에서 막으면
            // 수행 불가능한 전략은 생성 자체가 되지 않는다.
            _sb.Append("\"strategy\":{\"type\":\"string\",\"enum\":[");
            if (availableStrategies != null)
            {
                for (int i = 0; i < availableStrategies.Count; i++)
                {
                    if (i > 0) _sb.Append(',');
                    _sb.Append('"').Append(availableStrategies[i]).Append('"');
                }
            }
            else
            {
                for (int i = 0; i < StrategyCatalog.All.Length; i++)
                {
                    if (i > 0) _sb.Append(',');
                    _sb.Append('"').Append(StrategyCatalog.All[i]).Append('"');
                }
            }
            _sb.Append("]},");

            _sb.Append("\"action\":{\"type\":\"string\",\"enum\":[");
            for (int i = 0; i < availableActions.Count; i++)
            {
                if (i > 0) _sb.Append(',');
                _sb.Append('"').Append(ActionCatalog.ToWireName(availableActions[i])).Append('"');
            }
            _sb.Append("]},");

            if (!minimalOutput)
            {
                _sb.Append("\"duration_sec\":{\"type\":\"number\"},");
                if (!compactOutput) _sb.Append("\"target_distance\":{\"type\":\"number\"},");
                _sb.Append("\"reason\":{\"type\":\"string\"}");
            }
            else _sb.Length -= 1;   // 마지막 쉼표 제거 (action 뒤)
            _sb.Append("}}}}");
            return _sb.ToString();
        }
    }

    /// <summary>
    /// 전략 라벨의 폐집합.
    ///
    /// [왜 자유 문자열이면 안 되는가]
    /// 전략 라벨이 매번 달라지면 "전략 전환 빈도", "전략 다양성" 같은 지표를 집계할 수 없다.
    /// 평가 지표를 먼저 정하고 거기에 맞춰 출력 스키마를 닫은 것이다.
    /// 라벨을 추가하려면 반드시 분석 스크립트도 함께 갱신할 것.
    /// </summary>
    public static class StrategyCatalog
    {
        /// <summary>
        /// 전략 → 그 전략과 논리적으로 맞는 행동들.
        ///
        /// [왜 이 매핑이 필요한가 — 실제로 겪은 실패]
        /// 모델이 strategy=aggressive_chase 를 고르고도 action=MAINTAIN_DISTANCE 를
        /// 반환하는 일이 관측됐다. 전략은 맞는데 행동이 따라오지 않는 것이다.
        /// 소형 모델에서 흔한 실패이며, 원인은 두 가지다.
        ///   1) 출력에서 action이 strategy보다 먼저 생성되면 전략이 행동을 조건화하지 못한다
        ///   2) 어떤 전략에 어떤 행동이 맞는지 알려준 적이 없다
        /// 이 표가 (2)를 해결하고, 프롬프트 텍스트도 여기서 생성해 코드와 어긋나지 않게 한다.
        /// </summary>
        /// <summary>
        /// 전략이 '의미상' 성립하기 위한 상황 조건.
        ///
        /// [왜 행동 가용성만으로는 부족한가 — 로그가 보여준 것]
        /// qwen2.5:3b의 결정 181건을 분석했더니
        ///   - punish_recovery 55회 중 84%가 opening_available=False일 때
        ///   - opening_available=True인 39회 중 77%가 방어 전략
        /// 였다. ATTACK이 가능하기만 하면 punish_recovery가 목록에 남았으므로,
        /// 모델은 '응징할 빈틈'이 없는데도 그 라벨을 계속 골랐다.
        ///
        /// 라벨의 뜻을 프롬프트로 설명하는 대신, 뜻이 성립하지 않는 상황에서는
        /// 라벨 자체를 목록에서 뺀다. 이 프로젝트에서 네 번째로 같은 원리를 적용하는 것이다.
        /// </summary>
        [System.Flags]
        public enum Cond
        {
            None = 0,
            NeedsOpening = 1,      // 응징할 빈틈이 실제로 있어야 한다
            NeedsThreat = 2,       // 피할 공격이 실제로 와야 한다
            NeedsLowStamina = 4,   // 회복은 회복할 것이 있을 때만
            NeedsOutOfRange = 8    // 접근은 떨어져 있을 때만
        }

        public sealed class StrategyDef
        {
            public readonly string Name;
            /// <summary>이 전략을 수행하는 행동들. 정합성 판정과 가용성 판정의 단일 근거다.</summary>
            public readonly AgentActionType[] Actions;
            /// <summary>프롬프트에 넣을 설명. 위 배열과 반드시 같은 내용을 말해야 한다.</summary>
            public readonly string Description;
            /// <summary>이 전략이 의미를 갖기 위한 상황 조건.</summary>
            public readonly Cond Requires;

            public StrategyDef(string name, AgentActionType[] actions, string description,
                Cond requires = Cond.None)
            {
                Name = name; Actions = actions; Description = description; Requires = requires;
            }

            public bool Allows(AgentActionType a)
            {
                for (int i = 0; i < Actions.Length; i++)
                    if (Actions[i] == a) return true;
                return false;
            }

            /// <summary>상황 조건을 만족하는가. 스냅샷이 없으면 판정하지 않는다(모두 통과).</summary>
            public bool FitsSituation(GameStateSnapshot s)
            {
                if (s == null || Requires == Cond.None) return true;
                if ((Requires & Cond.NeedsOpening) != 0 && !s.openingAvailable) return false;
                if ((Requires & Cond.NeedsThreat) != 0 && !s.incomingAttack) return false;
                if ((Requires & Cond.NeedsLowStamina) != 0 && s.selfStamina01 > 0.5f) return false;
                if ((Requires & Cond.NeedsOutOfRange) != 0 && s.inAttackRange) return false;
                return true;
            }
        }

        private static readonly StrategyDef[] Defs =
        {
            new StrategyDef("punish_recovery",
                new[] { AgentActionType.Attack, AgentActionType.Chase },
                "ATTACK the recovering opponent", Cond.NeedsOpening),

            new StrategyDef("bait_and_counter",
                new[] { AgentActionType.Block, AgentActionType.StrafeLeft,
                        AgentActionType.StrafeRight, AgentActionType.MaintainDistance },
                "BLOCK, STRAFE_LEFT, STRAFE_RIGHT, MAINTAIN_DISTANCE"),

            new StrategyDef("evade_and_counter",
                new[] { AgentActionType.DodgeLeft, AgentActionType.DodgeRight,
                        AgentActionType.DodgeBack, AgentActionType.Attack },
                "DODGE_LEFT, DODGE_RIGHT, DODGE_BACK, then ATTACK", Cond.NeedsThreat),

            new StrategyDef("pressure",
                new[] { AgentActionType.Attack, AgentActionType.Chase },
                "ATTACK, or CHASE if out of range"),

            new StrategyDef("aggressive_chase",
                new[] { AgentActionType.Chase, AgentActionType.Attack },
                "CHASE to close the gap", Cond.NeedsOutOfRange),

            new StrategyDef("defensive_spacing",
                new[] { AgentActionType.Retreat, AgentActionType.MaintainDistance,
                        AgentActionType.StrafeLeft, AgentActionType.StrafeRight },
                "RETREAT, MAINTAIN_DISTANCE, STRAFE_LEFT, STRAFE_RIGHT"),

            new StrategyDef("recover_stamina",
                new[] { AgentActionType.Retreat, AgentActionType.MaintainDistance,
                        AgentActionType.Idle },
                "RETREAT, MAINTAIN_DISTANCE, IDLE", Cond.NeedsLowStamina),

            new StrategyDef("reposition",
                new[] { AgentActionType.StrafeLeft, AgentActionType.StrafeRight },
                "STRAFE_LEFT, STRAFE_RIGHT"),

            new StrategyDef("finish_pressure",
                new[] { AgentActionType.Chase, AgentActionType.Attack },
                "CHASE, ATTACK - close out a low-hp opponent"),

            // 상대를 놓쳤을 때. 이게 없으면 SEARCH를 수행하는 전략이 하나도 없어서
            // 시야를 잃은 순간 '정합한 전략'이 존재하지 않게 된다.
            new StrategyDef("reacquire",
                new[] { AgentActionType.Search, AgentActionType.Idle },
                "SEARCH, IDLE")
        };

        public static readonly string[] All = BuildAllNames();

        private static string[] BuildAllNames()
        {
            var names = new string[Defs.Length];
            for (int i = 0; i < Defs.Length; i++) names[i] = Defs[i].Name;
            return names;
        }

        public static bool IsKnown(string strategy)
        {
            if (string.IsNullOrEmpty(strategy)) return false;
            for (int i = 0; i < Defs.Length; i++)
                if (Defs[i].Name == strategy) return true;
            return false;
        }

        /// <summary>프롬프트에 넣을 매핑 표. 코드와 프롬프트가 한 소스에서 나온다.</summary>
        public static string ToPromptTable()
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < Defs.Length; i++)
                sb.Append("- ").Append(Defs[i].Name).Append(" -> ")
                  .Append(Defs[i].Description).Append('\n');
            return sb.ToString();
        }

        /// <summary>
        /// 지금 수행 가능한 전략만 남긴다. 행동을 좁힌 것과 똑같은 원리를 한 계층 위에 적용한 것이다.
        ///
        /// 판정 기준은 "이 전략의 행동 중 하나라도 지금 실행 가능한가"이다.
        /// 하나도 없으면 그 전략은 고르는 순간 반드시 실행 불가 행동으로 이어지므로,
        /// 목록에 남겨 두는 것은 모델에게 함정을 놓는 것과 같다.
        /// </summary>
        public static void BuildAvailable(List<AgentActionType> availableActions, List<string> into)
        {
            BuildAvailable(availableActions, null, into);
        }

        /// <summary>
        /// 두 관문을 모두 통과한 전략만 남는다.
        ///   1) 수행 가능성 — 그 전략의 행동 중 하나라도 지금 실행 가능한가
        ///   2) 의미 성립  — 그 전략이 뜻하는 상황이 지금 실제로 성립하는가
        /// obs가 null이면 2번은 검사하지 않는다(구버전 호출·단위 테스트 호환).
        /// </summary>
        public static void BuildAvailable(List<AgentActionType> availableActions,
            GameStateSnapshot obs, List<string> into)
        {
            into.Clear();
            for (int i = 0; i < Defs.Length; i++)
            {
                if (!Defs[i].FitsSituation(obs)) continue;
                for (int j = 0; j < availableActions.Count; j++)
                {
                    if (!Defs[i].Allows(availableActions[j])) continue;
                    into.Add(Defs[i].Name);
                    break;
                }
            }
            // 안전장치: 어떤 이유로도 빈 목록을 내보내지 않는다.
            if (into.Count == 0) into.Add("reposition");
        }

        /// <summary>
        /// 전략 → '지금 가능한' 그 전략의 행동들 을 JSON 객체로 쓴다.
        ///
        /// [왜 이름 목록만으로는 부족한가 — 실제로 겪은 실패]
        /// 전략을 "행동 중 하나라도 가능하면 남긴다"로 좁혔더니 다음이 남았다.
        ///   evade_and_counter -> DODGE_LEFT, DODGE_RIGHT, DODGE_BACK, then ATTACK
        /// 회피는 가능하지만 ATTACK이 쿨다운이던 상황에서도 이 전략은 살아남았고,
        /// 모델은 프롬프트의 고정 표를 보고 그중 ATTACK을 골라 또 검증에 실패했다.
        ///
        /// 즉 전략을 좁히는 것만으로는 부족하다. 그 전략 '안에서' 고를 수 있는 행동까지
        /// 같이 좁혀야, 잘못된 조합이 입력에 아예 표현되지 않는다.
        /// System 프롬프트의 표는 프리픽스 캐시를 위해 고정이어야 하므로,
        /// 상황에 따라 달라지는 이 표는 User 프롬프트에 넣는다.
        /// </summary>
        public static void AppendAvailableMap(System.Text.StringBuilder sb,
            List<AgentActionType> availableActions)
        {
            AppendAvailableMap(sb, availableActions, null);
        }

        public static void AppendAvailableMap(System.Text.StringBuilder sb,
            List<AgentActionType> availableActions, GameStateSnapshot obs)
        {
            sb.Append('{');
            bool firstStrategy = true;
            for (int i = 0; i < Defs.Length; i++)
            {
                // 맵과 이름 목록은 반드시 같은 관문을 통과해야 한다.
                // 어긋나면 모델이 목록에 없는 키를 맵에서 보게 된다.
                if (!Defs[i].FitsSituation(obs)) continue;
                bool firstAction = true;
                for (int j = 0; j < Defs[i].Actions.Length; j++)
                {
                    AgentActionType a = Defs[i].Actions[j];
                    if (!availableActions.Contains(a)) continue;

                    if (firstAction)
                    {
                        if (!firstStrategy) sb.Append(',');
                        sb.Append('"').Append(Defs[i].Name).Append("\":[");
                        firstStrategy = false;
                        firstAction = false;
                    }
                    else sb.Append(',');

                    sb.Append('"').Append(ActionCatalog.ToWireName(a)).Append('"');
                }
                if (!firstAction) sb.Append(']');
            }
            sb.Append('}');
        }

        /// <summary>
        /// 전략과 행동이 논리적으로 맞는지. 자동 교정에는 쓰지 않고 '측정'에만 쓴다.
        /// 여기서 행동을 몰래 바꾸면 LLM의 판단이 아닌 것을 LLM의 판단으로 기록하게 된다.
        /// 불일치율 자체가 보고할 만한 관측치다.
        /// </summary>
        public static bool IsCoherent(string strategy, AgentActionType action)
        {
            if (string.IsNullOrEmpty(strategy)) return true;
            for (int i = 0; i < Defs.Length; i++)
            {
                if (Defs[i].Name != strategy) continue;
                return Defs[i].Allows(action);
            }
            return true;   // 모르는 라벨은 판정하지 않는다
        }
    }
}
