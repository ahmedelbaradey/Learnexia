namespace Learnexia.Modules.Ai.Domain.Entities;

/// <summary>
/// One request inside an <see cref="AiBatchJob"/>. Intra-module FK to the job only. Holds non-PII metadata
/// needed to persist the result; never prompt text or model output.
/// </summary>
public class AiBatchJobItem
{
    public long Id { get; set; }
    public long JobId { get; set; }
    public AiBatchJob Job { get; set; } = null!;

    /// <summary>Equals the idempotency key (64-hex SHA-256 fits the provider custom_id regex).</summary>
    public string CustomId { get; set; } = null!;

    /// <summary>Pre-warm: AiResponseCache.CacheKey; questions: GenerationKey.</summary>
    public string IdempotencyKey { get; set; } = null!;

    public AiBatchItemKind ItemKind { get; set; }

    /// <summary>Non-PII metadata needed to persist the result (bounded size).</summary>
    public string PayloadJson { get; set; } = "{}";

    public AiBatchItemStatus Status { get; set; }

    /// <summary>Opaque cache row id or QuizQuestion id.</summary>
    public string? ResultRef { get; set; }
    public string? ErrorCode { get; set; }
    public DateTime? ProcessedAtUtc { get; set; }
}
