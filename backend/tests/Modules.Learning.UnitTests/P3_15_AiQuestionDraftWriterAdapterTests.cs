using System.Text.Json;
using FluentAssertions;
using Learnexia.Modules.Learning.Domain.Entities;
using Learnexia.Modules.Learning.Domain.Enums;
using Learnexia.Modules.Learning.Infrastructure.Contracts;
using Learnexia.Modules.Learning.Infrastructure.Persistence;
using TutorLanguage = Learnexia.Shared.Contracts.Ai.TutorLanguage;
using Learnexia.Shared.Contracts.Learning;
using Learnexia.Shared.Kernel.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Resources;
using Xunit;

namespace Modules.Learning.UnitTests;

/// <summary>P3-15-BE-5d: <see cref="AiQuestionDraftWriterAdapter"/> behaviour (InMemory provider).</summary>
public sealed class P3_15_AiQuestionDraftWriterAdapterTests : IDisposable
{
    private const int SkillId = 77;
    private readonly LearningDbContext _db;
    private readonly AiQuestionDraftWriterAdapter _sut;
    private int _gradeId;
    private int _lessonId;

    public P3_15_AiQuestionDraftWriterAdapterTests()
    {
        var opts = new DbContextOptionsBuilder<LearningDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new LearningDbContext(opts);
        _sut = new AiQuestionDraftWriterAdapter(_db, new StubLocalizer(), new NullLogger());
        SeedTree();
    }

    public void Dispose() => _db.Dispose();

    private void SeedTree()
    {
        var grade = new Grade { Number = 1, DisplayName = "G1" };
        _db.Grades.Add(grade);
        _db.SaveChanges();
        _gradeId = grade.Id;
        var subject = new Learnexia.Modules.Learning.Domain.Entities.Subject { Name = "Math", SubjectCode = SubjectCode.MATH, Language = ContentLanguage.En, GradeId = grade.Id };
        _db.Subjects.Add(subject);
        _db.SaveChanges();
        var unit = new Unit { Name = "U", SequenceOrder = 1, SubjectId = subject.Id };
        _db.Units.Add(unit);
        _db.SaveChanges();
        var lesson = NewLesson(unit.Id, "L1");
        _db.Lessons.Add(lesson);
        _db.SaveChanges();
        _lessonId = lesson.Id;
    }

    private static Lesson NewLesson(int unitId, string name, bool active = true) => new()
    {
        Name = name, Difficulty = DifficultyLevel.Easy, SequenceOrder = 1, UnitId = unitId, SkillId = SkillId, IsActive = active,
    };

    private static string Key(char c) => new(c, 64);

    private AiQuestionDraftDto Mcq(string key, string answer = "4", string[]? options = null, int difficulty = 2) => new(
        SkillId, 1, TutorLanguage.En, AiDraftQuestionType.Mcq, "What is 2+2?",
        JsonSerializer.Serialize(options ?? new[] { "3", "4", "5" }), JsonSerializer.Serialize(answer), difficulty, key);

    [Fact]
    public async Task Mcq_Creates_Forced_Draft_AI_Active()
    {
        var r = await _sut.CreateDraftAsync(Mcq(Key('a')));
        r.Outcome.Should().Be(AiQuestionDraftOutcome.Created);
        var q = await _db.QuizQuestions.SingleAsync(x => x.Id == r.QuestionId);
        q.LifecycleState.Should().Be(LifecycleState.Draft);
        q.GeneratedBy.Should().Be(GeneratedBy.AI);
        q.IsActive.Should().BeTrue();
        q.QuestionType.Should().Be(QuestionType.MCQ);
        q.Difficulty.Should().Be(DifficultyLevel.Medium);
        q.LessonId.Should().Be(_lessonId);
        q.SkillId.Should().Be(SkillId);
        q.GenerationKey.Should().Be(Key('a'));
        q.CorrectAnswer.Should().Be("\"4\"");
    }

    [Fact]
    public async Task SequenceOrder_Appends_PerLesson()
    {
        var a = await _sut.CreateDraftAsync(Mcq(Key('a')));
        var b = await _sut.CreateDraftAsync(Mcq(Key('b')));
        var qa = await _db.QuizQuestions.FindAsync(a.QuestionId);
        var qb = await _db.QuizQuestions.FindAsync(b.QuestionId);
        qb!.SequenceOrder.Should().Be(qa!.SequenceOrder + 1);
    }

