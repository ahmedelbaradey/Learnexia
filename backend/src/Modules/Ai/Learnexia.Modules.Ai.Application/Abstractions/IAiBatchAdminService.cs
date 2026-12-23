using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Application.Features.AdminBatch.Dtos;
using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Shared.Kernel.Responses;

namespace Learnexia.Modules.Ai.Application.Abstractions;

/// <summary>
/// Admin-surface service for the offline batch jobs (P3-15 BE-11). EF-free and Hangfire-free from the
/// Application point of view: the implementation (Ai.Infrastructure) enqueues the background jobs and reads job rows.
/// Reads return COUNTS and STATUS only — never items, prompts or model output.
/// </summary>
public interface IAiBatchAdminService
{
    /// <summary>True when <c>Ai:Batch:Enabled</c> is set. Triggers are refused while false.</summary>
    bool IsEnabled { get; }

    /// <summary>Enqueues one cache pre-warm run for <paramref name="scope"/>. Returns the background job id.</summary>
    string EnqueuePreWarm(AiBatchRunScope scope);

    /// <summary>Enqueues one bulk question-generation run for <paramref name="scope"/>. Returns the background job id.</summary>
    string EnqueueQuestionGeneration(AiBatchRunScope scope);

    /// <summary>True when a job of this kind is already Pending/Submitted/Processing (triggers are refused meanwhile).</summary>
    Task<bool> IsRunInFlightAsync(AiBatchJobKind kind, CancellationToken ct);

    Task<PaginatedResult<AiBatchJobDto>> GetJobsAsync(int page, int pageSize, AiBatchJobStatus? status, CancellationToken ct);

    Task<AiBatchJobDto?> GetJobAsync(long jobId, CancellationToken ct);
}
