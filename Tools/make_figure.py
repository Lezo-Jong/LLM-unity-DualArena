#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
README용 그림 1장을 만든다: 행동 지표와 성과 지표의 해리.

두 지표는 단위가 다르므로 **한 축에 겹쳐 그리지 않는다**(이중 축 금지).
같은 x 범주(조건)를 공유하는 두 개의 패널로 나란히 놓는다.

숫자는 Tools/compare_conditions.py의 출력을 그대로 옮긴 것이다.
"""

import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt

CONDS = ["B- (no memory)", "B (raw list)", "B+ (summary)", "B+o (relabeled)"]
DECLINE = [48.1, 60.4, 76.9, 76.3]      # % of free openings declined
DEALT = [40.8, 64.9, 58.3, 56.8]        # damage dealt per minute

THEMES = {
    "light": dict(surface="#fcfcfb", ink="#0b0b0b", ink2="#52514e",
                  grid="#e3e2dd", s1="#2a78d6", s2="#eb6834"),
    "dark":  dict(surface="#1a1a19", ink="#ffffff", ink2="#c3c2b7",
                  grid="#33322f", s1="#3987e5", s2="#d95926"),
}


def panel(ax, values, color, t, title, subtitle, xmax, fmt):
    ax.set_facecolor(t["surface"])
    y = range(len(CONDS))[::-1]
    bars = ax.barh(list(y), values, height=0.56, color=color, zorder=3)
    for b in bars:
        b.set_linewidth(0)
    for yy, v in zip(y, values):
        ax.text(v + xmax * 0.02, yy, fmt.format(v), va="center", ha="left",
                color=t["ink"], fontsize=10.5, fontweight="600", zorder=4)

    ax.set_yticks(list(y))
    ax.set_yticklabels(CONDS, color=t["ink"], fontsize=10)
    ax.set_xlim(0, xmax)
    ax.set_xticks([])
    ax.tick_params(axis="y", length=0, pad=6)
    for side in ("top", "right", "bottom", "left"):
        ax.spines[side].set_visible(False)
    ax.set_title(title, color=t["ink"], fontsize=12, fontweight="700",
                 loc="left", pad=16)
    ax.text(0, 1.035, subtitle, transform=ax.transAxes, color=t["ink2"],
            fontsize=9.5, va="bottom", ha="left")


def build(mode, out):
    t = THEMES[mode]
    fig, axes = plt.subplots(1, 2, figsize=(11.4, 3.5))
    fig.patch.set_facecolor(t["surface"])

    panel(axes[0], DECLINE, t["s1"], t,
          "Free openings declined",
          "lower is better  ·  monotonic with how explicit the pattern info is",
          100, "{:.0f}%")
    panel(axes[1], DEALT, t["s2"], t,
          "Damage dealt per minute",
          "higher is better  ·  the ordering does NOT follow",
          80, "{:.1f}")

    fig.text(0.008, 0.02,
             "qwen2.5:3b vs scripted opponent · 4,241 LLM decisions, 80 rounds · "
             "round-level permutation tests",
             color=t["ink2"], fontsize=8.5)
    fig.subplots_adjust(left=0.155, right=0.975, top=0.80, bottom=0.13, wspace=0.55)
    fig.savefig(out, dpi=200, facecolor=t["surface"])
    plt.close(fig)
    print("wrote", out)


if __name__ == "__main__":
    import sys
    d = sys.argv[1] if len(sys.argv) > 1 else "docs"
    build("light", d + "/dissociation-light.png")
    build("dark", d + "/dissociation-dark.png")
