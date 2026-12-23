namespace Learnexia.Shared.Contracts.Ai;

/// <summary>
/// Published (fail-soft) by the Ai bulk-question job after a Draft question has been created by Learning
/// (P3-15). Consumed by the Moderation module to enqueue one <c>ModerationItem</c> with source
/// <c>AiGeneratedQuestion</c> for human review. Approval never publishes the question — that stays
/// the explicit P7-05 lifecycle transition.
///
/// <para><strong>PII-light:</strong> carries only opaque ids and facets — never question text or answers.</para>
/// <para><strong>Dedup:</strong> <see cref="SourceEventId"/> is deterministic from the question's
/// <c>GenerationKey</c>, so redelivery/re-run cannot enqueue a second moderation item.</para>
/// </summary>
/// <param name="EventId">Unique id per publish.</param>
/// <param name="SourceEventId">Deterministic Guid derived from the GenerationKey (idempotency key).</param>
/// <param name="QuestionId">Learning QuizQuestion.Id — opaque content reference, no FK.</param>
/// <param name="SkillId">Target skill id (plain int).</param>
/// <param name="GradeId">Target grade id (plain int).</param>
/// <param name="Language">Language code of the question ("ar"/"en").</param>
/// <param name="GeneratedAtUtc">UTC time the draft was created.</param>
public sealed record AiQuestionDraftedIntegrationEvent(
    Guid EventId,
    Guid SourceEventId,
    int QuestionId,
    int SkillId,
    int GradeId,
    string Language,
    DateTime GeneratedAtUtc) : IIntegrationEvent
{
    DateTime IIntegrationEvent.OccurredOnUtc => GeneratedAtUtc;
}
