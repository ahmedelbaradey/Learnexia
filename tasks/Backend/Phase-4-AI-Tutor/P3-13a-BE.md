# P3-13a (backend) — Behavioral profile depth (new derivations)

> Story: [../../../user-stories/Phase-4-AI-Tutor/P3-13a-behavioral-profile-depth.md](../../../user-stories/Phase-4-AI-Tutor/P3-13a-behavioral-profile-depth.md)
> Brief: [../../../docs/briefs/recommendations-as-his-level-enrichment.md](../../../docs/briefs/recommendations-as-his-level-enrichment.md) (OQ-1)
> Phase 4 · Module: **Learning** (`StudentProfileEngine` / `DerivedProfile`). FE: [no frontend scope](../../Frontend/student-app/Phase-4-AI-Tutor/P3-13a-FE.md)

## Status: ✅ BUILT — branch `feat/P3-13a-profile-depth` (2026-12-23). Security-auditor PASS (0 Critical/High; `docs/security/P3-13a-audit.md`), reviewer PASS. **Merge before P3-15.**
Pipeline: analyzer → planner → (db-migration if persisted) → backend-feature → security-auditor (child behavioral data, mandatory) → reviewer → committer.

## Backend tasks
| ID | Task | Artifact | Deps | Est (h) | Status |
|---|---|---|---|---|---|
| P3-13a-DB-1 | **Migration**: 3 nullable jsonb columns (`PersistenceSignal`, `MasteryTrajectory`, `TimeOfDaySignal`) on `learning.StudentLearningProfiles` (lead decision 2) | `P3_13a_AddProfileDepthSignals` migration + config | P3-13 | 2 | ✅ |
| P3-13a-BE-1 | **Persistence proxy ("grit")**: hint-request rate (per-answer `HintUsed`) + retry-after-wrong rate → a bounded, explainable dimension on `DerivedProfile` | `StudentProfileEngine` + `DerivedProfile` | P3-13 | 5 | ✅ |
| P3-13a-BE-2 | **Mastery trajectory**: rate of improvement per skill over a recent window (not just current mastery %) | `StudentProfileEngine` + `DerivedProfile` | P3-09, P3-13 | 5 | ✅ |
| P3-13a-BE-3 | **Time-of-day signal**: accuracy/engagement by time band from attempt start timestamps (`Attempt.StartedAt`; `CompletedAt` is null during the eager recompute), converted to a configured zone (default Africa/Cairo, UTC fallback) | `StudentProfileEngine` + `DerivedProfile` | P3-13 | 5 | ✅ |
| P3-13a-BE-4 | **Guards + tests**: min-sample/confidence guard per dimension; cold-start returns null/neutral; deterministic; covered by `StudentProfileEngine` unit tests + an integration test through the existing profile read path | tests | BE-1..3 | 4 | ✅ |
| P3-13a-BE-5 | **security-auditor** (child behavioral data: no new exposure beyond the existing profile read authz) + **reviewer** gate | gate | BE-4 | — | ✅ |

## Out of scope
- **Motivation style** (engagement response to streaks/badges) — DEFERRED (needs a Gamification seam).
- **Downstream opt-in** (P5-09a recommendation engine, P3-14a Lexi framing) — separate follow-up edits.
- Any new cross-module seam: all inputs are Learning-module data (Analytics/P5-03 **not** required).

## Notes
- Mirror the existing 5-dimension derivation style in `StudentProfileEngine` (pure, deterministic). Do not introduce a design pattern (rule #8) without asking.
- If the new dimensions are persisted on `StudentLearningProfile`, that needs a `learning`-schema migration (db-migration agent).

## Lead decisions — 2026-12-23 (resolves the P3-13a brief's OQ-1..5; binding)
1. **Timezone:** a single config key `StudentProfile:Engine:TimeOfDayTimeZoneId`, default `Africa/Cairo`, falling back to UTC if invalid. Per-child zones wait for a future seam.
2. **Store, don't compute on read:** 3 optional jsonb columns on `learning.StudentLearningProfiles` (db-migration). `UpsertStudentLearningProfileAsync` must copy the new fields.
3. **API unchanged:** `GET /api/Learning/Profile` keeps its current 5 fields. The new dimensions live on `DerivedProfile` / the stored profile only.
4. **Persistence** = 0.6 × skill-level come-back rate (returned to skill S within the next 5 attempts after a wrong answer; unresolved windows excluded) + 0.4 × (1 − hint rate). Abandoned-after-wrong is a possible later component, not v1.
5. **Trajectory:** raw per-skill accuracy slope over the last 5 attempts (min 3 points, ≥2 answers per point). Document the adaptive-difficulty caveat for downstream consumers; a difficulty-adjusted version comes later.

New members on `DerivedProfile`/`StudentSignals` are **optional with defaults**, so the ~45 existing call sites compile unchanged. Also fix the stale HANDOFF §P3-13 text in this PR.
