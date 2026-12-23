using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Contracts.Learning;

namespace Learnexia.Modules.Ai.Application.Cache;

/// <summary>
/// P3-15 cache-key inputs for the offline pre-warm job. The runtime handlers (Explain, SimilarExample) hold PRIVATE
/// copies of the version tokens and compute their own inputs; this class deliberately holds the pre-warm job's OWN
/// copy so no runtime handler is touched. The two MUST stay in lock-step — the pre-warm → runtime-HIT parity test
/// (BE-7a, <c>FakeCountingGateway.CallCount == 0</c>) is what catches drift.
///
/// <para><strong>Parity rules (P-2):</strong></para>
/// <list type="bullet">
///   <item>Practice: <c>SimilarExampleCommandHandler</c> keys on <c>learningCtx.SubjectId</c>, which is <c>0</c> under
///     <c>AiHelper:ContextProvider=Rag</c> → <see cref="PracticeRuntimeSubjectId"/>; <c>skillKey = SkillId.ToString()</c>;
///     the age band comes from the JWT grade (the node's grade number stands in for it).</item>
///   <item>Explain: <c>ExplainConceptCommandHandler</c> keys on <c>lesson.SubjectId</c> (a Learning Subject row id) and
///     <c>ConceptId</c>; difficulty is <c>0</c>.</item>
/// </list>
/// </summary>
public static class AiPreWarmKeys
{
    /// <summary>Private copy of the runtime handlers' <c>PromptVersionV1</c>.</summary>
    public const string PromptVersion = "v1";

    /// <summary>Private copy of the runtime handlers' <c>CurriculumVersionMvp</c>.</summary>
    public const string CurriculumVersion = "mvp";

    /// <summary>SubjectId the Practice runtime handler puts in the key under the Rag context provider.</summary>
    public const int PracticeRuntimeSubjectId = 0;

    /// <summary>Difficulty dimension the Explain runtime handler uses (MVP).</summary>
    public const int ExplainRuntimeDifficulty = 0;

    /// <summary>Settings key for the Practice pool size, shared with <c>SimilarExampleCommandHandler</c> (<c>ai.cache.practicePoolSize</c>, default 5).</summary>
    public const string PracticePoolSizeSettingKey = "ai.cache.practicePoolSize";

    public const int DefaultPracticePoolSize = 5;

    public static string ForPractice(int skillId, int variationIndex, int gradeNumber, TutorLanguage language) =>
        AiCacheKeyBuilder.ForPractice(
            subjectId:         PracticeRuntimeSubjectId,
            skillKey:          skillId.ToString(),
            variationIndex:    variationIndex,
            jwtGrade:          gradeNumber,
            language:          language,
            promptVersion:     PromptVersion,
            curriculumVersion: CurriculumVersion);

    public static string ForExplain(int subjectRowId, int conceptId, int gradeNumber, TutorLanguage language) =>
        AiCacheKeyBuilder.ForExplain(
            subjectId:         subjectRowId,
            conceptId:         conceptId,
            jwtGrade:          gradeNumber,
            language:          language,
            difficulty:        ExplainRuntimeDifficulty,
            promptVersion:     PromptVersion,
            curriculumVersion: CurriculumVersion);

    /// <summary>
    /// Deterministic idempotency key for one generated question (brief B5):
    /// <c>SHA-256 hex({t:"QGen", skillId, gradeId, lang, qtype, slot, pv, cv})</c>. 64 hex chars — fits the
    /// provider <c>custom_id</c> pattern and the <c>GenerationKey</c> column.
    /// </summary>
    public static string ForQuestion(int skillId, int gradeId, TutorLanguage language, AiDraftQuestionType questionType, int slot)
    {
        var tuple = new
        {
            t    = "QGen",
            sid  = skillId,
            gid  = gradeId,
            lang = (int)language,
            qt   = (int)questionType,
            slot,
            pv   = PromptVersion,
            cv   = CurriculumVersion,
        };
        var json = JsonSerializer.Serialize(tuple);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }
}
