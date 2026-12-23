using Hangfire;
using Learnexia.Modules.Ai.Application.Abstractions;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Application.Options;
using Learnexia.Modules.Ai.Application.Services;
using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Kernel.Abstractions;
using Microsoft.Extensions.Options;

namespace Learnexia.Modules.Ai.Infrastructure.Jobs;

/// <summary>
/// P3-15 recurring poller. Advances persisted batch jobs across poll cycles; ALL state lives in
/// <c>ai.AiBatchJobs</c>/<c>AiBatchJobItems</c>, so it survives restarts and Hangfire storage loss.
///
/// <para>Per cycle: sweep orphan <c>Pending</c> rows (crash between the row write and the provider call →
/// <c>ORPHAN_SUBMIT</c>, with a warning because the provider has no create idempotency key) → claim jobs (xmin-guarded) →
/// poll. <c>InProgress</c>: record counts. <c>Ended</c>: <c>Processing</c> → each result item processed once
/// (idempotent; non-<c>Submitted</c> items are skipped) → <c>Completed</c>. <c>Expired</c>/<c>Canceled</c>/<c>NotFound</c>:
/// terminal job status and every unprocessed item freed. Past <c>ResultRetentionDays</c> → <c>Failed</c>.</para>
///
/// <para><strong>Cleanup guarantee:</strong> unknown, unreadable or oversized result lines are dropped by the provider, so
/// their items would stay <c>Submitted</c> forever and pin their idempotency keys. Every terminal transition therefore
/// goes through <see cref="IAiBatchJobStore.FinalizeAsync"/> with a cleanup status that moves any item still
/// <c>Submitted</c> to a final status.</para>
///
/// <para>Routing by <c>JobKind</c> is a plain <c>switch</c> to the two jobs' result methods — no handler registry, no
/// base class, no state classes (rule #8). Those methods own screening; this class never sees unscreened content
/// persisted. Nothing throws out of <see cref="RunAsync"/>. Logs carry counts and codes only.</para>
/// </summary>
public sealed class AiBatchPollJob
{
    /// <summary>Provider marker written to <c>ai.AiUsageLogs</c> so batch (discounted) usage is distinguishable.</summary>
    public const string UsageProviderMarker = "Claude.Batch";

    private const int MaxJobsPerCycle = 10;
    private static readonly TimeSpan MinPollInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan OrphanPendingAge = TimeSpan.FromMinutes(30);

    private readonly IAiBatchGateway _gateway;
    private readonly IAiBatchJobStore _store;
    private readonly AiBatchGuard _guard;
    private readonly AiCachePreWarmJob _preWarm;
    private readonly AiQuestionBatchJob _questions;
    private readonly IAiUsageRecorder _usage;
    private readonly AiBatchOptions _options;
    private readonly ILoggerManager _logger;

