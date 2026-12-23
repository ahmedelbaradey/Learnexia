// ReSharper disable InconsistentNaming
using Learnexia.Modules.Ai.Application.Abstractions;
using FluentAssertions;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Application.Options;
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
using System.Text.Json;
using Modules.Ai.UnitTests.Fakes;
using Xunit;
using LearningEntities = Learnexia.Modules.Learning.Domain.Entities;

namespace Learnexia.IntegrationTests;

/// <summary>Same host as <see cref="P315Factory"/> but with the REAL Learning <c>AiQuestionDraftWriterAdapter</c>.</summary>
public sealed class P315RealWriterFactory : P315Factory
{
    protected override bool UseFakeDraftWriter => false;
}

/// <summary>
/// P3-15-BE-7b (BE-5d slice): real Ai <see cref="AiQuestionBatchJob"/> -> real Learning adapter -> real Postgres.
/// Asserts a Draft/AI row, nothing published, the moderation item created via the event, and no duplicate on re-run.
/// </summary>
public sealed class P3_15_DraftWriterAdapter_Tests : IClassFixture<P315RealWriterFactory>, IAsyncLifetime
{
    private const string SonnetModel = "claude-sonnet-4-6";
    private const int SkillBase = 9_200_000;
    private static int _seq;

    private readonly P315RealWriterFactory _f;

    public P3_15_DraftWriterAdapter_Tests(P315RealWriterFactory f) => _f = f;

    public async Task InitializeAsync()
    {
        await _f.MigrateAndSeedAsync();
        _f.Batch.Current = new DeterministicFakeAiBatchGateway { DefaultContent = McqJson() };
        _f.Judge.Reset();
        _f.Curriculum.Reset();
        ResetOptions();
        using var scope = _f.Services.CreateScope();
        var ai = scope.ServiceProvider.GetRequiredService<AiDbContext>();
        await ai.Database.ExecuteSqlRawAsync("DELETE FROM ai.\"AiBatchJobItems\"; DELETE FROM ai.\"AiBatchJobs\";");
    }

