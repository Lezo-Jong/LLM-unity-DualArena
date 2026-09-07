using System;
using System.Text;
using AIvsPlayer.Core;
using AIvsPlayer.LLM;
using UnityEditor;
using UnityEngine;
using UnityEngine.Networking;

namespace AIvsPlayer.EditorTools
{
    /// <summary>
    /// 게임을 실행하지 않고 LLM 왕복을 검증하는 에디터 창.
    ///
    /// [왜 이게 Phase 4의 첫 단계여야 하는가]
    /// LLM 연결에서 실패하는 지점은 대부분 게임 로직이 아니라
    /// 엔드포인트 오타, 모델명 오타, Ollama 미실행, 모델 미다운로드, 응답 형식 차이다.
    /// 이걸 게임 안에서 디버깅하면 "AI가 안 움직인다"는 하나의 증상 뒤에
    /// 원인 다섯 개가 숨어 버린다. 왕복을 먼저 여기서 확정한 뒤 게임에 붙인다.
    ///
    /// 창에는 실제 파이프라인과 같은 코드가 쓰인다
    /// (GameStateSerializer → ContextBuilder → LLMClient의 body 형식 → DecisionValidator).
    /// 따라서 여기서 통과하면 게임에서도 통과한다.
    ///
    /// 메뉴: AIvsPlayer → LLM Test Window
    /// </summary>
    public class LLMTestWindow : EditorWindow
    {
        private LLMSettings _settings;
        private Vector2 _scroll;

        private string _rawResponse = "";
        private string _status = "대기 중";
        private string _validationResult = "";
        private string _userPrompt = "";
        private double _startTime;
        private UnityWebRequest _request;
        private UnityWebRequestAsyncOperation _operation;

        private readonly ContextBuilder _context = new ContextBuilder();
        private GameStateSnapshot _sample;

        // 콜드 스타트를 정상 상태 예산으로 재면 첫 요청은 반드시 실패한다.
        private bool _hasSucceededOnce;
        private int _activeTimeoutMs;

        [MenuItem("AIvsPlayer/LLM Test Window", false, 20)]
        public static void Open()
        {
            GetWindow<LLMTestWindow>("LLM Test");
        }

        private void OnEnable()
        {
            _sample = BuildSampleSnapshot();
            _userPrompt = _context.BuildUserPrompt(_sample);
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("1. 설정", EditorStyles.boldLabel);
            _settings = (LLMSettings)EditorGUILayout.ObjectField(
                "LLM Settings", _settings, typeof(LLMSettings), false);

            if (_settings == null)
            {
                EditorGUILayout.HelpBox(
                    "LLMSettings 에셋을 지정하세요.\n" +
                    "없으면 Project 창에서 Create → AIvsPlayer → LLM Settings 로 만드세요.",
                    MessageType.Info);
                return;
            }

            // 어떤 에셋을 보고 있는지 항상 표시한다.
            // LLMSettings 에셋이 여러 개일 때 "고쳤는데 반영이 안 된다"는 혼선이 생기는데,
            // 원인은 대개 창이 다른 에셋을 참조하고 있는 것이다.
            EditorGUILayout.LabelField("asset", AssetDatabase.GetAssetPath(_settings));
            EditorGUILayout.LabelField("endpoint", _settings.endpoint);
            EditorGUILayout.LabelField("model", _settings.model);

            // 씬의 LLMBrain이 실제로 쓰는 에셋과 다르면 경고한다.
            // 이 파일은 using System 과 using UnityEngine 을 함께 쓰므로
            // 'Object'는 모호한 참조가 된다. 반드시 정규화해서 쓴다.
            var sceneClient = UnityEngine.Object.FindAnyObjectByType<LLMClient>();
            if (sceneClient != null && sceneClient.Settings != null && sceneClient.Settings != _settings)
            {
                EditorGUILayout.HelpBox(
                    "⚠ 씬의 LLMClient는 다른 에셋을 쓰고 있습니다:\n" +
                    AssetDatabase.GetAssetPath(sceneClient.Settings) + "\n\n" +
                    "여기서 테스트한 설정과 게임에서 쓰는 설정이 달라집니다. " +
                    "아래 버튼으로 씬 쪽 에셋에 맞추세요.", MessageType.Warning);
                if (GUILayout.Button("씬의 LLMClient가 쓰는 에셋으로 전환"))
                {
                    _settings = sceneClient.Settings;
                    _hasSucceededOnce = false;
                    return;
                }
            }
            EditorGUILayout.LabelField("structured output", _settings.structuredOutput.ToString());
            EditorGUILayout.LabelField("output mode",
                _settings.compactOutput
                    ? "compact (~30 토큰, 빠름)"
                    : "verbose (~90 토큰, 3배 느림 — 분석용)");
            EditorGUILayout.LabelField("max tokens", _settings.maxTokens.ToString());
            EditorGUILayout.LabelField("timeout",
                _hasSucceededOnce
                    ? $"{_settings.timeoutMs}ms (정상)"
                    : $"{Mathf.Max(_settings.timeoutMs, _settings.firstRequestTimeoutMs)}ms " +
                      "(첫 요청 — 콜드 스타트 허용)");

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("2. 전송할 User 프롬프트 (샘플 상태)", EditorStyles.boldLabel);
            EditorGUILayout.LabelField($"추정 토큰: {_context.LastPromptTokensEstimate} " +
                                       $"(예산 400) / 문자 {_context.LastPromptChars}");

            if (GUILayout.Button("샘플 상태 다시 생성"))
            {
                _sample = BuildSampleSnapshot();
                _userPrompt = _context.BuildUserPrompt(_sample);
            }

            _scroll = EditorGUILayout.BeginScrollView(_scroll, GUILayout.Height(160));
            _userPrompt = EditorGUILayout.TextArea(_userPrompt, GUILayout.ExpandHeight(true));
            EditorGUILayout.EndScrollView();

            EditorGUILayout.Space();
            EditorGUI.BeginDisabledGroup(_request != null);
            if (GUILayout.Button("3. 요청 보내기", GUILayout.Height(30))) SendRequest();
            EditorGUI.EndDisabledGroup();

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("상태: " + _status);

            if (!string.IsNullOrEmpty(_validationResult))
            {
                EditorGUILayout.LabelField("4. 검증 결과", EditorStyles.boldLabel);
                EditorGUILayout.HelpBox(_validationResult,
                    _validationResult.StartsWith("OK") ? MessageType.Info : MessageType.Error);
            }

            if (!string.IsNullOrEmpty(_rawResponse))
            {
                EditorGUILayout.LabelField("원문 응답", EditorStyles.boldLabel);
                EditorGUILayout.TextArea(_rawResponse, GUILayout.Height(120));
            }

            EditorGUILayout.Space();
            EditorGUILayout.HelpBox(
                "연결이 안 되면 순서대로 확인하세요.\n" +
                "1) 터미널에서 ollama serve 가 떠 있는가\n" +
                "2) ollama list 에 설정한 모델명이 정확히 있는가 (태그까지: qwen2.5:7b)\n" +
                "3) endpoint 끝이 /v1/chat/completions 인가\n" +
                "4) 방화벽이 localhost:11434 를 막고 있지 않은가",
                MessageType.None);
        }

