using FluentAssertions;
using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Modules.Ai.Infrastructure.Persistence;
using Learnexia.Modules.Ai.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Modules.Ai.UnitTests;

/// <summary>
/// P3-15 BE-4a: job store transitions against the EF InMemory provider ONLY. These tests do NOT exercise the
/// Postgres <c>xmin</c> concurrency-token claim or the partial unique index on in-flight idempotency keys —
/// InMemory supports neither.
/// TODO(BE-7a, api-tester): add Postgres-backed (Testcontainers) tests in P3_15_AiBatch_Tests.cs for
///   (1) two concurrent <c>ClaimSubmittedJobsAsync</c> callers — exactly one claims a given job (xmin), and
///   (2) <c>CreatePendingAsync</c> with an idempotency key already held by an in-flight item returns
///       <see cref="Learnexia.Modules.Ai.Application.Abstractions.AiBatchCreateOutcome.DuplicateInFlight"/> and leaves no rows.
/// </summary>
public sealed class AiBatchJobStoreTests
{
    private static (AiBatchJobStore Store, AiDbContext Db) Create()
    {
        var db = new AiDbContext(new DbContextOptionsBuilder<AiDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
        return (new AiBatchJobStore(db), db);
    }

    private static AiBatchJob NewJob() => new()
    {
        JobKind = AiBatchJobKind.CachePreWarm, ModelId = "claude-sonnet-4-6", TriggerSource = "Admin", RequestCount = 2,
    };

    private static AiBatchJobItem NewItem(string key) => new()
    {
        CustomId = key, IdempotencyKey = key, ItemKind = AiBatchItemKind.Explain,
    };

    [Fact]
    public async Task Create_WritesPendingJob_WithSubmittedItems_AndInFlightKeysVisible()
    {
        var (store, _) = Create();
        var id = (await store.CreatePendingAsync(NewJob(), new[] { NewItem("k1"), NewItem("k2") }, default)).JobId;

        (await store.GetByIdAsync(id, default))!.Status.Should().Be(AiBatchJobStatus.Pending);
        (await store.GetSubmittedItemsAsync(id, default)).Should().HaveCount(2);
        (await store.GetInFlightKeysAsync(new[] { "k1", "k3" }, default)).Should().BeEquivalentTo(new[] { "k1" });
        (await store.CountInFlightJobsAsync(default)).Should().Be(1);
    }

    [Fact]
    public async Task Lifecycle_Submitted_Claim_Processing_ItemsTerminal_Completed()
    {
        var (store, _) = Create();
        var id = (await store.CreatePendingAsync(NewJob(), new[] { NewItem("k1"), NewItem("k2") }, default)).JobId;

        (await store.MarkSubmittedAsync(id, "msgbatch_1", default)).Should().BeTrue();
        (await store.MarkSubmittedAsync(id, "msgbatch_1", default)).Should().BeFalse(); // not Pending any more

        var claimed = await store.ClaimSubmittedJobsAsync(10, TimeSpan.FromMinutes(1), default);
        claimed.Should().ContainSingle();
        claimed[0].PollAttempts.Should().Be(1);
        // Just polled -> not claimable again inside the interval.
        (await store.ClaimSubmittedJobsAsync(10, TimeSpan.FromMinutes(1), default)).Should().BeEmpty();

        (await store.MarkProcessingAsync(id, 2, 0, 0, 0, default)).Should().BeTrue();

        var items = await store.GetSubmittedItemsAsync(id, default);
        (await store.MarkItemAsync(items[0].Id, AiBatchItemStatus.Persisted, "row1", null, default)).Should().BeTrue();
        // Already terminal -> skipped (idempotent re-processing).
        (await store.MarkItemAsync(items[0].Id, AiBatchItemStatus.RejectedSafety, null, "X", default)).Should().BeFalse();
        (await store.MarkItemAsync(items[1].Id, AiBatchItemStatus.RejectedSafety, null, "SAFETY", default)).Should().BeTrue();

        (await store.FinalizeAsync(id, AiBatchJobStatus.Completed, null, AiBatchItemStatus.Expired, 0.12m, default)).Should().BeTrue();

        var job = (await store.GetByIdAsync(id, default))!;
        job.Status.Should().Be(AiBatchJobStatus.Completed);
        job.PersistedCount.Should().Be(1);
        job.RejectedCount.Should().Be(1);
        job.ActualCostUsd.Should().Be(0.12m);
        (await store.FinalizeAsync(id, AiBatchJobStatus.Failed, "X", AiBatchItemStatus.Canceled, null, default)).Should().BeFalse(); // already terminal
    }

    [Fact]
    public async Task Finalize_Failed_FreesUnprocessedItems_SoKeysAreNoLongerInFlight()
    {
        var (store, _) = Create();
        var id = (await store.CreatePendingAsync(NewJob(), new[] { NewItem("k1") }, default)).JobId;
        await store.MarkSubmittedAsync(id, "msgbatch_1", default);

        await store.FinalizeAsync(id, AiBatchJobStatus.Expired, "BATCH_EXPIRED", AiBatchItemStatus.Expired, null, default);

        (await store.GetInFlightKeysAsync(new[] { "k1" }, default)).Should().BeEmpty();
        (await store.CountInFlightJobsAsync(default)).Should().Be(0);
    }

    [Fact]
    public async Task SweepOrphanPending_FailsOldPendingJobs_WithOrphanCode()
    {
        var (store, _) = Create();
        var id = (await store.CreatePendingAsync(NewJob(), new[] { NewItem("k1") }, default)).JobId;

        (await store.SweepOrphanPendingAsync(TimeSpan.FromHours(1), default)).Should().Be(0); // too fresh
        (await store.SweepOrphanPendingAsync(TimeSpan.Zero, default)).Should().Be(1);

        var job = (await store.GetByIdAsync(id, default))!;
        job.Status.Should().Be(AiBatchJobStatus.Failed);
        job.LastErrorCode.Should().Be("ORPHAN_SUBMIT");
        (await store.GetInFlightKeysAsync(new[] { "k1" }, default)).Should().BeEmpty();
    }

    [Fact]
    public async Task GetPage_ReturnsNewestFirst_FilteredByStatus_CountsOnly()
    {
        var (store, _) = Create();
        await store.CreatePendingAsync(NewJob(), new[] { NewItem("a") }, default);
        var second = (await store.CreatePendingAsync(NewJob(), new[] { NewItem("b") }, default)).JobId;
        await store.MarkSubmittedAsync(second, "msgbatch_2", default);

        var all = await store.GetPageAsync(1, 10, null, default);
        all.TotalCount.Should().Be(2);
        all.Data[0].Id.Should().Be(second);
        all.Data.Should().OnlyContain(j => j.Items.Count == 0);

        (await store.GetPageAsync(1, 10, AiBatchJobStatus.Submitted, default)).TotalCount.Should().Be(1);
    }

    [Fact]
    public async Task Create_ReturnsTypedCreatedResult_WithJobId()
    {
        var (store, _) = Create();
        var result = await store.CreatePendingAsync(NewJob(), new[] { NewItem("k1") }, default);

        result.Outcome.Should().Be(Learnexia.Modules.Ai.Application.Abstractions.AiBatchCreateOutcome.Created);
        result.JobId.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Finalize_Completed_FreesItemsStillSubmitted_WithCleanupStatusAndResultMissingCode()
    {
        // BE-4c / R1 #6: result lines the provider dropped (unknown/unreadable/oversized) leave items Submitted;
        // finalizing the job must move every one of them to the cleanup status so their keys are freed.
        var (store, _) = Create();
        var id = (await store.CreatePendingAsync(NewJob(), new[] { NewItem("k1"), NewItem("k2") }, default)).JobId;
        await store.MarkSubmittedAsync(id, "msgbatch_9", default);
        await store.MarkProcessingAsync(id, 1, 0, 0, 0, default);
        var items = await store.GetSubmittedItemsAsync(id, default);
        await store.MarkItemAsync(items[0].Id, AiBatchItemStatus.Persisted, "ref", null, default);

        (await store.FinalizeAsync(id, AiBatchJobStatus.Completed, null, AiBatchItemStatus.ProviderErrored, 0.01m, default))
            .Should().BeTrue();

        (await store.GetSubmittedItemsAsync(id, default)).Should().BeEmpty();
        (await store.GetInFlightKeysAsync(new[] { "k1", "k2" }, default)).Should().BeEmpty();
        var job = (await store.GetByIdAsync(id, default))!;
        job.Status.Should().Be(AiBatchJobStatus.Completed);
        job.PersistedCount.Should().Be(1);
        job.LastErrorCode.Should().BeNull();
        job.ActualCostUsd.Should().Be(0.01m);
    }
}
