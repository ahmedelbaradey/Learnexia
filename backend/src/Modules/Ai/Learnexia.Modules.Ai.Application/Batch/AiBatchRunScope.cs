using Learnexia.Shared.Contracts.Ai;

namespace Learnexia.Modules.Ai.Application.Batch;

/// <summary>Who started a batch run. Persisted on the job row as its name.</summary>
public enum AiBatchTriggerSource
{
    Schedule = 0,
    Admin = 1,
}

/// <summary>
/// Bounded, non-PII scope of one offline batch run (P3-15). Serialized by Hangfire as the job argument and stored as
/// <c>ScopeJson</c> on the job row. Every field narrows the run; <c>null</c> means "all". A plain settable class so
/// Hangfire's JSON serializer round-trips it.
/// </summary>
public sealed class AiBatchRunScope
{
    /// <summary>Learning SubjectCode 0..3 (0=Math, 1=Science, 2=Arabic, 3=English). Null = all subjects.</summary>
    public int? SubjectCode { get; set; }

    /// <summary>Learning Grade.Id. Null = all grades.</summary>
    public int? GradeId { get; set; }

    /// <summary>Single language to cover. Null = both Arabic and English.</summary>
    public TutorLanguage? Language { get; set; }

    /// <summary>Overrides <c>Ai:Batch:QuestionsPerSkill</c> for the question job (never above the hard cap). Null = config value.</summary>
    public int? QuestionsPerSkill { get; set; }

    public AiBatchTriggerSource Source { get; set; } = AiBatchTriggerSource.Schedule;

    /// <summary>Admin user id for <see cref="AiBatchTriggerSource.Admin"/> runs (plain int, no FK).</summary>
    public int? TriggeredByUserId { get; set; }
}
