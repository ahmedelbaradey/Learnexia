using System.Text.Json;
using Learnexia.Modules.Ai.Application.Abstractions;
using FluentAssertions;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Application.Cache;
using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Modules.Ai.Infrastructure.Jobs;
using Learnexia.Shared.Contracts.Ai;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Modules.Ai.UnitTests;

/// <summary>P3-15 BE-4c: the recurring poller — state in the DB, per-kind routing by switch, fail-soft, cleanup guarantee.</summary>
public sealed class AiBatchPollJobTests
{
    private static readonly AiBatchRunScope Scope = new();

    private static async Task<long> SeedSubmittedJobAsync(BatchJobKit kit, params string[] keys)
    {
        var items = keys.Select(k => new AiBatchJobItem
        {
            CustomId = k, IdempotencyKey = k, ItemKind = AiBatchItemKind.Practice,
            PayloadJson = JsonSerializer.Serialize(new AiBatchItemPayload { Language = TutorLanguage.Ar, SkillId = 42, GradeId = 7, GradeNumber = 4 }),
        }).ToList();
        var id = (await kit.Store.CreatePendingAsync(
            new AiBatchJob { JobKind = AiBatchJobKind.CachePreWarm, ModelId = BatchJobKit.ModelId, TriggerSource = "Schedule", RequestCount = keys.Length },
            items, default)).JobId;
        await kit.Store.MarkSubmittedAsync(id, "msgbatch_seed", default);
        return id;
    }

