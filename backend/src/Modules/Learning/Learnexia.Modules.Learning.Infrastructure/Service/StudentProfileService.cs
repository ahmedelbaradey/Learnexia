using System.Text.Json;
using System.Text.Json.Serialization;
using Learnexia.Modules.Learning.Application.Abstractions;
using Learnexia.Modules.Learning.Application.Features.Mastery.Dtos;
using Learnexia.Modules.Learning.Application.Services;
using Learnexia.Modules.Learning.Domain.Enums;
using Learnexia.Modules.Learning.Domain.Services;
using Learnexia.Shared.Kernel.Abstractions;
using Microsoft.Extensions.Options;

namespace Learnexia.Modules.Learning.Infrastructure.Service;

/// <summary>
/// In-process implementation of <see cref="IStudentProfileService"/> (P3-13 BE-6).
///
/// Thin orchestrator: fetches signals from the repository, calls the pure engine, and persists
/// the result. Mirrors the shape of <see cref="AdaptivityService"/> (P3-08).
///
/// Registered as Scoped in <c>AddLearningInfrastructure</c>.
///
/// TRANSACTION NOTE — two call sites with different semantics:
/// (a) CompleteAttemptCommandHandler (BE-7 completion hook): runs INSIDE the ambient UoW
///     transaction. RecomputeProfile stages its changes via UpsertStudentLearningProfileAsync;
///     UoW commits everything atomically after the handler returns. Do NOT open a nested
///     transaction here.
/// (b) StudentProfileRecomputeJob (BE-7 nightly sweep): runs OUTSIDE any HTTP command pipeline.
///     The job creates its own scope; UpsertStudentLearningProfileAsync stages changes but the
///     job's scope does not have a UoW behavior — the DbContext.SaveChangesAsync is called
///     explicitly after each profile write inside the job's loop.
///
/// JSON serialization: the jsonb columns (QuestionTypeAffinity, RecurringErrorClusters,
/// FatigueSignal) hold System.Text.Json-serialized strings, matching the ContentBlock.Payload
/// pattern (application layer owns shape; DB stores opaque jsonb).
/// </summary>
public class StudentProfileService : IStudentProfileService
{
    private readonly ILearningRepository _repository;
    private readonly IMasteryService _masteryService;
    private readonly IOptions<StudentProfileOptions> _options;
    private readonly ILoggerManager _logger;

    // JSON options: camelCase for consistency with the rest of the API surface.
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    // P3-13a depth columns: same camelCase, enums stored by name.
    private static readonly JsonSerializerOptions DepthJsonOpts = CreateDepthJsonOptions();

