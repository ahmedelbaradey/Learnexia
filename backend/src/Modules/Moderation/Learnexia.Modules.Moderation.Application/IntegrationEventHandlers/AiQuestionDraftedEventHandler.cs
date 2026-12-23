using Learnexia.Modules.Moderation.Application.Abstractions;
using Learnexia.Modules.Moderation.Domain.Enums;
using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Kernel.Abstractions;
using MediatR;
using System.Text.Json.Nodes;

namespace Learnexia.Modules.Moderation.Application.IntegrationEventHandlers;

/// <summary>
/// Cross-module consumer of <see cref="AiQuestionDraftedIntegrationEvent"/> (P3-15). Enqueues one
/// <c>ModerationItem</c> (Status=Pending, Source=AiGeneratedQuestion) per drafted question via
/// <see cref="IModerationQueueWriter"/>, which owns idempotency (unique SourceEventId) and fail-soft.
///
/// <para>The event carries no question text; the item references the question by id only
/// (<c>ContentReference</c> = QuestionId). Moderation approval never publishes anything in Learning.</para>
/// </summary>
public sealed class AiQuestionDraftedEventHandler : INotificationHandler<AiQuestionDraftedIntegrationEvent>
{
    private readonly IModerationQueueWriter _writer;
    private readonly ILoggerManager _logger;

    public AiQuestionDraftedEventHandler(IModerationQueueWriter writer, ILoggerManager logger)
    {
        _writer = writer;
        _logger = logger;
    }

    public async Task Handle(AiQuestionDraftedIntegrationEvent notification, CancellationToken cancellationToken)
    {
        _logger.LogInfo(
            $"Moderation: received AiQuestionDraftedIntegrationEvent " +
            $"(SourceEventId={notification.SourceEventId}, QuestionId={notification.QuestionId}).");

        // PII-light verdict payload: opaque ids/facets only, no question text.
        var verdictJson = new JsonObject
        {
            ["questionId"] = notification.QuestionId,
            ["skillId"]    = notification.SkillId,
            ["gradeId"]    = notification.GradeId,
            ["language"]   = notification.Language,
        }.ToJsonString();

        await _writer.EnqueueIfNotExistsAsync(
            sourceEventId:    notification.SourceEventId,
            source:           ModerationSource.AiGeneratedQuestion,
            contentReference: notification.QuestionId.ToString(),
            safetyVerdict:    verdictJson,
            studentId:        null,
            taskKind:         null,
            subjectCode:      null,
            grade:            null, // GradeId is an entity id, not a grade number; carried in the verdict JSON
            detectedAt:       notification.GeneratedAtUtc,
            cancellationToken: cancellationToken);
    }
}
