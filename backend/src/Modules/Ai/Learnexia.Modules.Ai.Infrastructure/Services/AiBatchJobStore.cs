using Learnexia.Modules.Ai.Application.Abstractions;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Modules.Ai.Infrastructure.Persistence;
using Learnexia.Shared.Kernel.Responses;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Learnexia.Modules.Ai.Infrastructure.Services;

/// <summary>
/// EF implementation of <see cref="IAiBatchJobStore"/>. Commits with <c>SaveChangesAsync(userId: 0)</c> (system
/// background work, ADR-0001). The job + items insert is one explicit transaction (rule #3: no Unit of Work).
/// Concurrency conflicts on the xmin token are reported as <c>false</c>, and a violation of the in-flight
/// idempotency-key unique index on create is reported as a typed result — neither is thrown.
/// </summary>
public sealed class AiBatchJobStore : IAiBatchJobStore
{
    private const int SystemUserId = 0;

    private static readonly AiBatchJobStatus[] InFlightStatuses =
        { AiBatchJobStatus.Pending, AiBatchJobStatus.Submitted, AiBatchJobStatus.Processing };

    private readonly AiDbContext _db;

    public AiBatchJobStore(AiDbContext db) => _db = db;

    public async Task<AiBatchCreateResult> CreatePendingAsync(AiBatchJob job, IReadOnlyList<AiBatchJobItem> items, CancellationToken ct)
    {
        job.Status    = AiBatchJobStatus.Pending;
        job.CreatedAt = DateTime.UtcNow;
        foreach (var item in items)
        {
            item.Status = AiBatchItemStatus.Submitted;
            job.Items.Add(item);
        }

        try
        {
            // Multi-row write (job + N items): explicit transaction. InMemory provider ignores transactions.
            var strategy = _db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                _db.AiBatchJobs.Add(job);
                await _db.SaveChangesAsync(SystemUserId);
                await tx.CommitAsync(ct);
            });
            return new AiBatchCreateResult(AiBatchCreateOutcome.Created, job.Id);
        }
        catch (DbUpdateException ex)
        {
            // Nothing was committed (transaction disposed uncommitted). Drop the tracked graph so this
            // scoped context stays usable, then report a typed result instead of throwing.
            _db.ChangeTracker.Clear();
            var duplicate = ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
            return new AiBatchCreateResult(duplicate ? AiBatchCreateOutcome.DuplicateInFlight : AiBatchCreateOutcome.Failed, 0);
        }
    }

    public Task<bool> MarkSubmittedAsync(long jobId, string providerBatchId, CancellationToken ct) =>
        UpdateJobAsync(jobId, AiBatchJobStatus.Pending, job =>
        {
            job.Status          = AiBatchJobStatus.Submitted;
            job.ProviderBatchId = providerBatchId;
            job.SubmittedAtUtc  = DateTime.UtcNow;
        }, ct);

    public async Task<IReadOnlyList<AiBatchJob>> ClaimSubmittedJobsAsync(int max, TimeSpan minPollInterval, CancellationToken ct)
    {
        var now    = DateTime.UtcNow;
        var cutoff = now - minPollInterval;

        var candidates = await _db.AiBatchJobs
            .Where(j => (j.Status == AiBatchJobStatus.Submitted || j.Status == AiBatchJobStatus.Processing) &&
                        (j.LastPolledAtUtc == null || j.LastPolledAtUtc <= cutoff))
            .OrderBy(j => j.LastPolledAtUtc == null ? 0 : 1)
            .ThenBy(j => j.LastPolledAtUtc)
            .Take(max)
            .ToListAsync(ct);

        var claimed = new List<AiBatchJob>();
        foreach (var job in candidates)
        {
            job.LastPolledAtUtc = now;
            job.PollAttempts++;
            try
            {
                await _db.SaveChangesAsync(SystemUserId);
                claimed.Add(job);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Another worker claimed it first.
                _db.Entry(job).State = EntityState.Detached;
            }
        }
        return claimed;
    }

    public Task<bool> RecordCountsAsync(long jobId, int succeeded, int errored, int expired, int canceled, CancellationToken ct) =>
        UpdateJobAsync(jobId, AiBatchJobStatus.Submitted, job => SetCounts(job, succeeded, errored, expired, canceled), ct);

    public Task<bool> MarkProcessingAsync(long jobId, int succeeded, int errored, int expired, int canceled, CancellationToken ct) =>
        UpdateJobAsync(jobId, AiBatchJobStatus.Submitted, job =>
        {
            SetCounts(job, succeeded, errored, expired, canceled);
            job.Status     = AiBatchJobStatus.Processing;
            job.EndedAtUtc = DateTime.UtcNow;
        }, ct);

    public async Task<IReadOnlyList<AiBatchJobItem>> GetSubmittedItemsAsync(long jobId, CancellationToken ct) =>
        await _db.AiBatchJobItems.AsNoTracking()
            .Where(i => i.JobId == jobId && i.Status == AiBatchItemStatus.Submitted)
            .OrderBy(i => i.Id)
            .ToListAsync(ct);

    public async Task<bool> MarkItemAsync(long itemId, AiBatchItemStatus status, string? resultRef, string? errorCode, CancellationToken ct)
    {
        var item = await _db.AiBatchJobItems.FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null || item.Status != AiBatchItemStatus.Submitted)
            return false;

        item.Status         = status;
        item.ResultRef      = resultRef;
        item.ErrorCode      = errorCode;
        item.ProcessedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(SystemUserId);
        _db.Entry(item).State = EntityState.Detached;
        return true;
    }

    public async Task<bool> FinalizeAsync(
        long jobId, AiBatchJobStatus finalStatus, string? errorCode,
        AiBatchItemStatus freedItemStatus, decimal? actualCostUsd, CancellationToken ct)
    {
        var job = await _db.AiBatchJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null || !InFlightStatuses.Contains(job.Status))
            return false;

        var items = await _db.AiBatchJobItems.Where(i => i.JobId == jobId).ToListAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var item in items.Where(i => i.Status == AiBatchItemStatus.Submitted))
        {
            item.Status         = freedItemStatus;
            item.ErrorCode      = errorCode ?? AiBatchItemErrorCodes.ResultMissing;
            item.ProcessedAtUtc = now;
        }

        job.PersistedCount = items.Count(i => i.Status == AiBatchItemStatus.Persisted);
        job.SkippedCount   = items.Count(i => i.Status == AiBatchItemStatus.SkippedDuplicate);
        job.RejectedCount  = items.Count(i => i.Status is AiBatchItemStatus.RejectedSafety or AiBatchItemStatus.RejectedInvalid);
        job.Status         = finalStatus;
        job.LastErrorCode  = errorCode;
        if (actualCostUsd.HasValue)
            job.ActualCostUsd = (job.ActualCostUsd ?? 0m) + actualCostUsd.Value;   // accumulate across resumed runs
        job.EndedAtUtc   ??= now;
        job.CompletedAtUtc = now;

        try
        {
            await _db.SaveChangesAsync(SystemUserId);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    public async Task<IReadOnlySet<string>> GetInFlightKeysAsync(IReadOnlyCollection<string> idempotencyKeys, CancellationToken ct)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in idempotencyKeys.Distinct().Chunk(500))
        {
            var keys = chunk;
            var rows = await _db.AiBatchJobItems.AsNoTracking()
                .Where(i => i.Status == AiBatchItemStatus.Submitted && keys.Contains(i.IdempotencyKey))
                .Select(i => i.IdempotencyKey)
                .ToListAsync(ct);
            foreach (var k in rows) found.Add(k);
        }
        return found;
    }

    public Task<bool> HasInFlightJobOfKindAsync(AiBatchJobKind kind, CancellationToken ct) =>
        _db.AiBatchJobs.AsNoTracking().AnyAsync(j => j.JobKind == kind && InFlightStatuses.Contains(j.Status), ct);

    public async Task<decimal> SumSpendSinceAsync(DateTime sinceUtc, CancellationToken ct)
    {
        // Jobs that never reached the provider (no batch id) cost nothing. Materialize the two decimals: SUM over
        // a COALESCE of nullable decimals is simplest and portable done client-side on a bounded (24h) set.
        var rows = await _db.AiBatchJobs.AsNoTracking()
            .Where(j => j.CreatedAt >= sinceUtc && j.ProviderBatchId != null)
            .Select(j => new { j.ActualCostUsd, j.EstimatedCostUsd })
            .ToListAsync(ct);
        return rows.Sum(r => r.ActualCostUsd ?? r.EstimatedCostUsd ?? 0m);
    }

    private static readonly AiBatchItemStatus[] FailedItemStatuses =
    {
        AiBatchItemStatus.RejectedSafety, AiBatchItemStatus.RejectedInvalid,
        AiBatchItemStatus.PersistFailed, AiBatchItemStatus.ProviderErrored,
    };

    public async Task<IReadOnlySet<string>> GetBackedOffKeysAsync(
        IReadOnlyCollection<string> idempotencyKeys, int maxFailures, DateTime sinceUtc, CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (maxFailures <= 0) return result;
        foreach (var chunk in idempotencyKeys.Distinct().Chunk(500))
        {
            var keys = chunk;
            var failing = await _db.AiBatchJobItems.AsNoTracking()
                .Where(i => keys.Contains(i.IdempotencyKey) && i.ProcessedAtUtc >= sinceUtc && FailedItemStatuses.Contains(i.Status))
                .GroupBy(i => i.IdempotencyKey)
                .Select(g => new { Key = g.Key, Count = g.Count() })
                .ToListAsync(ct);
            foreach (var f in failing.Where(f => f.Count >= maxFailures)) result.Add(f.Key);
        }
        return result;
    }

    public async Task<bool> AddActualCostAsync(long jobId, decimal costUsd, CancellationToken ct)
    {
        var job = await _db.AiBatchJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null || !InFlightStatuses.Contains(job.Status)) return false;
        job.ActualCostUsd = (job.ActualCostUsd ?? 0m) + costUsd;
        return await SaveOrConflictAsync();
    }

    public async Task<bool> SetConsecutivePollErrorsAsync(long jobId, int count, CancellationToken ct)
    {
        var job = await _db.AiBatchJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null || !InFlightStatuses.Contains(job.Status)) return false;
        job.LastErrorCode = count > 0 ? AiBatchErrorCodes.PollErrorPrefix + count : null;
        return await SaveOrConflictAsync();
    }

    private async Task<bool> SaveOrConflictAsync()
    {
        try { await _db.SaveChangesAsync(SystemUserId); return true; }
        catch (DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); return false; }
    }

    public Task<int> CountInFlightJobsAsync(CancellationToken ct) =>
        _db.AiBatchJobs.AsNoTracking().CountAsync(j => InFlightStatuses.Contains(j.Status), ct);

    public async Task<int> SweepOrphanPendingAsync(TimeSpan olderThan, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow - olderThan;
        var ids = await _db.AiBatchJobs.AsNoTracking()
            .Where(j => j.Status == AiBatchJobStatus.Pending && j.CreatedAt <= cutoff)
            .Select(j => j.Id)
            .ToListAsync(ct);

        var swept = 0;
        foreach (var id in ids)
        {
            if (await FinalizeAsync(id, AiBatchJobStatus.Failed, "ORPHAN_SUBMIT", AiBatchItemStatus.Canceled, null, ct))
                swept++;
        }
        return swept;
    }

    public async Task<PaginatedResult<AiBatchJob>> GetPageAsync(int page, int pageSize, AiBatchJobStatus? status, CancellationToken ct)
    {
        page     = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = _db.AiBatchJobs.AsNoTracking().AsQueryable();
        if (status.HasValue)
            query = query.Where(j => j.Status == status.Value);

        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(j => j.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return PaginatedResult<AiBatchJob>.Success(rows, total, page, pageSize);
    }

    public Task<AiBatchJob?> GetByIdAsync(long jobId, CancellationToken ct) =>
        _db.AiBatchJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, ct);

    // ── helpers ───────────────────────────────────────────────────────────────

    private async Task<bool> UpdateJobAsync(long jobId, AiBatchJobStatus expected, Action<AiBatchJob> mutate, CancellationToken ct)
    {
        var job = await _db.AiBatchJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null || job.Status != expected)
            return false;

        mutate(job);
        try
        {
            await _db.SaveChangesAsync(SystemUserId);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private static void SetCounts(AiBatchJob job, int succeeded, int errored, int expired, int canceled)
    {
        job.SucceededCount = succeeded;
        job.ErroredCount   = errored;
        job.ExpiredCount   = expired;
        job.CanceledCount  = canceled;
    }
}
