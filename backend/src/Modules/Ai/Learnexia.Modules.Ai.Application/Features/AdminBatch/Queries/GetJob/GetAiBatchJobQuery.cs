using Learnexia.Modules.Ai.Application.Features.AdminBatch.Dtos;
using Learnexia.Shared.Kernel.Messaging;
using Learnexia.Shared.Kernel.Responses;

namespace Learnexia.Modules.Ai.Application.Features.AdminBatch.Queries.GetJob;

/// <summary>Single batch job by id (counts and status only).</summary>
public record GetAiBatchJobQuery(long Id) : IQuery<BaseResponse<AiBatchJobDto>>;
