using Learnexia.Modules.Ai.Application.Abstractions;
using Learnexia.Modules.Ai.Application.Features.AdminBatch.Dtos;
using Learnexia.Shared.Kernel.Abstractions;
using Learnexia.Shared.Kernel.Messaging;
using Learnexia.Shared.Kernel.Responses;
using Microsoft.Extensions.Localization;
using Resources;

namespace Learnexia.Modules.Ai.Application.Features.AdminBatch.Queries.GetJobs;

/// <summary>Handles <see cref="GetAiBatchJobsQuery"/>: clamps paging, delegates to <see cref="IAiBatchAdminService"/>. Empty page = HTTP 200.</summary>
public sealed class GetAiBatchJobsQueryHandler
    : BaseResponseHandler, IQueryHandler<GetAiBatchJobsQuery, BaseResponse<PaginatedResult<AiBatchJobDto>>>
{
    private readonly IAiBatchAdminService _admin;
    private readonly ILoggerManager _logger;
    private readonly IStringLocalizer<SharedResources> _localizer;

    public GetAiBatchJobsQueryHandler(IAiBatchAdminService admin, ILoggerManager logger, IStringLocalizer<SharedResources> localizer)
    {
        _admin     = admin;
        _logger    = logger;
        _localizer = localizer;
    }

    public async Task<BaseResponse<PaginatedResult<AiBatchJobDto>>> Handle(GetAiBatchJobsQuery request, CancellationToken cancellationToken)
    {
        try
        {
            var pageSize   = Math.Clamp(request.PageSize, 1, 100);
            var pageNumber = request.PageNumber < 1 ? 1 : request.PageNumber;

            var result = await _admin.GetJobsAsync(pageNumber, pageSize, request.Status, cancellationToken);

            if (result.TotalCount == 0)
                return EmptyCollection(PaginatedResult<AiBatchJobDto>.Success(new List<AiBatchJobDto>(), 0, pageNumber, pageSize));

            var response = Success(result);
            response.Message = _localizer[SharedResourcesKey.AiBatchJobsRetrievedSuccessfully].Value;
            return response;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error: in GetAiBatchJobsQuery");
            return ServerError<PaginatedResult<AiBatchJobDto>>();
        }
    }
}