    [Fact]
    public async Task TrueFalse_NormalizesOptionsAndAnswer()
    {
        var dto = new AiQuestionDraftDto(SkillId, 1, TutorLanguage.En, AiDraftQuestionType.TrueFalse, "Sky is blue.",
            "[]", JsonSerializer.Serialize("TRUE"), 1, Key('e'));
        var r = await _sut.CreateDraftAsync(dto);
        r.Outcome.Should().Be(AiQuestionDraftOutcome.Created);
        var q = await _db.QuizQuestions.FindAsync(r.QuestionId);
        q!.Options.Should().Be("[\"True\",\"False\"]");
        q.CorrectAnswer.Should().Be("\"true\"");
    }

    [Fact]
    public async Task TrueFalse_BadAnswer_Invalid()
    {
        var dto = new AiQuestionDraftDto(SkillId, 1, TutorLanguage.En, AiDraftQuestionType.TrueFalse, "x?",
            "[]", JsonSerializer.Serialize("maybe"), 1, Key('e'));
        (await _sut.CreateDraftAsync(dto)).Outcome.Should().Be(AiQuestionDraftOutcome.Invalid);
    }

    [Fact]
    public async Task FillInBlank_Creates_WithEmptyOptions()
    {
        var dto = new AiQuestionDraftDto(SkillId, 1, TutorLanguage.En, AiDraftQuestionType.FillInBlank, "2 + __ = 5",
            "[]", JsonSerializer.Serialize("3"), 1, Key('f'));
        var r = await _sut.CreateDraftAsync(dto);
        r.Outcome.Should().Be(AiQuestionDraftOutcome.Created);
        (await _db.QuizQuestions.FindAsync(r.QuestionId))!.Options.Should().Be("[]");
    }

    [Fact]
    public async Task Mcq_AnswerNotAnOption_Invalid()
        => (await _sut.CreateDraftAsync(Mcq(Key('a'), answer: "9"))).Outcome.Should().Be(AiQuestionDraftOutcome.Invalid);

    [Fact]
    public async Task Mcq_SingleOption_Invalid()
        => (await _sut.CreateDraftAsync(Mcq(Key('a'), "4", new[] { "4" }))).Outcome.Should().Be(AiQuestionDraftOutcome.Invalid);

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public async Task Difficulty_OutOfRange_Invalid(int d)
        => (await _sut.CreateDraftAsync(Mcq(Key('a'), difficulty: d))).Outcome.Should().Be(AiQuestionDraftOutcome.Invalid);

    [Fact]
    public async Task OptionsNotJsonArray_Invalid()
    {
        var dto = Mcq(Key('a')) with { Options = "not json" };
        (await _sut.CreateDraftAsync(dto)).Outcome.Should().Be(AiQuestionDraftOutcome.Invalid);
    }

    [Fact]
    public async Task CorrectAnswerNotJsonString_Invalid()
    {
        var dto = Mcq(Key('a')) with { CorrectAnswer = "4" };   // a JSON number, not a JSON-encoded string
        (await _sut.CreateDraftAsync(dto)).Outcome.Should().Be(AiQuestionDraftOutcome.Invalid);
    }

    [Fact]
    public async Task OverLongText_Invalid()
    {
        var dto = Mcq(Key('a')) with { QuestionText = new string('x', AiQuestionDraftWriterAdapter.MaxQuestionTextChars + 1) };
        (await _sut.CreateDraftAsync(dto)).Outcome.Should().Be(AiQuestionDraftOutcome.Invalid);
    }

    [Fact]
    public async Task BadGenerationKeyLength_Invalid()
        => (await _sut.CreateDraftAsync(Mcq("short"))).Outcome.Should().Be(AiQuestionDraftOutcome.Invalid);

    [Fact]
    public async Task NoLessonForSkill_TargetNotFound()
    {
        var dto = Mcq(Key('a')) with { SkillId = 999 };
        (await _sut.CreateDraftAsync(dto)).Outcome.Should().Be(AiQuestionDraftOutcome.TargetNotFound);
    }

