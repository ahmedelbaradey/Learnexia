using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Shared.Kernel.Responses;

namespace Learnexia.Modules.Ai.Application.Abstractions;

/// <summary>
/// Persistence seam for <see cref="AiBatchJob"/> / <see cref="AiBatchJobItem"/> (P3-15). EF-free; the
/// implementation lives in Ai.Infrastructure. Status transitions are plain methods (no State pattern).
/// Concurrency: job rows carry the Npgsql <c>xmin</c> token; a lost race returns <c>false</c> / skips the row
/// rather than throwing. Jobs never persist prompt text or model output.
/// </summary>
public interface IAiBatchJobStore
{
    /// <summary>
    /// Creates a <see cref="AiBatchJobStatus.Pending"/> job together with its items in ONE explicit transaction.
    /// Never throws for persistence conflicts: a violation of the in-flight idempotency-key unique index (another
    /// run already holds one of the keys) is reported as <see cref="AiBatchCreateOutcome.DuplicateInFlight"/>, any
    /// other persistence failure as <see cref="AiBatchCreateOutcome.Failed"/>. The change tracker is cleared on failure.
    /// </summary>
    Task<AiBatchCreateResult> CreatePendingAsync(AiBatchJob job, IReadOnlyList<AiBatchJobItem> items, CancellationToken ct);

    /// <summary>Pending → Submitted; stores the provider batch id and stamps <c>SubmittedAtUtc</c>.</summary>
    Task<bool> MarkSubmittedAsync(long jobId, string providerBatchId, CancellationToken ct);

    /// <summary>
    /// Claims up to <paramref name="max"/> Submitted — or stranded Processing (a run died mid-way) — jobs not polled within <paramref name="minPollInterval"/>
    /// (oldest <c>LastPolledAtUtc</c> first), stamping <c>LastPolledAtUtc</c> and incrementing <c>PollAttempts</c>
    /// guarded by the xmin token. Jobs lost to a concurrent claimer are skipped. Returned jobs exclude items.
    /// </summary>
    Task<IReadOnlyList<AiBatchJob>> ClaimSubmittedJobsAsync(int max, TimeSpan minPollInterval, CancellationToken ct);

    /// <summary>Records provider request counts on a job (while still InProgress).</summary>
    Task<bool> RecordCountsAsync(long jobId, int succeeded, int errored, int expired, int canceled, CancellationToken ct);

    /// <summary>Submitted → Processing (provider reported Ended); stamps <c>EndedAtUtc</c> and counts.</summary>
    Task<bool> MarkProcessingAsync(long jobId, int succeeded, int errored, int expired, int canceled, CancellationToken ct);

    /// <summary>Items of the job still in <see cref="AiBatchItemStatus.Submitted"/> (read-only snapshot).</summary>
    Task<IReadOnlyList<AiBatchJobItem>> GetSubmittedItemsAsync(long jobId, CancellationToken ct);

    /// <summary>
    /// Terminal transition for one item. Only applies when the item is still <see cref="AiBatchItemStatus.Submitted"/>
    /// (idempotent re-processing); returns false when skipped.
    /// </summary>
    Task<bool> MarkItemAsync(long itemId, AiBatchItemStatus status, string? resultRef, string? errorCode, CancellationToken ct);

    /// <summary>
    /// Final transition for a job (Completed / Failed / Expired / Canceled). Rolls Persisted/Skipped/Rejected counts up
    /// from the items, ACCUMULATES <paramref name="actualCostUsd"/> onto any cost already recorded (null = nothing recorded; the stored value stays null if never recorded), and moves any item still Submitted to <paramref name="freedItemStatus"/> so its idempotency
    /// key is no longer in flight. Freed items carry <paramref name="errorCode"/>, or
    /// <see cref="AiBatchItemErrorCodes.ResultMissing"/> when none is given (e.g. a Completed job whose provider
    /// result line was unknown, unreadable or oversized and dropped by the provider). No-op (false) when the job is already terminal.
    /// </summary>
    Task<bool> FinalizeAsync(
        long jobId, AiBatchJobStatus finalStatus, string? errorCode,
        AiBatchItemStatus freedItemStatus, decimal? actualCostUsd, CancellationToken ct);

