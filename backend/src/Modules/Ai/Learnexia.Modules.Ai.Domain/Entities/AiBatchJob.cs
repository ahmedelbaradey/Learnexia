namespace Learnexia.Modules.Ai.Domain.Entities;

/// <summary>
/// One provider batch run (cache pre-warm or question generation). bigint identity key, so this does not
/// derive from the int-keyed kernel base. No cross-module FKs: <see cref="TriggeredByUserId"/> is a plain int.
/// No prompt text or model output is stored. <see cref="Version"/> maps to Npgsql xmin for claim-safe
/// status transitions.
/// </summary>
public class AiBatchJob
{
    public long Id { get; set; }
    public AiBatchJobKind JobKind { get; set; }
    public AiBatchJobStatus Status { get; set; }
    public string Provider { get; set; } = "Claude";
    public string? ProviderBatchId { get; set; }
    public string ModelId { get; set; } = null!;

    public int RequestCount { get; set; }
    public int SucceededCount { get; set; }
    public int ErroredCount { get; set; }
    public int ExpiredCount { get; set; }
    public int CanceledCount { get; set; }

    public int PersistedCount { get; set; }
    public int SkippedCount { get; set; }
    public int RejectedCount { get; set; }

    public decimal? EstimatedCostUsd { get; set; }
    public decimal? ActualCostUsd { get; set; }

    /// <summary><c>Schedule</c> or <c>Admin</c>.</summary>
    public string TriggerSource { get; set; } = null!;
    public int? TriggeredByUserId { get; set; }

    /// <summary>Non-PII run parameters (subject codes, grade ids, languages, counts).</summary>
    public string ScopeJson { get; set; } = "{}";

    public DateTime? SubmittedAtUtc { get; set; }
    public DateTime? LastPolledAtUtc { get; set; }
    public DateTime? EndedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public int PollAttempts { get; set; }

    /// <summary>Stable error code only, never a provider body.</summary>
    public string? LastErrorCode { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>Npgsql xmin row version (optimistic concurrency).</summary>
    public uint Version { get; set; }

    public List<AiBatchJobItem> Items { get; set; } = new();
}