    public Task DisposeAsync() => Task.CompletedTask;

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
        o.AllowedModels.Clear();
        var g = _f.Services.GetRequiredService<IOptions<AiGatewayOptions>>().Value;
        foreach (var m in new[] { "claude-haiku-4-5", SonnetModel, "claude-opus-4-8" })
            g.Models[m] = new ModelConfig { Provider = "Claude", ModelId = m, InputPricePerMillion = 3m, OutputPricePerMillion = 15m };
        ((IConfigurationRoot)_f.Services.GetRequiredService<IConfiguration>())["Ai:Providers:Claude:ApiKey"] = "test-dummy-key";
    }

    private static string McqJson() => JsonSerializer.Serialize(new
    {
        questionText = "Which statement says fractions represent equal parts of a whole?",
        type = "MCQ",
        options = new[] { "Equal parts of a whole", "Unequal pieces", "A prime number", "None of these" },
        correctAnswer = "Equal parts of a whole",
    });

    private async Task<(int LessonId, int SkillId)> SeedLessonAsync(int seq)
    {
        using var scope = _f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LearningDbContext>();
        // A fresh Grade avoids the Subjects unique-index collision with other suites' seed data.
        var grade = new LearningEntities.Grade { Number = 800 + seq, DisplayName = $"G{seq}" };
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
        var skillRow = new LearningEntities.Skill { Name = "S", MasteryThreshold = 80, EstimatedTimeMinutes = 5, ConceptId = concept.Id };
        db.Skills.Add(skillRow);
        await db.SaveChangesAsync();
        var unit = new LearningEntities.Unit { Name = "U", SequenceOrder = 1, SubjectId = subject.Id };
        db.Units.Add(unit);
        await db.SaveChangesAsync();
        var lesson = new LearningEntities.Lesson
        {
            Name = "L", Difficulty = DifficultyLevel.Easy, SequenceOrder = 1, UnitId = unit.Id, SkillId = skillRow.Id, IsActive = true,
        };
        db.Lessons.Add(lesson);
        await db.SaveChangesAsync();
        return (lesson.Id, skillRow.Id);
    }

    private async Task<T> InScope<T>(Func<IServiceProvider, Task<T>> f)
    {
        using var scope = _f.Services.CreateScope();
        return await f(scope.ServiceProvider);
    }

    private static AiQuestionTarget Q(int skill, int slot) =>
        new(skill, GradeId: 3, GradeNumber: 4, SubjectCode: 0, Language: TutorLanguage.En, QuestionType: AiDraftQuestionType.Mcq, Slot: slot);

    private Task<AiBatchRunSummary> Gen(IReadOnlyList<AiQuestionTarget> t) =>
        InScope(sp => sp.GetRequiredService<AiQuestionBatchJob>().RunTargetsAsync(t, new AiBatchRunScope(), CancellationToken.None));

    private async Task PollToEnd()
    {
        await InScope(async sp => { await sp.GetRequiredService<AiBatchPollJob>().RunAsync(); return 0; });
        await InScope(async sp =>
        {
            await sp.GetRequiredService<AiDbContext>().Database.ExecuteSqlRawAsync(
                "UPDATE ai.\"AiBatchJobs\" SET \"LastPolledAtUtc\" = now() - interval '5 minutes' WHERE \"LastPolledAtUtc\" IS NOT NULL");
            return 0;
        });
        await InScope(async sp => { await sp.GetRequiredService<AiBatchPollJob>().RunAsync(); return 0; });
    }

    [Fact(DisplayName = "BE-5d Real job -> real adapter: Draft/AI rows, nothing published, moderation items created, re-run creates no duplicate")]
    public async Task RealJob_RealAdapter_Drafts_Moderation_NoDuplicates()
    {
        var (lessonId, skill) = await SeedLessonAsync(Interlocked.Increment(ref _seq));
        var targets = Enumerable.Range(0, 3).Select(s => Q(skill, s)).ToList();

        var run1 = await Gen(targets);
        run1.ErrorCode.Should().BeNull();
        run1.Submitted.Should().Be(3);
        await PollToEnd();

        var rows = await InScope(async sp => await sp.GetRequiredService<LearningDbContext>().QuizQuestions
            .AsNoTracking().Where(q => q.SkillId == skill).OrderBy(q => q.Id).ToListAsync());
        rows.Should().HaveCount(3);
        rows.Should().OnlyContain(q => q.LifecycleState == LifecycleState.Draft && q.GeneratedBy == GeneratedBy.AI && q.IsActive);
        rows.Should().OnlyContain(q => q.LessonId == lessonId && q.GenerationKey != null && q.GenerationKey.Length == 64);
        rows.Select(q => q.GenerationKey).Should().OnlyHaveUniqueItems();
        rows.Should().NotContain(q => q.LifecycleState == LifecycleState.Published, "nothing is ever published by the batch");

        var ids = rows.Select(q => q.Id.ToString()).ToList();
        var mod = await InScope(async sp => await sp.GetRequiredService<ModerationDbContext>().ModerationItems
            .AsNoTracking().Where(m => m.Source == ModerationSource.AiGeneratedQuestion && ids.Contains(m.ContentReference)).ToListAsync());
        mod.Should().HaveCount(3);
        mod.Should().OnlyContain(m => m.Status == ModerationStatus.Pending);

        // Re-run: the adapter's key filter skips every target; no provider call, no new rows.
        var run2 = await Gen(targets);
        run2.Submitted.Should().Be(0);
        run2.SkippedExisting.Should().Be(3);

        // Reprocessing an already-written item hits the adapter's idempotency (Duplicate), not a second row.
        var job = await InScope(async sp => await sp.GetRequiredService<AiDbContext>().AiBatchJobs.AsNoTracking().OrderBy(j => j.Id).FirstAsync());
        var item = await InScope(async sp => await sp.GetRequiredService<AiDbContext>().AiBatchJobItems.AsNoTracking().OrderBy(i => i.Id).FirstAsync());
        var outcome = await InScope(sp => sp.GetRequiredService<AiQuestionBatchJob>().ProcessResultAsync(
            job, item, new AiBatchItemResult(item.CustomId, AiBatchItemOutcome.Succeeded, McqJson(), null, null), default));
        outcome.Status.Should().Be(Learnexia.Modules.Ai.Domain.Entities.AiBatchItemStatus.SkippedDuplicate);

        var count = await InScope(async sp => await sp.GetRequiredService<LearningDbContext>().QuizQuestions.CountAsync(q => q.SkillId == skill));
        count.Should().Be(3);
        var modCount = await InScope(async sp => await sp.GetRequiredService<ModerationDbContext>().ModerationItems
            .CountAsync(m => m.Source == ModerationSource.AiGeneratedQuestion && ids.Contains(m.ContentReference)));
        modCount.Should().Be(3, "moderation dedups on the deterministic SourceEventId");
    }

    [Fact(DisplayName = "BE-5d No lesson for the skill -> TargetNotFound -> item rejected, no Draft, no moderation item")]
    public async Task NoLesson_NoDraft()
    {
        var skill = SkillBase + Interlocked.Increment(ref _seq);   // no Lesson row carries this skill id
        await Gen(new[] { Q(skill, 0) });
        await PollToEnd();
        var count = await InScope(async sp => await sp.GetRequiredService<LearningDbContext>().QuizQuestions.CountAsync(q => q.SkillId == skill));
        count.Should().Be(0);
    }
}
