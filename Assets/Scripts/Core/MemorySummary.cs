using System.Collections.Generic;
using System.Text;

namespace AIvsPlayer.Core
{
    /// <summary>
    /// 최근 상대 행동열을 한 줄 요약으로 압축한다. 조건 B⁺를 만드는 장치.
    ///
    /// [왜 이 조건이 필요해졌는가 — 절제 실험이 남긴 질문]
    /// 조건 B(원시 행동열 제공)와 B⁻(제거)를 비교한 결과, 패턴 정보를 빼자
    /// 방어 편향이 줄고(최빈 전략 59%→37%), 접근이 늘고(CHASE 20%→37%),
    /// 전략 다양성과 일관성이 모두 개선되었다 (TVD=0.218, p&lt;0.0001).
    ///
    /// 즉 모델은 그 정보를 무시한 게 아니라 '해롭게' 쓰고 있었다. 그렇다면
    /// 남는 질문은 "정보를 줄 것인가"가 아니라 **"어떤 형태로 줄 것인가"**다.
    ///
    /// [가설]
    /// 원시 행동열은 이런 모양이다.
    ///     ["Attack","AttackRecovery","Attack","AttackWindup","Attack","Idle"]
    /// 'Attack' 문자열이 다섯 번 반복되어 나타난다. 소형 모델이 이 반복 자체를
    /// 위협 강도로 읽고 방어로 수렴했다면, 같은 사실을 반복 없이 전달했을 때
    /// 편향이 줄어야 한다.
    ///     "last 6: 5 attacking, 1 neutral"
    /// 사실 내용은 동일하고, 토큰은 줄며, 무엇보다 반복이 사라진다
    /// (단위 테스트로 확인: 요약 모드의 프롬프트에 'Attack' 등장 0회).
    ///
    /// [설계 원칙]
    /// - 해석하지 않는다. "위험하다", "공격적이다" 같은 평가어를 쓰지 않는다.
    ///   그건 프롬프트가 판단을 대신하는 것이고, 측정하려는 것이 바로 모델의 판단이다.
    /// - 개수만 센다. 순서 정보는 버린다 — 그것이 이 조건의 조작 내용이다.
    /// - Unity에 의존하지 않는다. 단위 테스트가 가능해야 한다.
    /// </summary>
    public static class MemorySummary
    {
        public static string Summarize(List<string> recentActions)
        {
            return Summarize(recentActions, false);
        }

        /// <summary>
        /// 행동열 → "last 6: 4 attacking, 1 approaching, 1 neutral"
        /// 비어 있으면 null을 반환한다(직렬화에서 항목 자체가 빠진다).
        ///
        /// separateOpenings=true면 후딜(AttackRecovery)과 경직(Stunned)을
        /// attacking에서 떼어 'openings'로 따로 센다 (조건 B⁺ᵒ).
        ///     "last 6: 3 attacking, 2 openings, 1 neutral"
        ///
        /// [왜 이 구분이 필요한가 — B⁺ 결과가 드러낸 것]
        /// 기본 요약은 선딜·타격·후딜을 모두 attacking으로 센다. 그런데 후딜은
        /// 전투 규칙상 **위협이 아니라 기회**다 — 상대가 방어할 수 없는 유일한 순간이고,
        /// 프롬프트도 "AttackRecovery가 공격할 최적의 시점"이라고 명시하고 있다.
        ///
        /// 즉 B⁺의 "5 attacking"은 기회를 위협으로 이름 붙여 보고하고 있었다.
        /// 그리고 그 조건에서 에이전트는 확실한 공격 기회를 76% 거절했다 —
        /// 세 조건 중 최악이다.
        ///
        /// 이 스위치는 **같은 관측을 다른 이름으로** 보고한다. 개수도 순서도
        /// 그대로이고 바뀌는 것은 라벨뿐이므로, 행동이 달라진다면 그 원인은
        /// 정보량이 아니라 '무엇으로 불렀는가'에 있다.
        /// </summary>
        public static string Summarize(List<string> recentActions, bool separateOpenings)
        {
            if (recentActions == null || recentActions.Count == 0) return null;

            int attacking = 0, approaching = 0, evading = 0, openings = 0, neutral = 0;
            for (int i = 0; i < recentActions.Count; i++)
            {
                string a = recentActions[i];
                if (separateOpenings && IsOpening(a)) { openings++; continue; }
                switch (Bucket(a))
                {
                    case 0: attacking++; break;
                    case 1: approaching++; break;
                    case 2: evading++; break;
                    default: neutral++; break;
                }
            }

            var sb = new StringBuilder(56);
            sb.Append("last ").Append(recentActions.Count).Append(": ");
            bool first = true;
            first = Append(sb, first, attacking, "attacking");
            first = Append(sb, first, openings, "openings");
            first = Append(sb, first, approaching, "approaching");
            first = Append(sb, first, evading, "evading");
            Append(sb, first, neutral, "neutral");
            return sb.ToString();
        }

        /// <summary>
        /// 상대가 방어할 수 없는 순간. 후딜과 경직.
        /// PerceptionSystem의 openingAvailable 판정과 같은 행동 집합을 쓴다 —
        /// 프롬프트의 요약과 전술 플래그가 다른 것을 가리키면 안 된다.
        /// </summary>
        private static bool IsOpening(string a)
        {
            return a == "AttackRecovery" || a == "Stunned";
        }

        private static bool Append(StringBuilder sb, bool first, int n, string label)
        {
            if (n <= 0) return first;
            if (!first) sb.Append(", ");
            sb.Append(n).Append(' ').Append(label);
            return false;
        }

        /// <summary>
        /// 0=공격 1=접근 2=회피/방어 3=중립.
        ///
        /// 선딜·타격·후딜은 모두 attacking으로 센다(관측 단위별로 하나씩).
        /// 한 번의 공격이 세 단계로 관측되므로 타격 프레임만 세면 공격 빈도가
        /// 심하게 과소평가된다.
        /// (DecisionContext.opponentAttackRatio와 동일한 기준을 쓴다 —
        ///  분석 지표와 프롬프트가 다른 정의를 쓰면 해석이 어긋난다.)
        /// </summary>
        private static int Bucket(string a)
        {
            if (a == "Attack" || a == "AttackWindup" || a == "AttackRecovery") return 0;
            if (a == "Approach") return 1;
            if (a == "Block" || a == "Dodge") return 2;
            return 3;   // Idle, Strafe, Retreat, Stunned, Dead
        }
    }
}
