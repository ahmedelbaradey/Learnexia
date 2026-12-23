using Learnexia.Modules.Ai.Application.Abstractions;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Application.Options;
using Learnexia.Shared.Contracts.Ai;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Learnexia.Modules.Ai.Application.Services;

/// <summary>Verdict of <see cref="AiBatchGuard.CheckAsync"/>. <see cref="ErrorCode"/> is a stable <see cref="AiBatchErrorCodes"/> value when denied.</summary>
public sealed record AiBatchGuardDecision(bool Allowed, string? ErrorCode, string ModelId, decimal EstimatedCostUsd)
{
    public static AiBatchGuardDecision Deny(string errorCode, string modelId = "", decimal estimate = 0m) =>
        new(false, errorCode, modelId, estimate);
}

/// <summary>
/// P3-15 pre-submit guardrails (BE-6b / AC-5). ONE method that checks the caps in a fixed order and returns a stable
/// error code — deliberately NOT a chain-of-responsibility or policy pipeline (CLAUDE.md rule #8).
///
/// <para>Order: master switch → provider key → model allow-list → per-run request cap → in-flight batch guard →
/// worst-case per-run cost ceiling → rolling 24h cost ceiling (list price × <c>PriceMultiplier</c> × max tokens). Any failure aborts the whole run.</para>
/// </summary>
public sealed class AiBatchGuard
{
    // Conservative worst-case: 2 characters per input token (Arabic tokenizes heavier than English).
    private const int CharsPerInputToken = 2;
    private const decimal TokensPerMillion = 1_000_000m;
    private const string ClaudeApiKeyConfig = "Ai:Providers:Claude:ApiKey";

    private readonly AiBatchOptions _options;
    private readonly AiGatewayOptions _gateway;
    private readonly IAiModelRouter _router;
    private readonly IAiBatchJobStore _store;
    private readonly IConfiguration _configuration;

    public AiBatchGuard(
        IOptions<AiBatchOptions> options,
        IOptions<AiGatewayOptions> gateway,
        IAiModelRouter router,
        IAiBatchJobStore store,
        IConfiguration configuration)
    {
        _options       = options.Value;
        _gateway       = gateway.Value;
        _router        = router;
        _store         = store;
        _configuration = configuration;
    }

    public bool Enabled => _options.Enabled;

    /// <summary>Failures at/above this many inside <see cref="BackoffSinceUtc"/> make a key skip (M3 per-key back-off).</summary>
    public int BackoffMaxFailures => _options.KeyBackoffMaxFailures;

    public DateTime BackoffSinceUtc => DateTime.UtcNow.AddDays(-Math.Max(1, _options.KeyBackoffWindowDays));

    /// <summary>
    /// Cheap pre-check run BEFORE any target resolution / retrieval / prompt building (L3): enabled, provider key present,
    /// valid config, and room for at least one more in-flight batch. A denial means the run is a no-op.
    /// </summary>
    public async Task<AiBatchGuardDecision> PreCheckAsync(CancellationToken ct)
    {
        if (!_options.Enabled)
            return AiBatchGuardDecision.Deny(AiBatchErrorCodes.Disabled);
        if (string.IsNullOrWhiteSpace(_configuration[ClaudeApiKeyConfig]))
            return AiBatchGuardDecision.Deny(AiBatchErrorCodes.ProviderUnavailable);
        if (_options.PriceMultiplier <= 0m)
            return AiBatchGuardDecision.Deny(AiBatchErrorCodes.InvalidConfig);   // fail closed: a zero multiplier would zero the estimate
        if (await _store.CountInFlightJobsAsync(ct) >= _options.MaxInFlightBatches)
            return AiBatchGuardDecision.Deny(AiBatchErrorCodes.MaxInFlight);
        return new AiBatchGuardDecision(true, null, string.Empty, 0m);
    }

    /// <summary>Largest number of requests one run may submit (<c>MaxRequestsPerBatch × MaxBatchesPerRun</c>).</summary>
    public int MaxItemsPerRun => Math.Max(0, _options.MaxRequestsPerBatch) * Math.Max(0, _options.MaxBatchesPerRun);

    public int MaxItemsPerBatch => Math.Max(1, _options.MaxRequestsPerBatch);

