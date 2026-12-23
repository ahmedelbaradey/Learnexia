using Learnexia.Modules.Ai.Application.Abstractions;
using Learnexia.Modules.Ai.Application.Features.AdminBatch.Dtos;
using Learnexia.Shared.Kernel.Abstractions;
using Learnexia.Shared.Kernel.Messaging;
using Learnexia.Shared.Kernel.Responses;
using Microsoft.Extensions.Localization;
using Resources;

namespace Learnexia.Modules.Ai.Application.Features.AdminBatch.Queries.GetJob;

/// <summary>Handles <see cref="GetAiBatchJobQuery"/>. Unknown id = localized 404.</summary>
public sealed class GetAiBatchJobQueryHandler
    : BaseResponseHandler, IQueryHandler<GetAiBatchJobQuery, BaseResponse<AiBatchJobDto>>
{
    private readonly IAiBatchAdminService _admin;
    private readonly ILoggerManager _logger;
    private readonly IStringLocalizer<SharedResources> _localizer;

    public GetAiBatchJobQueryHandler(IAiBatchAdminService admin, ILoggerManager logger, IStringLocalizer<SharedResources> localizer)
    {
        _admin     = admin;
        _logger    = logger;
        _localizer = localizer;
    }

    public async Task<BaseResponse<AiBatchJobDto>> Handle(GetAiBatchJobQuery request, CancellationToken cancellationToken)
    {
        try
        {
            var job = await _admin.GetJobAsync(request.Id, cancellationToken);
            if (job is null)
                return NotFound<AiBatchJobDto>(_localizer[SharedResourcesKey.AiBatchJobNotFound].Value);

            var response = Success(job);
            response.Message = _localizer[SharedResourcesKey.AiBatchJobsRetrievedSuccessfully].Value;
            return response;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error: in GetAiBatchJobQuery");
            return ServerError<AiBatchJobDto>();
        }
    }
}
