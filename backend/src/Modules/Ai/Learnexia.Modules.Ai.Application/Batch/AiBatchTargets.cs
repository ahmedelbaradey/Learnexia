using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Contracts.Learning;

namespace Learnexia.Modules.Ai.Application.Batch;

/// <summary>
/// One cache entry the pre-warm job should generate. Ids are the RUNTIME's ids (see <see cref="Cache.AiPreWarmKeys"/>):
/// <c>SkillId</c> is a Learning <c>Skill.Id</c> (NOT a KnowledgeNode id), <c>ConceptId</c> a Learning <c>Concept.Id</c>,
/// <c>SubjectRowId</c> a Learning <c>Subject.Id</c> row id.
/// </summary>
/// <param name="Kind">Only <see cref="AiBatchItemKind.Practice"/> and <see cref="AiBatchItemKind.Explain"/> are pre-warmed (WhyWrong is deferred).</param>
/// <param name="GradeNumber">School grade number (1–6) — stands in for the JWT grade that drives the cache age band.</param>
/// <param name="SubjectCode">Learning SubjectCode 0..3, used to pick the prompt subject template.</param>
/// <param name="VariationIndex">Practice pool slot 0..practicePoolSize-1.</param>
/// <param name="SubjectRowId">Explain only: the lesson's Subject row id as the runtime keys it.</param>
/// <param name="ConceptId">Explain only: the concept id as the runtime keys it.</param>
public sealed record AiPreWarmTarget(
    AiBatchItemKind Kind,
    int SkillId,
    int GradeId,
    int GradeNumber,
    int SubjectCode,
    TutorLanguage Language,
    int VariationIndex = 0,
    int? SubjectRowId = null,
    int? ConceptId = null);

/// <summary>One question the bulk job should generate. <c>SkillId</c>/<c>GradeId</c> are server-chosen, never from model output.</summary>
public sealed record AiQuestionTarget(
    int SkillId,
    int GradeId,
    int GradeNumber,
    int SubjectCode,
    TutorLanguage Language,
    AiDraftQuestionType QuestionType,
    int Slot);

/// <summary>Outcome counts of one job run (logged; never contains content).</summary>
public sealed record AiBatchRunSummary(
    int Targets,
    int SkippedExisting,
    int SkippedInFlight,
    int SkippedNoContext,
    int Submitted,
    int BatchesCreated,
    string? ErrorCode,
    int SkippedBackoff = 0);
