using Learnexia.Modules.Learning.Domain.Enums;

namespace Learnexia.Modules.Learning.Domain.Services;

/// <summary>
/// Pure static domain service for deriving the four AC1 behavioral attributes (P3-13) plus the
/// three P3-13a depth dimensions (persistence, mastery trajectory, time-of-day) from pre-fetched
/// learning signals.
///
/// CONTRACT:
/// - Pure static — no database, no DI, no side effects. The caller (StudentProfileService)
///   pre-fetches all signals into <see cref="StudentSignals"/> and resolves options from DI
///   before calling <see cref="Derive"/>.
/// - ONE plain static class with SEVEN private derivation methods (4 + 3 for P3-13a) (plan rule 8 — highest risk
///   in the cluster). No Strategy / Visitor / Pipeline / State patterns. Each derivation is a
///   private method called sequentially from Derive.
/// - Thread-safe: no shared mutable state.
/// - Deterministic and reproducible: same inputs always produce the same output (AC2).
/// - Rule-based and explainable: every attribute can be traced back to its inputs (FR-AI-6).
///
/// COLD-START:
///   When <c>signals.TotalAnswers &lt; options.ColdStartDataPointThreshold</c>, returns neutral
///   defaults: empty affinity/clusters, null attention span, Standard style, DataPointCount=0.
///
/// PATTERN CAUTION (rule 8):
///   The four derivations live as four private methods in this one class. If a future maintainer
///   feels the urge to extract them into separate classes or introduce an abstraction pattern,
///   they MUST stop and ask the lead before doing so.
/// </summary>
public static class StudentProfileEngine
{
    /// <summary>
    /// Derives the behavioral profile for a student from pre-aggregated signals.
    /// </summary>
    /// <param name="signals">Pre-fetched signal aggregates (assembled by StudentProfileService).</param>
    /// <param name="options">Tunable thresholds (resolved from IOptions&lt;StudentProfileOptions&gt;).</param>
    /// <returns>
    ///     A <see cref="DerivedProfile"/> with four behavioral attributes. On cold-start
    ///     (TotalAnswers &lt; ColdStartDataPointThreshold) returns neutral defaults.
    /// </returns>
    public static DerivedProfile Derive(StudentSignals signals, StudentProfileOptions options)
    {
        // ── Cold-start guard ─────────────────────────────────────────────────────────────────────────
        // Insufficient data → return neutral defaults; do not adapt yet. DataPointCount = 0 signals
        // to consumers (P3-03, P3-08) that this profile is not yet reliable.
        if (signals.TotalAnswers < options.ColdStartDataPointThreshold)
        {
            return new DerivedProfile(
                QuestionTypeAffinity:     new Dictionary<string, double>(),
                RecurringErrorSkillIds:   Array.Empty<int>(),
                AttentionSpanMinutes:     null,
                PreferredExplanationStyle: ExplanationStyle.Standard,
                DataPointCount:           0)
            {
                Persistence         = null,
                MasteryTrajectories = Array.Empty<SkillTrajectory>(),
                TimeOfDay           = null,
            };
        }

        // ── Four derivations (sequential — order matters for ExplanationStyle which uses affinity) ──
        var affinity      = DeriveQuestionTypeAffinity(signals, options);
        var errorClusters = DeriveRecurringErrorClusters(signals, options);
        var attentionSpan = DeriveAttentionSpan(signals, options);
        var style         = DeriveExplanationStyle(signals, affinity, options);
        // P3-13a depth dimensions (independent of the four above).
        var persistence   = DerivePersistence(signals, options);
        var trajectories  = DeriveMasteryTrajectories(signals, options);
        var timeOfDay     = DeriveTimeOfDay(signals, options);

        return new DerivedProfile(
            QuestionTypeAffinity:     affinity,
            RecurringErrorSkillIds:   errorClusters,
            AttentionSpanMinutes:     attentionSpan,
            PreferredExplanationStyle: style,
            DataPointCount:           signals.TotalAnswers)
        {
            Persistence         = persistence,
            MasteryTrajectories = trajectories,
            TimeOfDay           = timeOfDay,
        };
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────────
    // P3-13a DEPTH DERIVATIONS — pure, deterministic, 4-dp rounded, null/empty below min-samples.
    // ─────────────────────────────────────────────────────────────────────────────────────────────

    private const double DefaultRetryWeight = 0.6;
    private const double DefaultHintWeight  = 0.4;

    /// <summary>
    /// D6 Persistence (grit proxy).
    /// A "wrong episode" is an (attempt A, skill S) point with at least one wrong answer. Looking at
    /// the student's attempts after A (ordered by start time, then id; only attempts that have at
    /// least one skill-tagged answer are visible to the engine), the episode is:
    /// retried if S appears in the first <c>RetryLookaheadAttempts</c> later attempts; not retried if
    /// that many later attempts exist and none touches S; pending (excluded) otherwise.
    /// RetryAfterWrongRate = retried / (retried + notRetried); HintRate = sum(hints) / TotalAnswers.
    /// Score = clamp01(wRetry * RetryAfterWrongRate + wHint * (1 - HintRate)); weights &lt;= 0 fall back
    /// to 0.6/0.4 and are normalised to sum 1. Band: Low &lt; PersistenceLowBand, High &gt;= PersistenceHighBand.
    /// Null when resolved episodes &lt; MinResolvedWrongEpisodes.
    /// </summary>
    private static PersistenceSignal? DerivePersistence(StudentSignals signals, StudentProfileOptions options)
    {
        var points = signals.SkillAttemptPoints;
        if (points.Count == 0)
            return null;

        var lookahead = Math.Max(1, options.RetryLookaheadAttempts);

        var attemptOrder = points
            .GroupBy(p => p.AttemptId)
            .Select(g => (AttemptId: g.Key, StartedAtUtc: g.Min(p => p.StartedAtUtc)))
            .OrderBy(a => a.StartedAtUtc)
            .ThenBy(a => a.AttemptId)
            .Select(a => a.AttemptId)
            .ToList();
        var indexByAttempt = new Dictionary<int, int>();
        for (var i = 0; i < attemptOrder.Count; i++)
            indexByAttempt[attemptOrder[i]] = i;

        var skillsByAttempt = points
            .GroupBy(p => p.AttemptId)
            .ToDictionary(g => g.Key, g => g.Select(p => p.SkillId).ToHashSet());

        var retried = 0;
        var notRetried = 0;
        foreach (var point in points.Where(p => p.Total - p.Correct >= 1))
        {
            var idx = indexByAttempt[point.AttemptId];
            var cameBack = false;
            var examined = 0;
            for (var j = idx + 1; j < attemptOrder.Count && examined < lookahead; j++, examined++)
            {
                if (skillsByAttempt[attemptOrder[j]].Contains(point.SkillId))
                {
                    cameBack = true;
                    break;
                }
            }

            if (cameBack) retried++;
            else if (examined >= lookahead) notRetried++;
            // else pending → excluded
        }

        var resolved = retried + notRetried;
        if (resolved == 0 || resolved < options.MinResolvedWrongEpisodes)
            return null;

        var retryRate = (double)retried / resolved;
        var totalHints = signals.HintAnswerCountByType.Sum(h => h.HintCount);
        var hintRate = signals.TotalAnswers <= 0
            ? 0.0
            : Math.Clamp((double)totalHints / signals.TotalAnswers, 0.0, 1.0);

        var wRetry = options.PersistenceRetryWeight;
        var wHint  = options.PersistenceHintWeight;
        if (!(wRetry > 0) || !(wHint > 0) || double.IsInfinity(wRetry) || double.IsInfinity(wHint))
        {
            wRetry = DefaultRetryWeight;
            wHint  = DefaultHintWeight;
        }
        var sum = wRetry + wHint;
        wRetry /= sum;
        wHint  /= sum;

        var score = Math.Clamp(wRetry * retryRate + wHint * (1.0 - hintRate), 0.0, 1.0);
        var band = score < options.PersistenceLowBand ? PersistenceBand.Low
                 : score >= options.PersistenceHighBand ? PersistenceBand.High
                 : PersistenceBand.Medium;

        return new PersistenceSignal(
            Score:                 Math.Round(score, 4),
            Band:                  band,
            RetryAfterWrongRate:   Math.Round(retryRate, 4),
            HintRate:              Math.Round(hintRate, 4),
            ResolvedWrongEpisodes: resolved);
    }

    /// <summary>
    /// D7 Mastery trajectory per skill. Points with at least <c>MinAnswersPerTrajectoryPoint</c>
    /// answers, ordered by (StartedAtUtc, AttemptId), last <c>TrajectoryWindowAttempts</c> kept;
    /// y = Correct/Total, x = 0..n-1; slope = OLS, clamped to [-1,1]. Improving at slope &gt;= flat band,
    /// Declining at slope &lt;= -flat band, else Steady. Skills need at least <c>MinTrajectoryPoints</c>
    /// points (never fewer than 2). Result capped at <c>MaxTrajectorySkills</c>, most recently practiced
    /// first, then SkillId ascending.
    ///
    /// CAVEAT (adaptive-difficulty confound): adaptivity (P3-08/P3-11) holds accuracy inside a band, so a
    /// raw slope can read Steady while ability rises. Downstream consumers must not interpret Steady as
    /// "not learning". A difficulty-adjusted version is future work.
    /// </summary>
    private static IReadOnlyList<SkillTrajectory> DeriveMasteryTrajectories(StudentSignals signals, StudentProfileOptions options)
    {
        if (signals.SkillAttemptPoints.Count == 0)
            return Array.Empty<SkillTrajectory>();

        var window = Math.Max(2, options.TrajectoryWindowAttempts);
        var minPoints = Math.Max(2, options.MinTrajectoryPoints);
        var maxSkills = Math.Max(0, options.MaxTrajectorySkills);
        var result = new List<(SkillTrajectory Trajectory, DateTime LastStartedAtUtc)>();

        foreach (var skill in signals.SkillAttemptPoints.GroupBy(p => p.SkillId))
        {
            var pts = skill
                .Where(p => p.Total >= options.MinAnswersPerTrajectoryPoint && p.Total > 0)
                .OrderBy(p => p.StartedAtUtc)
                .ThenBy(p => p.AttemptId)
                .TakeLast(window)
                .ToList();
            if (pts.Count < minPoints)
                continue;

            var n = pts.Count;
            var ys = pts.Select(p => (double)p.Correct / p.Total).ToList();
            var xMean = (n - 1) / 2.0;
            var yMean = ys.Average();
            double num = 0, den = 0;
            for (var i = 0; i < n; i++)
            {
                num += (i - xMean) * (ys[i] - yMean);
                den += (i - xMean) * (i - xMean);
            }
            var slope = Math.Round(Math.Clamp(num / den, -1.0, 1.0), 4);
            var direction = slope >= options.TrajectoryFlatBand ? TrajectoryDirection.Improving
                          : slope <= -options.TrajectoryFlatBand ? TrajectoryDirection.Declining
                          : TrajectoryDirection.Steady;

            result.Add((new SkillTrajectory(
                skill.Key, slope, direction, n, Math.Round(ys[0], 4), Math.Round(ys[n - 1], 4)),
                pts[n - 1].StartedAtUtc));
        }

        return result
            .OrderByDescending(r => r.LastStartedAtUtc)
            .ThenBy(r => r.Trajectory.SkillId)
            .Take(maxSkills)
            .Select(r => r.Trajectory)
            .ToList();
    }

    /// <summary>
    /// D8 Time-of-day. Local hours map to fixed bands (Morning 05-11, Afternoon 12-16, Evening 17-20,
    /// Night 21-04). A band qualifies with at least <c>MinAnswersPerTimeBand</c> answers.
    /// MostActiveBand = qualifying band with most answers (tie → enum order). BestAccuracyBand needs
    /// at least 2 qualifying bands and a lead of at least <c>TimeBandAccuracyMargin</c> over the
    /// runner-up, else null. Null signal when no band qualifies. The engine sees hours only; zone
    /// conversion happens in Infrastructure.
    /// </summary>
    private static TimeOfDaySignal? DeriveTimeOfDay(StudentSignals signals, StudentProfileOptions options)
    {
        if (signals.AnswersByLocalHour.Count == 0)
            return null;

        var bands = signals.AnswersByLocalHour
            .Where(h => h.LocalHour is >= 0 and <= 23 && h.Total > 0)
            .GroupBy(h => BandForHour(h.LocalHour))
            .Select(g => (Band: g.Key, Correct: g.Sum(h => h.Correct), Total: g.Sum(h => h.Total)))
            .Where(b => b.Total >= Math.Max(1, options.MinAnswersPerTimeBand))
            .OrderBy(b => b.Band)
            .ToList();
        if (bands.Count == 0)
            return null;

        var accuracy = bands.ToDictionary(b => b.Band, b => Math.Round((double)b.Correct / b.Total, 4));
        var mostActive = bands.OrderByDescending(b => b.Total).ThenBy(b => b.Band).First().Band;

        TimeBand? best = null;
        if (bands.Count >= 2)
        {
            var ranked = bands
                .OrderByDescending(b => accuracy[b.Band])
                .ThenBy(b => b.Band)
                .ToList();
            if (Math.Round(accuracy[ranked[0].Band] - accuracy[ranked[1].Band], 4) >= options.TimeBandAccuracyMargin)
                best = ranked[0].Band;
        }

        return new TimeOfDaySignal(
            MostActiveBand:   mostActive,
            BestAccuracyBand: best,
            AccuracyByBand:   accuracy.OrderBy(kv => kv.Key).ToDictionary(kv => kv.Key.ToString(), kv => kv.Value),
            QualifyingBandCount: bands.Count);
    }

    private static TimeBand BandForHour(int hour) => hour switch
    {
        >= 5 and <= 11  => TimeBand.Morning,
        >= 12 and <= 16 => TimeBand.Afternoon,
        >= 17 and <= 20 => TimeBand.Evening,
        _               => TimeBand.Night,
    };

    // ─────────────────────────────────────────────────────────────────────────────────────────────
    // PRIVATE DERIVATION METHODS — seven separate derivations, one plain method each.
    // Do NOT refactor these into strategy classes, plugins, or registries without lead approval.
    // ─────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Derives per-QuestionType affinity from answer aggregates.
    ///
    /// RULE: For each QuestionType, compute success rate = correct / total.
    /// A type is included in the affinity map only when:
    ///   (a) it has at least <c>options.MinSamplePerQuestionType</c> answers (min-sample guard), AND
    ///   (b) its success rate exceeds the student's overall accuracy
    ///       (affinity = meaningfully above average, not just above zero).
    ///
    /// OUTPUT: Dictionary with QuestionType.ToString() keys and [0.0..1.0] success-rate values,
    /// restricted to "above-overall" types that passed the min-sample guard. Empty when no types
    /// qualify.
    /// </summary>
    private static IReadOnlyDictionary<string, double> DeriveQuestionTypeAffinity(
        StudentSignals signals,
        StudentProfileOptions options)
    {
        var affinity = new Dictionary<string, double>();
        var overall  = signals.OverallAccuracy;

        foreach (var (type, correct, total) in signals.AnswersByType)
        {
            // Min-sample guard: ignore types with too few answers (unreliable rate).
            if (total < options.MinSamplePerQuestionType)
                continue;

            var successRate = (double)correct / total;

            // Affinity = above-overall-rate with min-sample satisfied.
            if (successRate > overall)
                affinity[type.ToString()] = Math.Round(successRate, 4);
        }

        return affinity;
    }

    /// <summary>
    /// Identifies skills with recurring wrong-answer patterns.
    ///
    /// RULE: A skill is a "recurring error cluster" when the student has recorded
    /// <c>wrongCount &gt;= options.RecurringErrorThreshold</c> incorrect answers for that skill
    /// across all attempts. The threshold is configurable — default 3.
    ///
    /// OUTPUT: List of SkillIds that qualify. Empty when no skills meet the threshold.
    /// </summary>
    private static IReadOnlyList<int> DeriveRecurringErrorClusters(
        StudentSignals signals,
        StudentProfileOptions options)
    {
        var clusters = new List<int>();

        foreach (var (skillId, wrongCount) in signals.SkillErrorCounts)
        {
            if (wrongCount >= options.RecurringErrorThreshold)
                clusters.Add(skillId);
        }

        return clusters;
    }

    /// <summary>
    /// Derives the attention-span proxy from accuracy-over-time buckets.
    ///
    /// RULE: Scan the <c>SessionAccuracyBuckets</c> (ordered by MinuteBucket ascending) for the
    /// first bucket where accuracy drops more than <c>options.AccuracyDropThreshold</c> below
    /// the session-start accuracy (bucket 0 or the first available bucket). If such a bucket is
    /// found, return its MinuteBucket as <c>AttentionSpanMinutes</c>; otherwise return null.
    ///
    /// NULL = insufficient data (fewer than 2 buckets) or no drop detected within the window.
    ///
    /// v1 proxy from Attempt/StudentAnswer timestamps; enrich from P5-03 (not yet built) when
    /// available. P5-03 (session signals) will provide truer cross-attempt session boundaries;
    /// for now this uses the within-attempt elapsed-time proxy assembled by StudentProfileService.
    /// </summary>
    private static int? DeriveAttentionSpan(
        StudentSignals signals,
        StudentProfileOptions options)
    {
        var buckets = signals.SessionAccuracyBuckets;

        // Need at least 2 buckets to detect a drop (a baseline and a later point).
        if (buckets.Count < 2)
            return null;

        var baselineAccuracy = buckets[0].Accuracy;

        for (var i = 1; i < buckets.Count; i++)
        {
            var drop = baselineAccuracy - buckets[i].Accuracy;

            if (drop >= options.AccuracyDropThreshold)
                return buckets[i].MinuteBucket;
        }

        return null;
    }

    /// <summary>
    /// Derives the preferred explanation style from question-type affinity and hint behavior.
    ///
    /// Speculative derivation — confirm ExplanationStyle enum values match P3-03 prompt builder
    /// before enabling this feature in production. The enum values (Standard/Simplified/Visual/
    /// StepByStep) are provisional pending P3-03 implementation (AI module, not yet built).
    ///
    /// RULE (conservative heuristic — not a measurement):
    ///   - High affinity for Matching + high hint rate on any type → Visual
    ///     (student succeeds at pattern-matching / visual formats and relies on hints for text).
    ///   - High affinity for FillInBlank + low hint rate → StepByStep
    ///     (student succeeds at fill-in-the-blank with minimal prompts → follows structured reasoning).
    ///   - High hint rate across the board with low overall accuracy → Simplified
    ///     (student frequently seeks hints and struggles → simpler explanations may help).
    ///   - All other cases → Standard (default; also returned when affinity map is empty).
    ///
    /// The thresholds used here are hardcoded heuristics (0.5 for "high hint rate",
    /// presence of Matching/FillInBlank in the affinity map). They are intentionally simple
    /// because ExplanationStyle is the weakest / most speculative attribute (brief §Q1).
    /// When P3-03 is built, the consuming prompt builder should treat this value as a hint,
    /// not a hard directive.
    /// </summary>
    private static ExplanationStyle DeriveExplanationStyle(
        StudentSignals signals,
        IReadOnlyDictionary<string, double> affinity,
        StudentProfileOptions options)
    {
        // On empty affinity (insufficient differentiated data), default to Standard.
        if (affinity.Count == 0)
            return ExplanationStyle.Standard;

        // Compute overall hint rate across all types for the "Simplified" signal.
        var totalAnswers = signals.TotalAnswers;
        var totalHints   = signals.HintAnswerCountByType.Sum(h => h.HintCount);
        var overallHintRate = totalAnswers == 0 ? 0.0 : (double)totalHints / totalAnswers;

        // Check per-type hint rates for the stronger heuristics.
        var hintRateByType = signals.HintAnswerCountByType
            .Where(h => h.Total > 0)
            .ToDictionary(h => h.Type.ToString(), h => (double)h.HintCount / h.Total);

        var hasMatchingAffinity    = affinity.ContainsKey(QuestionType.Matching.ToString());
        var hasFillInBlankAffinity = affinity.ContainsKey(QuestionType.FillInBlank.ToString());

        // Heuristic A — Visual: strong Matching affinity + high overall hint rate.
        // Matching/visual format + hint reliance → visual explanation preferred.
        if (hasMatchingAffinity && overallHintRate >= 0.5)
            return ExplanationStyle.Visual;

        // Heuristic B — StepByStep: FillInBlank affinity + low hint rate.
        // Succeeds at fill-in (procedural) with few hints → follows step-by-step reasoning.
        hintRateByType.TryGetValue(QuestionType.FillInBlank.ToString(), out var fillHintRate);
        if (hasFillInBlankAffinity && fillHintRate < 0.3)
            return ExplanationStyle.StepByStep;

        // Heuristic C — Simplified: high overall hint rate + below-average overall accuracy.
        // Frequent hints + struggles → simplify explanations.
        if (overallHintRate >= 0.5 && signals.OverallAccuracy < 0.5)
            return ExplanationStyle.Simplified;

        // Default — Standard: no strong pattern detected.
        return ExplanationStyle.Standard;
    }
}