        private void Update()
        {
            if (_operation == null) return;

            double elapsedMs = (EditorApplication.timeSinceStartup - _startTime) * 1000.0;

            if (!_operation.isDone)
            {
                if (elapsedMs > _activeTimeoutMs)
                {
                    _request.Abort();
                    _validationResult =
                        $"{elapsedMs:0}ms 안에 응답이 오지 않았습니다.\n\n" +
                        (_hasSucceededOnce
                            ? "모델이 이미 메모리에 있는데도 느립니다. GPU가 아니라 CPU로 " +
                              "추론 중일 가능성이 높습니다.\n" +
                              "PowerShell에서 'ollama ps' 의 PROCESSOR 열을 확인하세요.\n" +
                              "100% CPU 라면 qwen2.5:3b 로 내리거나, CombatStats의 " +
                              "attackWindup/Recovery를 늘려 전투 리듬을 모델 속도에 맞추세요."
                            : "첫 요청이라 모델 로딩(콜드 스타트)일 수 있습니다.\n" +
                              "PowerShell에서 아래를 먼저 실행해 모델을 올린 뒤 다시 시도하세요.\n\n" +
                              "irm -Method Post http://localhost:11434/api/generate " +
                              "-ContentType 'application/json' " +
                              "-Body '{\"model\":\"" + _settings.model + "\",\"prompt\":\"hi\",\"stream\":false}'");
                    Finish($"타임아웃 ({elapsedMs:0}ms > {_activeTimeoutMs}ms)", null);
                }
                else
                {
                    _status = $"전송 중... {elapsedMs:0}ms";
                    Repaint();
                }
                return;
            }

            if (_request.result == UnityWebRequest.Result.Success)
            {
                string body = _request.downloadHandler.text;
                JsonValue root;
                string error;

                if (!MiniJson.TryParse(body, out root, out error))
                {
                    Finish($"응답 파싱 실패: {error}", body);
                    return;
                }

                string content = root["choices"][0]["message"]["content"].AsString();
                if (string.IsNullOrEmpty(content))
                {
                    Finish("choices[0].message.content 가 비어 있음 — 모델명을 확인하세요", body);
                    return;
                }

                DecisionValidator.Failure failure;
                string detail;
                var decision = DecisionValidator.Validate(content, _sample, out failure, out detail);

                bool wasColdStart = !_hasSucceededOnce;
                _hasSucceededOnce = true;

                string latencyVerdict =
                    wasColdStart ? "  ← 콜드 스타트 포함. 한 번 더 눌러 정상 지연을 재세요."
                    : elapsedMs > 1200 ? "  ← 1.2s 초과. 실시간 전투에는 느립니다 (3b 권장)"
                    : elapsedMs > 800 ? "  ← 교전 주기(0.8s)와 비슷. 사용은 가능"
                    : "  ← 양호";

                _validationResult = decision != null
                    ? $"OK — action={ActionCatalog.ToWireName(decision.action)} " +
                      $"strategy={decision.strategy} duration={decision.durationSec:0.00}s\n" +
                      $"observation: {decision.observation}\nreason: {decision.reason}\n\n" +
                      $"지연 {elapsedMs:0}ms{latencyVerdict}"
                    : $"검증 실패 [{failure}]\n{detail}";

                Finish($"완료 ({elapsedMs:0}ms)", content);
            }
            else
            {
                Finish($"HTTP {_request.responseCode} — {_request.error}",
                    _request.downloadHandler != null ? _request.downloadHandler.text : null);
            }
        }

