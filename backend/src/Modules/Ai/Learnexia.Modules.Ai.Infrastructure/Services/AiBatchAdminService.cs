using Hangfire;
using Learnexia.Modules.Ai.Application.Abstractions;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Application.Features.AdminBatch.Dtos;
using Learnexia.Modules.Ai.Application.Options;
using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Modules.Ai.Infrastructure.Jobs;
using Learnexia.Shared.Kernel.Responses;
using Microsoft.Extensions.Options;

namespace Learnexia.Modules.Ai.Infrastructure.Services;

/// <summary>
/// Admin surface over the offline batch jobs (P3-15 BE-11): enqueues bounded runs through Hangfire and reads job rows
/// as COUNTS/STATUS only (no items, prompts, model output or provider ids). Mirrors the ReEmbed trigger shape; the
/// Hangfire dependency stays in Infrastructure so Application remains framework-free.
/// </summary>
public sealed class AiBatchAdminService : IAiBatchAdminService
{
    private readonly IAiBatchJobStore _store;
    private readonly IBackgroundJobClient _jobs;
    private readonly AiBatchOptions _options;

    public AiBatchAdminService(IAiBatchJobStore store, IBackgroundJobClient jobs, IOptions<AiBatchOptions> options)
    {
        _store   = store;
        _jobs    = jobs;
        _options = options.Value;
    }

    public bool IsEnabled => _options.Enabled;

    public string EnqueuePreWarm(AiBatchRunScope scope) =>
        _jobs.Enqueue<AiCachePreWarmJob>(job => job.RunAsync(scope, CancellationToken.None));

    public string EnqueueQuestionGeneration(AiBatchRunScope scope) =>
        _jobs.Enqueue<AiQuestionBatchJob>(job => job.RunAsync(scope, CancellationToken.None));

    public Task<bool> IsRunInFlightAsync(AiBatchJobKind kind, CancellationToken ct) =>
        _store.HasInFlightJobOfKindAsync(kind, ct);

    public async Task<PaginatedResult<AiBatchJobDto>> GetJobsAsync(int page, int pageSize, AiBatchJobStatus? status, CancellationToken ct)
    {
        var rows = await _store.GetPageAsync(page, pageSize, status, ct);
        return PaginatedResult<AiBatchJobDto>.Success(
            rows.Data.Select(ToDto).ToList(), rows.TotalCount, rows.CurrentPage, rows.PageSize);
    }

    public async Task<AiBatchJobDto?> GetJobAsync(long jobId, CancellationToken ct)
    {
        var job = await _store.GetByIdAsync(jobId, ct);
        return job is null ? null : ToDto(job);
    }

    private static AiBatchJobDto ToDto(AiBatchJob j) => new(
        j.Id, j.JobKind, j.Status, j.ModelId,
        j.RequestCount, j.SucceededCount, j.ErroredCount, j.ExpiredCount, j.CanceledCount,
        j.PersistedCount, j.SkippedCount, j.RejectedCount,
        j.EstimatedCostUsd, j.ActualCostUsd,
        j.TriggerSource, j.TriggeredByUserId,
        j.CreatedAt, j.SubmittedAtUtc, j.LastPolledAtUtc, j.CompletedAtUtc,
        j.PollAttempts, j.LastErrorCode);
}
