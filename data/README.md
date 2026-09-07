# 실험 원본 로그

Unity `EpisodeLogger`가 남긴 JSONL. 한 줄이 한 이벤트다.

| 이벤트 | 의미 |
|---|---|
| `round_start` | 라운드 시작. **조건 라벨(`condition`, `output_mode`, `model`)이 여기에 있다** |
| `decision` | 뇌가 내린 결정 하나. `source`(LLM/Rule/Fallback), `strategy`, `action`, 그리고 결정 시점의 상태 스냅샷 |
| `outcome` | 그 결정의 실행 결과. `damage_dealt`, `damage_taken`, `whiffed`, `duration` |
| `round_end` | 라운드 종료와 승자 |

## 조건 대응표

`output_mode` 필드가 실험 조건을 결정한다.

| 파일 | 조건 |
|---|---|
| `aivsplayer_A_rule_*` | **A** — 규칙 기반 베이스라인 |
| `output_mode = compact+lean` | **B** — 원시 행동열 제공 |
| `output_mode = compact+lean+nomem` | **B⁻** — 기억 제거 |
| `output_mode = compact+lean+summem` | **B⁺** — 한 줄 요약 |
| `output_mode = compact+lean+summem_opn` | **B⁺ᵒ** — 요약, 기회를 따로 라벨 |

## 주의

- Unity의 `StreamWriter`가 BOM을 쓴다. 파이썬에서 읽을 때 `encoding="utf-8-sig"`가 필요하다.
- `source == "Fallback"`인 결정은 LLM이 아니라 폴백 뇌가 내린 것이다.
  주 뇌의 판단 통계에서는 제외해야 한다(두 뇌를 번갈아 본 것이 '전환'으로 집계된다).
- 여기 있는 로그는 **분석용이지 학습용이 아니다.** 이 프로젝트는 로그로 모델을
  학습시켜 행동을 정하는 경로를 의도적으로 두지 않았다.
