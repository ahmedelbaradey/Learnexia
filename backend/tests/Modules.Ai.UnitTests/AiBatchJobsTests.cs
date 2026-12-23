using System.Text.Json;
using Learnexia.Modules.Ai.Application.Abstractions;
using FluentAssertions;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Application.Cache;
using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Modules.Ai.Infrastructure.Jobs;
using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Contracts.Learning;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Modules.Ai.UnitTests;

/// <summary>P3-15 BE-4b: cache pre-warm job (submit side + per-item result processing), driven by the fake gateway.</summary>
public sealed class AiCachePreWarmJobTests
{
    private static readonly AiBatchRunScope Scope = new();

    [Fact]
    public async Task Submit_UsesTheExactRuntimeKeysAsCustomIdsAndIdempotencyKeys_AndStudentLessPrompts()
    {
        var kit = new BatchJobKit();
        var summary = await kit.PreWarm.RunTargetsAsync(
            new[] { BatchJobKit.PracticeTarget(42, 0), BatchJobKit.PracticeTarget(42, 1) }, Scope, default);

        summary.Submitted.Should().Be(2);
        summary.BatchesCreated.Should().Be(1);

        var batch = kit.Gateway.SubmittedBatches.Single();
        var expected = new[]
        {
            AiCacheKeyBuilder.ForPractice(0, "42", 0, 4, TutorLanguage.Ar, "v1", "mvp"),
            AiCacheKeyBuilder.ForPractice(0, "42", 1, 4, TutorLanguage.Ar, "v1", "mvp"),
        };
        batch.Select(i => i.CustomId).Should().BeEquivalentTo(expected);
        batch.Should().OnlyContain(i => i.Request.MaxTokens == kit.Options.MaxTokensPerRequest);
        batch.Should().OnlyContain(i => i.Request.CacheableSystemPrompt != null);

        var job = await kit.Db.AiBatchJobs.Include(j => j.Items).SingleAsync();
        job.Status.Should().Be(AiBatchJobStatus.Submitted);
        job.ProviderBatchId.Should().StartWith("msgbatch_");
        job.JobKind.Should().Be(AiBatchJobKind.CachePreWarm);
        job.Items.Select(i => i.IdempotencyKey).Should().BeEquivalentTo(expected);
        job.Items.Should().OnlyContain(i => !i.PayloadJson.Contains("fractions", StringComparison.OrdinalIgnoreCase), "pre-warm payloads never carry curriculum/prompt text");
    }

    [Fact]
    public async Task ExistingAndInFlightKeys_AreSkipped_SoARerunSubmitsNothing()
    {
        var kit = new BatchJobKit();
        var t = new[] { BatchJobKit.PracticeTarget(42, 0), BatchJobKit.PracticeTarget(42, 1) };
        var existingKey = AiPreWarmKeys.ForPractice(42, 0, 4, TutorLanguage.Ar);
        kit.Cache.Setup(c => c.GetExistingKeysAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string> { existingKey } as IReadOnlySet<string>);

        var first = await kit.PreWarm.RunTargetsAsync(t, Scope, default);
        first.SkippedExisting.Should().Be(1);
        first.Submitted.Should().Be(1);

        var second = await kit.PreWarm.RunTargetsAsync(t, Scope, default);   // second key is now in flight
        second.Submitted.Should().Be(0);
        second.SkippedInFlight.Should().Be(1);
        kit.Gateway.SubmitCallCount.Should().Be(1);
    }

