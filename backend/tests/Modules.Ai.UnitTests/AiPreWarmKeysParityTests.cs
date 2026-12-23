using System.Reflection;
using FluentAssertions;
using Learnexia.Modules.Ai.Application.Cache;
using Learnexia.Modules.Ai.Application.Features.Explain.Commands;
using Learnexia.Modules.Ai.Application.Features.Hint.Commands;
using Learnexia.Modules.Ai.Application.Features.SimilarExample.Commands;
using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Contracts.Learning;
using Xunit;

namespace Modules.Ai.UnitTests;

/// <summary>
/// P3-15 P-2: the pre-warm job keeps its OWN copy of the runtime key inputs. These tests pin that copy to the runtime
/// handlers (which stay untouched) so drift fails the build instead of silently wasting batch spend.
/// The full pre-warm → runtime-HIT proof (zero gateway calls) is the api-tester's BE-7a parity test.
/// </summary>
public sealed class AiPreWarmKeysParityTests
{
    private static string? PrivateConst(Type handler, string name) =>
        handler.GetField(name, BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Public)?.GetRawConstantValue() as string;

    [Theory]
    [InlineData(typeof(ExplainConceptCommandHandler), "PromptVersionV1", "CurriculumVersionMvp")]
    [InlineData(typeof(SimilarExampleCommandHandler), "PromptVersionV1", "CurriculumVersionMvp")]
    [InlineData(typeof(GetHintCommandHandler), "PromptVersionV1", "CurriculumVersionMvp")]
    public void VersionTokens_MatchTheRuntimeHandlersPrivateConstants(Type handler, string promptField, string curriculumField)
    {
        PrivateConst(handler, promptField).Should().Be(AiPreWarmKeys.PromptVersion);
        PrivateConst(handler, curriculumField).Should().Be(AiPreWarmKeys.CurriculumVersion);
    }

    [Theory]
    [InlineData(0, 4, TutorLanguage.Ar)]
    [InlineData(3, 6, TutorLanguage.En)]
    [InlineData(4, 2, TutorLanguage.En)]
    public void Practice_KeyMatchesRuntimeInputs_SubjectIdZeroUnderRag_SkillIdAsKey(int variation, int grade, TutorLanguage lang)
    {
        // Runtime (SimilarExampleCommandHandler): subjectId = learningCtx.SubjectId (0 under Rag), skillKey = request.SkillId.ToString().
        var runtime = AiCacheKeyBuilder.ForPractice(
            subjectId: 0, skillKey: 42.ToString(), variationIndex: variation, jwtGrade: grade, language: lang,
            promptVersion: "v1", curriculumVersion: "mvp");

        AiPreWarmKeys.ForPractice(42, variation, grade, lang).Should().Be(runtime);
    }

    [Fact]
    public void Practice_KeyDiffersBySkillVariationBandAndLanguage()
    {
        var baseKey = AiPreWarmKeys.ForPractice(42, 0, 4, TutorLanguage.Ar);
        AiPreWarmKeys.ForPractice(43, 0, 4, TutorLanguage.Ar).Should().NotBe(baseKey);
        AiPreWarmKeys.ForPractice(42, 1, 4, TutorLanguage.Ar).Should().NotBe(baseKey);
        AiPreWarmKeys.ForPractice(42, 0, 2, TutorLanguage.Ar).Should().NotBe(baseKey);   // band1 vs band2
        AiPreWarmKeys.ForPractice(42, 0, 5, TutorLanguage.Ar).Should().Be(baseKey);      // same band2
        AiPreWarmKeys.ForPractice(42, 0, 4, TutorLanguage.En).Should().NotBe(baseKey);
    }

    [Fact]
    public void Explain_KeyMatchesRuntimeInputs_LessonSubjectRowId_ConceptId_DifficultyZero()
    {
        var runtime = AiCacheKeyBuilder.ForExplain(
            subjectId: 2, conceptId: 9, jwtGrade: 5, language: TutorLanguage.En, difficulty: 0,
            promptVersion: "v1", curriculumVersion: "mvp");

        AiPreWarmKeys.ForExplain(2, 9, 5, TutorLanguage.En).Should().Be(runtime);
    }

    [Fact]
    public void QuestionGenerationKey_IsDeterministic64Hex_AndFitsCustomIdPattern()
    {
        var a = AiPreWarmKeys.ForQuestion(42, 7, TutorLanguage.En, AiDraftQuestionType.Mcq, 0);
        a.Should().Be(AiPreWarmKeys.ForQuestion(42, 7, TutorLanguage.En, AiDraftQuestionType.Mcq, 0));
        a.Should().MatchRegex("^[0-9a-f]{64}$");
        AiPreWarmKeys.ForQuestion(42, 7, TutorLanguage.En, AiDraftQuestionType.Mcq, 1).Should().NotBe(a);
        AiPreWarmKeys.ForQuestion(42, 7, TutorLanguage.Ar, AiDraftQuestionType.Mcq, 0).Should().NotBe(a);
        AiPreWarmKeys.ForQuestion(42, 7, TutorLanguage.En, AiDraftQuestionType.TrueFalse, 0).Should().NotBe(a);
    }
}
