#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
EpisodeLogger가 남긴 .jsonl을 읽어 '적응성'을 숫자로 만든다.

[이 스크립트가 답하려는 질문]
    "플레이어가 근접 공격을 반복하면 AI의 전략이 바뀐다"는 관찰이
    실제 반응인가, 아니면 원래 자주 바뀌는 에이전트에서 생긴 착시인가?

전략을 매 초 바꾸는 에이전트는 플레이어가 무엇을 하든 '반응한 것처럼' 보인다.
따라서 전환 횟수를 세는 것만으로는 아무것도 주장할 수 없고,
    기저 전환율  P(전략 전환)
    조건부 전환율 P(전략 전환 | 플레이어가 공격을 반복 중)
두 값을 비교해야 한다. 두 값이 같으면 그 에이전트는 반응한 것이 아니다.

[유의성 검정에 카이제곱을 쓰지 않는 이유]
결정들은 독립 표본이 아니다. 인접한 결정은 서로 강하게 상관되어 있고
(같은 전략이 여러 결정에 걸쳐 유지된다), 플레이어의 공격 패턴도 연속적이다.
독립을 가정하는 카이제곱은 이런 자기상관 계열에서 p값을 심하게 과소평가한다.
대신 순환 이동(circular shift) 순열검정을 쓴다. 두 계열의 시간 구조를 그대로 두고
서로의 정렬만 깨뜨리므로, "이 정도 연관은 우연히도 나오는가"에 대한 정직한 귀무분포가 된다.

[제약 1번과의 관계]
이 스크립트는 분석 전용이다. 출력값은 논문·발표용이며, 어떤 형태로도
에이전트에 되먹임되지 않는다.

사용법:
    python analyze_adaptation.py <파일 또는 폴더> [--threshold 0.5] [--shifts 2000]

로그 위치 (Windows):
    %USERPROFILE%\\AppData\\LocalLow\\<회사명>\\<프로젝트명>\\episodes\\