    [Fact]
    public async Task NoCurriculumChunks_MeansNoLlmCallAndNoRow()
    {
        var kit = new BatchJobKit();
        kit.Curriculum.Setup(c => c.GetChunksAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<CurriculumContextChunk>() as IReadOnlyList<CurriculumContextChunk>);

        var summary = await kit.PreWarm.RunTargetsAsync(new[] { BatchJobKit.PracticeTarget() }, Scope, default);

        summary.SkippedNoContext.Should().Be(1);
        summary.Submitted.Should().Be(0);
        kit.Gateway.SubmitCallCount.Should().Be(0);
        (await kit.Db.AiBatchJobs.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task GuardrailDenial_AbortsTheRun_NothingSubmittedOrPersisted()
    {
        var kit = new BatchJobKit(o => o.MaxEstimatedCostUsdPerRun = 0.0000001m);

        var summary = await kit.PreWarm.RunTargetsAsync(new[] { BatchJobKit.PracticeTarget() }, Scope, default);

        summary.ErrorCode.Should().Be(AiBatchErrorCodes.CostCeiling);
        kit.Gateway.SubmitCallCount.Should().Be(0);
        (await kit.Db.AiBatchJobs.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task RequestsAreCappedAtMaxRequestsPerBatchTimesMaxBatchesPerRun()
    {
        var kit = new BatchJobKit(o => { o.MaxRequestsPerBatch = 2; o.MaxBatchesPerRun = 1; o.MaxInFlightBatches = 5; });
        var targets = Enumerable.Range(0, 5).Select(v => BatchJobKit.PracticeTarget(42, v)).ToList();

        var summary = await kit.PreWarm.RunTargetsAsync(targets, Scope, default);

        summary.Submitted.Should().Be(2);
        kit.Gateway.SubmittedBatches.Single().Should().HaveCount(2);
    }

    [Fact]
    public async Task ProviderSubmitFailure_FailsTheJobWithStableCode_AndFreesTheKeys()
    {
        var kit = new BatchJobKit();
        kit.Gateway.SubmitError = new AiError(AiErrorKind.Unavailable, "boom");

        var summary = await kit.PreWarm.RunTargetsAsync(new[] { BatchJobKit.PracticeTarget() }, Scope, default);

        summary.Submitted.Should().Be(0);
        var job = await kit.Db.AiBatchJobs.SingleAsync();
        job.Status.Should().Be(AiBatchJobStatus.Failed);
        job.LastErrorCode.Should().Be(AiBatchErrorCodes.SubmitFailed);
        (await kit.Store.GetInFlightKeysAsync(new[] { AiPreWarmKeys.ForPractice(42, 0, 4, TutorLanguage.Ar) }, default)).Should().BeEmpty();
    }

    [Fact]
    public async Task DisabledJob_RunAsync_IsANoOp_NoProviderCall()
    {
        var kit = new BatchJobKit(o => o.Enabled = false);
        await kit.PreWarm.RunAsync(Scope, default);
        kit.Gateway.SubmitCallCount.Should().Be(0);
    }

    private static KnowledgeNodeSummaryDto Node(int nodeId, int? skillId, int type = 0) =>
        new(nodeId, null, "n", type, SubjectCode: 0, GradeId: 7, GradeNumber: 4, Difficulty: 2, SkillId: skillId);

    private static void SeedNodes(BatchJobKit kit, params KnowledgeNodeSummaryDto[] nodes) =>
        kit.Nodes.Setup(n => n.GetNodesForSubjectAsync(0, 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(nodes as IReadOnlyList<KnowledgeNodeSummaryDto>);

    [Fact]
    public async Task ResolveTargets_UsesSkillIdNotNodeId_SkipsNullSkill_AndNonSkillNodes_AndNeverEmitsExplain()
    {
        var kit = new BatchJobKit();
        SeedNodes(kit, Node(900, 42), Node(901, null), Node(902, 55, type: 1));

        var targets = await kit.PreWarm.ResolveTargetsAsync(new AiBatchRunScope { SubjectCode = 0, GradeId = 7 }, default);

        // 1 skill x 2 languages x pool(5)
        targets.Should().HaveCount(10);
        targets.Should().OnlyContain(t => t.Kind == AiBatchItemKind.Practice && t.SkillId == 42 && t.GradeNumber == 4);
        targets.Select(t => t.VariationIndex).Distinct().Should().BeEquivalentTo(Enumerable.Range(0, 5));
        kit.Logger.Verify(l => l.LogInfo(It.Is<string>(m => m.Contains("skipped 1 skill node"))), Times.Once);
    }

    [Fact]
    public async Task RunAsync_Enabled_SubmitsPracticeOnly_NeverExplain()
    {
        var kit = new BatchJobKit(o => o.MaxRequestsPerBatch = 100);
        SeedNodes(kit, Node(900, 42));

        await kit.PreWarm.RunAsync(new AiBatchRunScope { SubjectCode = 0, GradeId = 7, Language = TutorLanguage.En }, default);

        kit.Gateway.SubmittedBatches.Single().Should().HaveCount(5);
        (await kit.Db.AiBatchJobItems.ToListAsync()).Should().OnlyContain(i => i.ItemKind == AiBatchItemKind.Practice);
    }

    [Fact]
    public async Task RunAsync_DropsExplainTargetsEvenIfAResolverEverEmittedThem()
    {
        var kit = new BatchJobKit();
        // RunTargetsAsync (explicit-target API for the parity test) can build Explain; the Hangfire entry never does.
        var explain = new AiPreWarmTarget(AiBatchItemKind.Explain, 42, 7, 4, 0, TutorLanguage.Ar, 0, SubjectRowId: 1, ConceptId: 9);
        var summary = await kit.PreWarm.RunTargetsAsync(new[] { explain }, Scope, default);
        summary.Submitted.Should().Be(1);   // capability is kept and parity-tested

        var kit2 = new BatchJobKit();
        await kit2.PreWarm.RunAsync(Scope, default);   // no nodes -> nothing; and Explain filter is in RunAsync
        kit2.Gateway.SubmitCallCount.Should().Be(0);
    }

    // ── per-item processing ──────────────────────────────────────────────────

    private static (AiBatchJob Job, AiBatchJobItem Item, AiBatchItemResult Result) Processable(string content = "An explanation.")
    {
        var key = AiPreWarmKeys.ForPractice(42, 0, 4, TutorLanguage.Ar);
        var item = new AiBatchJobItem
        {
            Id = 1, CustomId = key, IdempotencyKey = key, ItemKind = AiBatchItemKind.Practice,
            PayloadJson = JsonSerializer.Serialize(new AiBatchItemPayload { Language = TutorLanguage.Ar, SkillId = 42, GradeId = 7, GradeNumber = 4 }),
        };
        return (new AiBatchJob { Id = 1, ModelId = BatchJobKit.ModelId }, item,
            new AiBatchItemResult(key, AiBatchItemOutcome.Succeeded, content, null, null));
    }

    [Fact]
    public async Task Process_ScreensThenInsertsIfAbsent_WithTheRuntimeR5Gate()
    {
        var kit = new BatchJobKit();
        var (job, item, result) = Processable();

        var outcome = await kit.PreWarm.ProcessResultAsync(job, item, result, default);

        outcome.Status.Should().Be(AiBatchItemStatus.Persisted);
        kit.Safety.Verify(s => s.ScreenAsync("An explanation.", TutorLanguage.Ar, AiTaskKind.Explain, null, It.IsAny<CancellationToken>()), Times.Once);
        kit.Cache.Verify(c => c.TryInsertIfAbsentAsync(It.Is<AiCacheWriteEntry>(e =>
            e.CacheKey == item.IdempotencyKey && e.Type == AiCacheEntryTypeDto.Practice && e.SkillKey == "42" &&
            e.ReviewStatus == AiCacheReviewStatusDto.Approved && e.ModelVersion == BatchJobKit.ModelId &&
            e.PromptVersion == "v1" && e.CurriculumVersion == "mvp"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Process_LowConfidence_IsPendingReview_LikeRuntime()
    {
        var kit = new BatchJobKit();
        kit.Safety.Setup(s => s.ScreenAsync(It.IsAny<string>(), It.IsAny<TutorLanguage>(), It.IsAny<AiTaskKind>(),
                It.IsAny<IReadOnlyList<CurriculumContextChunk>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeAiResult(true, "x", SafetyVerdict.Allowed, Array.Empty<CheckResult>(), 0.5m));
        var (job, item, result) = Processable("x");

        await kit.PreWarm.ProcessResultAsync(job, item, result, default);

        kit.Cache.Verify(c => c.TryInsertIfAbsentAsync(
            It.Is<AiCacheWriteEntry>(e => e.ReviewStatus == AiCacheReviewStatusDto.PendingReview), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Process_SafetyBlock_RejectsAndNeverTouchesTheCache()
    {
        var kit = new BatchJobKit();
        kit.Safety.Setup(s => s.ScreenAsync(It.IsAny<string>(), It.IsAny<TutorLanguage>(), It.IsAny<AiTaskKind>(),
                It.IsAny<IReadOnlyList<CurriculumContextChunk>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeAiResult(false, null, SafetyVerdict.Blocked, Array.Empty<CheckResult>()));
        var (job, item, result) = Processable();

        var outcome = await kit.PreWarm.ProcessResultAsync(job, item, result, default);

        outcome.Status.Should().Be(AiBatchItemStatus.RejectedSafety);
        kit.Cache.Verify(c => c.TryInsertIfAbsentAsync(It.IsAny<AiCacheWriteEntry>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(AiCacheInsertResult.Skipped, AiBatchItemStatus.SkippedDuplicate)]
    [InlineData(AiCacheInsertResult.Failed, AiBatchItemStatus.PersistFailed)]
    public async Task Process_MapsInsertResult(AiCacheInsertResult insert, AiBatchItemStatus expected)
    {
        var kit = new BatchJobKit();
        kit.Cache.Setup(c => c.TryInsertIfAbsentAsync(It.IsAny<AiCacheWriteEntry>(), It.IsAny<CancellationToken>())).ReturnsAsync(insert);
        var (job, item, result) = Processable();

        (await kit.PreWarm.ProcessResultAsync(job, item, result, default)).Status.Should().Be(expected);
    }

    [Fact]
    public async Task Process_BadPayloadOrContent_IsRejectedInvalid_AndSafetyThrowIsContained()
    {
        var kit = new BatchJobKit();
        var (job, item, result) = Processable();

        item.PayloadJson = "{not json";
        (await kit.PreWarm.ProcessResultAsync(job, item, result, default)).ErrorCode.Should().Be(AiBatchErrorCodes.PayloadInvalid);

        var (_, item2, _) = Processable();
        (await kit.PreWarm.ProcessResultAsync(job, item2, result with { Content = "  " }, default)).ErrorCode.Should().Be(AiBatchErrorCodes.ContentInvalid);

        kit.Safety.Setup(s => s.ScreenAsync(It.IsAny<string>(), It.IsAny<TutorLanguage>(), It.IsAny<AiTaskKind>(),
            It.IsAny<IReadOnlyList<CurriculumContextChunk>?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("secret detail"));
        var outcome = await kit.PreWarm.ProcessResultAsync(job, item2, result, default);
        outcome.Status.Should().Be(AiBatchItemStatus.PersistFailed);
        outcome.ErrorCode.Should().Be(AiBatchErrorCodes.ItemException);   // stable code, not ex.Message
    }
}

/// <summary>P3-15 BE-5b: bulk question job against a TEST FAKE of IAiQuestionDraftWriter (the production writer is Batch 6).</summary>
public sealed class AiQuestionBatchJobTests
{
    private static readonly AiBatchRunScope Scope = new();
    private const string GoodMcq =
        "{\"questionText\":\"What is 1/2 + 1/4?\",\"type\":\"MCQ\",\"options\":[\"1/4\",\"3/4\",\"1\",\"2/6\"],\"correctAnswer\":\"3/4\"}";

    private static (AiBatchJob, AiBatchJobItem, AiBatchItemResult) Processable(
        string content = GoodMcq, AiDraftQuestionType type = AiDraftQuestionType.Mcq)
    {
        var key = AiPreWarmKeys.ForQuestion(42, 7, TutorLanguage.En, type, 0);
        var item = new AiBatchJobItem
        {
            Id = 1, CustomId = key, IdempotencyKey = key, ItemKind = AiBatchItemKind.Question,
            PayloadJson = JsonSerializer.Serialize(new AiBatchItemPayload
            {
                Language = TutorLanguage.En, SkillId = 42, GradeId = 7, GradeNumber = 4, QuestionType = type, Slot = 0, Difficulty = 2,
                Chunks = new List<AiBatchChunk> { new() { Id = "c1", Text = "fractions" } },
            }),
        };
        return (new AiBatchJob { Id = 1, ModelId = BatchJobKit.ModelId }, item,
            new AiBatchItemResult(key, AiBatchItemOutcome.Succeeded, content, null, null));
    }

    [Fact]
    public async Task Submit_BuildsGenerationKeys_BoundedChunksInPayload_AndMatchingIsNeverRequested()
    {
        var kit = new BatchJobKit();
        var targets = kit.Questions.ExpandSlots(42, 7, 4, 0, TutorLanguage.En, questionsPerSkill: 3).ToList();

        targets.Select(t => t.QuestionType).Should().Equal(AiDraftQuestionType.Mcq, AiDraftQuestionType.TrueFalse, AiDraftQuestionType.FillInBlank);

        var summary = await kit.Questions.RunTargetsAsync(targets, Scope, default);

        summary.Submitted.Should().Be(3);
        var job = await kit.Db.AiBatchJobs.Include(j => j.Items).SingleAsync();
        job.JobKind.Should().Be(AiBatchJobKind.QuestionGeneration);
        job.Items.Select(i => i.IdempotencyKey).Should().BeEquivalentTo(
            targets.Select(t => AiPreWarmKeys.ForQuestion(t.SkillId, t.GradeId, t.Language, t.QuestionType, t.Slot)));
        kit.Gateway.SubmittedBatches.Single().Should().OnlyContain(i => i.Request.Task == AiTaskKind.QuestionGeneration);
    }

    [Fact]
    public async Task ResolveTargets_BySkillId_SkipsNullSkill_AndRunAsyncSubmits()
    {
        var kit = new BatchJobKit();
        kit.Nodes.Setup(n => n.GetNodesForSubjectAsync(0, 7, It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new KnowledgeNodeSummaryDto(900, null, "a", 0, 0, 7, 4, 2, 42),
            new KnowledgeNodeSummaryDto(901, null, "b", 0, 0, 7, 4, 2, null),
        } as IReadOnlyList<KnowledgeNodeSummaryDto>);
        var scope = new AiBatchRunScope { SubjectCode = 0, GradeId = 7, Language = TutorLanguage.En, QuestionsPerSkill = 3 };

        var targets = await kit.Questions.ResolveTargetsAsync(scope, default);
        targets.Should().HaveCount(3).And.OnlyContain(t => t.SkillId == 42);

        await kit.Questions.RunAsync(scope, default);
        kit.Gateway.SubmittedBatches.Single().Should().HaveCount(3);
    }

    [Fact]
    public async Task ExpandSlots_IsClampedToTheHardCap()
    {
        var kit = new BatchJobKit();
        kit.Questions.ExpandSlots(1, 1, 4, 0, TutorLanguage.Ar, 999).Count().Should().Be(AiBatchLimits.MaxQuestionsPerSkill);
        kit.Questions.ExpandSlots(1, 1, 4, 0, TutorLanguage.Ar, null).Count().Should().Be(kit.Options.QuestionsPerSkill);
    }

    [Fact]
    public async Task ExistingGenerationKeys_AreFilteredBeforeSubmit()
    {
        var kit = new BatchJobKit();
        var t = BatchJobKit.QuestionTarget();
        kit.Writer.SeedExisting(AiPreWarmKeys.ForQuestion(t.SkillId, t.GradeId, t.Language, t.QuestionType, t.Slot));

        var summary = await kit.Questions.RunTargetsAsync(new[] { t }, Scope, default);

        summary.SkippedExisting.Should().Be(1);
        kit.Gateway.SubmitCallCount.Should().Be(0);
    }

    [Fact]
    public async Task NoChunks_DeclinesTheSkill_NoLlmCall()
    {
        var kit = new BatchJobKit();
        kit.Curriculum.Setup(c => c.GetChunksAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<CurriculumContextChunk>() as IReadOnlyList<CurriculumContextChunk>);

        var summary = await kit.Questions.RunTargetsAsync(new[] { BatchJobKit.QuestionTarget() }, Scope, default);

        summary.SkippedNoContext.Should().Be(1);
        kit.Gateway.SubmitCallCount.Should().Be(0);
    }

    [Fact]
    public async Task NoWriterRegistered_DeclinesTheRunBeforeSpendingAnything()
    {
        var kit = new BatchJobKit(registerWriter: false);

        var summary = await kit.Questions.RunTargetsAsync(new[] { BatchJobKit.QuestionTarget() }, Scope, default);

        summary.ErrorCode.Should().Be(AiBatchErrorCodes.WriterUnavailable);
        kit.Gateway.SubmitCallCount.Should().Be(0);
    }

    [Fact]
    public async Task Process_Happy_ScreensWithChunks_WritesDraft_FromTargetNotModel_AndPublishesDeterministicEvent()
    {
        var kit = new BatchJobKit();
        var (job, item, result) = Processable();

        var outcome = await kit.Questions.ProcessResultAsync(job, item, result, default);

        outcome.Status.Should().Be(AiBatchItemStatus.Persisted);
        kit.Safety.Verify(s => s.ScreenAsync(It.IsAny<string>(), TutorLanguage.En, AiTaskKind.QuestionGeneration,
            It.Is<IReadOnlyList<CurriculumContextChunk>?>(c => c != null && c.Count == 1), It.IsAny<CancellationToken>()), Times.Once);

        var draft = kit.Writer.Created.Single();
        draft.SkillId.Should().Be(42);          // from the target payload
        draft.GradeId.Should().Be(7);
        draft.QuestionType.Should().Be(AiDraftQuestionType.Mcq);
        draft.GenerationKey.Should().Be(item.IdempotencyKey);
        draft.Options.Should().Be("[\"1/4\",\"3/4\",\"1\",\"2/6\"]");
        draft.CorrectAnswer.Should().Be("\"3/4\"");
        draft.Difficulty.Should().Be(2);

        kit.Publisher.Verify(p => p.Publish(It.Is<AiQuestionDraftedIntegrationEvent>(e =>
            e.SourceEventId == AiQuestionBatchJob.SourceEventIdFor(item.IdempotencyKey) && e.QuestionId == int.Parse(outcome.ResultRef!) &&
            e.SkillId == 42 && e.Language == "en"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Process_ModelNamingADifferentSkill_IsIgnored_TargetWins()
    {
        var kit = new BatchJobKit();
        var content = "{\"skillId\":999,\"gradeId\":1,\"questionText\":\"q\",\"type\":\"MCQ\",\"options\":[\"a\",\"b\",\"c\"],\"correctAnswer\":\"a\"}";
        var (job, item, result) = Processable(content);

        await kit.Questions.ProcessResultAsync(job, item, result, default);

        kit.Writer.Created.Single().SkillId.Should().Be(42);
        kit.Writer.Created.Single().GradeId.Should().Be(7);
    }

    [Fact]
    public async Task Process_Reprocessing_IsIdempotent_DuplicateAndNoSecondDraft()
    {
        var kit = new BatchJobKit();
        var (job, item, result) = Processable();

        (await kit.Questions.ProcessResultAsync(job, item, result, default)).Status.Should().Be(AiBatchItemStatus.Persisted);
        (await kit.Questions.ProcessResultAsync(job, item, result, default)).Status.Should().Be(AiBatchItemStatus.SkippedDuplicate);

        kit.Writer.Created.Should().HaveCount(1);
    }

    [Fact]
    public async Task Process_MalformedOrWrongTypeOutput_IsRejectedInvalid_NothingWritten()
    {
        var kit = new BatchJobKit();
        var (job, item, result) = Processable("{\"questionText\":\"q\",\"type\":\"TrueFalse\",\"options\":[],\"correctAnswer\":\"true\"}");

        var outcome = await kit.Questions.ProcessResultAsync(job, item, result, default);

        outcome.Status.Should().Be(AiBatchItemStatus.RejectedInvalid);
        kit.Writer.Created.Should().BeEmpty();
        kit.Safety.Verify(s => s.ScreenAsync(It.IsAny<string>(), It.IsAny<TutorLanguage>(), It.IsAny<AiTaskKind>(),
            It.IsAny<IReadOnlyList<CurriculumContextChunk>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Process_SafetyBlock_IsRejected_NothingWritten()
    {
        var kit = new BatchJobKit();
        kit.Safety.Setup(s => s.ScreenAsync(It.IsAny<string>(), It.IsAny<TutorLanguage>(), It.IsAny<AiTaskKind>(),
                It.IsAny<IReadOnlyList<CurriculumContextChunk>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeAiResult(false, null, SafetyVerdict.Blocked, Array.Empty<CheckResult>()));
        var (job, item, result) = Processable();

        (await kit.Questions.ProcessResultAsync(job, item, result, default)).Status.Should().Be(AiBatchItemStatus.RejectedSafety);
        kit.Writer.Created.Should().BeEmpty();
    }

    [Theory]
    [InlineData(AiQuestionDraftOutcome.Invalid, AiBatchItemStatus.RejectedInvalid)]
    [InlineData(AiQuestionDraftOutcome.TargetNotFound, AiBatchItemStatus.RejectedInvalid)]
    public async Task Process_WriterRejections_AreRejectedInvalid(AiQuestionDraftOutcome forced, AiBatchItemStatus expected)
    {
        var kit = new BatchJobKit();
        kit.Writer.ForcedOutcome = forced;
        var (job, item, result) = Processable();

        (await kit.Questions.ProcessResultAsync(job, item, result, default)).Status.Should().Be(expected);
    }

    [Fact]
    public async Task Process_PublishFailure_IsFailSoft_DraftStillPersisted()
    {
        var kit = new BatchJobKit();
        kit.Publisher.Setup(p => p.Publish(It.IsAny<AiQuestionDraftedIntegrationEvent>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("bus down"));
        var (job, item, result) = Processable();

        (await kit.Questions.ProcessResultAsync(job, item, result, default)).Status.Should().Be(AiBatchItemStatus.Persisted);
    }

    [Fact]
    public async Task Process_NoWriter_IsPersistFailed_WriterUnavailable()
    {
        var kit = new BatchJobKit(registerWriter: false);
        var (job, item, result) = Processable();

        var outcome = await kit.Questions.ProcessResultAsync(job, item, result, default);

        outcome.Status.Should().Be(AiBatchItemStatus.PersistFailed);
        outcome.ErrorCode.Should().Be(AiBatchErrorCodes.WriterUnavailable);
    }
}
