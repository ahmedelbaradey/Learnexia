using Learnexia.Modules.Ai.Application.Abstractions;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Application.Features.AdminBatch.Dtos;
using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Shared.Kernel.Abstractions;
using Learnexia.Shared.Kernel.Messaging;
using Learnexia.Shared.Kernel.Responses;
using Microsoft.Extensions.Localization;
using Resources;

namespace Learnexia.Modules.Ai.Application.Features.AdminBatch.Commands.TriggerQuestions;

/// <summary>
/// Handles <see cref="TriggerAiBatchQuestionsCommand"/>: refuses (localized) while <c>Ai:Batch:Enabled</c> is off,
/// otherwise enqueues the run through <see cref="IAiBatchAdminService"/> and returns the background-job id.
/// </summary>
public sealed class TriggerAiBatchQuestionsCommandHandler
    : BaseResponseHandler, ICommandHandler<TriggerAiBatchQuestionsCommand, BaseResponse<AiBatchTriggerDto>>
{
    private readonly IAiBatchAdminService _admin;
    private readonly ICurrentUserService _currentUser;
    private readonly ILoggerManager _logger;
    private readonly IStringLocalizer<SharedResources> _localizer;

    public TriggerAiBatchQuestionsCommandHandler(
        IAiBatchAdminService admin,
        ICurrentUserService currentUser,
        ILoggerManager logger,
        IStringLocalizer<SharedResources> localizer)
    {
        _admin       = admin;
        _currentUser = currentUser;
        _logger      = logger;
        _localizer   = localizer;
    }

    public async Task<BaseResponse<AiBatchTriggerDto>> Handle(TriggerAiBatchQuestionsCommand request, CancellationToken cancellationToken)
    {
        try
        {
            if (!_admin.IsEnabled)
                return BadRequest<AiBatchTriggerDto>(_localizer[SharedResourcesKey.AiBatchDisabled].Value);

            // L3: one run of a kind at a time — repeated triggers must not stack Hangfire jobs that repeat expensive resolution.
            if (await _admin.IsRunInFlightAsync(AiBatchJobKind.QuestionGeneration, cancellationToken))
                return Conflict<AiBatchTriggerDto>(_localizer[SharedResourcesKey.AiBatchRunAlreadyInFlight].Value);

            var scope = new AiBatchRunScope
            {
                SubjectCode       = request.SubjectCode,
                GradeId           = request.GradeId,
                Language          = request.Language,
                QuestionsPerSkill = request.QuestionsPerSkill,
                Source            = AiBatchTriggerSource.Admin,
                TriggeredByUserId = _currentUser.UserId,
            };

            var jobId = _admin.EnqueueQuestionGeneration(scope);
            _logger.LogInfo($"P3-15 AdminAiBatch: question-generation run enqueued (backgroundJobId={jobId}).");

            var response = Success(new AiBatchTriggerDto(jobId, AiBatchJobKind.QuestionGeneration));
            response.Message = _localizer[SharedResourcesKey.AiBatchQuestionGenEnqueued].Value;
            return response;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error: in TriggerAiBatchQuestionsCommand");
            return ServerError<AiBatchTriggerDto>();
        }
    }
}