    /// <summary>Subset of <paramref name="idempotencyKeys"/> that currently belong to an in-flight (Submitted) item.</summary>
    Task<IReadOnlySet<string>> GetInFlightKeysAsync(IReadOnlyCollection<string> idempotencyKeys, CancellationToken ct);

    /// <summary>True when a job of <paramref name="kind"/> is Pending / Submitted / Processing (admin trigger de-dup).</summary>
    Task<bool> HasInFlightJobOfKindAsync(AiBatchJobKind kind, CancellationToken ct);

    /// <summary>Sum of job costs (actual when known, else estimated) for jobs created since <paramref name="sinceUtc"/> that reached the provider (rolling daily spend).</summary>
    Task<decimal> SumSpendSinceAsync(DateTime sinceUtc, CancellationToken ct);

    /// <summary>
    /// Subset of <paramref name="idempotencyKeys"/> whose items ended Rejected* / PersistFailed / ProviderErrored at least
    /// <paramref name="maxFailures"/> times since <paramref name="sinceUtc"/> (per-key back-off: stop re-buying a key that keeps failing).
    /// </summary>
    Task<IReadOnlySet<string>> GetBackedOffKeysAsync(IReadOnlyCollection<string> idempotencyKeys, int maxFailures, DateTime sinceUtc, CancellationToken ct);

    /// <summary>Adds <paramref name="costUsd"/> to the job's ActualCostUsd (interrupted runs persist their partial cost so a resume sums, never loses or double-counts).</summary>
    Task<bool> AddActualCostAsync(long jobId, decimal costUsd, CancellationToken ct);

    /// <summary>
    /// Persists the job's CONSECUTIVE persistent-poll-error count in the existing <c>LastErrorCode</c> field
    /// (<c>POLL_ERR_n</c>; 0 clears it) — no schema change. Only meaningful while the job is in flight.
    /// </summary>
    Task<bool> SetConsecutivePollErrorsAsync(long jobId, int count, CancellationToken ct);

    /// <summary>Number of jobs in Pending / Submitted / Processing.</summary>
    Task<int> CountInFlightJobsAsync(CancellationToken ct);

    /// <summary>
    /// Fails (<c>ORPHAN_SUBMIT</c>) Pending jobs older than <paramref name="olderThan"/> (crash between row write and
    /// provider call). Returns how many were swept.
    /// </summary>
    Task<int> SweepOrphanPendingAsync(TimeSpan olderThan, CancellationToken ct);

    /// <summary>Paged job list (counts only, no items), newest first.</summary>
    Task<PaginatedResult<AiBatchJob>> GetPageAsync(int page, int pageSize, AiBatchJobStatus? status, CancellationToken ct);

    /// <summary>Single job (counts only, no items); null when not found.</summary>
    Task<AiBatchJob?> GetByIdAsync(long jobId, CancellationToken ct);
}

/// <summary>Outcome of <see cref="IAiBatchJobStore.CreatePendingAsync"/>.</summary>
public enum AiBatchCreateOutcome
{
    Created,

    /// <summary>The partial unique index on in-flight idempotency keys fired: a concurrent run owns one of these keys.</summary>
    DuplicateInFlight,

    /// <summary>Any other persistence failure.</summary>
    Failed,
}

/// <summary>Typed result of creating a job; <paramref name="JobId"/> is non-zero only when <see cref="AiBatchCreateOutcome.Created"/>.</summary>
public sealed record AiBatchCreateResult(AiBatchCreateOutcome Outcome, long JobId);

/// <summary>Stable item-level error codes (technical identifiers, never user-facing text).</summary>
public static class AiBatchItemErrorCodes
{
    public const string ResultMissing = "RESULT_MISSING";
}
