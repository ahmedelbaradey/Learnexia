using FluentValidation;
using Microsoft.Extensions.Localization;
using Resources;

namespace Learnexia.Modules.Ai.Application.Features.AdminBatch.Commands.TriggerPreWarm;

/// <summary>Bounds the admin pre-warm scope (runs via <c>ValidationBehavior</c>, commands only).</summary>
public sealed class TriggerAiBatchPreWarmCommandValidator : AbstractValidator<TriggerAiBatchPreWarmCommand>
{
    private const int MinSubjectCode = 0;
    private const int MaxSubjectCode = 3;

    public TriggerAiBatchPreWarmCommandValidator(IStringLocalizer<SharedResources> localizer)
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
    }
}
