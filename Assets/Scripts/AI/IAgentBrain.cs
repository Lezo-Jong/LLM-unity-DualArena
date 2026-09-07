using System;
using AIvsPlayer.Core;
using AIvsPlayer.GameState;

namespace AIvsPlayer.AI
{
    /// <summary>
    /// 이 프로젝트에서 가장 중요한 인터페이스.
    ///
    /// [아키텍처상 역할]
    /// "무엇을 할지 정하는 주체"를 완전히 교체 가능하게 만든다.
    ///   - RuleBasedBrain      → Agent A (베이스라인)
    ///   - LLMBrain            → Agent B (생성형 AI 에이전트)
    ///   - ScriptedBrain       → 파일럿/튜토리얼용
    /// 세 구현이 (1) 동일한 GameStateSnapshot을 입력받고 (2) 동일한 AgentDecision을
    /// 출력하며 (3) 동일한 ActionExecutor로 실행되므로, 실험에서 달라지는 것은
    /// 오직 '의사결정 방식' 하나뿐이다. 이것이 9번 항목(연구 평가)의 내적 타당도를 만든다.
    ///
    /// RequestDecision이 콜백 기반인 이유: RuleBasedBrain은 즉시 콜백을 호출하지만
    /// LLMBrain은 수백 ms 뒤에 호출한다. 호출자(AIAgentController)는 둘을 구분하지 않는다.
    /// 즉 비동기 지연이 아키텍처에 처음부터 내장되어 있다(제약 9번).
    /// </summary>
    public interface IAgentBrain
    {
        /// <summary>로그/실험 조건 라벨. 예: "rule_v1", "gpt4o_ctx_v2"</summary>
        string BrainId { get; }

        /// <summary>이 Brain이 생성하는 결정의 기본 출처.</summary>
        DecisionSource Source { get; }

        /// <summary>이전 요청을 아직 처리 중인가. true면 새 요청을 보내지 않는다(중복 요청 방지).</summary>
        bool IsBusy { get; }

        void Initialize(Combatant self, Combatant opponent);

        /// <summary>
        /// 결정을 요청한다. 동기 구현은 즉시, 비동기 구현은 나중에 onDecision을 호출한다.
        /// onDecision에 null을 넘기면 "결정 실패" → 호출자가 Fallback을 쓴다.
        /// </summary>
        void RequestDecision(GameStateSnapshot observation, Action<AgentDecision> onDecision);

        /// <summary>직전 결정의 실행 결과(Feedback 단계). 다음 판단의 재료가 된다.</summary>
        void OnOutcome(ActionOutcome outcome);

        void ResetBrain();
    }
}