    private static Mock<IAiBatchGateway> PollReturning(AiBatchPollResult result)
    {
        var gw = new Mock<IAiBatchGateway>();
        gw.Setup(g => g.PollBatchAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(result);
        return gw;
    }

    [Fact]
    public async Task EndToEnd_PreWarm_SubmitThenPollInProgressThenEnded_PersistsAllAndCompletes()
    {
        var kit = new BatchJobKit();
        kit.Gateway.PollsBeforeEnded = 1;
        await kit.PreWarm.RunTargetsAsync(
            new[] { BatchJobKit.PracticeTarget(42, 0), BatchJobKit.PracticeTarget(42, 1) }, Scope, default);
        var jobId = (await kit.Db.AiBatchJobs.SingleAsync()).Id;

        await kit.Poll.RunAsync(default);                         // InProgress
        (await kit.Store.GetByIdAsync(jobId, default))!.Status.Should().Be(AiBatchJobStatus.Submitted);
        (await kit.Store.GetByIdAsync(jobId, default))!.PollAttempts.Should().Be(1);

        await kit.MakeClaimableAsync(jobId);
        await kit.Poll.RunAsync(default);                         // Ended -> processed

        var job = (await kit.Store.GetByIdAsync(jobId, default))!;
        job.Status.Should().Be(AiBatchJobStatus.Completed);
        job.PersistedCount.Should().Be(2);
        job.ActualCostUsd.Should().BeGreaterThan(0m);
        job.CompletedAtUtc.Should().NotBeNull();
        (await kit.Store.GetSubmittedItemsAsync(jobId, default)).Should().BeEmpty();

        kit.Cache.Verify(c => c.TryInsertIfAbsentAsync(It.IsAny<AiCacheWriteEntry>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        // Usage is recorded at the discounted price under a distinguishable provider marker.
        kit.Usage.Verify(u => u.Record(It.Is<AiUsage>(x => x.Provider == AiBatchPollJob.UsageProviderMarker && x.EstimatedCostUsd > 0m),
            AiTaskKind.Explain, null), Times.Exactly(2));
    }

    [Fact]
    public async Task SecondCycleAfterCompletion_DoesNothing_Reprocessing_IsIdempotent()
    {
        var kit = new BatchJobKit();
        await kit.PreWarm.RunTargetsAsync(new[] { BatchJobKit.PracticeTarget() }, Scope, default);
        var jobId = (await kit.Db.AiBatchJobs.SingleAsync()).Id;
        await kit.Poll.RunAsync(default);
        await kit.MakeClaimableAsync(jobId);   // no-op for a Completed job: it is no longer claimable
        await kit.Poll.RunAsync(default);

        kit.Cache.Verify(c => c.TryInsertIfAbsentAsync(It.IsAny<AiCacheWriteEntry>(), It.IsAny<CancellationToken>()), Times.Once);
        (await kit.Store.GetByIdAsync(jobId, default))!.Status.Should().Be(AiBatchJobStatus.Completed);
    }

    [Fact]
    public async Task MixedOutcomes_OnlySucceededPersisted_OthersMappedAndKeysFreed()
    {
        var kit = new BatchJobKit();
        await kit.PreWarm.RunTargetsAsync(
            Enumerable.Range(0, 4).Select(v => BatchJobKit.PracticeTarget(42, v)).ToList(), Scope, default);
        var items = await kit.Db.AiBatchJobItems.OrderBy(i => i.Id).ToListAsync();
        kit.Gateway.ScriptError(items[1].CustomId, AiBatchItemOutcome.Errored);
        kit.Gateway.ScriptError(items[2].CustomId, AiBatchItemOutcome.Expired);
        kit.Gateway.ScriptError(items[3].CustomId, AiBatchItemOutcome.Canceled);

        await kit.Poll.RunAsync(default);

        var done = await kit.Db.AiBatchJobItems.AsNoTracking().OrderBy(i => i.Id).ToListAsync();
        done.Select(i => i.Status).Should().Equal(
            AiBatchItemStatus.Persisted, AiBatchItemStatus.ProviderErrored, AiBatchItemStatus.Expired, AiBatchItemStatus.Canceled);
        done[1].ErrorCode.Should().StartWith("PROVIDER_");
        (await kit.Store.GetInFlightKeysAsync(done.Select(i => i.IdempotencyKey).ToList(), default)).Should().BeEmpty();
    }

    [Fact]
    public async Task ResultLinesDroppedByTheProvider_StillGetAFinalStatus_ViaFinalizeCleanup()
    {
        // R1 #6: unknown/unreadable/oversized lines never reach us; those items must not stay Submitted forever.
        var kit = new BatchJobKit(pollGateway: PollReturning(new AiBatchPollResult
        {
            Successed = true, Status = AiBatchStatus.Ended, SucceededCount = 1,
            Items = new[] { new AiBatchItemResult("k1", AiBatchItemOutcome.Succeeded, "text", null, null) },
        }).Object);
        var id = await SeedSubmittedJobAsync(kit, "k1", "k2", "k3");

        await kit.Poll.RunAsync(default);

        var items = await kit.Db.AiBatchJobItems.AsNoTracking().OrderBy(i => i.IdempotencyKey).ToListAsync();
        items[0].Status.Should().Be(AiBatchItemStatus.Persisted);
        items[1].Status.Should().Be(AiBatchItemStatus.ProviderErrored);
        items[2].Status.Should().Be(AiBatchItemStatus.ProviderErrored);
        items[1].ErrorCode.Should().Be("RESULT_MISSING");
        (await kit.Store.GetByIdAsync(id, default))!.Status.Should().Be(AiBatchJobStatus.Completed);
        (await kit.Store.GetInFlightKeysAsync(new[] { "k2", "k3" }, default)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(AiBatchStatus.Expired, AiBatchJobStatus.Expired, AiBatchItemStatus.Expired, null)]
    [InlineData(AiBatchStatus.Canceled, AiBatchJobStatus.Canceled, AiBatchItemStatus.Canceled, null)]
    [InlineData(AiBatchStatus.NotFound, AiBatchJobStatus.Failed, AiBatchItemStatus.Canceled, "BATCH_NOT_FOUND")]
    public async Task TerminalProviderStatuses_FinalizeTheJob_AndFreeUnprocessedItems(
        AiBatchStatus provider, AiBatchJobStatus expectedJob, AiBatchItemStatus expectedItem, string? code)
    {
        var kit = new BatchJobKit(pollGateway: PollReturning(new AiBatchPollResult { Successed = true, Status = provider }).Object);
        var id = await SeedSubmittedJobAsync(kit, "k1", "k2");

        await kit.Poll.RunAsync(default);

        var job = (await kit.Store.GetByIdAsync(id, default))!;
        job.Status.Should().Be(expectedJob);
        job.LastErrorCode.Should().Be(code);
        (await kit.Db.AiBatchJobItems.AsNoTracking().ToListAsync()).Should().OnlyContain(i => i.Status == expectedItem);
    }

    [Fact]
    public async Task ProviderPollError_LeavesTheJobSubmitted_ForTheNextCycle()
    {
        var kit = new BatchJobKit(pollGateway: PollReturning(AiBatchPollResult.Fail(new AiError(AiErrorKind.Unavailable, "x"))).Object);
        var id = await SeedSubmittedJobAsync(kit, "k1");

        await kit.Poll.RunAsync(default);

        (await kit.Store.GetByIdAsync(id, default))!.Status.Should().Be(AiBatchJobStatus.Submitted);
    }

    [Fact]
    public async Task ResultRetentionExceeded_FailsTheJob_AndFreesItems()
    {
        var kit = new BatchJobKit(o => o.ResultRetentionDays = 1, pollGateway: PollReturning(new AiBatchPollResult { Successed = true, Status = AiBatchStatus.InProgress }).Object);
        var id = await SeedSubmittedJobAsync(kit, "k1");
        var job = await kit.Db.AiBatchJobs.SingleAsync(j => j.Id == id);
        job.SubmittedAtUtc = DateTime.UtcNow.AddDays(-2);
        await kit.Db.SaveChangesAsync(0);

        await kit.Poll.RunAsync(default);

        var done = (await kit.Store.GetByIdAsync(id, default))!;
        done.Status.Should().Be(AiBatchJobStatus.Failed);
        done.LastErrorCode.Should().Be(AiBatchErrorCodes.RetentionExceeded);
    }

    [Fact]
    public async Task OrphanPendingJobs_AreFailedWithStableCode_AndWarned()
    {
        var kit = new BatchJobKit();
        var id = (await kit.Store.CreatePendingAsync(
            new AiBatchJob { JobKind = AiBatchJobKind.CachePreWarm, ModelId = BatchJobKit.ModelId, TriggerSource = "Schedule" },
            new[] { new AiBatchJobItem { CustomId = "o", IdempotencyKey = "o", ItemKind = AiBatchItemKind.Practice } }, default)).JobId;
        var job = await kit.Db.AiBatchJobs.SingleAsync(j => j.Id == id);
        job.CreatedAt = DateTime.UtcNow.AddHours(-2);
        await kit.Db.SaveChangesAsync(0);

        await kit.Poll.RunAsync(default);

        (await kit.Store.GetByIdAsync(id, default))!.LastErrorCode.Should().Be(AiBatchErrorCodes.OrphanSubmit);
        kit.Logger.Verify(l => l.LogWarn(It.Is<string>(m => m.Contains(AiBatchErrorCodes.OrphanSubmit))), Times.Once);
    }

    [Fact]
    public async Task OneItemThrowing_MarksThatItemFailed_AndContinues()
    {
        var kit = new BatchJobKit();
        await kit.PreWarm.RunTargetsAsync(
            new[] { BatchJobKit.PracticeTarget(42, 0), BatchJobKit.PracticeTarget(42, 1) }, Scope, default);
        var calls = 0;
        kit.Cache.Setup(c => c.TryInsertIfAbsentAsync(It.IsAny<AiCacheWriteEntry>(), It.IsAny<CancellationToken>()))
            .Returns(() => ++calls == 1 ? throw new InvalidOperationException("db down") : Task.FromResult(AiCacheInsertResult.Inserted));

        await kit.Poll.RunAsync(default);   // must not throw

        var items = await kit.Db.AiBatchJobItems.AsNoTracking().OrderBy(i => i.Id).ToListAsync();
        items.Select(i => i.Status).Should().BeEquivalentTo(new[] { AiBatchItemStatus.PersistFailed, AiBatchItemStatus.Persisted });
        (await kit.Db.AiBatchJobs.SingleAsync()).Status.Should().Be(AiBatchJobStatus.Completed);
    }

    [Fact]
    public async Task GatewayThrowing_NeverEscapesRun()
    {
        var gw = new Mock<IAiBatchGateway>();
        gw.Setup(g => g.PollBatchAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("kaboom"));
        var kit = new BatchJobKit(pollGateway: gw.Object);
        await SeedSubmittedJobAsync(kit, "k1");

        var act = () => kit.Poll.RunAsync(default);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Disabled_PollIsANoOp_NoGatewayCall()
    {
        var gw = new Mock<IAiBatchGateway>();
        var kit = new BatchJobKit(o => o.Enabled = false, pollGateway: gw.Object);
        await SeedSubmittedJobAsync(kit, "k1");

        await kit.Poll.RunAsync(default);

        gw.Verify(g => g.PollBatchAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task StrandedProcessingJob_IsResumedOnTheNextCycle()
    {
        var kit = new BatchJobKit(pollGateway: PollReturning(new AiBatchPollResult
        {
            Successed = true, Status = AiBatchStatus.Ended, SucceededCount = 1,
            Items = new[] { new AiBatchItemResult("k1", AiBatchItemOutcome.Succeeded, "text", null, null) },
        }).Object);
        var id = await SeedSubmittedJobAsync(kit, "k1");
        await kit.Store.MarkProcessingAsync(id, 1, 0, 0, 0, default);   // a dead run left it Processing
        await kit.MakeClaimableAsync(id);

        await kit.Poll.RunAsync(default);

        (await kit.Store.GetByIdAsync(id, default))!.Status.Should().Be(AiBatchJobStatus.Completed);
    }

    [Fact]
    public async Task QuestionJobs_AreRoutedToTheQuestionProcessor()
    {
        var kit = new BatchJobKit();
        await kit.Questions.RunTargetsAsync(new[] { BatchJobKit.QuestionTarget() }, Scope, default);
        var key = (await kit.Db.AiBatchJobItems.SingleAsync()).IdempotencyKey;
        kit.Gateway.ScriptContent(key,
            "{\"questionText\":\"What is 1/2 + 1/4?\",\"type\":\"MCQ\",\"options\":[\"1/4\",\"3/4\",\"1\",\"2/6\"],\"correctAnswer\":\"3/4\"}");

        await kit.Poll.RunAsync(default);

        kit.Writer.Created.Should().ContainSingle();
        kit.Cache.Verify(c => c.TryInsertIfAbsentAsync(It.IsAny<AiCacheWriteEntry>(), It.IsAny<CancellationToken>()), Times.Never);
        kit.Usage.Verify(u => u.Record(It.IsAny<AiUsage>(), AiTaskKind.QuestionGeneration, null), Times.Once);
        (await kit.Db.AiBatchJobs.SingleAsync()).PersistedCount.Should().Be(1);
    }
}
