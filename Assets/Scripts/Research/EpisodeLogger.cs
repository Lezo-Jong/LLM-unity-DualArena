using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using AIvsPlayer.AI;
using AIvsPlayer.Core;
using AIvsPlayer.GameState;
using UnityEngine;

namespace AIvsPlayer.Research
{
    /// <summary>
    /// 연구용 이벤트 로거 (JSON Lines).
    ///
    /// [제약 1번과의 관계 — 반드시 읽을 것]
    /// 이 로그는 '분석용'이지 '학습용'이 아니다. 어떤 코드도 이 파일을 다시 읽어
    /// 에이전트의 행동을 결정하지 않는다. 즉
    ///     Player Log → Dataset → Model Training → Behavior Prediction
    /// 경로는 이 프로젝트에 존재하지 않는다. 여기 쌓인 것은 사후 통계
    /// (행동 다양성, 적응성, 일관성, LLM 개입 비율)를 계산하기 위한 관찰 기록이다.
    ///
    /// 기록 단위는 '프레임'이 아니라 '결정'이다. 프레임 로그는 용량만 크고
    /// 해석 단위와 맞지 않는다.
    /// </summary>
    public class EpisodeLogger : MonoBehaviour
    {
        [SerializeField] private MatchManager match;
        [SerializeField] private AIAgentController agentController;
        [SerializeField] private string fileNamePrefix = "aivsplayer";
        [Tooltip("대본 상대를 쓰는 통제 실험일 때 연결한다. 비어 있으면 무시된다.")]
        [SerializeField] private ScriptedOpponent scripted;
        [SerializeField] private bool logToConsole = false;

        private StreamWriter _writer;
        private readonly StringBuilder _sb = new StringBuilder();
        private string _filePath;

        private void OnEnable()
        {
            OpenFile();
            if (agentController != null)
            {
                agentController.OnDecisionApplied += LogDecision;
                agentController.OnOutcomeProduced += LogOutcome;
            }
            if (match != null)
            {
                match.OnRoundStarted += LogRoundStart;
                match.OnRoundEnded += LogRoundEnd;
            }
        }

        private void OnDisable()
        {
            if (agentController != null)
            {
                agentController.OnDecisionApplied -= LogDecision;
                agentController.OnOutcomeProduced -= LogOutcome;
            }
            if (match != null)
            {
                match.OnRoundStarted -= LogRoundStart;
                match.OnRoundEnded -= LogRoundEnd;
            }
            CloseFile();
        }

        private void OpenFile()
        {
            string dir = Path.Combine(Application.persistentDataPath, "episodes");
            Directory.CreateDirectory(dir);
            string stamp = System.DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string condition = match != null ? match.ConditionLabel : "unknown";
            _filePath = Path.Combine(dir, $"{fileNamePrefix}_{condition}_{stamp}.jsonl");
            _writer = new StreamWriter(_filePath, append: true, Encoding.UTF8) { AutoFlush = true };
            Debug.Log($"[EpisodeLogger] → {_filePath}");
        }

        private void CloseFile()
        {
            _writer?.Flush();
            _writer?.Dispose();
            _writer = null;
        }

        private void LogRoundStart(int round)
        {
            Begin("round_start");
            Num("round", round);
            Str("condition", match != null ? match.ConditionLabel : "unknown");
            Str("brain", agentController?.Brain?.BrainId);

            // 모델과 출력 모드를 라운드마다 남긴다. 실험 중에 설정을 바꾸는 일은
            // 반드시 생기고, 그걸 기록하지 않으면 나중에 조건이 섞인 로그를 갈라낼 수 없다.
            var llm = agentController?.Brain as AIvsPlayer.LLM.LLMBrain;
            if (llm != null)
            {
                Str("model", llm.ModelName);
                Str("output_mode", llm.OutputMode);
            }
            End();
        }

        private void LogRoundEnd(int round, string winner)
        {
            Begin("round_end");
            Num("round", round);
            Str("winner", winner);
            End();
        }

