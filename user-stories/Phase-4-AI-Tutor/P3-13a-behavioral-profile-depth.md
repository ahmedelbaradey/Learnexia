# Behavioral profile depth — new derivations (grit / trajectory / time-of-day)

- **Project:** Learnexia
- **Sprint / Phase:** Phase 4 — AI Tutor *(SCHEDULED 2026-12-23 — lead approval)*
- **Epic:** Adaptive Learning Profile (BE2/BE7 moat)
- **Issue type:** Story (enrichment of P3-13)
- **Story Points:** ~5 (estimate) — new profile derivations + tests + security review.
- **Labels:** `backend`, `learning`, `adaptive`
- **Requirements:** FR-AD-5

## Status: SCHEDULED (2026-12-23) — was BACKLOG (lead decision 2026-06-18)
The lead approved building this on 2026-12-23 with **three** derivations: persistence, mastery trajectory and time-of-day. **Motivation style is deferred** (it needs a Gamification seam and the signal is weak). Task breakdown: [P3-13a-BE](../../tasks/Backend/Phase-4-AI-Tutor/P3-13a-BE.md) (FE: [no frontend scope](../../tasks/Frontend/student-app/Phase-4-AI-Tutor/P3-13a-FE.md)).

Recorded per rule #9 (agreed direction → story before build), but **deferred**. The current "as his level" enrichment (P5-09a + P3-14a) uses only the **5 existing** `DerivedProfile` dimensions. This story would extend P3-13 with NEW behavioral derivations the recommendation engine + Lexi could then consume. **Do not build until the lead schedules it.**

## Description
As the adaptive system, I want richer behavioral signals about each child — beyond the current 5 — so recommendations and Lexi can adapt to *how* they learn at a deeper level.

## New derivations (scope as scheduled)
- **Persistence / grit proxy** — e.g. from hint-request rate + retry-after-wrong behaviour (does the child push through hard items or bail?).
- **Time-of-day signal** — when the child learns best / most accurately (depends on richer event capture; see **P5-03** analytics events).
- **Mastery trajectory** — rate-of-improvement per skill over time (not just current mastery %).
- ~~**Motivation style**~~ — **DEFERRED** (needs a Gamification seam; weak signal). Not part of this story.

## Acceptance Criteria
- New dimensions are derived in `StudentProfileEngine`, exposed on `DerivedProfile`, min-sample/confidence-guarded, cold-start safe.
- Each is deterministic + explainable; covered by `StudentProfileEngine` tests.
- All three are derived from **Learning-module data only** (per-answer `HintUsed`, retry behaviour, attempt timestamps, mastery history). No new cross-module seam.
- Downstream consumers (P5-09a engine, P3-14a Lexi) opt in deliberately (separate follow-up edits, **not** part of this story).

## Notes
- Brief: [../../docs/briefs/recommendations-as-his-level-enrichment.md](../../docs/briefs/recommendations-as-his-level-enrichment.md) (OQ-1). Likely depends on **P5-03** (analytics event capture) for the truer time-of-day / engagement signals — the current `AttentionSpanMinutes` is a v1 proxy.
- When scheduled: run the full pipeline (analyzer → planner → backend-feature → security-auditor → reviewer).
