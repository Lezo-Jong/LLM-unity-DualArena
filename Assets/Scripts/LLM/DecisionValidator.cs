using AIvsPlayer.Core;
using UnityEngine;

namespace AIvsPlayer.LLM
{
    /// <summary>
    /// LLM 원문 → AgentDecision. 환각의 마지막 방벽.
    ///
    /// [가장 중요한 설계 원칙: 고쳐 쓰지 않는다]
    /// 검증에 실패하면 값을 보정하거나 그럴듯한 기본값으로 채우지 않고 null을 반환한다.
    /// "대충 고쳐 쓰기"를 허용하면 LLM의 품질 문제가 로그에서 사라져
    /// "우리 에이전트는 잘 동작한다"는 착각을 만든다. 실패는 실패로 세야
    /// 프롬프트를 고칠 근거가 생기고, 논문에 실패율을 보고할 수 있다.
    ///
    /// 단 예외가 둘 있다. 둘 다 '행동 선택'에 영향을 주지 않는 항목이라 정규화만 한다.
    ///   - duration_sec / target_distance: 범위 밖이면 Clamp (실행 안정성 문제일 뿐)
    ///   - strategy: 목록 밖이면 "unspecified" (집계용 라벨일 뿐, 실행과 무관)
    /// action 만큼은 절대 보정하지 않는다.
    /// </summary>
    public static class DecisionValidator
    {
        public enum Failure
        {
            None = 0,
            EmptyContent,        // 응답 본문 없음
            NoJsonObject,        // 자연어만 있고 '{' 조차 없음 → 모델이 형식 지시를 무시함
            TruncatedJson,       // '{'는 있는데 닫히지 않음 → 대개 max_tokens 부족
            ParseError,          // 형태는 갖췄으나 문법이 깨짐
            MissingAction,       // action 필드 없음
            UnknownAction,       // enum에 없는 행동 (진짜 환각)
            UnavailableAction    // enum엔 있지만 지금 실행 불가 (스태미나/쿨다운)
        }

        public const float MinDuration = 0.3f;
        public const float MaxDuration = 1.5f;
        public const float MaxTargetDistance = 8f;

        public static AgentDecision Validate(string rawContent, GameStateSnapshot obs,
            out Failure failure, out string detail)
        {
            failure = Failure.None;
            detail = null;

            if (string.IsNullOrEmpty(rawContent))
            {
                failure = Failure.EmptyContent;
                return null;
            }

            // ```json 펜스나 앞뒤 설명을 걷어낸다
            string objectText = MiniJson.ExtractFirstObject(rawContent);
            if (objectText == null)
            {
                // 두 실패를 구분해야 처방이 갈린다.
                //   '{' 있음 + 안 닫힘 → 응답이 잘린 것. max_tokens를 올려야 한다.
                //   '{' 조차 없음     → 모델이 형식 지시를 무시한 것. 프롬프트/모델을 바꿔야 한다.
                bool started = rawContent.IndexOf('{') >= 0;
                failure = started ? Failure.TruncatedJson : Failure.NoJsonObject;
                detail = Truncate(rawContent, 200);
                return null;
            }

            JsonValue json;
            string parseError;
            if (!MiniJson.TryParse(objectText, out json, out parseError) || !json.IsObject)
            {
                failure = Failure.ParseError;
                detail = parseError + " :: " + Truncate(objectText, 200);
                return null;
            }

            string actionRaw = json["action"].AsString();
            if (string.IsNullOrEmpty(actionRaw))
            {
                failure = Failure.MissingAction;
                detail = Truncate(objectText, 200);
                return null;
            }

            AgentActionType action;
            if (!ActionCatalog.TryParse(actionRaw, out action))
            {
                failure = Failure.UnknownAction;
                detail = actionRaw;
                return null;
            }

            // ★ 이 한 줄이 "스태미나 없는데 회피" 같은 실행 불가 결정을 막는다.
            if (obs != null && !obs.availableActions.Contains(action))
            {
                failure = Failure.UnavailableAction;
                detail = actionRaw;
                return null;
            }

            string strategy = json["strategy"].AsString();
            if (!StrategyCatalog.IsKnown(strategy)) strategy = "unspecified";

            float duration = json["duration_sec"].AsFloat(ActionCatalog.DefaultDuration(action));
            float targetDistance = json["target_distance"].AsFloat(0f);

            return new AgentDecision
            {
                action = action,
                strategy = strategy,
                durationSec = Mathf.Clamp(duration, MinDuration, MaxDuration),
                targetDistance = Mathf.Clamp(targetDistance, 0f, MaxTargetDistance),
                observation = Truncate(json["observation"].AsString(), 90),
                reason = Truncate(json["reason"].AsString(), 140),
                confidence = Mathf.Clamp01(json["confidence"].AsFloat(1f)),
                source = DecisionSource.LLM
            };
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return s.Length <= max ? s : s.Substring(0, max);
        }
    }
}
