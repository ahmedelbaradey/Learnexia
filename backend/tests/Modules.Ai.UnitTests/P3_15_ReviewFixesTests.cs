using Learnexia.Modules.Ai.Application.Abstractions;
using FluentAssertions;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Modules.Ai.Infrastructure.Cache;
using Learnexia.Modules.Ai.Infrastructure.Persistence;
using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Kernel.Abstractions;
using Learnexia.Shared.Kernel.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Moq;
using Xunit;

namespace Modules.Ai.UnitTests;

/// <summary>P3-15 R2 review fixes: resume accounting, persistent poll errors, cancellation in the cache insert.</summary>
public sealed class P3_15_ReviewFixesTests
{
    private static SafeAiResult Pass(string c) => new(true, c, SafetyVerdict.Allowed, Array.Empty<CheckResult>(), 0.9m);
    private static SafeAiResult Block() => new(false, null, SafetyVerdict.Blocked, Array.Empty<CheckResult>());

    private static async Task<long> SubmittedJobAsync(BatchJobKit kit, string key = "k")
    {
        var id = (await kit.Store.CreatePendingAsync(
            new AiBatchJob { JobKind = AiBatchJobKind.CachePreWarm, ModelId = BatchJobKit.ModelId, TriggerSource = "Schedule" },
            new[] { new AiBatchJobItem { CustomId = key, IdempotencyKey = key, ItemKind = AiBatchItemKind.Practice } }, default)).JobId;
        await kit.Store.MarkSubmittedAsync(id, "msgbatch_" + key, default);
        return id;
    }

    // ── 1. resume after a partial cycle ──────────────────────────────────────

    [Fact]
    public async Task ResumeAfterPartialCycle_UsageNotDuplicated_AndCostIsTheSum()
    {
        var kit = new BatchJobKit();
        await kit.PreWarm.RunTargetsAsync(
            new[] { BatchJobKit.PracticeTarget(42, 0), BatchJobKit.PracticeTarget(42, 1) }, new AiBatchRunScope(), default);
        var jobId = (await kit.Db.AiBatchJobs.SingleAsync()).Id;

        // Cycle 1: first item completes, shutdown hits while screening the second.
        using var cts = new CancellationTokenSource();
        var calls = 0;
        kit.Safety.Setup(s => s.ScreenAsync(It.IsAny<string>(), It.IsAny<TutorLanguage>(), It.IsAny<AiTaskKind>(),
                It.IsAny<IReadOnlyList<CurriculumContextChunk>?>(), It.IsAny<CancellationToken>()))
            .Returns((string c, TutorLanguage _, AiTaskKind _, IReadOnlyList<CurriculumContextChunk>? _, CancellationToken _) =>
            {
                if (++calls == 2) { cts.Cancel(); return Task.FromResult(Block()); }
                return Task.FromResult(Pass(c));
            });
        await kit.Poll.RunAsync(cts.Token);

        (await kit.Store.GetSubmittedItemsAsync(jobId, default)).Should().HaveCount(1);
        (await kit.Store.GetByIdAsync(jobId, default))!.Status.Should().Be(AiBatchJobStatus.Processing);

        // Cycle 2: resume with a healthy safety layer.
        kit.Safety.Setup(s => s.ScreenAsync(It.IsAny<string>(), It.IsAny<TutorLanguage>(), It.IsAny<AiTaskKind>(),
                It.IsAny<IReadOnlyList<CurriculumContextChunk>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string c, TutorLanguage _, AiTaskKind _, IReadOnlyList<CurriculumContextChunk>? _, CancellationToken _) => Pass(c));
        await kit.MakeClaimableAsync(jobId);
        await kit.Poll.RunAsync(default);

        var perItem = kit.Guard.CostOf(BatchJobKit.ModelId, 10, 20);   // the fake reports 10 prompt / 20 completion tokens
        var job = (await kit.Store.GetByIdAsync(jobId, default))!;
        job.Status.Should().Be(AiBatchJobStatus.Completed);
        job.PersistedCount.Should().Be(2);
        job.ActualCostUsd.Should().Be(perItem * 2, "cycle-1 cost is persisted on interruption and cycle-2 adds to it");
        kit.Usage.Verify(u => u.Record(It.IsAny<AiUsage>(), It.IsAny<AiTaskKind>(), null), Times.Exactly(2));
    }

    [Fact]
    public async Task ActualCost_StaysNull_WhenNothingWasEverBilled()
    {
        var kit = new BatchJobKit();
        var id = await SubmittedJobAsync(kit);
        await kit.Store.MarkProcessingAsync(id, 0, 1, 0, 0, default);

        await kit.Store.FinalizeAsync(id, AiBatchJobStatus.Completed, null, AiBatchItemStatus.ProviderErrored, null, default);

        (await kit.Store.GetByIdAsync(id, default))!.ActualCostUsd.Should().BeNull();
    }

    [Fact]
    public async Task Finalize_AccumulatesOntoRecordedCost()
    {
        var kit = new BatchJobKit();
        var id = await SubmittedJobAsync(kit);
        await kit.Store.AddActualCostAsync(id, 0.25m, default);

        await kit.Store.FinalizeAsync(id, AiBatchJobStatus.Completed, null, AiBatchItemStatus.ProviderErrored, 0.5m, default);

        (await kit.Store.GetByIdAsync(id, default))!.ActualCostUsd.Should().Be(0.75m);
    }