    [Fact]
    public async Task InactiveLessonOnly_TargetNotFound()
    {
        var l = await _db.Lessons.FindAsync(_lessonId);
        l!.IsActive = false;
        await _db.SaveChangesAsync();
        (await _sut.CreateDraftAsync(Mcq(Key('a')))).Outcome.Should().Be(AiQuestionDraftOutcome.TargetNotFound);
    }

    [Fact]
    public async Task SoftDeletedLesson_TargetNotFound()
    {
        var l = await _db.Lessons.FindAsync(_lessonId);
        l!.IsDeleted = true;
        await _db.SaveChangesAsync();
        (await _sut.CreateDraftAsync(Mcq(Key('a')))).Outcome.Should().Be(AiQuestionDraftOutcome.TargetNotFound);
    }

    [Fact]
    public async Task MultipleLessons_TieBreak_IsDeterministicLowestId()
    {
        var unitId = (await _db.Lessons.FindAsync(_lessonId))!.UnitId;
        _db.Lessons.Add(NewLesson(unitId, "L2"));
        _db.Lessons.Add(NewLesson(unitId, "L3"));
        await _db.SaveChangesAsync();
        var r = await _sut.CreateDraftAsync(Mcq(Key('a')));
        (await _db.QuizQuestions.FindAsync(r.QuestionId))!.LessonId.Should().Be(_lessonId);
    }

    [Fact]
    public async Task Repeat_SameKey_Duplicate_WithExistingId_NoSecondRow()
    {
        var first = await _sut.CreateDraftAsync(Mcq(Key('a')));
        var second = await _sut.CreateDraftAsync(Mcq(Key('a')));
        second.Outcome.Should().Be(AiQuestionDraftOutcome.Duplicate);
        second.QuestionId.Should().Be(first.QuestionId);
        (await _db.QuizQuestions.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]   // uppercase hex
    [InlineData("gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg")]   // non-hex
    public async Task GenerationKey_NotLowercaseHex_Invalid(string key)
        => (await _sut.CreateDraftAsync(Mcq(key))).Outcome.Should().Be(AiQuestionDraftOutcome.Invalid);

    [Fact]
    public async Task Mcq_DuplicateOptionsCaseInsensitive_Invalid()
        => (await _sut.CreateDraftAsync(Mcq(Key('a'), "Paris", new[] { "Paris", "paris ", "Rome" }))).Outcome
            .Should().Be(AiQuestionDraftOutcome.Invalid);

    [Theory]
    [InlineData("\u202E")]   // RLO
    [InlineData("\u2067")]   // RLI
    public async Task BidiControlChars_Invalid(string bidi)
    {
        var dto = Mcq(Key('a')) with { QuestionText = "What is" + bidi + " 2+2?" };
        (await _sut.CreateDraftAsync(dto)).Outcome.Should().Be(AiQuestionDraftOutcome.Invalid);
    }

    [Fact]
    public async Task ZwnjAndZwj_AreAllowed()
    {
        var dto = Mcq(Key('a')) with { QuestionText = "ما هو\u200C العدد\u200D؟" };
        (await _sut.CreateDraftAsync(dto)).Outcome.Should().Be(AiQuestionDraftOutcome.Created);
    }

    [Fact]
    public async Task GetExistingKeys_ReturnsOnlyExisting_AndChunks()
    {
        await _sut.CreateDraftAsync(Mcq(Key('a')));
        await _sut.CreateDraftAsync(Mcq(Key('b')));
        var query = new List<string> { Key('a'), Key('b'), Key('c') };
        for (var i = 0; i < 1200; i++) query.Add(i.ToString("x").PadLeft(64, '0'));   // forces >1 chunk
        var found = await _sut.GetExistingGenerationKeysAsync(query);
        found.Should().BeEquivalentTo(new[] { Key('a'), Key('b') });
        (await _sut.GetExistingGenerationKeysAsync(Array.Empty<string>())).Should().BeEmpty();
    }

    private sealed class StubLocalizer : IStringLocalizer<SharedResources>
    {
        public LocalizedString this[string name] => new(name, name);
        public LocalizedString this[string name, params object[] arguments] => new(name, name);
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }

    private sealed class NullLogger : ILoggerManager
    {
        public void LogInfo(string message) { }
        public void LogDebug(string message) { }
        public void LogWarn(string message) { }
        public void LogError(Exception? ex, string message) { }
    }
}