    /// <summary>Hard ceiling for <c>max_tokens</c> on every request in a run.</summary>
    public int MaxTokensPerRequest => Math.Max(1, _options.MaxTokensPerRequest);

    /// <summary>Resolves the model a task would use, for stamping job rows.</summary>
    public string ResolveModelId(AiTaskKind task) => _router.Route(task, tierHint: null).ModelId;

    /// <summary>
    /// Checks every guardrail for a run of <paramref name="itemCount"/> requests whose prompts total
    /// <paramref name="totalPromptChars"/> characters. Callers must already have trimmed the list to
    /// <see cref="MaxItemsPerRun"/> and clamped each request's <c>MaxTokens</c> to <see cref="MaxTokensPerRequest"/>.
    /// </summary>
    public async Task<AiBatchGuardDecision> CheckAsync(
        AiTaskKind task, int itemCount, long totalPromptChars, CancellationToken ct)
    {
        if (!_options.Enabled)
            return AiBatchGuardDecision.Deny(AiBatchErrorCodes.Disabled);

        if (string.IsNullOrWhiteSpace(_configuration[ClaudeApiKeyConfig]))
            return AiBatchGuardDecision.Deny(AiBatchErrorCodes.ProviderUnavailable);

        if (_options.PriceMultiplier <= 0m)
            return AiBatchGuardDecision.Deny(AiBatchErrorCodes.InvalidConfig);

        var route = _router.Route(task, tierHint: null);
        if (!_options.GetAllowedModels().Contains(route.ModelId, StringComparer.Ordinal))
            return AiBatchGuardDecision.Deny(AiBatchErrorCodes.ModelNotAllowed, route.ModelId);

        if (itemCount <= 0 || itemCount > MaxItemsPerRun)
            return AiBatchGuardDecision.Deny(AiBatchErrorCodes.CapExceeded, route.ModelId);

        var batchesNeeded = (int)Math.Ceiling(itemCount / (double)MaxItemsPerBatch);
        var inFlight = await _store.CountInFlightJobsAsync(ct);
        if (inFlight + batchesNeeded > _options.MaxInFlightBatches)
            return AiBatchGuardDecision.Deny(AiBatchErrorCodes.MaxInFlight, route.ModelId);

        if (!_gateway.Models.TryGetValue(route.ModelId, out var price) ||
            price.InputPricePerMillion <= 0m || price.OutputPricePerMillion <= 0m)  // BOTH prices are required: output tokens dominate cost
            return AiBatchGuardDecision.Deny(AiBatchErrorCodes.PricingUnknown, route.ModelId); // cannot enforce a ceiling without a price

        var inputTokens  = totalPromptChars / (decimal)CharsPerInputToken;
        var outputTokens = (decimal)itemCount * MaxTokensPerRequest;
        var estimate = ((inputTokens / TokensPerMillion) * price.InputPricePerMillion +
                        (outputTokens / TokensPerMillion) * price.OutputPricePerMillion) * _options.PriceMultiplier;

        if (estimate > _options.MaxEstimatedCostUsdPerRun)
            return AiBatchGuardDecision.Deny(AiBatchErrorCodes.CostCeiling, route.ModelId, estimate);

        // M3: cumulative ceiling over the last 24h across ALL runs (rows already exist, so one query).
        var spent = await _store.SumSpendSinceAsync(DateTime.UtcNow.AddHours(-24), ct);
        if (spent + estimate > _options.MaxEstimatedCostUsdPerDay)
            return AiBatchGuardDecision.Deny(AiBatchErrorCodes.DailyCostCeiling, route.ModelId, estimate);

        return new AiBatchGuardDecision(true, null, route.ModelId, estimate);
    }

    /// <summary>Actual (discounted) cost of one finished request, from the configured list prices × <c>PriceMultiplier</c>. Zero when the model has no price.</summary>
    public decimal CostOf(string modelId, int promptTokens, int completionTokens)
    {
        if (!_gateway.Models.TryGetValue(modelId, out var price)) return 0m;
        return ((promptTokens / TokensPerMillion) * price.InputPricePerMillion +
                (completionTokens / TokensPerMillion) * price.OutputPricePerMillion) * _options.PriceMultiplier;
    }
}