    // ── 2. persistent poll errors ────────────────────────────────────────────

    private static Mock<IAiBatchGateway> Sequence(params AiBatchPollResult[] results)
    {
        var gw = new Mock<IAiBatchGateway>();
        var seq = gw.SetupSequence(g => g.PollBatchAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()));
        foreach (var r in results) seq = seq.ReturnsAsync(r);
        return gw;
    }

    private static AiBatchPollResult Bad() => AiBatchPollResult.Fail(new AiError(AiErrorKind.BadRequest, "x"));
    private static AiBatchPollResult Transient() => AiBatchPollResult.Fail(new AiError(AiErrorKind.Unavailable, "x"));
    private static AiBatchPollResult InProgress() => new() { Successed = true, Status = AiBatchStatus.InProgress };

    private static async Task Cycle(BatchJobKit kit, long id)
    {
        await kit.Poll.RunAsync(default);
        await kit.MakeClaimableAsync(id);
    }

    [Fact]
    public async Task ThreeConsecutiveBadRequestPolls_FailTheJob_FreeItemsAndTheInFlightSlot()
    {
        var kit = new BatchJobKit(pollGateway: Sequence(Bad(), Bad(), Bad()).Object);
        var id = await SubmittedJobAsync(kit);

        await Cycle(kit, id);
        (await kit.Store.GetByIdAsync(id, default))!.LastErrorCode.Should().Be("POLL_ERR_1");
        await Cycle(kit, id);
        (await kit.Store.GetByIdAsync(id, default))!.Status.Should().Be(AiBatchJobStatus.Submitted);
        await Cycle(kit, id);

        var job = (await kit.Store.GetByIdAsync(id, default))!;
        job.Status.Should().Be(AiBatchJobStatus.Failed);
        job.LastErrorCode.Should().Be(AiBatchErrorCodes.PollFailedPersistent);
        (await kit.Store.GetInFlightKeysAsync(new[] { "k" }, default)).Should().BeEmpty();
        (await kit.Store.CountInFlightJobsAsync(default)).Should().Be(0);
    }

    [Fact]
    public async Task SuccessfulPoll_ResetsTheConsecutiveCounter()
    {
        var kit = new BatchJobKit(pollGateway: Sequence(Bad(), Bad(), InProgress(), Bad(), Bad()).Object);
        var id = await SubmittedJobAsync(kit);

        for (var i = 0; i < 5; i++) await Cycle(kit, id);

        var job = (await kit.Store.GetByIdAsync(id, default))!;
        job.Status.Should().Be(AiBatchJobStatus.Submitted, "2 + reset + 2 never reaches 3 in a row");
        job.LastErrorCode.Should().Be("POLL_ERR_2");
    }

    [Fact]
    public async Task TransientErrors_NeitherCountNorReset()
    {
        var kit = new BatchJobKit(pollGateway: Sequence(Bad(), Transient(), Bad(), Transient(), Bad()).Object);
        var id = await SubmittedJobAsync(kit);

        for (var i = 0; i < 5; i++) await Cycle(kit, id);

        (await kit.Store.GetByIdAsync(id, default))!.LastErrorCode.Should().Be(AiBatchErrorCodes.PollFailedPersistent);
    }

    [Fact]
    public async Task ResultsTooLarge_UsesTheSameCounter_AndKeepsItsOwnFinalCode()
    {
        var tooLarge = AiBatchPollResult.Fail(new AiError(AiErrorKind.InternalError, AiBatchErrorCodes.ResultsTooLarge));
        var kit = new BatchJobKit(pollGateway: Sequence(Bad(), tooLarge, tooLarge).Object);
        var id = await SubmittedJobAsync(kit);

        for (var i = 0; i < 3; i++) await Cycle(kit, id);

        var job = (await kit.Store.GetByIdAsync(id, default))!;
        job.Status.Should().Be(AiBatchJobStatus.Failed);
        job.LastErrorCode.Should().Be(AiBatchErrorCodes.ResultsTooLarge);
    }

    // ── 8. cancellation in the cache insert ──────────────────────────────────

    [Fact]
    public async Task TryInsertIfAbsent_RethrowsCancellation_InsteadOfFailed()
    {
        var db = new AiDbContext(new DbContextOptionsBuilder<AiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var settings = new Mock<IGlobalSettingsProvider>();
        settings.Setup(s => s.GetBool("ai.cache.autoApproveEnabled", It.IsAny<bool>())).Returns(true);
        settings.Setup(s => s.GetInt(It.IsAny<string>(), It.IsAny<int>())).Returns<string, int>((_, d) => d);
        var repo = new AiResponseCacheRepository(db, new Mock<IDistributedCache>().Object, settings.Object, new Mock<ILoggerManager>().Object);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => repo.TryInsertIfAbsentAsync(
            new AiCacheWriteEntry("key-cancel-1", "r", AiCacheEntryTypeDto.Practice, "1", null, "mvp", "v1", "m", AiCacheReviewStatusDto.Approved, 0.9m), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
