using UnityEngine;

namespace AIvsPlayer.LLM
{
    /// <summary>구조화 출력 강제 방식. 백엔드가 지원하는 수준에 맞춰 고른다.</summary>
    public enum StructuredOutputMode
    {
        /// <summary>강제 없음. 프롬프트와 Validator에만 의존 (호환성 최상, 실패율 최고).</summary>
        None = 0,
        /// <summary>response_format={"type":"json_object"}. Ollama·OpenAI 모두 지원. 기본값.</summary>
        JsonObject = 1,
        /// <summary>response_format={"type":"json_schema"}. OpenAI 및 최신 Ollama. 가장 강력.</summary>
        JsonSchema = 2
    }

    /// <summary>
    /// LLM 백엔드 설정. 엔드포인트만 바꾸면 Ollama ↔ OpenAI ↔ 프록시가 전환된다.
    ///
    /// [아키텍처상 역할]
    /// 모델·온도·지연 예산은 실험의 조작/통제 대상이므로 코드가 아니라 에셋에 있어야 한다.
    /// 조건별로 이 에셋을 복제하면 그게 곧 실험 조건 정의가 된다.
    ///
    /// [보안 주의]
    /// apiKey를 채운 채로 빌드하면 실행 파일에서 키가 추출된다.
    /// 실험 빌드를 배포할 계획이라면 로컬 프록시를 두고 키는 서버에만 둔다.
    /// Ollama 로컬 사용 시에는 키가 아예 필요 없다.
    /// </summary>
    [CreateAssetMenu(fileName = "LLMSettings", menuName = "AIvsPlayer/LLM Settings")]
    public class LLMSettings : ScriptableObject
    {
        [Header("Endpoint (OpenAI 호환)")]
        [Tooltip("Ollama: http://localhost:11434/v1/chat/completions\n" +
                 "OpenAI: https://api.openai.com/v1/chat/completions")]
        public string endpoint = "http://localhost:11434/v1/chat/completions";

        [Tooltip("Ollama 예: qwen2.5:7b, llama3.1:8b, gemma2:9b\n" +
                 "작고 빠른 모델일수록 실시간 전투에 유리하다.")]
        public string model = "qwen2.5:7b";

        [Tooltip("Ollama는 비워 둘 것. 빌드에 키를 포함하지 말 것.")]
        public string apiKey = "";

        [Header("Sampling")]
        [Tooltip("0에 가까울수록 일관되지만 행동이 단조로워진다. " +
                 "'행동 다양성' 지표에 직접 영향을 주므로 실험에서 고정하고 보고해야 한다.")]
        [Range(0f, 2f)] public float temperature = 0.7f;

        [Tooltip("전술 결정은 짧다. 크게 잡으면 지연만 늘어난다. " +
                 "compactOutput=true면 80이면 충분하다.")]
        public int maxTokens = 120;

        [Header("Structured output")]
        public StructuredOutputMode structuredOutput = StructuredOutputMode.JsonObject;

        [Tooltip("★ 실시간 전투의 지연을 좌우하는 가장 중요한 설정.\n\n" +
                 "이 루프의 지연은 입력이 아니라 '출력 토큰 수'가 지배한다. " +
                 "모델은 초당 40~60토큰을 생성하므로, 출력이 100토큰이면 그것만으로 2초가 걸린다.\n\n" +
                 "true  : action / strategy / duration / reason(8단어) 만 생성 (약 30토큰)\n" +
                 "false : observation(12단어)까지 생성 (약 90토큰, 3배 느림)\n\n" +
                 "observation은 사실상 모델이 입력 상태를 다시 말하는 것이고, " +
                 "그 상태는 이미 EpisodeLogger에 전부 기록되므로 연구상 손실이 거의 없다. " +
                 "실시간 플레이는 true, 프롬프트 튜닝이나 질적 분석 시에만 false를 권장한다.")]
        public bool compactOutput = true;

        [Tooltip("★★ 지연이 전투 리듬을 망가뜨릴 때의 최후 수단. compactOutput보다 우선한다.\n\n" +
                 "strategy와 action 두 필드만 생성한다 (약 12토큰, compact의 약 1/3).\n" +
                 "출력 토큰 수가 지연을 지배하므로 체감 효과가 가장 크다.\n\n" +
                 "【잃는 것】 reason이 사라져 \'근거-행동 정합성\' 지표를 코딩할 수 없다.\n" +
                 "【잃지 않는 것】 duration_sec은 어차피 matchDurationToLatency가 덮어쓰므로 " +
                 "지금까지 생성 비용만 내고 버려지던 값이다.\n\n" +
                 "반응 속도를 보는 구간에서 켜고, 질적 분석 구간에서는 끈다. " +
                 "어느 쪽을 썼는지는 조건별로 반드시 보고할 것.")]
        public bool minimalOutput = false;

        [Tooltip("★ 소형 모델(3B~8B)이면 켜는 것을 권장.\n\n" +
                 "System 프롬프트를 약 1800토큰 → 약 500토큰으로 줄인다.\n\n" +
                 "행동 문제가 생길 때마다 규칙을 덧붙인 결과 지시문이 비대해졌는데, " +
                 "그 사이 available_actions / available_strategies가 같은 압력을 " +
                 "구조적으로 집행하게 되었다. 구조가 강제하는 것을 산문으로 또 말하는 것은 " +
                 "비용일 뿐 아니라, 소형 모델에서는 뒤쪽 규칙이 묻혀 오히려 해롭다.\n\n" +
                 "지연과 판단 품질이 둘 다 좋아질 수 있으므로 반드시 A/B로 비교하고, " +
                 "어느 쪽을 썼는지 조건별로 보고할 것.")]
        public bool leanSystemPrompt = false;

        [Header("Reliability")]
        [Tooltip("정상 상태의 타임아웃. 이 시간을 넘기면 끊고 Fallback으로 넘어간다. " +
                 "전투 한 교전(약 0.8초)보다 크게 잡으면 의미가 없다.")]
        public int timeoutMs = 2500;

        [Tooltip("첫 요청에만 적용되는 타임아웃. 모델을 메모리에 올리는 콜드 스타트는 " +
                 "5~20초가 걸리며 이는 피할 수 없는 현상이므로, 정상 상태 예산과 분리한다. " +
                 "이 값을 timeoutMs와 같게 두면 첫 요청이 항상 실패한다.")]
        public int firstRequestTimeoutMs = 30000;

        [Tooltip("429/5xx/연결오류에만 재시도한다. 게임 중이므로 1회면 충분하다.")]
        [Range(0, 3)] public int maxRetries = 1;

        [Header("Circuit breaker")]
        [Tooltip("연속 실패가 이 횟수에 도달하면 일정 시간 호출을 아예 중단한다. " +
                 "서버가 죽었을 때 매 결정마다 타임아웃을 기다리는 상황을 막는다.")]
        public int circuitBreakFailures = 3;
        public float circuitOpenSeconds = 30f;

        [Header("Debug")]
        public bool logRequests = false;
        public bool logResponses = true;
        [Tooltip("검증 실패 시 원문을 콘솔에 남긴다. 프롬프트 튜닝 단계에서 반드시 켤 것.")]
        public bool logValidationFailures = true;
    }
}
