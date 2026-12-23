using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Contracts.Learning;

namespace Learnexia.Modules.Ai.Application.Batch;

/// <summary>
/// Non-PII metadata stored in <c>AiBatchJobItem.PayloadJson</c> — everything needed to persist a result later
/// without re-deriving it from model output. One flat record for both job kinds (kind-specific fields are null for
/// the other kind). Never carries prompt text or model output; grounding chunks (questions only) are bounded.
/// </summary>
public sealed class AiBatchItemPayload
{
    public TutorLanguage Language { get; set; }
    public int SkillId { get; set; }
    public int GradeId { get; set; }
    public int GradeNumber { get; set; }
    public int SubjectCode { get; set; }

    // ── Cache pre-warm ───────────────────────────────────────────────────────
    /// <summary>The SubjectId dimension exactly as the runtime handler puts it in the cache key.</summary>
    public int? KeySubjectId { get; set; }
    public int? ConceptId { get; set; }
    public int? VariationIndex { get; set; }
    public string? PromptVersion { get; set; }
    public string? CurriculumVersion { get; set; }

    // ── Question generation ──────────────────────────────────────────────────
    public AiDraftQuestionType? QuestionType { get; set; }
    public int? Slot { get; set; }
    public int? Difficulty { get; set; }

    /// <summary>Bounded grounding chunks for the hallucination check (questions only).</summary>
    public List<AiBatchChunk>? Chunks { get; set; }
}

/// <summary>A bounded grounding chunk (id + text) carried in the item payload.</summary>
public sealed class AiBatchChunk
{
    public string Id { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
}
