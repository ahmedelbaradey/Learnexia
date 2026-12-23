using Learnexia.Shared.Contracts.Ai;

namespace Learnexia.Shared.Contracts.Learning;

/// <summary>
/// Cross-module synchronous write seam (P3-15): Ai calls, Learning implements. Hands an
/// AI-generated, already safety-screened question to Learning to be stored as a DRAFT.
///
/// <para><strong>Draft-only by construction:</strong> there is deliberately NO lifecycle,
/// <c>GeneratedBy</c> or <c>IsActive</c> parameter. The Learning adapter forces
/// <c>LifecycleState=Draft</c> and <c>GeneratedBy=AI</c>; publishing remains the explicit P7-05 admin
/// transition. There is also NO lesson id — the adapter resolves the target lesson server-side from
/// <see cref="AiQuestionDraftDto.SkillId"/> + <see cref="AiQuestionDraftDto.GradeId"/> so the
/// target is never chosen by model output.</para>
///
/// <para>Mirrors <see cref="IPedagogicalTreeWriter"/> — plain ints/strings only, no cross-module FK,
/// not an <c>INotification</c>. Registered in <c>AddLearningInfrastructure()</c> as Scoped.</para>
/// </summary>
public interface IAiQuestionDraftWriter
{
    /// <summary>
    /// Validates and stores one draft question. Idempotent on <see cref="AiQuestionDraftDto.GenerationKey"/>:
    /// a repeat returns <see cref="AiQuestionDraftOutcome.Duplicate"/> with the existing question id.
    /// Never throws for expected conditions — they are encoded in the result.
    /// </summary>
    Task<AiQuestionDraftResult> CreateDraftAsync(AiQuestionDraftDto draft, CancellationToken ct = default);

    /// <summary>
    /// Returns the subset of <paramref name="generationKeys"/> that already exist as questions, so the
    /// Ai job can skip them before spending tokens. Materialized; empty input yields an empty set.
    /// </summary>
    Task<IReadOnlySet<string>> GetExistingGenerationKeysAsync(
        IReadOnlyCollection<string> generationKeys,
        CancellationToken ct = default);
}

/// <summary>Question shapes the AI generator may produce. <c>Matching</c> is intentionally absent.</summary>
public enum AiDraftQuestionType
{
    Mcq,
    TrueFalse,
    FillInBlank,
}

/// <summary>
/// A generated question. <see cref="SkillId"/>/<see cref="GradeId"/> come from the job's target, never from model output.
/// </summary>
/// <param name="SkillId">Learning Skill.Id (plain int, no FK) the question targets.</param>
/// <param name="GradeId">Learning Grade.Id (plain int, no FK).</param>
/// <param name="Language">Language of the question text.</param>
/// <param name="QuestionType">MCQ / TrueFalse / FillInBlank.</param>
/// <param name="QuestionText">Question stem (length-capped by the adapter to the column max).</param>
/// <param name="Options">Per-type options as a JSON string (MCQ: string array; TrueFalse/FillInBlank: adapter normalizes).</param>
/// <param name="CorrectAnswer">Correct answer as a JSON string; must be valid for <paramref name="QuestionType"/>.</param>
/// <param name="Difficulty">Difficulty 1-3 (Learning DifficultyLevel: Easy=1, Medium=2, Hard=3); the Ai job sends 1-3.</param>
/// <param name="GenerationKey">Deterministic SHA-256 hex idempotency key (64 chars).</param>
public sealed record AiQuestionDraftDto(
    int SkillId,
    int GradeId,
    TutorLanguage Language,
    AiDraftQuestionType QuestionType,
    string QuestionText,
    string Options,
    string CorrectAnswer,
    int Difficulty,
    string GenerationKey);

/// <summary>Result of <see cref="IAiQuestionDraftWriter.CreateDraftAsync"/>.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="QuestionId">Created or existing question id (Created / Duplicate); null otherwise.</param>
public sealed record AiQuestionDraftResult(AiQuestionDraftOutcome Outcome, int? QuestionId);

public enum AiQuestionDraftOutcome
{
    Created,
    Duplicate,
    Invalid,
    TargetNotFound,
}