        private void SendRequest()
        {
            _rawResponse = "";
            _validationResult = "";
            _status = "전송 중...";

            _context.compactOutput = _settings.compactOutput;
            string systemPrompt = _context.BuildSystemPrompt();
            string body = BuildBody(systemPrompt, _userPrompt);

            _request = new UnityWebRequest(_settings.endpoint, "POST");
            _request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
            _request.downloadHandler = new DownloadHandlerBuffer();
            _request.SetRequestHeader("Content-Type", "application/json");
            if (!string.IsNullOrEmpty(_settings.apiKey))
                _request.SetRequestHeader("Authorization", "Bearer " + _settings.apiKey);

            _activeTimeoutMs = _hasSucceededOnce
                ? _settings.timeoutMs
                : Mathf.Max(_settings.timeoutMs, _settings.firstRequestTimeoutMs);

            _startTime = EditorApplication.timeSinceStartup;
            _operation = _request.SendWebRequest();
        }

        private void Finish(string status, string raw)
        {
            _status = status;
            if (raw != null) _rawResponse = raw;
            if (_request != null) _request.Dispose();
            _request = null;
            _operation = null;
            Repaint();
        }

        /// <summary>LLMClient.BuildRequestBody 와 같은 형식. 두 곳이 어긋나면 테스트 의미가 없다.</summary>
        private string BuildBody(string systemPrompt, string userPrompt)
        {
            var sb = new StringBuilder(1024);
            sb.Append("{\"model\":\"").Append(MiniJson.Escape(_settings.model)).Append("\",");
            sb.Append("\"stream\":false,");
            sb.Append("\"temperature\":").Append(MiniJson.Num(_settings.temperature)).Append(',');
            sb.Append("\"max_tokens\":").Append(_settings.maxTokens).Append(',');
            if (_settings.structuredOutput != StructuredOutputMode.None)
                sb.Append("\"response_format\":{\"type\":\"json_object\"},");
            sb.Append("\"messages\":[");
            sb.Append("{\"role\":\"system\",\"content\":\"").Append(MiniJson.Escape(systemPrompt)).Append("\"},");
            sb.Append("{\"role\":\"user\",\"content\":\"").Append(MiniJson.Escape(userPrompt)).Append("\"}");
            sb.Append("]}");
            return sb.ToString();
        }

        /// <summary>
        /// 예시 1(플레이어가 공격적으로 접근)에 해당하는 상태.
        /// 여기서 모델이 BLOCK / DODGE 계열을 고르면 상황 해석이 되고 있다는 뜻이다.
        /// ATTACK을 고르면 프롬프트가 전투 물리를 충분히 전달하지 못한 것이다.
        /// </summary>
        private static GameStateSnapshot BuildSampleSnapshot()
        {
            var s = new GameStateSnapshot
            {
                tick = 412,
                selfHp = 62f, selfHpMax = 100f, selfStamina01 = 0.41f,
                opponentHp = 78f, opponentHpMax = 100f, opponentStamina01 = 0.66f,
                distance = 2.1f,
                closingSpeed = 1.9f,
                distanceToArenaEdge = 3.2f,
                opponentAction = ObservedAction.AttackWindup,
                selfPreviousAction = AgentActionType.StrafeRight,
                incomingAttack = true,
                openingAvailable = false,
                inAttackRange = true,
                selfLowHp = false,
                opponentLowHp = false,
                opponentVisible = true
            };

            s.recentOpponentActions.AddRange(new[]
            { "Approach", "Attack", "AttackRecovery", "Approach", "AttackWindup" });
            s.memoryHighlights.Add("player attacked in 4 of the last 5 exchanges");
            s.memoryHighlights.Add("player always steps forward before attacking");
            s.lastOutcome = "StrafeRight: no contact (dist 3.4->2.1)";

            s.availableActions.AddRange(new[]
            {
                AgentActionType.Idle, AgentActionType.Chase, AgentActionType.Retreat,
                AgentActionType.MaintainDistance, AgentActionType.StrafeLeft,
                AgentActionType.StrafeRight, AgentActionType.Block,
                AgentActionType.DodgeLeft, AgentActionType.DodgeRight, AgentActionType.DodgeBack
            });
            return s;
        }
    }
}
