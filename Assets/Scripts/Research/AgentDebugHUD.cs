using System.Collections.Generic;
using AIvsPlayer.AI;
using AIvsPlayer.Core;
using AIvsPlayer.GameState;
using AIvsPlayer.LLM;
using UnityEngine;

namespace AIvsPlayer.Research
{
    /// <summary>
    /// 에이전트의 '머릿속'을 화면에 띄우는 디버그 오버레이.
    ///
    /// [왜 필수인가]
    /// 생성형 에이전트를 만들 때 가장 흔한 실패는 "그럴듯해 보이지만 사실은
    /// LLM이 거의 개입하지 않고 있는" 상태다. 결정의 source(LLM/Fallback/Reflex)와
    /// 지연 시간을 항상 눈으로 확인해야 그 착시를 피할 수 있다.
    /// Phase 4 이후에는 이 HUD가 곧 디버깅의 중심이 된다.
    ///
    /// 실험 참가자에게 보여줄 화면에서는 반드시 꺼야 한다(설명 편향 방지).
    /// </summary>
    public class AgentDebugHUD : MonoBehaviour
    {
        [SerializeField] private AIAgentController agentController;
        [SerializeField] private PerceptionSystem perception;
        [SerializeField] private MatchManager match;
        [SerializeField] private bool visible = true;

        private AgentDecision _lastDecision;
        private ActionOutcome _lastOutcome;
        private GUIStyle _style;

        // 최근 결정 이력. 한 줄만 보면 흐름을 읽을 수 없다 —
        // "플레이어가 공격을 반복하자 AI가 전략을 바꿨는가"는 시퀀스로만 보인다.
        private readonly List<string> _history = new List<string>();
        [SerializeField] private int historySize = 8;
        [Tooltip("LLM이 실제로 정한 결정만 이력에 남긴다. " +
                 "bridge_hold나 Fallback을 섞으면 LLM의 판단으로 착각하기 쉽다.")]
        [SerializeField] private bool historyLlmOnly = false;

        [Header("Adaptation readout")]
        [Tooltip("이 비율을 넘는 구간을 '플레이어가 공격을 반복하는 중'으로 본다. " +
                 "분석 스크립트(analyze_adaptation.py)의 기본값과 같게 유지할 것.")]
        [SerializeField, Range(0f, 1f)] private float attackHeavyThreshold = 0.5f;

        // 전략 전환 통계. 눈으로 본 것을 숫자로 바꾸기 위한 최소한의 집계다.
        // "가끔 바뀌는 것처럼 보인다"와 "패턴에 반응해서 바뀐다"는 전혀 다른 주장이고,
        // 그 둘을 가르는 것은 조건부 전환율과 기저 전환율의 차이뿐이다.
        private string _dwellStrategy;
        private float _dwellStartedAt;
        private int _decisionsTotal, _switchesTotal;
        private int _decisionsAttackHeavy, _switchesAttackHeavy;
        // 집계에 쓴 결정 / 주 뇌의 결정이 아니라 버린 결정. 후자가 많으면 표본 자체가 얇다.
        private int _decisionsCounted, _decisionsSkipped;

        private void OnEnable()
        {
            // 라운드가 바뀌면 적응성 통계를 새로 잰다.
            //
            // [왜 반드시 필요한가]
            // 실험 중에 모델이나 출력 모드를 바꾸는 일은 반드시 생긴다. 그런데 통계가
            // 세션 내내 누적되면, 설정을 바꾼 뒤에 읽는 숫자에 바꾸기 전의 데이터가
            // 섞여 있다. 그러면 "고쳤는데 수치가 안 변하네"라는 잘못된 결론에 이른다.
            // 실제로 그럴 뻔했다.
            if (match != null) match.OnRoundStarted += ResetAdaptationStats;

            if (agentController == null) return;
            agentController.OnDecisionApplied += HandleDecision;
            agentController.OnOutcomeProduced += o => _lastOutcome = o;
        }

