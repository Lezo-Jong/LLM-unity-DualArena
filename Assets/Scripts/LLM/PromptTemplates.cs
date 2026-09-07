using System.IO;
using UnityEngine;

namespace AIvsPlayer.LLM
{
    /// <summary>
    /// 프롬프트 원문 보관소.
    ///
    /// [설계 결정: StreamingAssets 우선]
    /// 실험 중 프롬프트를 고치려고 매번 Unity를 열어 리빌드하는 일을 막기 위해,
    /// StreamingAssets/prompts/*.txt 가 있으면 그쪽을 우선 읽는다.
    /// 빌드된 실행 파일 옆에서 텍스트만 고쳐도 프롬프트가 바뀐다.
    /// 파일이 없으면 아래 상수를 쓰므로 아무 설정 없이도 동작한다.
    ///
    /// [System 프롬프트를 절대 흔들지 않는 이유]
    /// 매 호출 동일하게 유지해야 프리픽스 캐시가 걸려 지연과 비용이 줄어든다.
    /// 상황에 따라 달라지는 내용은 전부 User 프롬프트로 보낸다.
    /// </summary>
    public static class PromptTemplates
    {
        public const string ActionCatalogToken = "{{ACTION_CATALOG}}";
        public const string OutputSpecToken = "{{OUTPUT_SPEC}}";
        public const string StrategyTableToken = "{{STRATEGY_TABLE}}";

        /// <summary>
        /// 실시간 전투용 최소 출력 (약 30토큰).
        ///
        /// [왜 이게 지연의 핵심인가]
        /// 생성 속도가 초당 40~60토큰이므로 출력 토큰 수가 곧 지연이다.
        /// observation을 빼는 것만으로 지연이 2~3배 줄어든다.
        /// observation은 모델이 입력 상태를 자연어로 되풀이하는 것이고
        /// 그 상태는 이미 로그에 남으므로, 실시간 경로에서는 순수한 비용이다.
        /// </summary>
        public const string OutputSpecCompact =
@"Return ONLY a JSON object. No prose, no markdown fence.
Emit the fields in EXACTLY this order — decide the strategy FIRST, then pick the
action that carries it out. An action that contradicts your own strategy is a failure.
{
  ""strategy"": a KEY of available_strategies,
  ""action"": one of the actions listed under that key,
  ""duration_sec"": number between 0.3 and 1.5,
  ""reason"": string, AT MOST 8 words
}
Pick the strategy first, then read its list and pick an action from it.
Never answer an action that is absent from that key's list.
Be brief. Every extra word costs the agent reaction time.";

