using FluentAssertions;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Application.Options;
using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Shared.Contracts.Ai;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Modules.Ai.UnitTests;

/// <summary>P3-15 BE-6b / AC-5: the single guard method checks caps in a fixed order and returns stable codes.</summary>
public sealed class AiBatchGuardTests
{
    private static Task<Learnexia.Modules.Ai.Application.Services.AiBatchGuardDecision> Check(BatchJobKit kit, int items = 10, long chars = 10_000) =>
        kit.Guard.CheckAsync(AiTaskKind.Explain, items, chars, default);

    [Fact]
    public async Task Allowed_WhenEverythingWithinLimits_ReturnsModelAndEstimate()
    {
        var kit = new BatchJobKit();
        var d = await Check(kit);

        d.Allowed.Should().BeTrue();
        d.ModelId.Should().Be(BatchJobKit.ModelId);
        d.EstimatedCostUsd.Should().BeGreaterThan(0m);
    }

    [Fact]
    public async Task Disabled_IsDeniedFirst()
    {
        var kit = new BatchJobKit(o => o.Enabled = false);
        (await Check(kit)).ErrorCode.Should().Be(AiBatchErrorCodes.Disabled);
    }

    [Fact]
    public async Task NoClaudeKey_IsProviderUnavailable()
    {
        var kit = new BatchJobKit(withApiKey: false);
        (await Check(kit)).ErrorCode.Should().Be(AiBatchErrorCodes.ProviderUnavailable);
    }

    [Fact]
    public async Task ModelNotInAllowList_IsDenied()
    {
        var kit = new BatchJobKit(o => o.AllowedModels = new List<string> { "some-other-model" });
        (await Check(kit)).ErrorCode.Should().Be(AiBatchErrorCodes.ModelNotAllowed);
    }

    [Fact]
    public async Task RequestsOverPerRunCap_AreDenied()
    {
        var kit = new BatchJobKit(o => { o.MaxRequestsPerBatch = 5; o.MaxBatchesPerRun = 2; });
        kit.Guard.MaxItemsPerRun.Should().Be(10);
        (await Check(kit, items: 11)).ErrorCode.Should().Be(AiBatchErrorCodes.CapExceeded);
        (await Check(kit, items: 10)).Allowed.Should().BeTrue();
    }

    [Fact]
    public async Task InFlightBatches_AtLimit_AreDenied()
    {
        var kit = new BatchJobKit(o => o.MaxInFlightBatches = 1);
        await kit.Store.CreatePendingAsync(
            new AiBatchJob { JobKind = AiBatchJobKind.CachePreWarm, ModelId = BatchJobKit.ModelId, TriggerSource = "Schedule" },
            new[] { new AiBatchJobItem { CustomId = "k", IdempotencyKey = "k", ItemKind = AiBatchItemKind.Practice } }, default);

        (await Check(kit)).ErrorCode.Should().Be(AiBatchErrorCodes.MaxInFlight);
    }

    [Fact]
    public async Task CostEstimateOverCeiling_AbortsTheRun()
    {
        var kit = new BatchJobKit(o => o.MaxEstimatedCostUsdPerRun = 0.0001m);
        var d = await Check(kit, items: 100, chars: 1_000_000);

        d.ErrorCode.Should().Be(AiBatchErrorCodes.CostCeiling);
        d.EstimatedCostUsd.Should().BeGreaterThan(0.0001m);
    }

    [Fact]
    public async Task NoPriceConfigured_FailsClosed_BecauseTheCeilingCannotBeEnforced()
    {
        var kit = new BatchJobKit(withPrice: false);
        (await Check(kit)).ErrorCode.Should().Be(AiBatchErrorCodes.PricingUnknown);
    }

    [Fact]
    public void CostOf_AppliesPriceMultiplier()
    {
        var kit = new BatchJobKit(o => o.PriceMultiplier = 0.5m);
        // 1M in * $3 + 1M out * $15 = $18, halved by the batch discount.
        kit.Guard.CostOf(BatchJobKit.ModelId, 1_000_000, 1_000_000).Should().Be(9m);
        kit.Guard.CostOf("unpriced-model", 1_000_000, 1_000_000).Should().Be(0m);
    }

    // ── R1: conservative defaults and the empty-start allow-list ──────────────

    [Fact]
    public void Defaults_AreTheBriefsConservativeNumbers()
    {
        var o = new AiBatchOptions();
        o.Enabled.Should().BeFalse();
        o.MaxRequestsPerBatch.Should().Be(500);
        o.MaxBatchesPerRun.Should().Be(1);
        o.MaxInFlightBatches.Should().Be(2);
        o.MaxEstimatedCostUsdPerRun.Should().Be(5m);
        o.QuestionsPerSkill.Should().Be(5);
    }

    [Fact]
    public void AllowedModels_StartsEmpty_AndFallsBackToSonnetOnlyWhenNothingConfigured()
    {
        var o = new AiBatchOptions();
        o.AllowedModels.Should().BeEmpty();
        o.GetAllowedModels().Should().Equal("claude-sonnet-4-6");
    }

    [Fact]
    public void AllowedModels_ConfigCanNarrow_WithoutADuplicateDefault()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ai:Batch:AllowedModels:0"] = "claude-haiku-4-5",
        }).Build();

        var o = new AiBatchOptions();
        config.GetSection(AiBatchOptions.SectionName).Bind(o);

        o.GetAllowedModels().Should().Equal("claude-haiku-4-5"); // no appended default
    }
}