        private void OnDisable()
        {
            if (match != null) match.OnRoundStarted -= ResetAdaptationStats;
            if (agentController == null) return;
            agentController.OnDecisionApplied -= HandleDecision;
        }

        private void ResetAdaptationStats(int round)
        {
            _dwellStrategy = null;
            _dwellStartedAt = Time.time;
            _decisionsTotal = _switchesTotal = 0;
            _decisionsAttackHeavy = _switchesAttackHeavy = 0;
            _decisionsCounted = _decisionsSkipped = 0;
            _history.Clear();
        }

        private void HandleDecision(AgentDecision d)
        {
            _lastDecision = d;
            TrackStrategySwitch(d);

            if (historyLlmOnly && d.source != DecisionSource.LLM) return;

            string color =
                d.source == DecisionSource.LLM ? "#7CFC8A" :
                d.source == DecisionSource.Reflex ? "#FF6ADF" :
                d.source == DecisionSource.Rule ? "#79C0FF" : "#8A8A92";

            _history.Add($"<color={color}>{d.source,-8}</color> {d.strategy} " +
                         $"<color=#B0B0B8>/ {ActionCatalog.ToWireName(d.action)}</color>");
            if (_history.Count > historySize) _history.RemoveAt(0);
        }

        /// <summary>
        /// 적응성 통계는 '연구 대상인 뇌가 스스로 내린 결정'만으로 계산해야 한다.
        ///
        /// [처음에 틀렸던 부분 — 반드시 읽을 것]
        /// bridge_hold와 Reflex만 제외하고 Fallback을 포함했더니 전환율이 크게 부풀려졌다.
        /// 조건 B에서 Fallback은 RuleBasedBrain이 내린 결정이고, 그 뇌는 설계상
        /// LLM과 다른 전략 라벨을 고른다. LLM 실패가 잦으면
        ///     LLM전략 → 규칙전략 → LLM전략 → ...
        /// 이 되어 매 결정이 '전환'으로 집계된다. 그건 적응이 아니라 두 뇌를 번갈아 본 것이다.
        /// 게다가 그 잡음은 조건과 무관하게 섞이므로 신호를 정확히 지운다.
        ///
        /// 따라서 남기는 것은 LLM(조건 B의 주 뇌) 또는 Rule(조건 A의 주 뇌)뿐이다.
        /// </summary>
        private void TrackStrategySwitch(AgentDecision d)
        {
            if (d.source == DecisionSource.LLM || d.source == DecisionSource.Rule)
                _decisionsCounted++;
            else
            {
                _decisionsSkipped++;
                return;
            }
            if (d.strategy == "bridge_hold") return;

            bool attackHeavy = d.context != null && d.context.opponentAttackRatio >= attackHeavyThreshold;
            bool switched = _dwellStrategy != null && d.strategy != _dwellStrategy;

            // 첫 결정은 '전환'이 아니므로 분모에서도 뺀다.
            if (_dwellStrategy != null)
            {
                _decisionsTotal++;
                if (switched) _switchesTotal++;
                if (attackHeavy)
                {
                    _decisionsAttackHeavy++;
                    if (switched) _switchesAttackHeavy++;
                }
            }

            if (switched || _dwellStrategy == null)
            {
                _dwellStrategy = d.strategy;
                _dwellStartedAt = Time.time;
            }
        }

        private void Update()
        {
            // F1. 입력 백엔드(Legacy/New)와 무관하게 동작한다.
            if (InputCompat.ToggleDebugPressed) visible = !visible;
        }

