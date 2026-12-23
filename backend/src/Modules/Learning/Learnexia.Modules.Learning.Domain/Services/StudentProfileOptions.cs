namespace Learnexia.Modules.Learning.Domain.Services;

/// <summary>
/// Configuration for the Student Profile Engine (P3-13). Bound from
/// <c>appsettings.json: StudentProfile:Engine</c>.
///
/// Placed in the Domain layer (alongside the pure engine it configures) so that
/// <see cref="StudentProfileEngine"/> can reference it without violating the
/// Application → Domain dependency direction. Mirrors the pattern established by
/// <see cref="AdaptivityOptions"/> and <see cref="SpacedRepetitionOptions"/>.
///
/// All thresholds are tunables — product has not specified exact values; these are
/// defensible v1 defaults (flagged in HANDOFF for review).
/// </summary>
public sealed class StudentProfileOptions
{
    /// <summary>Config section key — <c>"StudentProfile:Engine"</c>.</summary>
    public const string SectionName = "StudentProfile:Engine";

    /// <summary>
    /// Minimum number of answers required per QuestionType before that type is considered
    /// for affinity scoring. Types with fewer answers than this are excluded from the
    /// affinity map (insufficient sample — not reliable). Default: 5.
    /// </summary>
    public int MinSamplePerQuestionType { get; set; } = 5;

    /// <summary>
    /// Minimum number of wrong answers on the same skill before it is classified as a
    /// recurring-error cluster. Default: 3 (three incorrect answers on a skill = pattern).
    /// </summary>
    public int RecurringErrorThreshold { get; set; } = 3;

    /// <summary>
    /// Accuracy-drop threshold that triggers the attention-span / fatigue signal.
    /// When accuracy in a later minute-bucket falls below the session-start accuracy by this
    /// fraction, the engine records that minute-bucket as the attention-span limit.
    /// Default: 0.15 (15% drop from session-start accuracy).
    /// </summary>
    public double AccuracyDropThreshold { get; set; } = 0.15;

    /// <summary>
    /// Width of each time bucket used for attention-span derivation, in minutes.
    /// Answers within an attempt are bucketed into windows of this many minutes.
    /// Default: 20 (each bucket covers 20 minutes of elapsed attempt time).
    /// </summary>
    public int AttentionWindowMinutes { get; set; } = 20;

    /// <summary>
    /// Total-answers threshold below which the profile is treated as cold-start.
    /// When <c>StudentSignals.TotalAnswers &lt; ColdStartDataPointThreshold</c>, the engine
    /// returns neutral default values for all four attributes and skips derivation.
    /// Default: 10.
    /// </summary>
    public int ColdStartDataPointThreshold { get; set; } = 10;

    // ── P3-13a: behavioral depth ────────────────────────────────────────────────────────────────

    /// <summary>Persistence: number of subsequent attempts in which a return to the skill counts as a come-back. Default 5 (values &lt; 1 are treated as 1).</summary>
    public int RetryLookaheadAttempts { get; set; } = 5;

    /// <summary>Persistence: minimum resolved wrong episodes before a score is produced. Default 3.</summary>
    public int MinResolvedWrongEpisodes { get; set; } = 3;

    /// <summary>Persistence: weight of the come-back rate. Default 0.6 (weights &lt;= 0 fall back to defaults; normalised to sum 1).</summary>
    public double PersistenceRetryWeight { get; set; } = 0.6;

    /// <summary>Persistence: weight of (1 - hint rate). Default 0.4.</summary>
    public double PersistenceHintWeight { get; set; } = 0.4;

    /// <summary>Persistence: scores below this are Low. Default 0.40.</summary>
    public double PersistenceLowBand { get; set; } = 0.40;

    /// <summary>Persistence: scores at or above this are High. Default 0.70.</summary>
    public double PersistenceHighBand { get; set; } = 0.70;

    /// <summary>Trajectory: number of most recent per-skill points used. Default 5.</summary>
    public int TrajectoryWindowAttempts { get; set; } = 5;

    /// <summary>Trajectory: minimum points for a skill to be included. Default 3.</summary>
    public int MinTrajectoryPoints { get; set; } = 3;

    /// <summary>Trajectory: minimum answers in an attempt for it to count as a point. Default 2.</summary>
    public int MinAnswersPerTrajectoryPoint { get; set; } = 2;

    /// <summary>Trajectory: |slope| below this is Steady. Default 0.05.</summary>
    public double TrajectoryFlatBand { get; set; } = 0.05;

    /// <summary>Trajectory: maximum skills returned (most recently practiced first). Default 20.</summary>
    public int MaxTrajectorySkills { get; set; } = 20;

    /// <summary>Time-of-day: minimum answers for a band to qualify. Default 20.</summary>
    public int MinAnswersPerTimeBand { get; set; } = 20;

    /// <summary>Time-of-day: required accuracy lead of the best band over the runner-up. Default 0.10.</summary>
    public double TimeBandAccuracyMargin { get; set; } = 0.10;

    /// <summary>
    /// Time-of-day: IANA/Windows zone id used to map attempt start times to local hours. Default
    /// <c>Africa/Cairo</c>; an unresolvable id falls back to UTC (resolved in StudentProfileService).
    /// </summary>
    public string TimeOfDayTimeZoneId { get; set; } = "Africa/Cairo";
}