    private static JsonSerializerOptions CreateDepthJsonOptions()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
        };
        o.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
        return o;
    }

    // Resolved lazily once per service instance (scoped). UTC fallback + one warning.
    private TimeZoneInfo? _timeOfDayZone;

    private TimeZoneInfo ResolveTimeOfDayZone(string zoneId)
    {
        if (_timeOfDayZone is not null)
            return _timeOfDayZone;

        try
        {
            _timeOfDayZone = string.IsNullOrWhiteSpace(zoneId)
                ? throw new TimeZoneNotFoundException()
                : TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            _logger.LogWarn($"P3-13a: time-of-day zone '{zoneId}' could not be resolved; falling back to UTC.");
            _timeOfDayZone = TimeZoneInfo.Utc;
        }

        return _timeOfDayZone;
    }

    public StudentProfileService(
        ILearningRepository repository,
        IMasteryService masteryService,
        IOptions<StudentProfileOptions> options,
        ILoggerManager logger)
    {
        _repository     = repository;
        _masteryService = masteryService;
        _options        = options;
        _logger         = logger;
    }

    /// <inheritdoc/>
    public async Task RecomputeProfile(int studentId, CancellationToken ct = default)
    {
        try
        {
            var opts = _options.Value;

            // ── 1. Fetch answer signals from the repository (P2-08 data). ─────────────────────────
            var signals = await _repository.GetStudentAnswerSignalsAsync(studentId, ResolveTimeOfDayZone(opts.TimeOfDayTimeZoneId), ct);

            // ── 2. Fetch mastery data (P3-09) and enrich the SkillErrorCounts signal. ─────────────
            // The mastery service already aggregates per-skill data; we use its NeedsReview status
            // as an additional data point. For v1, SkillErrorCounts from raw answers is the primary
            // input; mastery NeedsReview supplements it by confirming the pattern persists.
            // (P3-09 mastery is the canonical weak-area store; raw wrong-count is the leading indicator.)
            var masteryRows = await _masteryService.GetMasteryForStudent(studentId, ct);

            // Build an enriched signal: skills flagged NeedsReview by mastery but not yet in the
            // raw error counts (e.g. skills practiced before this approach was in place) get a
            // synthetic wrong-count of RecurringErrorThreshold so they are included in clusters.
            var rawErrorSkillIds = signals.SkillErrorCounts.Select(e => e.SkillId).ToHashSet();
            var masteryErrorSkills = masteryRows
                .Where(m => m.Status == MasteryStatus.NeedsReview && !rawErrorSkillIds.Contains(m.SkillId))
                .Select(m => (m.SkillId, WrongCount: opts.RecurringErrorThreshold))
                .ToList();

            // Merge raw + mastery-derived error counts into an enriched list.
            var enrichedErrorCounts = signals.SkillErrorCounts
                .Concat(masteryErrorSkills)
                .ToList();

            var enrichedSignals = new StudentSignals(
                AnswersByType:          signals.AnswersByType,
                SkillErrorCounts:       enrichedErrorCounts,
                SessionAccuracyBuckets: signals.SessionAccuracyBuckets,
                OverallAccuracy:        signals.OverallAccuracy,
                TotalAnswers:           signals.TotalAnswers,
                HintAnswerCountByType:  signals.HintAnswerCountByType)
            {
                SkillAttemptPoints = signals.SkillAttemptPoints,
                AnswersByLocalHour = signals.AnswersByLocalHour,
            };

            // ── 3. Call the pure engine. ─────────────────────────────────────────────────────────
            var derived = StudentProfileEngine.Derive(enrichedSignals, opts);

            // ── 4. Map DerivedProfile → StudentLearningProfile entity. ─────────────────────────
            var profile = await _repository.GetOrCreateStudentLearningProfileAsync(studentId, ct);

            profile.StudentId   = studentId;
            profile.DataPointCount            = derived.DataPointCount;
            profile.PreferredExplanationStyle = derived.PreferredExplanationStyle;
            profile.AttentionSpanMinutes      = derived.AttentionSpanMinutes;
            profile.LastRecomputedAt          = DateTime.UtcNow;

            // Serialize the jsonb columns via System.Text.Json (same approach as ContentBlock.Payload).
            profile.QuestionTypeAffinity = derived.QuestionTypeAffinity.Count > 0
                ? JsonSerializer.Serialize(derived.QuestionTypeAffinity, JsonOpts)
                : null;

            profile.RecurringErrorClusters = derived.RecurringErrorSkillIds.Count > 0
                ? JsonSerializer.Serialize(derived.RecurringErrorSkillIds, JsonOpts)
                : null;

            // FatigueSignal stores the bucket-level detail (raw buckets used for derivation).
            // This is the detail behind AttentionSpanMinutes — useful for debugging/transparency.
            var fatigueDetail = enrichedSignals.SessionAccuracyBuckets
                .Select(b => new { minuteBucket = b.MinuteBucket, accuracy = b.Accuracy })
                .ToList();
            profile.FatigueSignal = fatigueDetail.Count > 0
                ? JsonSerializer.Serialize(fatigueDetail, JsonOpts)
                : null;

            // P3-13a depth dimensions. Child behavioral data: serialized only, never logged.
            profile.PersistenceSignal = derived.Persistence is not null
                ? JsonSerializer.Serialize(derived.Persistence, DepthJsonOpts)
                : null;
            profile.MasteryTrajectory = derived.MasteryTrajectories.Count > 0
                ? JsonSerializer.Serialize(derived.MasteryTrajectories, DepthJsonOpts)
                : null;
            profile.TimeOfDaySignal = derived.TimeOfDay is not null
                ? JsonSerializer.Serialize(derived.TimeOfDay, DepthJsonOpts)
                : null;

            // ── 5. Upsert (stage only — caller's UoW or explicit SaveChanges commits). ─────────
            await _repository.UpsertStudentLearningProfileAsync(profile, ct);

            _logger.LogInfo(
                $"P3-13: StudentProfileService.RecomputeProfile — studentId={studentId}, dataPointCount={derived.DataPointCount}, style={derived.PreferredExplanationStyle}.");
        }
        catch (Exception ex)
        {
            // Log but do NOT rethrow — a profile recompute failure must not abort the enclosing
            // command (CompleteAttemptCommandHandler) or the sweep job iteration.
            _logger.LogError(ex, $"P3-13: StudentProfileService.RecomputeProfile failed for studentId={studentId}.");
        }
    }

    /// <inheritdoc/>
    public async Task<DerivedProfile> GetProfile(int studentId, CancellationToken ct = default)
    {
        var row = await _repository.GetStudentLearningProfileAsync(studentId, ct);

        if (row is null)
        {
            // Cold-start: no profile row exists yet. Return neutral defaults.
            return new DerivedProfile(
                QuestionTypeAffinity:      new Dictionary<string, double>(),
                RecurringErrorSkillIds:    Array.Empty<int>(),
                AttentionSpanMinutes:      null,
                PreferredExplanationStyle: ExplanationStyle.Standard,
                DataPointCount:            0);
        }

        // Deserialize the jsonb columns. Null / empty / malformed → safe empty defaults.
        var affinity = DeserializeJsonbDict(row.QuestionTypeAffinity);
        var clusters = DeserializeJsonbList(row.RecurringErrorClusters);

        return new DerivedProfile(
            QuestionTypeAffinity:      affinity,
            RecurringErrorSkillIds:    clusters,
            AttentionSpanMinutes:      row.AttentionSpanMinutes,
            PreferredExplanationStyle: row.PreferredExplanationStyle,
            DataPointCount:            row.DataPointCount)
        {
            Persistence         = ValidPersistence(DeserializeDepth<PersistenceSignal>(row.PersistenceSignal)),
            MasteryTrajectories = ValidTrajectories(DeserializeDepth<List<SkillTrajectory?>>(row.MasteryTrajectory)),
            TimeOfDay           = ValidTimeOfDay(DeserializeDepth<TimeOfDaySignal>(row.TimeOfDaySignal)),
        };
    }

    // ── Private helpers ─────────────────────────────────────────────────────────────────────────

    private static bool In01(double v) => double.IsFinite(v) && v >= 0.0 && v <= 1.0;

    // Post-read validation: partly filled but syntactically valid jsonb must not become a confident signal.
    private static PersistenceSignal? ValidPersistence(PersistenceSignal? p)
        => p is not null
           && p.ResolvedWrongEpisodes >= 1
           && In01(p.Score) && In01(p.RetryAfterWrongRate) && In01(p.HintRate)
           && Enum.IsDefined(p.Band)
            ? p
            : null;

    private static IReadOnlyList<SkillTrajectory> ValidTrajectories(List<SkillTrajectory?>? list)
    {
        if (list is null)
            return Array.Empty<SkillTrajectory>();

        return list
            .Where(t => t is not null
                        && t.PointCount >= 2
                        && Enum.IsDefined(t.Direction)
                        && double.IsFinite(t.SlopePerAttempt) && t.SlopePerAttempt >= -1.0 && t.SlopePerAttempt <= 1.0
                        && In01(t.FirstAccuracy) && In01(t.LastAccuracy))
            .Select(t => t!)
            .ToList();
    }

    private static TimeOfDaySignal? ValidTimeOfDay(TimeOfDaySignal? t)
    {
        if (t is null || t.AccuracyByBand is null || t.QualifyingBandCount < 1)
            return null;
        if (t.MostActiveBand is { } m && !Enum.IsDefined(m)) return null;
        if (t.BestAccuracyBand is { } b && !Enum.IsDefined(b)) return null;
        if (t.AccuracyByBand.Values.Any(v => !In01(v))) return null;
        return t;
    }

    // Fail-safe: absent/malformed jsonb → null (never throws, never echoes exception text).
    private static T? DeserializeDepth<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<T>(json, DepthJsonOpts);
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyDictionary<string, double> DeserializeJsonbDict(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new Dictionary<string, double>();

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, double>>(json, JsonOpts)
                   ?? new Dictionary<string, double>();
        }
        catch
        {
            return new Dictionary<string, double>();
        }
    }

    private static IReadOnlyList<int> DeserializeJsonbList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Array.Empty<int>();

        try
        {
            return (IReadOnlyList<int>?)JsonSerializer.Deserialize<List<int>>(json, JsonOpts) ?? Array.Empty<int>();
        }
        catch
        {
            return Array.Empty<int>();
        }
    }
}
