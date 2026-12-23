using Learnexia.Shared.Contracts.Ai;

namespace Learnexia.Modules.Ai.Application.Abstractions;

/// <summary>
/// Provider-neutral seam for the offline Batch API (P3-15). Internal to the Ai module (lives in Ai.Application so module isolation makes any outside use a compile error). Used ONLY by the offline
/// pre-generation jobs (cache pre-warm + bulk question generation) — never on a student
/// request path. Implemented by <c>ClaudeBatchProvider</c> in <c>Ai.Infrastructure</c>;
/// test projects substitute a deterministic fake.
///
/// <para>Failures are encoded in the typed results (mirrors <see cref="AiResult"/>) rather than thrown. The only
/// exception that escapes is caller cancellation (<see cref="OperationCanceledException"/>), which is rethrown by design.</para>
/// <para>Batch output is NOT screened here. Callers MUST route every item through
/// <see cref="ISafetyLayer.ScreenAsync"/> before persisting it (enforced by an architecture test).</para>
/// </summary>
public interface IAiBatchGateway
{
    /// <summary>Submit one batch of independent requests. Each item carries a caller-supplied <c>CustomId</c>.</summary>
    Task<AiBatchSubmission> SubmitBatchAsync(
        IReadOnlyList<AiBatchRequestItem> items,
        CancellationToken ct = default);

    /// <summary>Poll a previously submitted batch; when ended, the result carries the per-item outcomes.</summary>
    Task<AiBatchPollResult> PollBatchAsync(
        string providerBatchId,
        CancellationToken ct = default);
}

/// <summary>One request inside a batch. <paramref name="CustomId"/> is chosen by the caller and echoed back on the result.</summary>
public sealed record AiBatchRequestItem(string CustomId, AiRequest Request);

/// <summary>Result of <see cref="IAiBatchGateway.SubmitBatchAsync"/>.</summary>
public sealed record AiBatchSubmission
{
    public required bool Successed { get; init; }

    /// <summary>Provider batch id. Null when <see cref="Successed"/> is false.</summary>
    public string? ProviderBatchId { get; init; }

    /// <summary>Typed, safe error. Non-null when <see cref="Successed"/> is false.</summary>
    public AiError? Error { get; init; }

    public static AiBatchSubmission Ok(string providerBatchId) =>
        new() { Successed = true, ProviderBatchId = providerBatchId };

    public static AiBatchSubmission Fail(AiError error) =>
        new() { Successed = false, Error = error };
}

/// <summary>Result of <see cref="IAiBatchGateway.PollBatchAsync"/>.</summary>
public sealed record AiBatchPollResult
{
    /// <summary>True when the poll call itself succeeded (the batch may still be <see cref="AiBatchStatus.InProgress"/>).</summary>
    public required bool Successed { get; init; }

    public AiBatchStatus Status { get; init; }

    public int SucceededCount { get; init; }
    public int ErroredCount { get; init; }
    public int ExpiredCount { get; init; }
    public int CanceledCount { get; init; }

    /// <summary>Per-item outcomes; populated only when <see cref="Status"/> is <see cref="AiBatchStatus.Ended"/>.</summary>
    public IReadOnlyList<AiBatchItemResult> Items { get; init; } = [];

    /// <summary>Typed, safe error. Non-null when <see cref="Successed"/> is false.</summary>
    public AiError? Error { get; init; }

    public static AiBatchPollResult Fail(AiError error) =>
        new() { Successed = false, Error = error };
}

/// <summary>Outcome of a single batch item, matched back to the request by <paramref name="CustomId"/> (order is not guaranteed).</summary>
/// <param name="CustomId">Echo of <see cref="AiBatchRequestItem.CustomId"/>.</param>
/// <param name="Outcome">Terminal outcome of this item.</param>
/// <param name="Content">Raw model text. Non-null only when <paramref name="Outcome"/> is <see cref="AiBatchItemOutcome.Succeeded"/>. UNSCREENED.</param>
/// <param name="Usage">Usage telemetry (best-effort; null when not reported).</param>
/// <param name="Error">Typed, safe error for non-succeeded items.</param>
public sealed record AiBatchItemResult(
    string CustomId,
    AiBatchItemOutcome Outcome,
    string? Content,
    AiUsage? Usage,
    AiError? Error);

/// <summary>Lifecycle of a provider batch as seen through the seam.</summary>
public enum AiBatchStatus
{
    InProgress,
    Ended,
    Canceled,
    Expired,
    NotFound,
}

/// <summary>Terminal outcome of one batch item.</summary>
public enum AiBatchItemOutcome
{
    Succeeded,
    Errored,
    Expired,
    Canceled,
}