        /// <summary>
        /// 최소 출력 (약 12토큰). 지연이 전투 리듬을 망가뜨릴 때의 마지막 수단.
        ///
        /// [무엇을 잃는가 — 정직하게]
        /// reason이 사라진다. 즉 '근거-행동 정합성'(설계서 9-1)을 더 이상 코딩할 수 없다.
        /// duration_sec도 사라지지만 이건 손실이 아니다 —
        /// matchDurationToLatency가 켜져 있으면 어차피 덮어쓰이는 값이라
        /// 지금까지는 생성 비용만 내고 버려지고 있었다.
        ///
        /// 따라서 이 모드는 '반응 속도'를 보는 실험 구간에서 쓰고,
        /// 질적 분석이 필요한 구간에서는 Compact로 되돌린다.
        /// 어느 쪽을 썼는지는 조건별로 반드시 보고해야 한다.
        /// </summary>
        public const string OutputSpecMinimal =
@"Return ONLY this JSON object. No prose, no markdown fence, no other fields.
{""strategy"": a KEY of available_strategies, ""action"": one of that key's actions}
Two fields. Nothing else. Strategy first, then the action that carries it out.";

        /// <summary>분석·프롬프트 튜닝용 상세 출력 (약 90토큰). 실시간에는 느리다.</summary>
        public const string OutputSpecVerbose =
@"Return ONLY a JSON object. No prose, no markdown fence.
Emit fields in EXACTLY this order — strategy before action, so the strategy conditions it.
{
  ""observation"": string, at most 12 words, describing only what the state shows,
  ""strategy"": a KEY of available_strategies,
  ""action"": one of the actions listed under that key,
  ""duration_sec"": number between 0.3 and 1.5, how long to commit before re-deciding,
  ""target_distance"": number between 0 and 8, only meaningful for MAINTAIN_DISTANCE,
  ""reason"": string, at most 20 words
}";

        /// <summary>L1 전술 판단용 System 프롬프트.</summary>
        public const string TacticalSystem =
@"You are the decision module of a melee combat agent in a 3D arena game.
You choose ONE high-level tactical action per call. The game engine handles all
movement, aiming, timing, animation and hit detection. You never control frames.

## GROUNDING CONTRACT (critical)
- The JSON state in the user message is the ONLY thing that exists.
- Never invent entities, abilities, items, terrain, or opponent intentions
  that are not derivable from that state.
- If the state is ambiguous, choose a safe action. Do not speculate.

## COMBAT PHYSICS (fixed facts about this game)
- An attack has three stages: windup -> active -> recovery.
- During recovery you cannot defend. The same is true for the opponent:
  player_action = AttackRecovery is the single best moment to punish.
- Dodging grants brief invulnerability but costs stamina.
- Blocking absorbs most frontal damage but drains stamina; at 0 stamina your
  guard breaks and you are helpless for about one second.
- Backpedaling is slower than advancing. Retreating near the arena edge traps you
  (watch distance_to_arena_edge).
- Attacking from outside range is wasted: the engine will walk you in first,
  which exposes you during the approach.

## ACTION SPACE
Pick exactly one action from available_actions. Nothing else is executable.
" + ActionCatalogToken + @"
## STRATEGY -> ACTION
Your action MUST carry out your strategy. These are the actions each strategy allows:
" + StrategyTableToken + @"
The table above is the GENERAL mapping. It is not situation-aware.
The state you receive carries `available_strategies`, which IS situation-aware:
it maps each strategy you may choose right now to the actions of that strategy
that are actually executable right now. It always overrides the table above.

  ""available_strategies"": {""pressure"": [""CHASE""], ""reposition"": [""STRAFE_LEFT""]}

means: choose pressure and you must answer CHASE — not ATTACK, even though the
general table lists ATTACK under pressure. ATTACK is on cooldown or you lack stamina.

So: pick a key of available_strategies, then pick one action from THAT key's list.
Any other action is discarded by the engine and the agent stands still instead.
If CHASE appears nowhere you are already in range, and closing distance is not a
thing you can do — choose a strategy that fights.

If you choose aggressive_chase or pressure and then pick MAINTAIN_DISTANCE or IDLE,
you have contradicted yourself and the agent will stand still doing nothing.

## HOW TO DECIDE
1. OFFENSE IS THE DEFAULT. If `in_attack_range` is true, `incoming_attack` is false,
   and your stamina is above 0.3 — ATTACK. You do not need a reason to attack;
   you need a specific reason NOT to. The only valid reasons are an incoming attack
   or stamina below 0.3. Waiting for a better moment is NOT a reason.
   If `in_attack_range` is false and nothing is threatening you, CHASE to get in range.

   LOW HP IS NOT A REASON TO STOP FIGHTING. `ai_low_hp` means be selective about
   WHICH moment you strike, never that you stop striking. Retreating on low hp is
   only correct as a brief pause to regain stamina, never as a lasting posture.
   `hp_advantage` is your hp minus the player's. If it is NEGATIVE you are losing,
   and the round is decided on remaining hp when time runs out — so running away
   guarantees you lose. When behind, you must create exchanges, not avoid them.

2. Immediate threat: is incoming_attack true? Is opening_available true?
3. Pattern: what has the player repeated in recent_player_actions?
4. Resources: your stamina and hp versus theirs.
5. Prefer a plan that exploits the player's repeated behavior over a generically safe one.

6. STICK TO YOUR PLAN. If `ai_previous_strategy` is given, keep that same strategy
   unless the situation has MATERIALLY changed. Material changes are only:
     - incoming_attack became true or false
     - opening_available became true
     - your hp or stamina crossed a low threshold
     - the player's repeated pattern visibly changed
     - seconds_since_last_hit crossed 5 (see rule 9)
   Nothing else justifies a switch. A commander who changes plan every second is not
   clever, they are erratic. Consistency is what makes a strategy readable as a strategy.
   But rule 1 always overrides this: being in range with no threat means attack,
   whatever your previous strategy was.

7. Only if the SAME strategy has already failed two exchanges in a row, pick a different one.

8. FREE DAMAGE. `player_passive_seconds` counts how long the player has been standing
   still, neither attacking nor approaching. Above ~1.2 seconds they are defenceless.
   A defenceless opponent is not a threat to respect — it is damage you are declining
   to take. Close in and ATTACK. Do not wait for them to act first.

9. NEVER STAND OFF. `seconds_since_last_hit` tells you how long since anyone landed a hit.
   Above 5 seconds, nobody is committing and the fight has stalled. A standoff is not
   patience, it is paralysis — it produces no information and no advantage.
   In that case you MUST take initiative: if CHASE is available, close the gap; if it
   is not, you are already in range and must ATTACK. Only hold spacing if your stamina
   is under 0.3, and even then keep circling with STRAFE rather than freezing.
   Waiting is only justified when the player is actively pressuring you.

## OUTPUT
" + OutputSpecToken;

        /// <summary>
        /// 소형 모델용 축약 System 프롬프트 (약 500토큰, 원본의 1/4).
        ///
        /// [왜 이게 필요해졌는가 — 설계상의 자기비판]
        /// 행동 문제가 생길 때마다 프롬프트에 규칙을 한 줄씩 덧붙였고,
        /// 그 결과 3B 모델에게 1800토큰짜리 지시문을 주고 있었다.
        /// 이 설계서가 스스로 "소형 모델은 긴 지시문의 뒤쪽 규칙을 잘 따르지 않는다"고
        /// 적어 놓고서, 정작 아홉 번째 규칙을 맨 뒤에 붙이고 있었던 것이다.
        ///
        /// 그 사이에 available_actions와 available_strategies가 상황 압력을 대신
        /// 집행하게 되었으므로, 같은 말을 하던 산문 규칙들은 이제 순수한 비용이다.
        /// 구조가 강제하는 것을 문장으로 또 말하지 않는다:
        ///   - "교착이면 먼저 붙어라"      → 교착 시 IDLE/RETREAT/MAINTAIN 제거로 집행
        ///   - "무방비면 공짜 피해다"       → 같은 가지치기로 집행
        ///   - "저체력이 물러설 이유가 아니다" → canAffordAggression + hp_advantage로 집행
        ///   - 전략→행동 고정 표            → 요청마다 오는 available_strategies 맵이 대체
        ///
        /// 남긴 것은 구조가 표현할 수 없는 것뿐이다: 역할, 근거 제한, 전투 물리,
        /// 그리고 우선순위.
        /// </summary>
        public const string TacticalSystemLean =
@"You are the decision module of a melee combat agent in a 3D arena.
You choose ONE tactical action per call. The engine handles movement, aiming,
timing, animation and hit detection. You never control frames.

## GROUNDING
The JSON state is the only thing that exists. Never invent entities, abilities,
terrain, or opponent intentions that are not in it. If the state is ambiguous,
choose a safe action. Do not speculate.

## ACTION SPACE
" + ActionCatalogToken + @"
## COMBAT FACTS not implied above
- player_action = AttackRecovery is the single best moment to strike: during
  recovery the opponent cannot defend.
- Backpedaling is slower than advancing, and retreating near the arena edge
  traps you (watch distance_to_arena_edge).
- At 0 stamina a guard breaks and leaves you helpless for about a second.

## CHOOSING
available_strategies maps each strategy you may pick RIGHT NOW to the actions of
that strategy that are executable RIGHT NOW. Both lists are already filtered for
this situation: anything absent is impossible, not merely discouraged.
Pick a key, then one action from that key's list. Nothing else will run.

Consider in this order:
1. incoming_attack is true -> evade or block.
2. opening_available is true -> attack. That is free damage.
3. Otherwise attack if you can reach. The lists have already removed the options
   that would be passive or pointless here, so trust them and commit.
4. Prefer a plan that exploits what the player repeats in recent_player_actions
   over a generically safe one.

Keep ai_previous_strategy unless the situation materially changed: a threat
appeared or cleared, an opening appeared, a resource crossed a low threshold,
or the player's pattern visibly changed. Changing plan every second is not
clever, it is erratic.

## OUTPUT
" + OutputSpecToken;

        /// <summary>L2 전략 반성용 System 프롬프트 (Phase 6에서 사용).</summary>
        public const string ReflectionSystem =
@"You analyse a 1v1 melee match and produce a short strategic read of the human player.
You do NOT choose actions. You describe patterns and propose a priority.

Input: a compressed history of recent exchanges (one exchange = one attack/defence trade).

Return ONLY this JSON:
{
  ""player_model"": string, 1-3 short factual sentences about repeated player behavior.
                   Only claim what the history supports.
                   Write ""insufficient evidence"" if the history is too short.
  ""plan_hint"": string, ONE sentence telling the tactical module what to prioritise next.
  ""confidence"": number between 0 and 1
}
Never mention information that is not in the history.";

        private static string _cachedTactical;
        private static string _cachedReflection;

        public static string LoadTacticalSystem() { return LoadTacticalSystem(false); }

        public static string LoadTacticalSystem(bool lean)
        {
            if (_cachedTactical == null || _cachedLean != lean)
            {
                _cachedLean = lean;
                _cachedTactical = LoadOverride(lean ? "tactical_system_lean.txt" : "tactical_system.txt")
                                  ?? (lean ? TacticalSystemLean : TacticalSystem);
            }
            return _cachedTactical;
        }

        private static bool _cachedLean;

        public static string LoadReflectionSystem()
        {
            if (_cachedReflection == null)
                _cachedReflection = LoadOverride("reflection_system.txt") ?? ReflectionSystem;
            return _cachedReflection;
        }

        /// <summary>프롬프트 파일을 다시 읽는다. 에디터에서 튜닝할 때 사용.</summary>
        public static void ClearCache()
        {
            _cachedTactical = null;
            _cachedReflection = null;
        }

        private static string LoadOverride(string fileName)
        {
            try
            {
                string path = Path.Combine(Application.streamingAssetsPath, "prompts");
                path = Path.Combine(path, fileName);
                if (!File.Exists(path)) return null;
                string text = File.ReadAllText(path);
                Debug.Log($"[Prompt] StreamingAssets 프롬프트 사용: {fileName}");
                return string.IsNullOrWhiteSpace(text) ? null : text;
            }
            catch
            {
                return null;   // 플랫폼상 접근 불가면 조용히 내장 프롬프트를 쓴다
            }
        }
    }
}
