using Learnexia.Modules.Ai.Application.Features.AdminBatch.Dtos;
using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Kernel.Messaging;
using Learnexia.Shared.Kernel.Responses;

namespace Learnexia.Modules.Ai.Application.Features.AdminBatch.Commands.TriggerQuestions;

/// <summary>
/// Admin trigger for one bulk Draft-question generation run (P3-15 BE-11). Every field narrows the run; null = all
/// (QuestionsPerSkill null = the configured value). Bounded by <see cref="TriggerAiBatchQuestionsCommandValidator"/>.
/// </summary>
public sealed record TriggerAiBatchQuestionsCommand : ICommand<BaseResponse<AiBatchTriggerDto>>
{
    /// <summary>Learning SubjectCode 0..3 (0=Math, 1=Science, 2=Arabic, 3=English).</summary>
    public int? SubjectCode { get; init; }

    /// <summary>Learning Grade.Id.</summary>
    public int? GradeId { get; init; }

    public TutorLanguage? Language { get; init; }

    /// <summary>Questions requested per skill; capped by <see cref="Batch.AiBatchLimits.MaxQuestionsPerSkill"/>.</summary>
    public int? QuestionsPerSkill { get; init; }
}
