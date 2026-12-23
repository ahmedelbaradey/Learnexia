using FluentValidation;
using Learnexia.Modules.Ai.Application.Batch;
using Microsoft.Extensions.Localization;
using Resources;

namespace Learnexia.Modules.Ai.Application.Features.AdminBatch.Commands.TriggerQuestions;

/// <summary>Bounds the admin question-generation scope (runs via <c>ValidationBehavior</c>, commands only).</summary>
public sealed class TriggerAiBatchQuestionsCommandValidator : AbstractValidator<TriggerAiBatchQuestionsCommand>
{
    private const int MinSubjectCode = 0;
    private const int MaxSubjectCode = 3;

    public TriggerAiBatchQuestionsCommandValidator(IStringLocalizer<SharedResources> localizer)
    {
        When(c => c.SubjectCode.HasValue, () =>
            RuleFor(c => c.SubjectCode!.Value)
                .InclusiveBetween(MinSubjectCode, MaxSubjectCode)
                .WithMessage(localizer[SharedResourcesKey.AiBatchInvalidSubjectCode]));

        When(c => c.GradeId.HasValue, () =>
            RuleFor(c => c.GradeId!.Value)
                .GreaterThan(0)
                .WithMessage(localizer[SharedResourcesKey.AiBatchInvalidGradeId]));

        When(c => c.Language.HasValue, () =>
            RuleFor(c => c.Language!.Value)
                .IsInEnum()
                .WithMessage(localizer[SharedResourcesKey.AiBatchInvalidLanguage]));

        When(c => c.QuestionsPerSkill.HasValue, () =>
            RuleFor(c => c.QuestionsPerSkill!.Value)
                .InclusiveBetween(1, AiBatchLimits.MaxQuestionsPerSkill)
                .WithMessage(localizer[SharedResourcesKey.AiBatchInvalidQuestionsPerSkill]));
    }
}