        private void OnGUI()
        {
            if (!visible) return;

            if (_style == null)
                _style = new GUIStyle(GUI.skin.label) { fontSize = 13, richText = true };

            var s = perception != null ? perception.Current : null;
            GUILayout.BeginArea(new Rect(12, 12, 540, 640), GUI.skin.box);

            if (match != null)
                GUILayout.Label($"<b>Round {match.RoundIndex}</b>  [{match.ConditionLabel}]  " +
                                $"{match.RoundElapsed:0.0}s", _style);

            if (_lastDecision != null)
            {
                // 지연이 길수록 결정은 '낡은 세계'를 보고 내려진다. 프리페치 선행 시간이
                // 곧 결정의 나이이므로, 이 값이 상황 변화 속도(공격 선딜)보다 크면
                // 아무리 프롬프트를 고쳐도 반응이 맞을 수 없다. 그 경계를 눈에 보이게 둔다.
                float lat = agentController != null ? agentController.LatencyEmaMs : 0f;
                string latColor = lat > 1200f ? "#FF7A7A" : lat > 800f ? "#FFD479" : "#9A9AA0";
                GUILayout.Label($"<b>DECISION</b>  <color=#7fd1ff>{_lastDecision.source}</color>  " +
                                $"<color={latColor}>{_lastDecision.latencyMs:0}ms</color>" +
                                (agentController != null
                                    ? $"  lead {agentController.PrefetchLead:0.00}s" +
                                      (agentController.StaleDecisionCount > 0
                                          ? $"  <color=#FF7A7A>stale {agentController.StaleDecisionCount}</color>"
                                          : "")
                                    : ""), _style);
                GUILayout.Label($"strategy : {_lastDecision.strategy}", _style);
                GUILayout.Label($"action   : {ActionCatalog.ToWireName(_lastDecision.action)} " +
                                $"({_lastDecision.durationSec:0.00}s)", _style);
                GUILayout.Label($"reason   : {_lastDecision.reason}", _style);
                if (!string.IsNullOrEmpty(_lastDecision.observation))
                    GUILayout.Label($"observed : {_lastDecision.observation}", _style);
            }

            if (s != null)
            {
                GUILayout.Space(6);
                GUILayout.Label($"<b>STATE</b> dist {s.distance:0.00}m  closing {s.closingSpeed:+0.0;-0.0}m/s", _style);
                GUILayout.Label($"self hp {s.selfHp:0}/{s.selfHpMax:0}  stam {s.selfStamina01:0.00}  " +
                                $"act {s.selfAction}", _style);
                GUILayout.Label($"opp  hp {s.opponentHp:0}/{s.opponentHpMax:0}  stam {s.opponentStamina01:0.00}  " +
                                $"act {s.opponentAction}", _style);
                GUILayout.Label($"flags: incoming={s.incomingAttack} opening={s.openingAvailable} " +
                                $"inRange={s.inAttackRange} edge={s.distanceToArenaEdge:0.0}", _style);

                // 교착 시간과 그때 실제로 남아 있는 선택지 — 왜 그 행동을 골랐는지 판단하려면 필요하다.
                string stallColor = s.secondsSinceLastExchange > 10f ? "#FF7A7A"
                                  : s.secondsSinceLastExchange > 5f ? "#FFD479" : "#9A9AA0";
                GUILayout.Label($"stall <color={stallColor}>{s.secondsSinceLastExchange:0.0}s</color>  " +
                                $"available({s.availableActions.Count}): " +
                                $"{string.Join(",", s.availableActions.ConvertAll(ActionCatalog.ToWireName))}", _style);
                // 지금 모델에게 실제로 제시된 전략 목록.
                // 행동 목록만 보여주면 조건 게이팅이 작동하는지 눈으로 확인할 수 없다.
                // 빈틈이 없는데 punish_recovery가 보이면 게이팅이 꺼져 있는 것이다.
                if (s.availableStrategies.Count > 0)
                {
                    bool leak = !s.openingAvailable &&
                                s.availableStrategies.Contains("punish_recovery");
                    string col = leak ? "#FF7A7A" : "#9A9AA0";
                    GUILayout.Label($"<color={col}>strat({s.availableStrategies.Count}): " +
                                    $"{string.Join(",", s.availableStrategies.ToArray())}</color>" +
                                    (leak ? "  ← 게이팅 꺼짐" : ""), _style);
                }

                GUILayout.Label($"opp recent: {string.Join(" > ", s.recentOpponentActions)}", _style);

                // ── 적응성 실시간 판독 ──
                // 이 세 숫자가 이 연구의 핵심 주장을 지탱한다.
                // attack% : 플레이어가 최근 관측창에서 공격에 쓴 비율 (독립변수)
                // dwell   : 지금 전략을 유지한 시간 (전략이 전략답게 유지되는가)
                // switch  : 전체 전환율 vs 공격 반복 구간의 전환율 (종속변수)
                // 두 전환율이 같으면, 전략이 바뀐 건 플레이어 때문이 아니라 그냥 자주 바뀌는 것이다.
                if (_decisionsTotal > 0)
                {
                    float baseRate = _switchesTotal / (float)_decisionsTotal;
                    float condRate = _decisionsAttackHeavy > 0
                        ? _switchesAttackHeavy / (float)_decisionsAttackHeavy : 0f;
                    float attackPct = _lastDecision != null && _lastDecision.context != null
                        ? _lastDecision.context.opponentAttackRatio : 0f;

                    string condColor = _decisionsAttackHeavy < 10 ? "#8A8A92"
                                     : condRate > baseRate * 1.5f ? "#7CFC8A" : "#FFD479";

                    GUILayout.Label(
                        $"<b>ADAPT</b> attack% <color=#FFD479>{attackPct:0.00}</color>  " +
                        $"dwell {Time.time - _dwellStartedAt:0.0}s  " +
                        $"switch base {baseRate:0.00} (n={_decisionsTotal}) → " +
                        $"<color={condColor}>attack-heavy {condRate:0.00} (n={_decisionsAttackHeavy})</color>",
                        _style);

                    // 표본 건전성. 버린 결정이 많으면 위 숫자는 얇은 표본 위에 서 있는 것이다.
                    int seen = _decisionsCounted + _decisionsSkipped;
                    if (seen > 0)
                    {
                        float skipShare = _decisionsSkipped / (float)seen;
                        string skipColor = skipShare > 0.3f ? "#FF7A7A"
                                         : skipShare > 0.1f ? "#FFD479" : "#9A9AA0";
                        GUILayout.Label(
                            $"      집계 {_decisionsCounted} / 제외 " +
                            $"<color={skipColor}>{_decisionsSkipped} ({skipShare:0.0%})</color>" +
                            "  ← 제외는 Fallback·bridge (주 뇌의 판단이 아님)", _style);
                    }
                }
                if (s.memoryHighlights.Count > 0)
                    GUILayout.Label($"memory: {string.Join(" | ", s.memoryHighlights)}", _style);
            }

            if (_lastOutcome != null)
            {
                GUILayout.Space(6);
                GUILayout.Label($"<b>LAST OUTCOME</b> {_lastOutcome.ToFeedbackLine()}", _style);
            }

            // 최근 결정 이력 (오래된 것 → 최신)
            if (_history.Count > 0)
            {
                GUILayout.Space(6);
                GUILayout.Label("<b>RECENT DECISIONS</b>", _style);
                for (int i = 0; i < _history.Count; i++)
                    GUILayout.Label("  " + _history[i], _style);
            }

            // LLM 조건에서만 표시. 성공률·지연·서킷 상태를 항상 눈에 두어야
            // "사실은 Fallback으로 싸우고 있었다"는 착시를 피할 수 있다.
            if (agentController != null)
            {
                GUILayout.Space(6);

                // ★ Phase 4 완료 기준. 70% 미만이면 관측된 행동의 상당 부분이
                //   Brain이 아니라 bridge(Fallback)의 결과다.
                float ratio = agentController.LlmControlRatio * 100f;
                string color = ratio >= 70f ? "#7CFC8A" : ratio >= 50f ? "#FFD479" : "#FF7A7A";
                GUILayout.Label(
                    $"<b>CONTROL</b> <color={color}>{ratio:0}%</color> by brain  " +
                    $"(latency ema {agentController.LatencyEmaMs:0}ms, " +
                    $"prefetch lead {agentController.PrefetchLead:0.00}s)", _style);

                var llm = agentController.Brain as LLMBrain;
                if (llm != null)
                    GUILayout.Label($"<b>LLM</b> {llm.StatusLine()}", _style);
            }

            GUILayout.EndArea();
        }
    }
}