        private void LogDecision(AgentDecision d)
        {
            Begin("decision");
            Num("tick", d.tick);
            Str("source", d.source.ToString());
            Str("strategy", d.strategy);
            Str("action", ActionCatalog.ToWireName(d.action));
            Num("duration", d.durationSec);
            Num("latency_ms", d.latencyMs);
            Num("confidence", d.confidence);
            Str("reason", d.reason);
            Str("observation", d.observation);
            // 제시된 전략 목록에 없던 라벨인가. 게이팅이 작동했는지, 그리고 모델이
            // 그 목록을 따르는지를 사후에 구분하려면 이 한 비트가 반드시 필요하다.
            Bool("strategy_offmenu", d.strategyOffMenu);

            // 결정이 무엇을 보고 내려졌는지. 이게 있어야 "플레이어가 공격을 반복하니
            // 전략이 바뀌었다"를 기저 전환율과 비교해 검증할 수 있다.
            var c = d.context;
            if (c != null)
            {
                Str("prev_strategy", c.previousStrategy);
                Str("opp_pattern", c.opponentPattern);
                Num("opp_attack_ratio", c.opponentAttackRatio);
                Num("distance", c.distance);
                Bool("in_range", c.inAttackRange);
                Bool("incoming", c.incomingAttack);
                Bool("opening", c.openingAvailable);
                Num("stamina", c.selfStamina01);
                Num("hp_advantage", c.hpAdvantage);
                Num("opp_passive_s", c.opponentPassiveSeconds);
                Num("since_hit_s", c.secondsSinceLastExchange);
                Num("available_n", c.availableCount);
                Num("strat_n", c.strategyCount);
            }

            // 통제 실험이라면 어떤 자극 블록 안에서 내려진 결정인지 함께 남긴다.
            // 블록은 AI 상태와 무관하게 미리 정해진 일정이므로 외생 변수이며,
            // 이것이 있어야 관찰 연관이 아니라 조작 효과를 말할 수 있다.
            if (scripted != null)
            {
                Str("block", scripted.CurrentBlock.ToString());
                Num("block_i", scripted.BlockIndex);
                Num("block_t", scripted.BlockElapsed);
                Bool("probe", scripted.IsProbe);
            }
            End();
        }

        private void LogOutcome(ActionOutcome o)
        {
            Begin("outcome");
            Num("tick", o.tick);
            Str("action", ActionCatalog.ToWireName(o.action));
            Str("strategy", o.strategy);
            Str("source", o.source.ToString());
            Num("damage_dealt", o.damageDealt);
            Num("damage_taken", o.damageTaken);
            Bool("evaded", o.evadedAttack);
            Bool("blocked", o.blockedAttack);
            Bool("whiffed", o.attackWhiffed);
            Bool("interrupted", o.interrupted);
            Num("dist_before", o.distanceBefore);
            Num("dist_after", o.distanceAfter);
            Num("duration", o.durationSec);
            End();
        }

        // ── 최소 JSON 라이터 (외부 의존성 없이, 할당 최소화) ──

        private readonly List<string> _fields = new List<string>();

        private void Begin(string type)
        {
            _fields.Clear();
            Str("type", type);
            Num("t", Time.time);
        }

        private void Str(string key, string value)
        {
            if (value == null) return;
            _fields.Add($"\"{key}\":\"{Escape(value)}\"");
        }

        private void Num(string key, float value) =>
            _fields.Add($"\"{key}\":{value.ToString("0.###", CultureInfo.InvariantCulture)}");

        private void Bool(string key, bool value) =>
            _fields.Add($"\"{key}\":{(value ? "true" : "false")}");

        private void End()
        {
            _sb.Clear();
            _sb.Append('{').Append(string.Join(",", _fields)).Append('}');
            string line = _sb.ToString();
            _writer?.WriteLine(line);
            if (logToConsole) Debug.Log(line);
        }

        private static string Escape(string s) =>
            s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ").Replace("\r", " ");
    }
}