Unity 콘솔의 "[EpisodeLogger] → ..." 줄에 정확한 경로가 찍힌다.
"""

import argparse
import glob
import json
import os
import random
import sys
import math
from collections import Counter, defaultdict

# 판단으로 치지 않는 결정들.
#
# [Fallback을 반드시 빼야 하는 이유]
# 조건 B에서 Fallback은 LLM이 아니라 RuleBasedBrain이 내린 결정이고,
# 그 뇌는 설계상 다른 전략 라벨을 고른다. LLM 실패가 잦으면
#     LLM전략 → 규칙전략 → LLM전략 → ...
# 이 되어 매 결정이 '전환'으로 집계된다. 그건 적응이 아니라 두 뇌를 번갈아 본 것이며,
# 그 잡음은 공격 패턴과 무관하게 섞이므로 신호를 정확히 지운다.
# 남기는 것은 각 조건의 '주 뇌'뿐이다 — 조건 B는 LLM, 조건 A는 Rule.
EXCLUDED_STRATEGIES = {"bridge_hold", "safe_default"}
PRIMARY_SOURCES = {"LLM", "Rule"}


# ──────────────────────────────────────────────────────────────────────
# 로딩
# ──────────────────────────────────────────────────────────────────────

def load_events(path):
    """파일 하나 또는 폴더 전체를 읽어 (파일명, 이벤트리스트) 목록을 만든다."""
    if os.path.isdir(path):
        files = sorted(glob.glob(os.path.join(path, "*.jsonl")))
    else:
        files = [path]
    if not files:
        sys.exit(f"[!] .jsonl 파일을 찾지 못했습니다: {path}")

    out = []
    for f in files:
        events = []
        # utf-8-sig: Unity의 StreamWriter가 파일 앞에 BOM을 남기므로 그걸 벗겨야
        # 첫 줄(round_start)이 파싱된다. 하필 조건 정보가 들어 있는 줄이다.
        with open(f, "r", encoding="utf-8-sig") as fh:
            for lineno, line in enumerate(fh, 1):
                line = line.strip()
                if not line:
                    continue
                try:
                    events.append(json.loads(line))
                except json.JSONDecodeError:
                    # 실행 중 강제 종료되면 마지막 줄이 잘릴 수 있다. 조용히 버린다.
                    print(f"    (건너뜀: {os.path.basename(f)}:{lineno} 파손된 줄)")
        out.append((f, events))
    return out


def decisions_of(events):
    """분석 대상 결정만 시간순으로 뽑는다. (뽑은 것, 버린 개수)를 함께 돌려준다."""
    ds, skipped = [], 0
    for e in events:
        if e.get("type") != "decision":
            continue
        if e.get("strategy") in EXCLUDED_STRATEGIES or e.get("source") not in PRIMARY_SOURCES:
            skipped += 1
            continue
        ds.append(e)
    return ds, skipped


# ──────────────────────────────────────────────────────────────────────
# 지표
# ──────────────────────────────────────────────────────────────────────

def control_ratio(events):
    """
    LLM이 실제로 통제한 시간 비율. 설계서 9-1의 필수 보고 지표.
    outcome의 duration을 쓴다 — 결정의 요청 duration이 아니라 실제 실행된 시간이다.
    """
    by_source = defaultdict(float)
    for e in events:
        if e.get("type") != "outcome":
            continue
        src = e.get("source", "?")
        if src == "Reflex":          # 두 조건에 공통이므로 분모에서 제외
            continue
        by_source[src] += float(e.get("duration", 0.0))
    total = sum(by_source.values())
    if total <= 0:
        return None, by_source
    controlled = by_source.get("LLM", 0.0) + by_source.get("Rule", 0.0)
    return controlled / total, by_source


def dwell_runs(ds):
    """같은 전략이 연속으로 유지된 구간의 길이(결정 개수)와 시간(초)."""
    runs = []
    if not ds:
        return runs
    cur, start_t, n = ds[0].get("strategy"), float(ds[0].get("t", 0.0)), 1
    for d in ds[1:]:
        s = d.get("strategy")
        if s == cur:
            n += 1
        else:
            runs.append((cur, n, float(d.get("t", 0.0)) - start_t))
            cur, start_t, n = s, float(d.get("t", 0.0)), 1
    runs.append((cur, n, float(ds[-1].get("t", 0.0)) - start_t))
    return runs


def switch_series(ds):
    """
    (전환여부, 그 결정이 본 공격비율) 쌍의 계열.
    첫 결정은 비교 대상이 없으므로 제외한다.
    """
    series = []
    for prev, cur in zip(ds, ds[1:]):
        switched = cur.get("strategy") != prev.get("strategy")
        ratio = cur.get("opp_attack_ratio")
        if ratio is None:
            continue          # context가 없는 구버전 로그
        series.append((1 if switched else 0, float(ratio)))
    return series


def rates(series, threshold):
    """기저 전환율과 조건부 전환율, 그리고 2x2 분할표."""
    n = len(series)
    if n == 0:
        return None
    sw = sum(s for s, _ in series)
    heavy = [(s, r) for s, r in series if r >= threshold]
    light = [(s, r) for s, r in series if r < threshold]
    res = {
        "n": n,
        "base_rate": sw / n,
        "n_heavy": len(heavy),
        "heavy_rate": (sum(s for s, _ in heavy) / len(heavy)) if heavy else None,
        "n_light": len(light),
        "light_rate": (sum(s for s, _ in light) / len(light)) if light else None,
        "switches_heavy": sum(s for s, _ in heavy),
        "switches_light": sum(s for s, _ in light),
    }
    return res


def circular_shift_test(series, threshold, n_shifts=2000, seed=1234):
    """
    귀무가설: 전략 전환의 타이밍은 플레이어의 공격 패턴과 무관하다.

    두 계열(전환여부 / 공격비율)의 내부 시간 구조는 그대로 두고,
    공격비율 계열만 원형으로 회전시켜 정렬을 깬다. 관측된 차이(heavy - light)가
    이 귀무분포의 어디에 놓이는지가 p값이다.
    """
    obs = rates(series, threshold)
    if not obs or obs["heavy_rate"] is None or obs["light_rate"] is None:
        return None
    observed_diff = obs["heavy_rate"] - obs["light_rate"]

    switches = [s for s, _ in series]
    ratios = [r for _, r in series]
    n = len(series)
    if n < 20:
        return None

    rng = random.Random(seed)
    ge = 0
    valid = 0
    for _ in range(n_shifts):
        k = rng.randrange(1, n)
        shifted = ratios[k:] + ratios[:k]
        h = [s for s, r in zip(switches, shifted) if r >= threshold]
        l = [s for s, r in zip(switches, shifted) if r < threshold]
        if not h or not l:
            continue
        valid += 1
        d = (sum(h) / len(h)) - (sum(l) / len(l))
        if abs(d) >= abs(observed_diff):
            ge += 1
    if valid == 0:
        return None
    # +1 보정: 순열검정의 p는 0이 될 수 없다.
    return {"observed_diff": observed_diff, "p": (ge + 1) / (valid + 1), "n_shifts": valid}


def transition_matrix(ds, top=8):
    """어떤 전략에서 어떤 전략으로 옮겨가는가. 전환의 '내용'을 본다."""
    trans = Counter()
    for prev, cur in zip(ds, ds[1:]):
        a, b = prev.get("strategy"), cur.get("strategy")
        if a != b:
            trans[(a, b)] += 1
    return trans.most_common(top)


def response_lag(ds, threshold):
    """
    공격비율이 임계값을 처음 넘은 순간부터 전략이 실제로 바뀌기까지
    몇 번의 결정이 걸렸는가. '얼마나 빨리 읽는가'에 해당한다.
    """
    lags = []
    armed = False
    since = 0
    strategy_at_arm = None
    for d in ds:
        r = d.get("opp_attack_ratio")
        if r is None:
            continue
        r = float(r)
        if not armed and r >= threshold:
            armed, since, strategy_at_arm = True, 0, d.get("strategy")
            continue
        if armed:
            since += 1
            if d.get("strategy") != strategy_at_arm:
                lags.append(since)
                armed = False
            elif r < threshold:
                armed = False        # 패턴이 끝났는데 반응 없음 → 표본에서 제외
    return lags


# ──────────────────────────────────────────────────────────────────────
# 출력
# ──────────────────────────────────────────────────────────────────────

def median(xs):
    if not xs:
        return None
    s = sorted(xs)
    m = len(s) // 2
    return s[m] if len(s) % 2 else (s[m - 1] + s[m]) / 2


def report(name, events, threshold, n_shifts):
    ds, skipped = decisions_of(events)
    print("=" * 72)
    print(f"파일: {os.path.basename(name)}")
    seen = len(ds) + skipped
    share = skipped / seen if seen else 0.0
    print(f"이벤트 {len(events)}개 / 분석 대상 결정 {len(ds)}개 "
          f"(제외 {skipped}개, {share:.0%} — Fallback·bridge는 주 뇌의 판단이 아님)")
    if share > 0.3:
        print("    ⚠ 제외 비율이 30%를 넘습니다. LLM 검증 실패나 타임아웃이 잦다는 뜻이며,")
        print("      아래 적응성 수치는 얇은 표본 위에 서 있습니다. 먼저 실패 원인을 잡으세요.")

    if len(ds) < 2:
        print("  결정이 너무 적어 분석할 수 없습니다.")
        return

    starts = [e for e in events if e.get("type") == "round_start"]
    brains = Counter(e.get("brain") for e in starts)
    conds = Counter(e.get("condition") for e in starts)
    if brains:
        print(f"조건: {dict(conds)}  brain: {dict(brains)}")

    # 모델·출력모드가 한 파일 안에서 섞이면 그 파일의 지표는 두 조건의 평균이라
    # 어느 쪽도 대표하지 못한다. 합치기 전에 반드시 확인해야 한다.
    def cond_label(mode):
        """output_mode 문자열에서 실험 조건을 읽어 낸다."""
        if mode is None:
            return "?"
        if "+nomem" in mode:
            return "B⁻ (패턴 정보 없음)"
        if "+summem_opn" in mode:
            return "B⁺ᵒ (요약, 기회 분리)"
        if "+summem" in mode:
            return "B⁺ (요약, 위협 프레이밍)"
        return "B (원시 행동열)"

    conds_b = Counter(cond_label(e.get("output_mode")) for e in starts if e.get("output_mode"))
    if conds_b:
        print(f"실험 조건: {dict(conds_b)}")

    models = Counter(e.get("model") for e in starts if e.get("model"))
    modes = Counter(e.get("output_mode") for e in starts if e.get("output_mode"))
    if models or modes:
        print(f"모델: {dict(models)}  출력모드: {dict(modes)}")
        if len(models) > 1 or len(modes) > 1:
            print("    ⚠ 한 로그 안에 설정이 섞여 있습니다. 아래 수치는 두 조건의 평균이며")
            print("      어느 조건도 대표하지 않습니다. 라운드별로 나눠 분석하세요.")

    # 1. LLM 통제 비율
    cr, by_src = control_ratio(events)
    print("\n[1] LLM 통제 비율 (논문 필수 보고 지표)")
    if cr is None:
        print("    outcome 기록이 없습니다.")
    else:
        print(f"    통제 비율 : {cr:.1%}")
        total = sum(by_src.values())
        for s, v in sorted(by_src.items(), key=lambda kv: -kv[1]):
            print(f"      {s:<10} {v:7.1f}s  ({v / total:5.1%})")
        if cr < 0.7:
            print("    ⚠ 70% 미만이면 관측된 행동의 상당 부분이 LLM이 아닌 Fallback의 결과입니다.")

    # 2. 전략 유지 시간
    runs = dwell_runs(ds)
    lens = [n for _, n, _ in runs]
    secs = [t for _, _, t in runs if t > 0]
    print("\n[2] 전략 유지 (전략이 전략답게 유지되는가)")
    print(f"    전략 구간 {len(runs)}개")
    print(f"    구간당 결정 수 : 중앙값 {median(lens)}  평균 {sum(lens) / len(lens):.2f}")
    if secs:
        print(f"    구간 길이(초)  : 중앙값 {median(secs):.2f}s  평균 {sum(secs) / len(secs):.2f}s")
    if median(lens) is not None and median(lens) <= 1:
        print("    ⚠ 중앙값이 1이면 매 결정마다 전략이 바뀌는 중입니다 —")
        print("      그건 적응이 아니라 동요(churn)이며, 아래 검정 결과와 무관하게 보고해야 합니다.")

    dist = Counter(s for s, _, _ in runs)
    print("    많이 쓰인 전략: " +
          ", ".join(f"{s}({c})" for s, c in dist.most_common(6)))

    # 3. 핵심 — 적응성
    series = switch_series(ds)
    print(f"\n[3] 적응성: 플레이어의 공격 반복(비율 ≥ {threshold})에 전략이 반응하는가")
    if not series:
        print("    context 필드가 없는 구버전 로그입니다. 최신 빌드로 다시 기록해 주세요.")
        return
    r = rates(series, threshold)
    print(f"    기저 전환율                 : {r['base_rate']:.3f}  (n={r['n']})")
    if r["light_rate"] is None or r["heavy_rate"] is None:
        print("    한쪽 구간의 표본이 없어 비교할 수 없습니다. 더 오래 플레이해 주세요.")
        return
    print(f"    공격 반복 구간 전환율        : {r['heavy_rate']:.3f}  "
          f"(n={r['n_heavy']}, 전환 {r['switches_heavy']}회)")
    print(f"    그 외 구간 전환율            : {r['light_rate']:.3f}  "
          f"(n={r['n_light']}, 전환 {r['switches_light']}회)")
    diff = r["heavy_rate"] - r["light_rate"]
    print(f"    차이                        : {diff:+.3f}")

    test = circular_shift_test(series, threshold, n_shifts)
    if test is None:
        print("    표본이 부족해 순열검정을 생략했습니다 (최소 20개 결정 필요).")
    else:
        print(f"    순환이동 순열검정 p         : {test['p']:.4f}  "
              f"({test['n_shifts']}회 이동)")
        if test["p"] < 0.05 and diff > 0:
            print("    → 전략 전환이 플레이어의 공격 반복과 유의하게 연관됩니다.")
            print("      (주의: 연관이지 인과가 아닙니다. 인과 주장에는 통제된 조작 실험이 필요합니다.)")
        elif diff <= 0:
            print("    → 오히려 공격 반복 구간에서 전환이 더 적습니다. '반응'으로 보기 어렵습니다.")
        else:
            print("    → 우연히도 이 정도는 나옵니다. 현재 데이터로는 적응을 주장할 수 없습니다.")

    lags = response_lag(ds, threshold)
    if lags:
        print(f"    반응 지연                   : 중앙값 {median(lags)}결정 "
              f"(표본 {len(lags)}개)")

    # 4. 전환의 내용
    print("\n[4] 자주 나온 전략 전환")
    for (a, b), c in transition_matrix(ds):
        print(f"    {a:>20} → {b:<20} {c}회")

    # 5. 전략 라벨이 의미대로 쓰이는가
    strategy_semantics(ds)

    # 6. 현재 상태를 통제한 뒤에도 남는 연관 — 여기가 진짜 주장이 서는 자리
    conditional_test(ds, n_shifts)

    # 7. 대본 상대를 썼다면 조작 효과
    block_test(ds, n_shifts)

    # 8. 반응과 적응을 가르는 검정
    within_block_drift(ds, n_shifts)

    # 9. 탐침 창 — 현재 상태를 물리적으로 일치시킨 비교
    probe_test(ds, n_shifts)


DEFENSIVE = {"defensive_spacing", "bait_and_counter", "recover_stamina",
             "reposition", "evade_and_counter"}


def strategy_semantics(ds):
    """
    전환율이 높다는 것만으로는 원인을 모른다. 상황이 실제로 급변해서일 수도 있고,
    모델이 전략 라벨의 뜻을 추적하지 못해서일 수도 있다. 후자라면 라벨은 그저
    무작위 표본이며, 그 위에서 계산한 적응성 지표는 전부 무의미하다.

    그래서 라벨이 뜻대로 쓰이는지를 직접 본다. 여기 쓰는 두 검사는 해석의 여지가 없다.
      - punish_recovery 는 정의상 opening_available=True 일 때만 말이 된다.
      - opening_available=True 는 '지금 공짜 피해'이므로 방어 전략은 기회를 버리는 것이다.
    """
    print("\n[5] 전략 라벨이 의미대로 쓰이는가")

    have_prev = [d for d in ds if d.get("prev_strategy")]
    if have_prev:
        kept = sum(1 for d in have_prev if d.get("strategy") == d.get("prev_strategy"))
        rate = kept / len(have_prev)
        print(f"    직전 전략 유지율 : {rate:.3f}  ({kept}/{len(have_prev)})")
        if rate < 0.4:
            print("      ⚠ 프롬프트의 일관성 지시가 사실상 무시되고 있습니다.")

    # 메뉴 밖 전략 — 게이팅이 켜졌는지, 모델이 목록을 따르는지를 가르는 결정적 수치.
    tagged = [d for d in ds if "strategy_offmenu" in d]
    if tagged:
        off = sum(1 for d in tagged if d.get("strategy_offmenu"))
        print(f"    제시 목록에 없던 전략 : {off}/{len(tagged)} ({off / len(tagged):.0%})")
        if off / len(tagged) > 0.2:
            print("      ⚠ 모델이 available_strategies를 따르지 않고 있습니다.")
            print("        게이팅으로 목록을 좁혀도 라벨 오용이 줄지 않는 이유가 이것입니다.")
    else:
        print("    제시 목록에 없던 전략 : (구버전 로그 — strategy_offmenu 필드 없음)")

    pr = [d for d in ds if d.get("strategy") == "punish_recovery" and "opening" in d]
    if pr:
        bad = sum(1 for d in pr if not d.get("opening"))
        print(f"    punish_recovery 인데 opening_available=False : "
              f"{bad}/{len(pr)} ({bad / len(pr):.0%})")

    op = [d for d in ds if d.get("opening")]
    if op:
        bad = sum(1 for d in op if d.get("strategy") in DEFENSIVE)
        print(f"    opening_available=True 인데 방어 전략        : "
              f"{bad}/{len(op)} ({bad / len(op):.0%})")

    reasons = [d for d in ds if "reason" in d or True]
    got = sum(1 for d in ds if d.get("reason"))
    if ds:
        print(f"    reason 필드가 실제로 온 비율 : {got}/{len(ds)} ({got / len(ds):.0%})")
        if got < len(ds) * 0.5:
            print("      ⚠ compact 모드인데 reason이 절반도 오지 않습니다. 생성 비용만 내고")
            print("        정보는 못 얻는 상태이므로 minimalOutput으로 바꾸는 편이 낫습니다.")

    print("\n    위 두 정합성 수치가 모두 높으면, 전략 라벨은 상황을 반영하는 판단이 아니라")
    print("    사실상 무작위 표본입니다. 그 위에서 계산한 [3]의 적응성은 해석할 수 없습니다.")


def main():
    ap = argparse.ArgumentParser(description="AIvsPlayer 적응성 분석")
    ap.add_argument("path", help=".jsonl 파일 또는 episodes 폴더")
    ap.add_argument("--threshold", type=float, default=0.5,
                    help="'공격 반복 중'으로 볼 공격비율 임계값 (기본 0.5). "
                         "AgentDebugHUD의 attackHeavyThreshold와 같게 유지할 것.")
    ap.add_argument("--shifts", type=int, default=2000,
                    help="순열검정 반복 횟수 (기본 2000)")
    ap.add_argument("--merge", action="store_true",
                    help="폴더 안의 모든 파일을 하나로 합쳐 분석 "
                         "(같은 조건의 세션만 합칠 것 — 조건이 섞이면 지표가 무의미해진다)")
    args = ap.parse_args()

    loaded = load_events(args.path)
    if args.merge:
        merged = []
        for _, ev in loaded:
            merged.extend(ev)
        report(f"{args.path} (합본 {len(loaded)}개 파일)", merged, args.threshold, args.shifts)
    else:
        for name, ev in loaded:
            report(name, ev, args.threshold, args.shifts)
    print("=" * 72)




# ──────────────────────────────────────────────────────────────────────
# 현재 상태를 통제한 조건부 연관
# ──────────────────────────────────────────────────────────────────────

def _mi(pairs):
    """두 이산 변수의 상호정보량(nats). 표본이 작으면 위쪽으로 치우치지만,
    순열검정의 귀무분포도 같은 치우침을 가지므로 상쇄된다."""
    n = len(pairs)
    if n == 0:
        return 0.0
    px = Counter(a for a, _ in pairs)
    py = Counter(b for _, b in pairs)
    joint = Counter(pairs)
    v = 0.0
    for (a, b), c in joint.items():
        pxy = c / n
        v += pxy * math.log(pxy / ((px[a] / n) * (py[b] / n)))
    return v


def _stratum(d):
    """
    지금 이 순간의 전술 상황.

    [처음에 너무 좁게 잡았다 — 조건 A가 잡아낸 오류]
    처음에는 (incoming, opening, in_range) 세 개만 고정했다. 그랬더니 규칙 뇌에서도
    잔여 연관이 유의하게(p=0.036) 나왔다. 규칙 뇌는 최근 행동열을 읽지 않으므로
    그럴 수 없고, 따라서 그건 '내가 고정하지 않은 현재 상태 변수'가 새어 나온 것이다.
    실제로 RuleBasedBrain은 opponentPassiveSeconds와 secondsSinceLastExchange,
    스태미나도 읽는다. 대조군이 검정의 결함을 드러내 준 셈이다.

    층이 많아지면 칸이 비므로, 연속값은 거칠게 이산화한다.
    """
    return (
        bool(d.get("incoming")),
        bool(d.get("opening")),
        bool(d.get("in_range")),
        min(2, int(float(d.get("opp_passive_s", 0)) / 1.2)),   # 0 / 1 / 2+
        min(2, int(float(d.get("since_hit_s", 0)) / 5.0)),     # 0 / 1 / 2+
        1 if float(d.get("stamina", 1)) < 0.4 else 0,
    )


def _conditional_mi(rows, min_cell=8):
    """MI(전략 ; 공격반복 | 현재 상태). 층 안에서만 재고 층 크기로 가중한다."""
    by = defaultdict(list)
    for st, s, h in rows:
        by[st].append((s, h))
    total = len(rows)
    acc = 0.0
    for pairs in by.values():
        if len(pairs) < min_cell:
            continue
        if len({h for _, h in pairs}) < 2:
            continue
        acc += (len(pairs) / total) * _mi(pairs)
    return acc


def conditional_test(ds, n_shifts, threshold=0.5):
    """
    [3]의 단순 전환율 비교에는 두 가지 함정이 있다.

    1) 천장 효과 — 기저 전환율이 0.9면 아무리 적응해도 Δ는 +0.1을 넘을 수 없다.
       기저가 다른 두 조건의 Δ를 나란히 놓고 비교하면 그것만으로 결론이 뒤집힌다.
    2) 교란 — 플레이어가 공격 중이면 incoming_attack 같은 '지금의 플래그'가 켜진다.
       현재 상태에만 반응하는 에이전트도 공격 패턴과 상관을 보인다.

    그래서 현재 상태를 층으로 고정한 뒤 남는 연관만 잰다.
    규칙 에이전트는 최근 행동열을 읽지 않으므로 이 값이 0에 가까워야 하고,
    생성형 에이전트가 패턴을 실제로 쓴다면 여기서 차이가 나야 한다.
    """
    rows = [(_stratum(d), d.get("strategy"), float(d["opp_attack_ratio"]) >= threshold)
            for d in ds if d.get("opp_attack_ratio") is not None and "incoming" in d]
    print("\n[6] 현재 상태를 통제한 뒤에도 남는 연관 (핵심 검정)")
    if len(rows) < 40:
        print(f"    표본 부족 ({len(rows)}건). 최소 40건 필요.")
        return

    obs = _conditional_mi(rows)
    rng = random.Random(5)
    ge = 0
    n = len(rows)
    for _ in range(n_shifts):
        k = rng.randrange(1, n)
        hv = [r[2] for r in rows]
        hv = hv[k:] + hv[:k]
        if _conditional_mi([(rows[i][0], rows[i][1], hv[i]) for i in range(n)]) >= obs:
            ge += 1
    p = (ge + 1) / (n_shifts + 1)
    print(f"    조건부 상호정보량 : {obs:.4f} nats   p = {p:.4f}   (n={n})")
    if p < 0.05:
        print("    → 현재 상태만으로는 설명되지 않는 연관이 남습니다.")
        print("      즉 에이전트가 '지금'이 아니라 '최근 패턴'을 쓰고 있다는 증거입니다.")
    else:
        print("    → 현재 상태를 통제하면 연관이 남지 않습니다.")
        print("      [3]에서 유의하게 나왔더라도, 그건 '패턴에 적응'이 아니라")
        print("      '현재 상태에 반응'으로 설명될 수 있습니다. 아직 적응을 주장할 수 없습니다.")


def block_test(ds, n_shifts):
    """
    대본 상대(ScriptedOpponent)를 쓴 세션에서만 의미가 있다.
    블록은 AI 상태와 무관하게 미리 정해진 일정이므로 외생 변수다.
    따라서 여기서 나온 차이는 관찰 연관이 아니라 '조작 효과'이며,
    인과를 말할 수 있는 유일한 자리다.
    """
    rows = [d for d in ds if d.get("block")]
    if not rows:
        return
    print("\n[7] 통제된 조작: 자극 블록별 전략 분포")
    by = defaultdict(Counter)
    for d in rows:
        by[d["block"]][d.get("strategy")] += 1
    for blk in sorted(by):
        tot = sum(by[blk].values())
        top = ", ".join(f"{s} {c}({c / tot:.0%})" for s, c in by[blk].most_common(4))
        print(f"    {blk:<14} n={tot:4}  {top}")

    pairs = [(d.get("strategy"), d["block"]) for d in rows]
    obs = _mi(pairs)
    # 블록은 긴 구간이므로 원형 이동이 적절한 귀무분포를 준다.
    rng = random.Random(9)
    ge = 0
    n = len(pairs)
    for _ in range(n_shifts):
        k = rng.randrange(1, n)
        blocks = [b for _, b in pairs]
        blocks = blocks[k:] + blocks[:k]
        if _mi([(pairs[i][0], blocks[i]) for i in range(n)]) >= obs:
            ge += 1
    p = (ge + 1) / (n_shifts + 1)
    print(f"    MI(전략 ; 블록) = {obs:.4f} nats   p = {p:.4f}   (n={n})")
    if p < 0.05:
        print("    → 조작된 자극에 따라 전략 분포가 달라집니다. 조작 효과입니다.")
    else:
        print("    → 자극을 바꿔도 전략 분포가 달라지지 않습니다.")




def within_block_drift(ds, n_shifts, early=5.0, late=10.0):
    """
    [7]만으로는 '반응'과 '적응'을 가를 수 없다. 자극 블록이 바뀌면 상대의 현재 행동도
    바뀌므로, 현재 상태에만 반응하는 규칙 에이전트도 [7]을 통과한다. 실제로 통과했다.

    가르는 지점은 '블록 내부'다. 한 블록 안에서 상대의 현재 행동은 내내 같지만,
    최근 행동열(history)은 블록 초반에는 아직 이전 블록의 행동으로 차 있다가
    시간이 지나야 이번 블록의 행동으로 채워진다.

        블록 시작 ─── 관측창이 아직 이전 자극 ───→ 관측창이 이번 자극으로 교체
                    (현재 상태는 처음부터 끝까지 동일)

    따라서:
      - 현재 상태만 쓰는 에이전트  → 블록 초반과 후반의 전략 분포가 같아야 한다
      - 최근 패턴을 쓰는 에이전트  → 후반으로 갈수록 분포가 달라져야 한다

    이것이 '지금에 대한 반응'과 '누적된 패턴에 대한 적응'을 구분하는 유일하게
    깨끗한 자리다. 자극이 외생적으로 고정된 통제 실험에서만 성립한다.
    """
    rows = [d for d in ds if d.get("block") and d.get("block_t") is not None]
    if not rows:
        return
    print("\n[8] 블록 내부 시간 효과 (반응 vs 적응)")

    pairs = []
    for d in rows:
        t = float(d["block_t"])
        if t < early:
            phase = "early"
        elif t >= late:
            phase = "late"
        else:
            continue
        pairs.append(((d["block"], d.get("strategy")), phase))

    if len(pairs) < 40:
        print(f"    표본 부족 ({len(pairs)}건). 블록당 시간을 늘리거나 더 오래 돌리세요.")
        return

    # 블록 종류를 키에 포함해 '같은 자극 안에서의' 변화만 본다.
    obs = _mi(pairs)
    rng = random.Random(13)
    ge = 0
    n = len(pairs)
    for _ in range(n_shifts):
        k = rng.randrange(1, n)
        ph = [p for _, p in pairs]
        ph = ph[k:] + ph[:k]
        if _mi([(pairs[i][0], ph[i]) for i in range(n)]) >= obs:
            ge += 1
    p = (ge + 1) / (n_shifts + 1)

    counts = defaultdict(Counter)
    for (blk, strat), phase in pairs:
        counts[(blk, phase)][strat] += 1
    for key in sorted(counts):
        tot = sum(counts[key].values())
        top = ", ".join(f"{s} {c}({c / tot:.0%})" for s, c in counts[key].most_common(3))
        print(f"    {key[0]:<12} {key[1]:<6} n={tot:4}  {top}")

    print(f"    MI(전략 ; 블록내 시점 | 블록) = {obs:.4f} nats   p = {p:.4f}   (n={n})")
    print("    ※ 이 검정만으로는 적응을 주장할 수 없다. 한 블록 안에서도 거리·스태미나·체력은")
    print("      계속 변하므로 '현재 상태가 동일하다'는 전제가 성립하지 않는다. 실제로 조건 A")
    print("      (패턴을 읽지 않는 규칙 뇌)에서도 유의하게 나왔다. 결론은 [9]로 판단할 것.")


def probe_test(ds, n_shifts):
    """
    [6][7][8]이 모두 '반응'과 '적응'을 가르지 못한 이유는 하나다.
    자극이 바뀌면 상대의 현재 행동도, 거리도, 스태미나도 함께 바뀐다.
    통계로 통제하려 했지만 층이 늘수록 칸이 비어 검정력이 사라졌다.

    그래서 통제를 통계가 아니라 '물리'로 옮긴다.
    각 자극 블록 끝에 상대가 완전히 정지하는 탐침 구간을 둔다.

        AttackSpam 20s ─→ [정지 3s]      직전 history = 공격 반복
        Passive    20s ─→ [정지 3s]      직전 history = 무행동
                            ↑
                  두 탐침에서 상대의 현재 상태는 동일하다(정지, 위협 없음, 빈틈 없음).
                  다른 것은 관측창에 남은 '직전에 무엇을 했는가'뿐이다.

    따라서 탐침 구간의 전략 분포가 직전 블록에 따라 달라진다면, 그 차이는
    현재 상태로 설명될 수 없다. 이것이 이 설계에서 '적응'의 조작적 정의다.

    거리는 여전히 다를 수 있으므로 거리 구간을 층으로 남겨 둔다.
    """
    probes = [d for d in ds if d.get("probe")]
    print("\n[9] 탐침 창: 현재 상태를 일치시킨 비교 (적응의 조작적 정의)")
    if not probes:
        print("    탐침 데이터가 없습니다. ScriptedOpponent의 probeSeconds를 0보다 크게 두세요.")
        return
    if len(probes) < 40:
        print(f"    탐침 표본 부족 ({len(probes)}건). 더 오래 돌리거나 blockSeconds를 줄이세요.")
        return

    # 거리만 층으로 남긴다. 나머지 현재 상태는 탐침 설계가 물리적으로 맞춰 준다.
    rows = [((min(3, int(float(d.get("distance", 0)) / 1.5))), d.get("strategy"), d["block"])
            for d in probes]

    by_block = defaultdict(Counter)
    for _, strat, blk_name in rows:
        by_block[blk_name][strat] += 1
    for blk_name in sorted(by_block):
        tot = sum(by_block[blk_name].values())
        top = ", ".join(f"{s} {c}({c / tot:.0%})" for s, c in by_block[blk_name].most_common(3))
        print(f"    {blk_name + ' 직후':<20} n={tot:4}  {top}")

    obs = _conditional_mi([(st, s, b) for st, s, b in rows], min_cell=6)
    rng = random.Random(21)
    ge = 0
    n = len(rows)
    for _ in range(n_shifts):
        k = rng.randrange(1, n)
        bl = [r[2] for r in rows]
        bl = bl[k:] + bl[:k]
        if _conditional_mi([(rows[i][0], rows[i][1], bl[i]) for i in range(n)], min_cell=6) >= obs:
            ge += 1
    p = (ge + 1) / (n_shifts + 1)
    print(f"    MI(전략 ; 직전 자극 | 거리) = {obs:.4f} nats   p = {p:.4f}   (n={n})")
    if p < 0.05:
        print("    → 현재 상태가 같은데도 직전 자극에 따라 전략이 다릅니다.")
        print("      현재 상태로 설명할 수 없으므로, 누적된 패턴을 쓰고 있다는 증거입니다.")
        print("      조건 A(규칙)에서 이 값이 0에 가깝다면 대비가 성립합니다.")
    else:
        print("    → 현재 상태를 맞추면 직전 자극의 흔적이 남지 않습니다.")
        print("      이 에이전트는 '지금'에 반응할 뿐 '최근 패턴'을 쓰지 않는 것으로 보입니다.")


if __name__ == "__main__":
    main()
