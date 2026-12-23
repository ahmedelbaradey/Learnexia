using Learnexia.Modules.Ai.Application.Features.AdminBatch.Dtos;
using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Kernel.Messaging;
using Learnexia.Shared.Kernel.Responses;

namespace Learnexia.Modules.Ai.Application.Features.AdminBatch.Commands.TriggerPreWarm;

/// <summary>
/// Admin trigger for one cache pre-warm run (P3-15 BE-11). Every field narrows the run; null = all.
/// The scope is bounded by <see cref="TriggerAiBatchPreWarmCommandValidator"/>.
/// </summary>
public sealed record TriggerAiBatchPreWarmCommand : ICommand<BaseResponse<AiBatchTriggerDto>>
{
    /// <summary>Learning SubjectCode 0..3 (0=Math, 1=Science, 2=Arabic, 3=English).</summary>
    public int? SubjectCode { get; init; }

    /// <summary>Learning Grade.Id.</summary>
    public int? GradeId { get; init; }

    public TutorLanguage? Language { get; init; }
}
