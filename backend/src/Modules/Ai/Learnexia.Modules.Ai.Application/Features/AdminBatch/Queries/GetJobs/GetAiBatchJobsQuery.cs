using Learnexia.Modules.Ai.Application.Features.AdminBatch.Dtos;
using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Shared.Kernel.Messaging;
using Learnexia.Shared.Kernel.Responses;

namespace Learnexia.Modules.Ai.Application.Features.AdminBatch.Queries.GetJobs;

/// <summary>Paged, newest-first list of batch jobs (counts and status only). Queries are not auto-validated; the handler clamps inputs.</summary>
public record GetAiBatchJobsQuery : IQuery<BaseResponse<PaginatedResult<AiBatchJobDto>>>
{
    public AiBatchJobStatus? Status { get; init; }

    /// <summary>1-based page number. Defaults to 1.</summary>
    public int PageNumber { get; init; } = 1;

    /// <summary>Page size, bounded to 1–100. Defaults to 20.</summary>
    public int PageSize { get; init; } = 20;
}