    public AiBatchPollJob(
        IAiBatchGateway gateway,
        IAiBatchJobStore store,
        AiBatchGuard guard,
        AiCachePreWarmJob preWarm,
        AiQuestionBatchJob questions,
        IAiUsageRecorder usage,
        IOptions<AiBatchOptions> options,
        ILoggerManager logger)
    {
        _gateway   = gateway;
        _store     = store;
        _guard     = guard;
        _preWarm   = preWarm;
        _questions = questions;
        _usage     = usage;
        _options   = options.Value;
        _logger    = logger;
    }

    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution(timeoutInSeconds: 300)]
    public async Task RunAsync(CancellationToken ct = default)
    {
        try
        {
            if (!_options.Enabled)
            {
                _logger.LogInfo("P3-15 Poll: Ai:Batch is disabled — nothing to do.");
                return;
            }

            var swept = await _store.SweepOrphanPendingAsync(OrphanPendingAge, ct);
            if (swept > 0)
                _logger.LogWarn($"P3-15 Poll: failed {swept} orphan Pending batch job(s) ({AiBatchErrorCodes.OrphanSubmit}); " +
                                "the provider may have accepted a batch that was never recorded (bounded cost).");

            var claimed = await _store.ClaimSubmittedJobsAsync(MaxJobsPerCycle, MinPollInterval, ct);
            foreach (var job in claimed)
            {
                try
                {
                    await PollOneAsync(job, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, $"P3-15 Poll: job {job.Id} failed this cycle (fail-soft; retried next cycle).");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "P3-15 Poll: cycle aborted (fail-soft).");
        }
    }

    private async Task PollOneAsync(AiBatchJob job, CancellationToken ct)
    {
        if (job.SubmittedAtUtc is { } submittedAt &&
            DateTime.UtcNow - submittedAt > TimeSpan.FromDays(Math.Clamp(_options.ResultRetentionDays, 1, AiBatchLimits.MaxResultRetentionDays)))
        {
            await _store.FinalizeAsync(job.Id, AiBatchJobStatus.Failed, AiBatchErrorCodes.RetentionExceeded,
                AiBatchItemStatus.Expired, null, ct);
            return;
        }

        if (string.IsNullOrEmpty(job.ProviderBatchId))
        {
            await _store.FinalizeAsync(job.Id, AiBatchJobStatus.Failed, AiBatchErrorCodes.OrphanSubmit,
                AiBatchItemStatus.Canceled, null, ct);
            return;
        }

        var poll = await _gateway.PollBatchAsync(job.ProviderBatchId, ct);
        if (!poll.Successed)
        {
            // Persistent-class failures (auth/bad-request, oversized results) count CONSECUTIVELY (dedicated counter kept in
            // LastErrorCode, no schema change) and fail the job after N so it cannot pin an in-flight slot forever.
            // Transient ones (rate-limit/5xx/timeout) neither count nor reset: they say nothing about the job.
            var persistent = poll.Error?.Kind == AiErrorKind.BadRequest || poll.Error?.SafeMessage == AiBatchErrorCodes.ResultsTooLarge;
            if (!persistent)
            {
                _logger.LogWarn($"P3-15 Poll: job {job.Id} poll failed code={AiBatchErrorCodes.FromProviderError(poll.Error)}; retrying next cycle.");
                return;
            }

            var consecutive = AiBatchErrorCodes.ConsecutivePollErrors(job.LastErrorCode) + 1;
            if (consecutive >= AiBatchLimits.MaxConsecutivePollErrors)
            {
                var code = poll.Error?.SafeMessage == AiBatchErrorCodes.ResultsTooLarge
                    ? AiBatchErrorCodes.ResultsTooLarge : AiBatchErrorCodes.PollFailedPersistent;
                await _store.FinalizeAsync(job.Id, AiBatchJobStatus.Failed, code, AiBatchItemStatus.ProviderErrored, null, ct);
                _logger.LogWarn($"P3-15 Poll: job {job.Id} failed after {consecutive} consecutive poll errors code={code}.");
            }
            else
            {
                await _store.SetConsecutivePollErrorsAsync(job.Id, consecutive, ct);
                _logger.LogWarn($"P3-15 Poll: job {job.Id} poll error {consecutive}/{AiBatchLimits.MaxConsecutivePollErrors} " +
                                $"code={AiBatchErrorCodes.FromProviderError(poll.Error)}; retrying next cycle.");
            }
            return;
        }

        // A successful poll resets the consecutive-error counter.
        if (AiBatchErrorCodes.ConsecutivePollErrors(job.LastErrorCode) > 0)
            await _store.SetConsecutivePollErrorsAsync(job.Id, 0, ct);

        switch (poll.Status)
        {
            case AiBatchStatus.InProgress when job.Status == AiBatchJobStatus.Submitted:
                await _store.RecordCountsAsync(job.Id, poll.SucceededCount, poll.ErroredCount, poll.ExpiredCount, poll.CanceledCount, ct);
                break;

            case AiBatchStatus.NotFound:
                await _store.FinalizeAsync(job.Id, AiBatchJobStatus.Failed, AiBatchErrorCodes.BatchNotFound,
                    AiBatchItemStatus.Canceled, null, ct);
                break;

            case AiBatchStatus.Canceled:
                await _store.FinalizeAsync(job.Id, AiBatchJobStatus.Canceled, null, AiBatchItemStatus.Canceled, null, ct);
                break;

            case AiBatchStatus.Expired:
                await _store.FinalizeAsync(job.Id, AiBatchJobStatus.Expired, null, AiBatchItemStatus.Expired, null, ct);
                break;

            case AiBatchStatus.Ended:
                await ProcessEndedAsync(job, poll, ct);
                break;
        }
    }

    private async Task ProcessEndedAsync(AiBatchJob job, AiBatchPollResult poll, CancellationToken ct)
    {
        // Submitted → Processing (xmin-guarded). A job already Processing was stranded by a dead run: resume it.
        if (job.Status == AiBatchJobStatus.Submitted &&
            !await _store.MarkProcessingAsync(job.Id, poll.SucceededCount, poll.ErroredCount, poll.ExpiredCount, poll.CanceledCount, ct))
            return; // lost the race to another worker

        var results = poll.Items
            .GroupBy(i => i.CustomId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var items = await _store.GetSubmittedItemsAsync(job.Id, ct);
        decimal cost = 0m;
        var recorded = false;

        try
        {
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();   // leave the job Processing; the next cycle resumes it
                try
                {
                    // No result line for this item: left Submitted and freed by FinalizeAsync below.
                    if (!results.TryGetValue(item.CustomId, out var result)) continue;

                    AiBatchItemOutcomeRecord outcome;
                    if (result.Outcome == AiBatchItemOutcome.Succeeded)
                    {
                        outcome = job.JobKind switch
                        {
                            AiBatchJobKind.CachePreWarm       => await _preWarm.ProcessResultAsync(job, item, result, ct),
                            AiBatchJobKind.QuestionGeneration => await _questions.ProcessResultAsync(job, item, result, ct),
                            _ => new AiBatchItemOutcomeRecord(AiBatchItemStatus.RejectedInvalid, null, AiBatchErrorCodes.PayloadInvalid),
                        };
                    }
                    else
                    {
                        outcome = new AiBatchItemOutcomeRecord(MapProviderOutcome(result.Outcome), null,
                            AiBatchErrorCodes.FromProviderError(result.Error));
                    }

                    // Usage/cost only when THIS run actually moved the item out of Submitted. An item a previous (interrupted)
                    // run already finished is skipped by MarkItemAsync, so a resume never records its usage twice.
                    if (await _store.MarkItemAsync(item.Id, outcome.Status, outcome.ResultRef, outcome.ErrorCode, ct)
                        && result.Outcome == AiBatchItemOutcome.Succeeded && result.Usage is not null)
                    {
                        cost += RecordUsage(job, result);
                        recorded = true;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, $"P3-15 Poll: item {item.Id} of job {job.Id} failed (fail-soft).");
                    await _store.MarkItemAsync(item.Id, AiBatchItemStatus.PersistFailed, null, AiBatchErrorCodes.ItemException, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Interrupted mid-way: persist what this run already billed so the resumed run adds to it (sum, not loss).
            if (recorded) await _store.AddActualCostAsync(job.Id, cost, CancellationToken.None);
            throw;
        }

        // Anything still Submitted (result line dropped by the provider) is moved to a final status here.
        await _store.FinalizeAsync(job.Id, AiBatchJobStatus.Completed, null, AiBatchItemStatus.ProviderErrored,
            recorded ? cost : null, ct);
    }

    /// <summary>Records the item's usage at the DISCOUNTED price under the batch provider marker. Platform cost: no student, no energy.</summary>
    private decimal RecordUsage(AiBatchJob job, AiBatchItemResult result)
    {
        if (result.Usage is null) return 0m;

        var cost = _guard.CostOf(job.ModelId, result.Usage.PromptTokens, result.Usage.CompletionTokens);
        var task = job.JobKind == AiBatchJobKind.QuestionGeneration ? AiTaskKind.QuestionGeneration : AiTaskKind.Explain;
        _usage.Record(result.Usage with { Provider = UsageProviderMarker, ModelId = job.ModelId, EstimatedCostUsd = cost }, task);
        return cost;
    }

    private static AiBatchItemStatus MapProviderOutcome(AiBatchItemOutcome outcome) => outcome switch
    {
        AiBatchItemOutcome.Expired  => AiBatchItemStatus.Expired,
        AiBatchItemOutcome.Canceled => AiBatchItemStatus.Canceled,
        _                           => AiBatchItemStatus.ProviderErrored,
    };
}
