// ReSharper disable InconsistentNaming
using Learnexia.Modules.Ai.Application.Abstractions;
using FluentAssertions;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Application.Options;
using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Modules.Ai.Infrastructure.Jobs;
using Learnexia.Modules.Ai.Infrastructure.Persistence;
using Learnexia.Modules.Learning.Domain.Enums;
using Learnexia.Modules.Learning.Infrastructure.Persistence;
using Learnexia.Modules.Moderation.Domain.Enums;
using Learnexia.Modules.Moderation.Infrastructure.Persistence;
using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Contracts.Learning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Modules.Ai.UnitTests.Fakes;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using LearningEntities = Learnexia.Modules.Learning.Domain.Entities;

namespace Learnexia.IntegrationTests;

/// <summary>
/// P3-15-BE-7b: question-path integration tests against the REAL Learning adapter on Postgres
/// (GenerationKey unique index, forced Draft/AI, lesson selection, answer validity, end-to-end job -> adapter -> moderation)
/// plus the BE-7a gaps (per-key back-off, cancellation, persistent poll errors).
/// </summary>
public sealed class P3_15_QuestionPath_BE7b_Tests : IClassFixture<P315RealWriterFactory>, IAsyncLifetime
{
    private const string SonnetModel = "claude-sonnet-4-6";
    private static int _gradeSeq = 900;     // distinct from the 800+ range used by the sibling suite

    private readonly P315RealWriterFactory _f;
    private readonly HttpClient _client;

    public P3_15_QuestionPath_BE7b_Tests(P315RealWriterFactory f)
    {
        _f = f;
        _client = f.CreateClient();
    }

