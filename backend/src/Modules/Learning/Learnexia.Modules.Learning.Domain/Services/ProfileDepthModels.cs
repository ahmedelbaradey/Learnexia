using Learnexia.Modules.Learning.Domain.Enums;

namespace Learnexia.Modules.Learning.Domain.Services;

// P3-13a — value records for the three behavioral-depth dimensions. Child behavioral data:
// never log, return over the API, or publish these values.

/// <summary>
/// Input point: one student's answers on one skill within one attempt. <paramref name="StartedAtUtc"/>
/// is <c>Attempt.StartedAt</c> normalised to UTC.
/// </summary>
public sealed record SkillAttemptPoint(int AttemptId, DateTime StartedAtUtc, int SkillId, int Correct, int Total);

/// <summary>Input bucket: answers aggregated by local hour (0..23) in the configured zone (resolved in Infrastructure).</summary>
public sealed record HourBucket(int LocalHour, int Correct, int Total);

/// <summary>
/// Persistence (grit proxy). Score = wRetry * RetryAfterWrongRate + wHint * (1 - HintRate), clamped to [0,1].
/// </summary>
public sealed record PersistenceSignal(
    double Score,
    PersistenceBand Band,
    double RetryAfterWrongRate,
    double HintRate,
    int ResolvedWrongEpisodes);

/// <summary>Per-skill accuracy trend over the most recent attempts (raw OLS slope of accuracy per attempt).</summary>
public sealed record SkillTrajectory(
    int SkillId,
    double SlopePerAttempt,
    TrajectoryDirection Direction,
    int PointCount,
    double FirstAccuracy,
    double LastAccuracy);

/// <summary>Time-of-day engagement/accuracy preference. <see cref="AccuracyByBand"/> keys are <see cref="TimeBand"/> names.</summary>
public sealed record TimeOfDaySignal(
    TimeBand? MostActiveBand,
    TimeBand? BestAccuracyBand,
    IReadOnlyDictionary<string, double> AccuracyByBand,
    int QualifyingBandCount);
