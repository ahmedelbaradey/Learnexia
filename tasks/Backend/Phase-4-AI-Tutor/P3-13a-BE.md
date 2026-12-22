# P3-13a (backend) — Behavioral profile depth (new derivations)

> Story: [../../../user-stories/Phase-4-AI-Tutor/P3-13a-behavioral-profile-depth.md](../../../user-stories/Phase-4-AI-Tutor/P3-13a-behavioral-profile-depth.md)
> Brief: [../../../docs/briefs/recommendations-as-his-level-enrichment.md](../../../docs/briefs/recommendations-as-his-level-enrichment.md) (OQ-1)
> Phase 4 · Module: **Learning** (`StudentProfileEngine` / `DerivedProfile`). FE: [no frontend scope](../../Frontend/student-app/Phase-4-AI-Tutor/P3-13a-FE.md)

## Status: 🟡 SCHEDULED 2026-12-23 (lead approval) — branch `feat/P3-13a-profile-depth`.
Pipeline: analyzer → planner → (db-migration if persisted) → backend-feature → security-auditor (child behavioral data, mandatory) → reviewer → committer.

## Backend tasks
| ID | Task | Artifact | Deps | Est (h) | Status |
|---|---|---|---|---|---|
| P3-13a-BE-1 | **Persistence proxy ("grit")**: hint-request rate (per-answer `HintUsed`) + retry-after-wrong rate → a bounded, explainable dimension on `DerivedProfile` | `StudentProfileEngine` + `DerivedProfile` | P3-13 | 5 | 🔲 |
| P3-13a-BE-2 | **Mastery trajectory**: rate of improvement per skill over a recent window (not just current mastery %) | `StudentProfileEngine` + `DerivedProfile` | P3-09, P3-13 | 5 | 🔲 |
| P3-13a-BE-3 | **Time-of-day signal**: accuracy/engagement by time band from attempt completion timestamps. The analyzer must settle the **timezone source** (UTC timestamps vs the child's local time) | `StudentProfileEngine` + `DerivedProfile` | P3-13 | 5 | 🔲 |
| P3-13a-BE-4 | **Guards + tests**: min-sample/confidence guard per dimension; cold-start returns null/neutral; deterministic; covered by `StudentProfileEngine` unit tests + an integration test through the existing profile read path | tests | BE-1..3 | 4 | 🔲 |
| P3-13a-BE-5 | **security-auditor** (child behavioral data: no new exposure beyond the existing profile read authz) + **reviewer** gate | gate | BE-4 | — | 🔲 |

## Out of scope
- **Motivation style** (engagement response to streaks/badges) — DEFERRED (needs a Gamification seam).
- **Downstream opt-in** (P5-09a recommendation engine, P3-14a Lexi framing) — separate follow-up edits.
- Any new cross-module seam: all inputs are Learning-module data (Analytics/P5-03 **not** required).

## Notes
- Mirror the existing 5-dimension derivation style in `StudentProfileEngine` (pure, deterministic). Do not introduce a design pattern (rule #8) without asking.
- If the new dimensions are persisted on `StudentLearningProfile`, that needs a `learning`-schema migration (db-migration agent).