    public async Task InitializeAsync()
    {
        await _f.MigrateAndSeedAsync();
        _f.Batch.Current = new DeterministicFakeAiBatchGateway { DefaultContent = McqJson("Equal parts of a whole") };
        _f.Judge.Reset();
        _f.Curriculum.Reset();
        ResetOptions();
        using var scope = _f.Services.CreateScope();
        var ai = scope.ServiceProvider.GetRequiredService<AiDbContext>();
        await ai.Database.ExecuteSqlRawAsync("DELETE FROM ai.\"AiBatchJobItems\"; DELETE FROM ai.\"AiBatchJobs\";");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ── helpers ──────────────────────────────────────────────────────────────

    private void ResetOptions()
    {
        var o = _f.Services.GetRequiredService<IOptions<AiBatchOptions>>().Value;
        o.Enabled = true;
        o.MaxRequestsPerBatch = 500;
        o.MaxBatchesPerRun = 1;
        o.MaxInFlightBatches = 2;
        o.MaxTokensPerRequest = 1024;
        o.MaxEstimatedCostUsdPerRun = 5m;
        o.MaxEstimatedCostUsdPerDay = 10m;
        o.PriceMultiplier = 0.5m;
        o.ResultRetentionDays = 28;
        o.KeyBackoffMaxFailures = 2;
        o.KeyBackoffWindowDays = 7;
        o.AllowedModels.Clear();
        var g = _f.Services.GetRequiredService<IOptions<AiGatewayOptions>>().Value;
        foreach (var m in new[] { "claude-haiku-4-5", SonnetModel, "claude-opus-4-8" })
            g.Models[m] = new ModelConfig { Provider = "Claude", ModelId = m, InputPricePerMillion = 3m, OutputPricePerMillion = 15m };
        ((IConfigurationRoot)_f.Services.GetRequiredService<IConfiguration>())["Ai:Providers:Claude:ApiKey"] = "test-dummy-key";
    }

    private static string McqJson(string correct) => JsonSerializer.Serialize(new
    {
        questionText = "Which statement says fractions represent equal parts of a whole?",
        type = "MCQ",
        options = new[] { "Equal parts of a whole", "Unequal pieces", "A prime number", "None of these" },
        correctAnswer = correct,
    });

    private static string NewKey() => Convert.ToHexString(SHA256.HashData(Guid.NewGuid().ToByteArray())).ToLowerInvariant();

    private sealed record Seeded(int GradeId, int SubjectId, int UnitId, int SkillId, int LessonId);

    /// <summary>Fresh grade/subject/concept/skill/unit/lesson chain (fresh Grade avoids the Subjects unique-index collision).</summary>
    private async Task<Seeded> SeedAsync(bool withLesson = true)
    {
        var n = Interlocked.Increment(ref _gradeSeq);
        using var scope = _f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LearningDbContext>();
        var grade = new LearningEntities.Grade { Number = n, DisplayName = $"G{n}" };
        db.Grades.Add(grade);
        await db.SaveChangesAsync();
        var subject = new LearningEntities.Subject
        {
            Name = "Math", SubjectCode = SubjectCode.MATH, Language = ContentLanguage.En, GradeId = grade.Id,
            LifecycleState = LifecycleState.Published,
        };
        db.Subjects.Add(subject);
        await db.SaveChangesAsync();
        var concept = new LearningEntities.Concept { Name = "C", DifficultyLevel = DifficultyLevel.Easy, SubjectId = subject.Id };
        db.Concepts.Add(concept);
        await db.SaveChangesAsync();
        var skill = new LearningEntities.Skill { Name = "S", MasteryThreshold = 80, EstimatedTimeMinutes = 5, ConceptId = concept.Id };
        db.Skills.Add(skill);
        await db.SaveChangesAsync();
        var unit = new LearningEntities.Unit { Name = "U", SequenceOrder = 1, SubjectId = subject.Id };
        db.Units.Add(unit);
        await db.SaveChangesAsync();
        var lessonId = 0;
        if (withLesson) lessonId = await AddLessonAsync(unit.Id, skill.Id);
        return new Seeded(grade.Id, subject.Id, unit.Id, skill.Id, lessonId);
    }

    private async Task<int> AddLessonAsync(int unitId, int skillId, bool active = true, bool deleted = false)
    {
        using var scope = _f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LearningDbContext>();
        var lesson = new LearningEntities.Lesson
        {
            Name = "L", Difficulty = DifficultyLevel.Easy, SequenceOrder = 1, UnitId = unitId, SkillId = skillId, IsActive = active,
        };
        db.Lessons.Add(lesson);
        await db.SaveChangesAsync();
        if (deleted)
            await db.Database.ExecuteSqlRawAsync("UPDATE learning.\"Lessons\" SET \"IsDeleted\" = true WHERE \"Id\" = {0}", lesson.Id);
        return lesson.Id;
    }

    private async Task<T> InScope<T>(Func<IServiceProvider, Task<T>> f)
    {
        using var scope = _f.Services.CreateScope();
        return await f(scope.ServiceProvider);
    }

    private Task<AiQuestionDraftResult> Create(AiQuestionDraftDto d) =>
        InScope(sp => sp.GetRequiredService<IAiQuestionDraftWriter>().CreateDraftAsync(d));

    private static AiQuestionDraftDto Dto(int skill, int grade, string? key = null,
        AiDraftQuestionType type = AiDraftQuestionType.Mcq, string? text = null,
        string? options = null, string? answer = null, int difficulty = 1) =>
        new(skill, grade, TutorLanguage.En, type, text ?? "Which statement is correct?",
            options ?? JsonSerializer.Serialize(new[] { "A1", "B1", "C1", "D1" }),
            answer ?? JsonSerializer.Serialize("A1"), difficulty, key ?? NewKey());

    private static AiQuestionTarget Q(int skill, int grade, int slot) =>
        new(skill, GradeId: grade, GradeNumber: 4, SubjectCode: 0, Language: TutorLanguage.En, QuestionType: AiDraftQuestionType.Mcq, Slot: slot);

    private Task<AiBatchRunSummary> Gen(IReadOnlyList<AiQuestionTarget> t) =>
        InScope(sp => sp.GetRequiredService<AiQuestionBatchJob>().RunTargetsAsync(t, new AiBatchRunScope(), CancellationToken.None));

    private async Task PollOnce(CancellationToken ct = default)
    {
        await InScope(async sp =>
        {
            await sp.GetRequiredService<AiDbContext>().Database.ExecuteSqlRawAsync(
                "UPDATE ai.\"AiBatchJobs\" SET \"LastPolledAtUtc\" = now() - interval '5 minutes' WHERE \"LastPolledAtUtc\" IS NOT NULL");
            await sp.GetRequiredService<AiBatchPollJob>().RunAsync(ct);
            return 0;
        });
    }

    private async Task PollToEnd()
    {
        await InScope(async sp => { await sp.GetRequiredService<AiBatchPollJob>().RunAsync(); return 0; });
        await PollOnce();
    }

    private Task<List<AiBatchJob>> Jobs() => InScope(sp => sp.GetRequiredService<AiDbContext>().AiBatchJobs.AsNoTracking().OrderBy(j => j.Id).ToListAsync());
    private Task<List<AiBatchJobItem>> Items() => InScope(sp => sp.GetRequiredService<AiDbContext>().AiBatchJobItems.AsNoTracking().OrderBy(i => i.Id).ToListAsync());
    private Task<List<LearningEntities.QuizQuestion>> Questions(int skill) =>
        InScope(sp => sp.GetRequiredService<LearningDbContext>().QuizQuestions.IgnoreQueryFilters().AsNoTracking()
            .Where(q => q.SkillId == skill).OrderBy(q => q.Id).ToListAsync());

    private async Task<string> AdminToken()
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "api/Users/Authentication/Sign-In")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { UserName = "superadmin", Password = "123Pa$$word!" }), Encoding.UTF8, "application/json"),
        };
        var resp = await _client.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data").GetProperty("accessToken").GetString()!;
    }

    private async Task<(HttpStatusCode Status, JsonElement Root, string Body)> Post(string url, object body, string bearer)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        var resp = await _client.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        return (resp.StatusCode, JsonDocument.Parse(text).RootElement.Clone(), text);
    }

    // ── 1. GenerationKey unique index ────────────────────────────────────────

    [Fact(DisplayName = "BE-7b-1a Concurrent CreateDraft with the same key: exactly one row, every other call is Duplicate with the winner's id")]
    public async Task Concurrent_SameKey_OneRow()
    {
        var s = await SeedAsync();
        var dto = Dto(s.SkillId, s.GradeId, NewKey());

        using var gate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            gate.Wait();
            return await Create(dto);
        })).ToArray();
        gate.Set();
        var results = await Task.WhenAll(tasks);

        var outcomes = string.Join(",", results.Select(r => r.Outcome));
        results.Count(r => r.Outcome == AiQuestionDraftOutcome.Created).Should().Be(1, "only one writer may win the unique index; " + outcomes);
        results.Count(r => r.Outcome == AiQuestionDraftOutcome.Duplicate).Should().Be(7, "losers get Duplicate; " + outcomes);
        var winner = results.Single(r => r.Outcome == AiQuestionDraftOutcome.Created).QuestionId;
        results.Where(r => r.Outcome == AiQuestionDraftOutcome.Duplicate).Should().OnlyContain(r => r.QuestionId == winner);
        (await Questions(s.SkillId)).Should().HaveCount(1);
    }

    [Fact(DisplayName = "BE-7b-1b Filtered unique index exists in Postgres; NULL keys are unconstrained")]
    public async Task UniqueIndex_Exists_NullsUnconstrained()
    {
        var s = await SeedAsync();
        await InScope(async sp =>
        {
            var db = sp.GetRequiredService<LearningDbContext>();
            var def = await db.Database.SqlQueryRaw<string>(
                "SELECT indexdef AS \"Value\" FROM pg_indexes WHERE indexname = 'UX_QuizQuestions_GenerationKey'").SingleAsync();
            def.Should().Contain("UNIQUE").And.Contain("GenerationKey").And.Contain("IS NOT NULL");
            return 0;
        });

        LearningEntities.QuizQuestion Keyless(string t) => new()
        {
            LessonId = s.LessonId, SkillId = s.SkillId, QuestionText = t, Options = "[]", CorrectAnswer = "\"x\"",
            QuestionType = QuestionType.FillInBlank, Difficulty = DifficultyLevel.Easy,
        };
        await InScope(async sp =>
        {
            var db = sp.GetRequiredService<LearningDbContext>();
            db.QuizQuestions.AddRange(Keyless("a"), Keyless("b"));
            await db.SaveChangesAsync();
            return 0;
        });
        (await Questions(s.SkillId)).Should().HaveCount(2);
    }

    [Fact(DisplayName = "BE-7b-1c A soft-deleted row still blocks its key: Duplicate (existing id), no second row, key reported as existing")]
    public async Task SoftDeleted_StillBlocksKey()
    {
        var s = await SeedAsync();
        var key = NewKey();
        var first = await Create(Dto(s.SkillId, s.GradeId, key));
        first.Outcome.Should().Be(AiQuestionDraftOutcome.Created);

        await InScope(async sp =>
        {
            await sp.GetRequiredService<LearningDbContext>().Database.ExecuteSqlRawAsync(
                "UPDATE learning.\"QuizQuestions\" SET \"IsDeleted\" = true WHERE \"Id\" = {0}", first.QuestionId!.Value);
            return 0;
        });

        var again = await Create(Dto(s.SkillId, s.GradeId, key));
        again.Outcome.Should().Be(AiQuestionDraftOutcome.Duplicate);
        again.QuestionId.Should().Be(first.QuestionId);
        (await Questions(s.SkillId)).Should().HaveCount(1);

        var existing = await InScope(sp => sp.GetRequiredService<IAiQuestionDraftWriter>()
            .GetExistingGenerationKeysAsync(new[] { key, NewKey() }));
        existing.Should().BeEquivalentTo(new[] { key });
    }

    // ── 2. forced fields / publish path ──────────────────────────────────────

    [Fact(DisplayName = "BE-7b-2a Forced fields: stored Draft + AI + active; moderation approve does not publish; admin P7-05 publish works")]
    public async Task ForcedFields_AdminPublish_ModerationApproveDoesNotPublish()
    {
        var s = await SeedAsync();
        var r = await Create(Dto(s.SkillId, s.GradeId));
        r.Outcome.Should().Be(AiQuestionDraftOutcome.Created);
        var qid = r.QuestionId!.Value;

        var row = (await Questions(s.SkillId)).Single();
        row.LifecycleState.Should().Be(LifecycleState.Draft);
        row.GeneratedBy.Should().Be(GeneratedBy.AI);
        row.IsActive.Should().BeTrue();
        row.LessonId.Should().Be(s.LessonId);

        var token = await AdminToken();

        await InScope(async sp =>
        {
            var mod = sp.GetRequiredService<ModerationDbContext>();
            mod.ModerationItems.Add(new Learnexia.Modules.Moderation.Domain.Entities.ModerationItem
            {
                SourceEventId = Guid.NewGuid(), Source = ModerationSource.AiGeneratedQuestion,
                ContentReference = qid.ToString(), SafetyVerdict = "{}", DetectedAt = DateTime.UtcNow,
            });
            await mod.SaveChangesAsync();
            return 0;
        });
        var modId = await InScope(sp => sp.GetRequiredService<ModerationDbContext>().ModerationItems
            .Where(m => m.ContentReference == qid.ToString()).Select(m => m.Id).SingleAsync());

        var review = await Post($"api/Admin/Moderation/{modId}/Review", new { decision = (int)ModerationStatus.Approved, reason = (string?)null }, token);
        review.Status.Should().Be(HttpStatusCode.OK, review.Body);
        (await InScope(sp => sp.GetRequiredService<ModerationDbContext>().ModerationItems.AsNoTracking().Where(m => m.Id == modId).Select(m => m.Status).SingleAsync()))
            .Should().Be(ModerationStatus.Approved);

        (await Questions(s.SkillId)).Single().LifecycleState.Should().Be(LifecycleState.Draft, "moderation approval must never publish");

        // Explicit admin path (VersionedEntityType.QuizQuestion = 4, Published = 2).
        var pub = await Post("api/learning/ContentLifecycle/Transition", new { entityType = 4, entityId = qid, targetState = 2 }, token);
        pub.Status.Should().Be(HttpStatusCode.OK, pub.Body);
        pub.Root.GetProperty("successed").GetBoolean().Should().BeTrue(pub.Body);
        (await Questions(s.SkillId)).Single().LifecycleState.Should().Be(LifecycleState.Published);
    }

    [Fact(DisplayName = "BE-7b-2b The contract carries no lifecycle / generatedBy / isActive / lessonId parameter (forced fields cannot be bypassed)")]
    public void Dto_HasNoForcedFieldInputs()
    {
        var names = typeof(AiQuestionDraftDto).GetProperties().Select(p => p.Name).ToList();
        names.Should().NotContain(n => n.Contains("Lifecycle", StringComparison.OrdinalIgnoreCase)
                                        || n.Contains("GeneratedBy", StringComparison.OrdinalIgnoreCase)
                                        || n.Contains("IsActive", StringComparison.OrdinalIgnoreCase)
                                        || n.Contains("Lesson", StringComparison.OrdinalIgnoreCase)
                                        || n.Contains("Publish", StringComparison.OrdinalIgnoreCase)
                                        || n.Contains("Quality", StringComparison.OrdinalIgnoreCase));
    }

    // ── 3. lesson selection ──────────────────────────────────────────────────

    [Fact(DisplayName = "BE-7b-3a Several lessons share a skill: same-grade lesson preferred, then lowest id; inactive and soft-deleted ignored")]
    public async Task LessonSelection_Deterministic()
    {
        var target = await SeedAsync(withLesson: false);
        var other = await SeedAsync(withLesson: false);
        var inactive = await AddLessonAsync(target.UnitId, target.SkillId, active: false);
        var deleted = await AddLessonAsync(target.UnitId, target.SkillId, deleted: true);
        var otherGradeLesson = await AddLessonAsync(other.UnitId, target.SkillId);
        var tgtFirst = await AddLessonAsync(target.UnitId, target.SkillId);
        var tgtSecond = await AddLessonAsync(target.UnitId, target.SkillId);

        var r1 = await Create(Dto(target.SkillId, target.GradeId));
        var r2 = await Create(Dto(target.SkillId, target.GradeId));
        var r3 = await Create(Dto(target.SkillId, other.GradeId));
        new[] { r1, r2, r3 }.Should().OnlyContain(r => r.Outcome == AiQuestionDraftOutcome.Created);

        var rows = (await Questions(target.SkillId)).ToDictionary(q => q.Id);
        rows[r1.QuestionId!.Value].LessonId.Should().Be(tgtFirst, "same-grade lesson with the lowest id wins over an earlier other-grade lesson");
        rows[r2.QuestionId!.Value].LessonId.Should().Be(tgtFirst, "deterministic: repeat resolves to the same lesson");
        rows[r3.QuestionId!.Value].LessonId.Should().Be(otherGradeLesson);
        rows.Values.Should().NotContain(q => q.LessonId == inactive || q.LessonId == deleted || q.LessonId == tgtSecond);
        rows[r2.QuestionId!.Value].SequenceOrder.Should().Be(rows[r1.QuestionId!.Value].SequenceOrder + 1);
    }

    [Fact(DisplayName = "BE-7b-3b No lesson of the requested grade: falls back to the lowest-id lesson for the skill")]
    public async Task LessonSelection_FallbackLowestId()
    {
        var s = await SeedAsync();
        var second = await AddLessonAsync(s.UnitId, s.SkillId);
        second.Should().BeGreaterThan(s.LessonId);
        var r = await Create(Dto(s.SkillId, 123456));
        r.Outcome.Should().Be(AiQuestionDraftOutcome.Created);
        (await Questions(s.SkillId)).Single().LessonId.Should().Be(s.LessonId);
    }

    [Fact(DisplayName = "BE-7b-3c Unknown skill, or a skill whose only lessons are inactive/soft-deleted -> TargetNotFound, no row")]
    public async Task TargetNotFound()
    {
        var s = await SeedAsync(withLesson: false);
        await AddLessonAsync(s.UnitId, s.SkillId, active: false);
        await AddLessonAsync(s.UnitId, s.SkillId, deleted: true);
        (await Create(Dto(s.SkillId, s.GradeId))).Should().Be(new AiQuestionDraftResult(AiQuestionDraftOutcome.TargetNotFound, null));
        (await Questions(s.SkillId)).Should().BeEmpty();
        (await Create(Dto(8_999_999, s.GradeId))).Outcome.Should().Be(AiQuestionDraftOutcome.TargetNotFound);
    }

    // ── 4. answer validity ───────────────────────────────────────────────────

    [Fact(DisplayName = "BE-7b-4a MCQ: valid -> Created; answer not among options / blank / too many options / too few -> Invalid, nothing stored")]
    public async Task Mcq_Validity()
    {
        var s = await SeedAsync();
        (await Create(Dto(s.SkillId, s.GradeId))).Outcome.Should().Be(AiQuestionDraftOutcome.Created);
        var count = (await Questions(s.SkillId)).Count;

        var bad = new[]
        {
            Dto(s.SkillId, s.GradeId, answer: JsonSerializer.Serialize("not-an-option")),
            Dto(s.SkillId, s.GradeId, answer: JsonSerializer.Serialize("  ")),
            Dto(s.SkillId, s.GradeId, options: JsonSerializer.Serialize(Enumerable.Range(0, 7).Select(i => $"o{i}")), answer: JsonSerializer.Serialize("o1")),
            Dto(s.SkillId, s.GradeId, options: JsonSerializer.Serialize(new[] { "A1" }), answer: JsonSerializer.Serialize("A1")),
        };
        foreach (var d in bad)
            (await Create(d)).Outcome.Should().Be(AiQuestionDraftOutcome.Invalid, $"options={d.Options} answer={d.CorrectAnswer}");
        (await Questions(s.SkillId)).Should().HaveCount(count);
    }

    [Theory(DisplayName = "BE-7b-4b TrueFalse: answer is normalized to lower-case and options to [True,False]")]
    [InlineData("True", "true")]
    [InlineData("false", "false")]
    [InlineData(" FALSE ", "false")]
    public async Task TrueFalse_Normalized(string answer, string stored)
    {
        var s = await SeedAsync();
        var r = await Create(Dto(s.SkillId, s.GradeId, type: AiDraftQuestionType.TrueFalse,
            options: "[]", answer: JsonSerializer.Serialize(answer)));
        r.Outcome.Should().Be(AiQuestionDraftOutcome.Created);
        var row = (await Questions(s.SkillId)).Single();
        row.QuestionType.Should().Be(QuestionType.TrueFalse);
        JsonSerializer.Deserialize<string>(row.CorrectAnswer).Should().Be(stored);
        JsonSerializer.Deserialize<List<string>>(row.Options).Should().Equal("True", "False");
    }

    [Fact(DisplayName = "BE-7b-4c TrueFalse with a non true/false answer -> Invalid")]
    public async Task TrueFalse_BadAnswer()
    {
        var s = await SeedAsync();
        (await Create(Dto(s.SkillId, s.GradeId, type: AiDraftQuestionType.TrueFalse, options: "[]", answer: JsonSerializer.Serialize("maybe"))))
            .Outcome.Should().Be(AiQuestionDraftOutcome.Invalid);
        (await Questions(s.SkillId)).Should().BeEmpty();
    }

    [Fact(DisplayName = "BE-7b-4d FillInBlank: options discarded to [], trimmed answer stored; empty answer -> Invalid")]
    public async Task FillInBlank_Normalized()
    {
        var s = await SeedAsync();
        var r = await Create(Dto(s.SkillId, s.GradeId, type: AiDraftQuestionType.FillInBlank,
            options: JsonSerializer.Serialize(new[] { "stray" }), answer: JsonSerializer.Serialize("  numerator ")));
        r.Outcome.Should().Be(AiQuestionDraftOutcome.Created);
        var row = (await Questions(s.SkillId)).Single();
        row.QuestionType.Should().Be(QuestionType.FillInBlank);
        row.Options.Should().Be("[]");
        JsonSerializer.Deserialize<string>(row.CorrectAnswer).Should().Be("numerator");

        (await Create(Dto(s.SkillId, s.GradeId, type: AiDraftQuestionType.FillInBlank, options: "[]", answer: JsonSerializer.Serialize(""))))
            .Outcome.Should().Be(AiQuestionDraftOutcome.Invalid);
    }

    [Fact(DisplayName = "BE-7b-4e Invalid: undefined type, difficulty 0/4/-1, bad JSON, blank/oversize text/answer, bad key, bad ids")]
    public async Task Invalid_Cases()
    {
        var s = await SeedAsync();
        var cases = new Dictionary<string, AiQuestionDraftDto>
        {
            ["undefined-type-99"] = Dto(s.SkillId, s.GradeId, type: (AiDraftQuestionType)99),
            ["undefined-type-3"]  = Dto(s.SkillId, s.GradeId, type: (AiDraftQuestionType)3),
            ["difficulty0"]       = Dto(s.SkillId, s.GradeId, difficulty: 0),
            ["difficulty4"]       = Dto(s.SkillId, s.GradeId, difficulty: 4),
            ["difficulty-1"]      = Dto(s.SkillId, s.GradeId, difficulty: -1),
            ["options-json"]      = Dto(s.SkillId, s.GradeId, options: "{not json"),
            ["options-object"]    = Dto(s.SkillId, s.GradeId, options: "{\"a\":1}"),
            ["answer-json"]       = Dto(s.SkillId, s.GradeId, answer: "not json"),
            ["answer-number"]     = Dto(s.SkillId, s.GradeId, answer: "42"),
            ["answer-empty"]      = Dto(s.SkillId, s.GradeId, answer: ""),
            ["text-blank"]        = Dto(s.SkillId, s.GradeId, text: "   "),
            ["text-too-long"]     = Dto(s.SkillId, s.GradeId, text: new string('x', 1001)),
            ["answer-too-long"]   = Dto(s.SkillId, s.GradeId, options: JsonSerializer.Serialize(new[] { new string('a', 301), "b" }), answer: JsonSerializer.Serialize(new string('a', 301))),
            ["key-short"]         = Dto(s.SkillId, s.GradeId, key: "abc"),
            ["key-empty"]         = Dto(s.SkillId, s.GradeId, key: ""),
            ["skill-0"]           = Dto(0, s.GradeId),
            ["grade-0"]           = Dto(s.SkillId, 0),
        };
        foreach (var (name, d) in cases)
        {
            var r = await Create(d);
            r.Outcome.Should().Be(AiQuestionDraftOutcome.Invalid, name);
            r.QuestionId.Should().BeNull(name);
        }
        (await Questions(s.SkillId)).Should().BeEmpty();
    }

    [Fact(DisplayName = "BE-7b-4f Difficulty 1/2/3 map to Easy/Medium/Hard")]
    public async Task Difficulty_Maps()
    {
        var s = await SeedAsync();
        foreach (var d in new[] { 1, 2, 3 })
            (await Create(Dto(s.SkillId, s.GradeId, difficulty: d))).Outcome.Should().Be(AiQuestionDraftOutcome.Created);
        (await Questions(s.SkillId)).Select(q => q.Difficulty).Should().Equal(DifficultyLevel.Easy, DifficultyLevel.Medium, DifficultyLevel.Hard);
    }

    // ── 5. end-to-end job -> adapter -> moderation ───────────────────────────

    [Fact(DisplayName = "BE-7b-5 End to end: question job -> real adapter -> moderation item references the id only (no question text)")]
    public async Task EndToEnd_ModerationItemHasNoQuestionText()
    {
        var s = await SeedAsync();
        const string stem = "Which statement says fractions represent equal parts of a whole?";
        (await Gen(new[] { Q(s.SkillId, s.GradeId, 0) })).Submitted.Should().Be(1);
        await PollToEnd();

        var q = (await Questions(s.SkillId)).Single();
        q.QuestionText.Should().Be(stem);
        q.LifecycleState.Should().Be(LifecycleState.Draft);

        var item = await InScope(sp => sp.GetRequiredService<ModerationDbContext>().ModerationItems.AsNoTracking()
            .SingleAsync(m => m.Source == ModerationSource.AiGeneratedQuestion && m.ContentReference == q.Id.ToString()));
        item.Status.Should().Be(ModerationStatus.Pending);
        JsonSerializer.Serialize(item).Should().NotContain("fractions").And.NotContain("Equal parts");
        item.SafetyVerdict.Should().Contain("questionId");

        var req = new HttpRequestMessage(HttpMethod.Get, $"api/Admin/Moderation/{item.Id}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await AdminToken());
        var resp = await _client.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain("Equal parts").And.NotContain("fractions represent");
    }

    // ── 6. BE-7a gaps ────────────────────────────────────────────────────────

    [Fact(DisplayName = "BE-7b-6a Per-key back-off: a key rejected twice in the window is skipped (SkippedBackoff), nothing submitted")]
    public async Task KeyBackoff()
    {
        var s = await SeedAsync();
        var t = new[] { Q(s.SkillId, s.GradeId, 0) };
        _f.Batch.Current = new DeterministicFakeAiBatchGateway { DefaultContent = "this is not json" };

        for (var i = 0; i < 2; i++)
        {
            (await Gen(t)).Submitted.Should().Be(1, $"run {i + 1}");
            await PollToEnd();
        }
        (await Items()).Should().OnlyContain(it => it.Status == AiBatchItemStatus.RejectedInvalid);

        var third = await Gen(t);
        third.Submitted.Should().Be(0);
        third.SkippedBackoff.Should().Be(1);
        (await Jobs()).Should().HaveCount(2);
        (await Questions(s.SkillId)).Should().BeEmpty();
    }

    [Fact(DisplayName = "BE-7b-6b Cancellation mid-processing leaves items Submitted (no partial finalize); a fresh poll completes without duplicates")]
    public async Task Cancellation_LeavesItemsSubmitted_ThenResumes()
    {
        var s = await SeedAsync();
        var scripted = new ScriptedBatchGateway();
        _f.Batch.Current = scripted;
        using var cts = new CancellationTokenSource();
        AiBatchPollResult Ended(IReadOnlyList<AiBatchRequestItem> sent) => new()
        {
            Successed = true, Status = AiBatchStatus.Ended, SucceededCount = sent.Count,
            Items = sent.Select(i => new AiBatchItemResult(i.CustomId, AiBatchItemOutcome.Succeeded, McqJson("Equal parts of a whole"), null, null)).ToList(),
        };
        scripted.OnPoll = sent => { cts.Cancel(); return Ended(sent); };

        (await Gen(Enumerable.Range(0, 3).Select(i => Q(s.SkillId, s.GradeId, i)).ToList())).Submitted.Should().Be(3);
        await InScope(async sp => { await sp.GetRequiredService<AiBatchPollJob>().RunAsync(cts.Token); return 0; });

        (await Items()).Should().OnlyContain(i => i.Status == AiBatchItemStatus.Submitted, "cancellation must not finalize or fail items");
        (await Jobs()).Single().Status.Should().NotBe(AiBatchJobStatus.Failed).And.NotBe(AiBatchJobStatus.Completed);
        (await Questions(s.SkillId)).Should().BeEmpty();

        scripted.OnPoll = Ended;
        await PollOnce();
        (await Jobs()).Single().Status.Should().Be(AiBatchJobStatus.Completed);
        (await Items()).Should().OnlyContain(i => i.Status == AiBatchItemStatus.Persisted);
        (await Questions(s.SkillId)).Should().HaveCount(3);
    }

    [Fact(DisplayName = "BE-7b-6c RESULTS_TOO_LARGE: counted per cycle (POLL_ERR_n); job Failed RESULTS_TOO_LARGE on the 3rd; items freed; terminal job not re-polled")]
    public async Task ResultsTooLarge_FailsAfterThree()
    {
        var s = await SeedAsync();
        var scripted = new ScriptedBatchGateway
        {
            OnPoll = _ => AiBatchPollResult.Fail(new AiError(AiErrorKind.InternalError, AiBatchErrorCodes.ResultsTooLarge)),
        };
        _f.Batch.Current = scripted;
        (await Gen(new[] { Q(s.SkillId, s.GradeId, 0) })).Submitted.Should().Be(1);

        await InScope(async sp => { await sp.GetRequiredService<AiBatchPollJob>().RunAsync(); return 0; });
        var j = (await Jobs()).Single();
        j.Status.Should().Be(AiBatchJobStatus.Submitted);
        j.LastErrorCode.Should().Be("POLL_ERR_1");

        await PollOnce();
        (await Jobs()).Single().LastErrorCode.Should().Be("POLL_ERR_2");
        (await Jobs()).Single().Status.Should().Be(AiBatchJobStatus.Submitted);

        await PollOnce();
        j = (await Jobs()).Single();
        j.Status.Should().Be(AiBatchJobStatus.Failed);
        j.LastErrorCode.Should().Be(AiBatchErrorCodes.ResultsTooLarge);
        (await Items()).Should().OnlyContain(i => i.Status != AiBatchItemStatus.Submitted);

        var polls = scripted.PollCount;
        await PollOnce();
        scripted.PollCount.Should().Be(polls);
    }

    [Fact(DisplayName = "BE-7b-6d Persistent BadRequest poll errors fail the job after 3; a good poll resets the counter; transient errors do not count")]
    public async Task PersistentPollError_FailsAfterThree_ResetOnSuccess_TransientIgnored()
    {
        var s = await SeedAsync();
        var scripted = new ScriptedBatchGateway();
        _f.Batch.Current = scripted;
        AiBatchPollResult Bad() => AiBatchPollResult.Fail(new AiError(AiErrorKind.BadRequest, "bad"));
        AiBatchPollResult Transient() => AiBatchPollResult.Fail(new AiError(AiErrorKind.Unavailable, "down"));
        AiBatchPollResult Progress() => new() { Successed = true, Status = AiBatchStatus.InProgress };

        (await Gen(new[] { Q(s.SkillId, s.GradeId, 0) })).Submitted.Should().Be(1);

        scripted.OnPoll = _ => Bad();
        await InScope(async sp => { await sp.GetRequiredService<AiBatchPollJob>().RunAsync(); return 0; });
        await PollOnce();
        (await Jobs()).Single().LastErrorCode.Should().Be("POLL_ERR_2");

        scripted.OnPoll = _ => Transient();
        await PollOnce();
        (await Jobs()).Single().LastErrorCode.Should().Be("POLL_ERR_2", "transient errors neither count nor reset");

        scripted.OnPoll = _ => Progress();
        await PollOnce();
        AiBatchErrorCodes.ConsecutivePollErrors((await Jobs()).Single().LastErrorCode).Should().Be(0, "a successful poll resets the counter");

        scripted.OnPoll = _ => Bad();
        for (var i = 0; i < 2; i++) await PollOnce();
        (await Jobs()).Single().Status.Should().Be(AiBatchJobStatus.Submitted, "only 2 consecutive since the reset");
        await PollOnce();
        var j = (await Jobs()).Single();
        j.Status.Should().Be(AiBatchJobStatus.Failed);
        j.LastErrorCode.Should().Be(AiBatchErrorCodes.PollFailedPersistent);
    }
}
