#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
조건 간 비교 (B / B⁻ / B⁺ / B⁺ᵒ).

[왜 라운드 단위 순열인가]
결정은 자기상관이 심하다. 한 결정을 독립 표본으로 보고 카이제곱을 돌리면
p가 심하게 과소평가된다. 반면 '라운드'는 서로 다른 스크립트 블록 순서로
독립 시작되므로 교환 가능(exchangeable) 단위로 볼 수 있다.
그래서 조건 라벨을 라운드 단위로 섞어 귀무분포를 만든다.
"""

import json
import glob
import os
import random
import argparse
from collections import Counter, defaultdict

MODE_TO_COND = {
    "compact+lean":             "B",
    "compact+lean+nomem":       "B-",
    "compact+lean+summem":      "B+",
    "compact+lean+summem_opn":  "B+o",
}

COND_LABEL = {
    "B":   "B  (원시 행동열)",
    "B-":  "B⁻ (기억 제거)",
    "B+":  "B⁺ (요약)",
    "B+o": "B⁺ᵒ(요약, 기회 분리)",
}

ORDER = ["B-", "B", "B+", "B+o"]


# ──────────────────────────────────────────────────────────────
# 로딩
# ──────────────────────────────────────────────────────────────

def load_rounds(paths, outcomes=None):
    """조건 → [라운드]; 라운드 = LLM 결정 리스트. 부수적으로 전체 결정도 센다.

    outcomes가 주어지면 조건 → [라운드 성과] 도 채운다.
    성과는 라운드를 단위로 모은다 — 대본 상대는 라운드마다 블록 순서를
    다시 섞어 시작하므로, 라운드가 교환 가능한 최소 단위다.
    """
    rounds = defaultdict(list)
    meta = defaultdict(lambda: {"all": 0, "llm": 0, "fallback": 0, "rule": 0, "files": set()})
    for p in sorted(paths):
        cond = None
        cur = None
        oc = None
        for line in open(p, encoding="utf-8-sig"):
            line = line.strip()
            if not line:
                continue
            try:
                o = json.loads(line)
            except ValueError:
                continue
            t = o.get("type")
            if t == "round_start":
                mode = o.get("output_mode")
                cond = MODE_TO_COND.get(mode)
                if cond is None:
                    cur = None
                    continue
                meta[cond]["files"].add(os.path.basename(p))
                cur = []
                rounds[cond].append(cur)
                if outcomes is not None:
                    oc = {"dealt": 0.0, "taken": 0.0, "dur": 0.0, "winner": None}
                    outcomes[cond].append(oc)
            elif t == "outcome" and oc is not None:
                oc["dealt"] += o.get("damage_dealt", 0)
                oc["taken"] += o.get("damage_taken", 0)
                oc["dur"] += o.get("duration", 0)
            elif t == "round_end" and oc is not None:
                oc["winner"] = o.get("winner")
            elif t == "decision" and cond is not None:
                meta[cond]["all"] += 1
                src = o.get("source")
                if src == "LLM":
                    meta[cond]["llm"] += 1
                    if cur is not None:
                        cur.append(o)
                elif src == "Fallback":
                    meta[cond]["fallback"] += 1
                else:
                    meta[cond]["rule"] += 1
    # 빈 라운드 제거
    for c in rounds:
        rounds[c] = [r for r in rounds[c] if r]
    return rounds, meta


def flat(rounds_of_cond):
    out = []
    for r in rounds_of_cond:
        out.extend(r)
    return out


# ──────────────────────────────────────────────────────────────
# 지표
# ──────────────────────────────────────────────────────────────

def dist(ds, key):
    c = Counter(d.get(key) for d in ds)
    n = sum(c.values())
    return {k: v / float(n) for k, v in c.items()}, n


def tvd(p, q):
    keys = set(p) | set(q)
    return 0.5 * sum(abs(p.get(k, 0.0) - q.get(k, 0.0)) for k in keys)


def entropy(p):
    import math
    return -sum(v * math.log(v, 2) for v in p.values() if v > 0)


def retention(rounds_of_cond):
    """연속한 두 결정의 전략이 같은 비율. 라운드 경계는 넘지 않는다."""
    same = 0
    tot = 0
    for r in rounds_of_cond:
        for i in range(1, len(r)):
            tot += 1
            if r[i].get("strategy") == r[i - 1].get("strategy"):
                same += 1
    return (same / float(tot)) if tot else float("nan"), tot


def free_damage(ds):
    """opening=True — 상대가 방어할 수 없는 순간(후딜/경직).
    시스템 프롬프트가 "punish now"라고 명시한 상황이다.
    여기서 ATTACK을 고르지 않으면 '거절'로 센다.

    사거리(in_range)를 함께 요구하지 않는 이유: 빈틈은 짧고, 사거리 밖이면
    ATTACK 대신 CHASE로 좁히는 것도 기회를 취하는 행동이다. 두 조건을 모두
    걸면 표본이 조건당 10개 안팎으로 줄어 아무것도 구분되지 않는다.
    (참고로 in_range까지 요구한 좁은 정의에서도 순서는 같다.)"""
    opp = [d for d in ds if d.get("opening")]
    if not opp:
        return float("nan"), 0
    declined = sum(1 for d in opp if d.get("action") != "ATTACK")
    return declined / float(len(opp)), len(opp)


def action_share(ds, action):
    if not ds:
        return float("nan")
    return sum(1 for d in ds if d.get("action") == action) / float(len(ds))


def p50(xs):
    xs = sorted(xs)
    if not xs:
        return float("nan")
    n = len(xs)
    return xs[n // 2] if n % 2 else 0.5 * (xs[n // 2 - 1] + xs[n // 2])


def modal_share(p):
    return max(p.values()) if p else float("nan")


# ──────────────────────────────────────────────────────────────
# 순열 검정 (라운드 단위)
# ──────────────────────────────────────────────────────────────

def perm_tvd(rounds_a, rounds_b, n_perm=10000, seed=7):
    rng = random.Random(seed)
    pa, _ = dist(flat(rounds_a), "strategy")
    pb, _ = dist(flat(rounds_b), "strategy")
    obs = tvd(pa, pb)
    pool = list(rounds_a) + list(rounds_b)
    na = len(rounds_a)
    hits = 0
    for _ in range(n_perm):
        rng.shuffle(pool)
        qa, _ = dist(flat(pool[:na]), "strategy")
        qb, _ = dist(flat(pool[na:]), "strategy")
        if tvd(qa, qb) >= obs:
            hits += 1
    return obs, (hits + 1) / float(n_perm + 1)


def perm_stat(rounds_a, rounds_b, fn, n_perm=10000, seed=11, flatten=True):
    """라운드를 단위로 조건 라벨을 섞는 양측 순열검정.

    flatten=True면 fn은 결정 리스트를 받고(전략·행동 지표),
    False면 라운드 객체 리스트를 그대로 받는다(성과 지표).
    """
    prep = flat if flatten else (lambda x: x)
    rng = random.Random(seed)
    obs = fn(prep(rounds_a)) - fn(prep(rounds_b))
    pool = list(rounds_a) + list(rounds_b)
    na = len(rounds_a)
    hits = 0
    for _ in range(n_perm):
        rng.shuffle(pool)
        d = fn(prep(pool[:na])) - fn(prep(pool[na:]))
        if abs(d) >= abs(obs) - 1e-12:
            hits += 1
    return obs, (hits + 1) / float(n_perm + 1)


def decline_rate(ds):
    r, n = free_damage(ds)
    return 0.0 if n == 0 else r


# ──────────────────────────────────────────────────────────────

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("dir")
    ap.add_argument("--perm", type=int, default=10000)
    a = ap.parse_args()

    paths = glob.glob(os.path.join(a.dir, "*.jsonl"))
    outcomes = defaultdict(list)
    rounds, meta = load_rounds(paths, outcomes)

    conds = [c for c in ORDER if c in rounds]

    print("=" * 74)
    print("조건별 요약")
    print("=" * 74)
    hdr = ("{:<22} {:>7} {:>7} {:>8} {:>8} {:>8} {:>8}"
           .format("조건", "n(LLM)", "라운드", "제어율", "보유율", "엔트로피", "p50ms"))
    print(hdr)
    print("-" * 74)
    stats = {}
    for c in conds:
        ds = flat(rounds[c])
        p, n = dist(ds, "strategy")
        ret, _ = retention(rounds[c])
        ctrl = meta[c]["llm"] / float(meta[c]["all"]) if meta[c]["all"] else float("nan")
        lat = p50([d.get("latency_ms", 0) for d in ds if d.get("latency_ms")])
        stats[c] = dict(p=p, n=n, ret=ret, ctrl=ctrl, lat=lat, ds=ds)
        print("{:<22} {:>7} {:>7} {:>7.1%} {:>8.3f} {:>8.3f} {:>8.0f}"
              .format(COND_LABEL[c], n, len(rounds[c]), ctrl, ret, entropy(p), lat))

    print()
    print("=" * 74)
    print("행동 편향")
    print("=" * 74)
    print("{:<22} {:>10} {:>9} {:>9} {:>9} {:>9}"
          .format("조건", "최빈전략", "ATTACK", "CHASE", "무료피해거절", "(기회n)"))
    print("-" * 74)
    for c in conds:
        ds = stats[c]["ds"]
        dr, dn = free_damage(ds)
        print("{:<22} {:>9.1%} {:>9.1%} {:>9.1%} {:>9.1%} {:>9}"
              .format(COND_LABEL[c], modal_share(stats[c]["p"]),
                      action_share(ds, "ATTACK"), action_share(ds, "CHASE"), dr, dn))
        stats[c]["decline"] = dr
        stats[c]["decline_n"] = dn

    print()
    print("=" * 74)
    print("최빈 전략 상위 5")
    print("=" * 74)
    for c in conds:
        top = sorted(stats[c]["p"].items(), key=lambda kv: -kv[1])[:5]
        print("{:<22} ".format(COND_LABEL[c]) +
              "  ".join("{} {:.0%}".format(k, v) for k, v in top))

    print()
    print("=" * 74)
    print("전략 분포 거리 (TVD) 및 라운드 단위 순열 p")
    print("=" * 74)
    for i in range(len(conds)):
        for j in range(i + 1, len(conds)):
            ci, cj = conds[i], conds[j]
            t, p = perm_tvd(rounds[ci], rounds[cj], a.perm)
            print("{:>5} vs {:<5}  TVD={:.4f}   p={:.4f}".format(ci, cj, t, p))

    print()
    print("=" * 74)
    print("무료 피해 거절률 차이 (라운드 단위 순열 p, 양측)")
    print("=" * 74)
    for i in range(len(conds)):
        for j in range(i + 1, len(conds)):
            ci, cj = conds[i], conds[j]
            d, p = perm_stat(rounds[ci], rounds[cj], decline_rate, a.perm)
            print("{:>5} - {:<5}  Δ={:+.3f}   p={:.4f}".format(ci, cj, d, p))

    print()
    print("=" * 74)
    print("빈틈 노출 분해 — '거절률'에 섞인 간격 교란 점검")
    print("=" * 74)
    print("{:<22} {:>8} {:>12} {:>16} {:>16}"
          .format("조건", "빈틈n", "사거리안%", "사거리안 ATTACK", "사거리밖 CHASE"))
    print("-" * 74)
    for c in conds:
        op = [d for d in stats[c]["ds"] if d.get("opening")]
        ir = [d for d in op if d.get("in_range")]
        out = [d for d in op if not d.get("in_range")]
        n = len(op)
        print("{:<22} {:>8} {:>11.0%} {:>13.0%}({:>2}) {:>13.0%}({:>2})"
              .format(COND_LABEL[c], n, (len(ir) / float(n)) if n else 0,
                      (sum(1 for d in ir if d["action"] == "ATTACK") / float(len(ir))) if ir else 0,
                      len(ir),
                      (sum(1 for d in out if d["action"] == "CHASE") / float(len(out))) if out else 0,
                      len(out)))

    print()
    print("=" * 74)
    print("성과 지표 (대본 상대이므로 조건 간 비교 가능)")
    print("=" * 74)

    def _per_min(rs, key):
        du = sum(r["dur"] for r in rs) / 60.0
        return (sum(r[key] for r in rs) / du) if du else 0.0

    def dealt(rs):
        return _per_min(rs, "dealt")

    def net(rs):
        du = sum(r["dur"] for r in rs) / 60.0
        return ((sum(r["dealt"] for r in rs) - sum(r["taken"] for r in rs)) / du) if du else 0.0

    orn = {c: [r for r in outcomes[c] if r["dur"] > 5] for c in conds}
    print("{:<22} {:>7} {:>10} {:>10} {:>9} {:>10}"
          .format("조건", "라운드", "가한/분", "받은/분", "순/분", "에이전트승"))
    print("-" * 74)
    for c in conds:
        rs = orn[c]
        w = sum(1 for r in rs if r["winner"] == "agent")
        print("{:<22} {:>7} {:>10.1f} {:>10.1f} {:>+9.1f} {:>7}/{}"
              .format(COND_LABEL[c], len(rs), dealt(rs), _per_min(rs, "taken"),
                      net(rs), w, len(rs)))
    print()
    for i in range(len(conds)):
        for j in range(i + 1, len(conds)):
            ci, cj = conds[i], conds[j]
            d1, p1 = perm_stat(orn[ci], orn[cj], dealt, a.perm, flatten=False)
            d2, p2 = perm_stat(orn[ci], orn[cj], net, a.perm, flatten=False)
            print("{:>5} - {:<5}  가한피해Δ {:+6.1f} p={:.4f}    순피해Δ {:+6.1f} p={:.4f}"
                  .format(ci, cj, d1, p1, d2, p2))

    print()
    print("=" * 74)
    print("독립 재현 (실행 파일별 거절률) — 조건 내 일관성 점검")
    print("=" * 74)
    per_file = defaultdict(list)
    for p in sorted(paths):
        sub, m2 = load_rounds([p])
        for c in sub:
            ds = flat(sub[c])
            r, n = free_damage(ds)
            if n >= 10:
                per_file[c].append((os.path.basename(p)[-19:-6], r, n))
    for c in conds:
        if c in per_file:
            print("{:<22} ".format(COND_LABEL[c]) +
                  "   ".join("{} {:.0%}(n={})".format(f, r, n) for f, r, n in per_file[c]))

    print()
    print("=" * 74)
    print("무결성")
    print("=" * 74)
    for c in conds:
        ds = stats[c]["ds"]
        off = sum(1 for d in ds if d.get("strategy_offmenu"))
        print("{:<22} off-menu 전략 {}/{}   파일 {}개"
              .format(COND_LABEL[c], off, len(ds), len(meta[c]["files"])))


if __name__ == "__main__":
    main()
