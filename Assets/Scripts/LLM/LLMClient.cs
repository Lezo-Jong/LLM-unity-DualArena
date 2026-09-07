using System;
using System.Collections;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace AIvsPlayer.LLM
{
    /// <summary>LLM 왕복 1회의 결과. 성공/실패 이유를 잃지 않고 상위로 올린다.</summary>
    public class LLMResponse
    {
        public bool ok;
        public string content;      // assistant 메시지 본문 (아직 검증 전)
        public string error;
        public long httpCode;
        public float latencyMs;
        public bool timedOut;
        public int attempts;
    }

    /// <summary>
    /// OpenAI 호환 Chat Completions 클라이언트.
    ///
    /// [아키텍처상 역할]
    /// 게임 로직이 단 한 줄도 없다. HTTP·타임아웃·재시도·취소·서킷브레이커만 담당한다.
    /// 이 경계가 지켜져야 나중에 백엔드를 바꿔도 Brain을 건드릴 일이 없다.
    ///
    /// [설계 결정 3가지]
    /// 1. async/await 대신 코루틴 — UniTask 등 외부 패키지 의존을 만들지 않기 위해서다.
    ///    IAgentBrain이 이미 콜백 기반이라 코루틴과 자연스럽게 맞물린다.
    /// 2. UnityWebRequest.timeout(초 단위) 대신 수동 타이머 — 전투 리듬이 0.8초 단위라
    ///    초 해상도 타임아웃은 너무 거칠다. ms 단위로 끊는다.
    /// 3. 서킷 브레이커 — 서버가 죽었을 때 매 결정마다 타임아웃을 기다리면
    ///    에이전트가 계속 bridge 행동만 하게 된다. 실패가 쌓이면 아예 호출을 멈추고
    ///    즉시 Fallback으로 넘겨 게임 리듬을 지킨다.
    /// </summary>
    public class LLMClient : MonoBehaviour
    {
        [SerializeField] private LLMSettings settings;

        private Coroutine _running;
        private int _generation;
        private float _circuitOpenUntil;

        // 콜드 스타트(모델 로딩)는 한 번뿐이고 5~20초가 걸린다.
        // 이걸 정상 상태 타임아웃(2.5초)으로 재면 첫 요청은 반드시 실패한다.
        // 그래서 "아직 한 번도 성공한 적 없는" 동안만 넉넉한 예산을 준다.
        private bool _hasSucceededOnce;

        public LLMSettings Settings { get { return settings; } }
        public bool IsBusy { get; private set; }
        public bool CircuitOpen { get { return Time.time < _circuitOpenUntil; } }
        public int ConsecutiveFailures { get; private set; }
        public float LastLatencyMs { get; private set; }
        public int TotalRequests { get; private set; }
        public int TotalFailures { get; private set; }

        /// <summary>
        /// 요청 1건. 이미 진행 중이면 아무것도 하지 않고 false를 반환한다(중복 요청 방지).
        /// </summary>
        /// <param name="schemaJson">JsonSchema 모드에서만 사용. null이면 무시된다.</param>
        public bool Send(string systemPrompt, string userPrompt, string schemaJson,
            Action<LLMResponse> onDone)
        {
            if (settings == null)
            {
                onDone(Fail("LLMSettings 미할당", 0, 0f));
                return false;
            }
            if (IsBusy) return false;

            if (CircuitOpen)
            {
                // 기다리지 않고 즉시 실패시킨다 → 상위가 곧바로 Fallback을 쓴다.
                onDone(Fail("circuit open", 0, 0f));
                return false;
            }

            _generation++;
            int gen = _generation;
            IsBusy = true;
            _running = StartCoroutine(SendRoutine(gen, systemPrompt, userPrompt, schemaJson, onDone));
            return true;
        }

        /// <summary>진행 중인 요청을 무효화한다(라운드 리셋 등).</summary>
        public void AbortAll()
        {
            _generation++;
            if (_running != null) StopCoroutine(_running);
            _running = null;
            IsBusy = false;
        }

        public void ResetCircuit()
        {
            ConsecutiveFailures = 0;
            _circuitOpenUntil = 0f;
        }

        private IEnumerator SendRoutine(int gen, string systemPrompt, string userPrompt,
            string schemaJson, Action<LLMResponse> onDone)
        {
            string body = BuildRequestBody(systemPrompt, userPrompt, schemaJson);
            if (settings.logRequests) Debug.Log($"[LLM] → {settings.endpoint}\n{body}");

            LLMResponse response = null;
            int attempt = 0;

            int timeoutBudget = _hasSucceededOnce
                ? settings.timeoutMs
                : Mathf.Max(settings.timeoutMs, settings.firstRequestTimeoutMs);

            if (!_hasSucceededOnce)
                Debug.Log($"[LLM] 첫 요청 — 모델 로딩(콜드 스타트) 대기 {timeoutBudget}ms. " +
                          "이후 요청부터는 " + settings.timeoutMs + "ms 예산이 적용됩니다.");

            while (attempt <= settings.maxRetries)
            {
                attempt++;
                float startTime = Time.realtimeSinceStartup;

                UnityWebRequest www = new UnityWebRequest(settings.endpoint, "POST");
                www.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
                www.downloadHandler = new DownloadHandlerBuffer();
                www.SetRequestHeader("Content-Type", "application/json");
                if (!string.IsNullOrEmpty(settings.apiKey))
                    www.SetRequestHeader("Authorization", "Bearer " + settings.apiKey);

                UnityWebRequestAsyncOperation op = www.SendWebRequest();

                bool timedOut = false;
                while (!op.isDone)
                {
                    if ((Time.realtimeSinceStartup - startTime) * 1000f > timeoutBudget)
                    {
                        www.Abort();
                        timedOut = true;
                        break;
                    }
                    yield return null;
                }

                float latency = (Time.realtimeSinceStartup - startTime) * 1000f;

                // 라운드 리셋 등으로 무효화된 요청이면 결과를 버린다.
                if (gen != _generation)
                {
                    www.Dispose();
                    yield break;
                }

                if (timedOut)
                {
                    response = Fail("timeout", 0, latency);
                    www.Dispose();
                    break;   // 타임아웃은 재시도하지 않는다 — 게임이 이미 기다렸다.
                }

                bool success = www.result == UnityWebRequest.Result.Success;
                long code = www.responseCode;
                string text = success ? www.downloadHandler.text : null;
                string netError = www.error;
                UnityWebRequest.Result result = www.result;
                www.Dispose();

                if (success)
                {
                    response = ParseEnvelope(text, code, latency);
                    if (response.ok) break;
                    // 200인데 파싱 실패 → 재시도해도 같을 확률이 높다.
                    break;
                }

                bool retryable = code == 429 || code >= 500 ||
                                 result == UnityWebRequest.Result.ConnectionError;
                response = Fail($"HTTP {code} {netError}", code, latency);

                if (!retryable || attempt > settings.maxRetries) break;

                // 지수 백오프 (게임 중이므로 상한 0.5초)
                float delay = Mathf.Min(0.1f * Mathf.Pow(2f, attempt - 1), 0.5f);
                yield return new WaitForSeconds(delay);
            }

            if (response == null) response = Fail("unknown failure", 0, 0f);
            response.attempts = attempt;

            IsBusy = false;
            _running = null;
            TotalRequests++;
            LastLatencyMs = response.latencyMs;

            if (response.ok)
            {
                ConsecutiveFailures = 0;

                if (!_hasSucceededOnce)
                {
                    _hasSucceededOnce = true;
                    // 콜드 스타트 지연은 이상치라 실험 데이터에서 제외해야 한다.
                    // 로그를 나중에 분석할 때 이 줄이 경계선 역할을 한다.
                    Debug.Log($"[LLM] 워밍업 완료 ({response.latencyMs:0}ms). " +
                              "이 요청의 지연은 모델 로딩을 포함하므로 분석에서 제외하세요.");
                }

                if (settings.logResponses)
                    Debug.Log($"[LLM] ← {response.latencyMs:0}ms\n{response.content}");
            }
            else
            {
                TotalFailures++;
                ConsecutiveFailures++;
                Debug.LogWarning($"[LLM] 실패({ConsecutiveFailures}회 연속): {response.error}");

                if (settings.circuitBreakFailures > 0 &&
                    ConsecutiveFailures >= settings.circuitBreakFailures)
                {
                    _circuitOpenUntil = Time.time + settings.circuitOpenSeconds;
                    ConsecutiveFailures = 0;
                    Debug.LogWarning($"[LLM] 서킷 오픈 — {settings.circuitOpenSeconds}초간 " +
                                     "Rule-Based Fallback으로 전환합니다. " +
                                     "(Ollama가 실행 중인지, 모델이 pull 되어 있는지 확인하세요)");
                }
            }

            onDone(response);
        }

        /// <summary>OpenAI 호환 응답 봉투에서 assistant 본문만 꺼낸다.</summary>
        private LLMResponse ParseEnvelope(string raw, long code, float latency)
        {
            JsonValue root;
            string error;
            if (!MiniJson.TryParse(raw, out root, out error))
                return Fail("응답 JSON 파싱 실패: " + error, code, latency);

            // 서버가 에러 객체를 200으로 돌려주는 경우도 있다.
            if (root["error"].Exists)
                return Fail("API error: " + root["error"]["message"].AsString("unknown"), code, latency);

            string content = root["choices"][0]["message"]["content"].AsString();
            if (string.IsNullOrEmpty(content))
                return Fail("content 비어 있음 (모델명이 잘못됐거나 응답 형식이 다름)", code, latency);

            return new LLMResponse
            {
                ok = true,
                content = content,
                httpCode = code,
                latencyMs = latency
            };
        }

        private string BuildRequestBody(string systemPrompt, string userPrompt, string schemaJson)
        {
            var sb = new StringBuilder(1024);
            sb.Append("{\"model\":\"").Append(MiniJson.Escape(settings.model)).Append("\",");
            sb.Append("\"stream\":false,");
            sb.Append("\"temperature\":").Append(MiniJson.Num(settings.temperature)).Append(',');
            sb.Append("\"max_tokens\":").Append(settings.maxTokens).Append(',');

            switch (settings.structuredOutput)
            {
                case StructuredOutputMode.JsonObject:
                    sb.Append("\"response_format\":{\"type\":\"json_object\"},");
                    break;
                case StructuredOutputMode.JsonSchema:
                    if (!string.IsNullOrEmpty(schemaJson))
                        sb.Append("\"response_format\":").Append(schemaJson).Append(',');
                    else
                        sb.Append("\"response_format\":{\"type\":\"json_object\"},");
                    break;
            }

            sb.Append("\"messages\":[");
            sb.Append("{\"role\":\"system\",\"content\":\"").Append(MiniJson.Escape(systemPrompt)).Append("\"},");
            sb.Append("{\"role\":\"user\",\"content\":\"").Append(MiniJson.Escape(userPrompt)).Append("\"}");
            sb.Append("]}");
            return sb.ToString();
        }

        private static LLMResponse Fail(string error, long code, float latency)
        {
            return new LLMResponse
            {
                ok = false,
                error = error,
                httpCode = code,
                latencyMs = latency,
                timedOut = error == "timeout"
            };
        }
    }
}
