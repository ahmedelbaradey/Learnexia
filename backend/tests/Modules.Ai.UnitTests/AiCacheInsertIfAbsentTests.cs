using FluentAssertions;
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

/// <summary>P3-15 BE-12a: insert-if-absent cache write never overwrites or un-invalidates.</summary>
public sealed class AiCacheInsertIfAbsentTests
{
    private static (AiResponseCacheRepository Repo, AiDbContext Db) Create(bool autoApprove = true)
    {
        var db = new AiDbContext(new DbContextOptionsBuilder<AiDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        var cache = new Mock<IDistributedCache>();
        var settings = new Mock<IGlobalSettingsProvider>();
        settings.Setup(s => s.GetBool("ai.cache.autoApproveEnabled", It.IsAny<bool>())).Returns(autoApprove);
        settings.Setup(s => s.GetInt(It.IsAny<string>(), It.IsAny<int>())).Returns<string, int>((_, d) => d);

        return (new AiResponseCacheRepository(db, cache.Object, settings.Object, new Mock<ILoggerManager>().Object), db);
    }

    private static AiCacheWriteEntry Entry(string key, string response = "new", AiCacheReviewStatusDto status = AiCacheReviewStatusDto.Approved) =>
        new(key, response, AiCacheEntryTypeDto.Explain, "10", null, "mvp", "v1", "claude-sonnet-4-6", status, 0.9m);

    [Fact]
    public async Task AbsentKey_IsInserted_AndServedWhenApproved()
    {
        var (repo, db) = Create();

        var result = await repo.TryInsertIfAbsentAsync(Entry("key-aaaaaaaa1"), default);

        result.Should().Be(AiCacheInsertResult.Inserted);
        (await db.AiResponseCaches.SingleAsync()).ReviewStatus.Should().Be(AiCacheReviewStatus.Approved);
    }

    [Fact]
    public async Task ExistingKey_IsSkipped_AndNeverOverwritten()
    {
        var (repo, db) = Create();
        await repo.TryInsertIfAbsentAsync(Entry("key-aaaaaaaa1", "original"), default);

        var second = await repo.TryInsertIfAbsentAsync(Entry("key-aaaaaaaa1", "replacement"), default);

        second.Should().Be(AiCacheInsertResult.Skipped);
        var row = await db.AiResponseCaches.SingleAsync();
        row.Response.Should().Be("original");
    }

    [Fact]
    public async Task InvalidatedRow_IsSkipped_AndStaysInvalidated()
    {
        var (repo, db) = Create();
        await repo.TryInsertIfAbsentAsync(Entry("key-aaaaaaaa1", "original"), default);
        var row = await db.AiResponseCaches.SingleAsync();
        row.InvalidatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        var result = await repo.TryInsertIfAbsentAsync(Entry("key-aaaaaaaa1", "replacement"), default);

        result.Should().Be(AiCacheInsertResult.Skipped);
        var after = await db.AiResponseCaches.AsNoTracking().SingleAsync();
        after.InvalidatedAt.Should().NotBeNull();
        after.Response.Should().Be("original");
    }

    [Fact]
    public async Task KillSwitchOff_DowngradesApprovedToPendingReview()
    {
        var (repo, db) = Create(autoApprove: false);

        (await repo.TryInsertIfAbsentAsync(Entry("key-aaaaaaaa1"), default)).Should().Be(AiCacheInsertResult.Inserted);

        (await db.AiResponseCaches.SingleAsync()).ReviewStatus.Should().Be(AiCacheReviewStatus.PendingReview);
    }

    [Fact]
    public async Task GetExistingKeys_ReturnsOnlyKeysWithRows_IncludingInvalidated()
    {
        var (repo, db) = Create();
        await repo.TryInsertIfAbsentAsync(Entry("key-aaaaaaaa1"), default);
        await repo.TryInsertIfAbsentAsync(Entry("key-aaaaaaaa2"), default);
        (await db.AiResponseCaches.SingleAsync(r => r.CacheKey == "key-aaaaaaaa2")).InvalidatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        var found = await repo.GetExistingKeysAsync(new[] { "key-aaaaaaaa1", "key-aaaaaaaa2", "key-aaaaaaaa3" }, default);

        found.Should().BeEquivalentTo(new[] { "key-aaaaaaaa1", "key-aaaaaaaa2" });
        (await repo.GetExistingKeysAsync(Array.Empty<string>(), default)).Should().BeEmpty();
    }

    [Fact]
    public async Task WriteAsync_StillOverwrites_ExistingBehaviourUnchanged()
    {
        var (repo, db) = Create();
        await repo.WriteAsync(Entry("key-aaaaaaaa1", "first"), default);
        await repo.WriteAsync(Entry("key-aaaaaaaa1", "second"), default);

        (await db.AiResponseCaches.SingleAsync()).Response.Should().Be("second");
    }
}
