using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Learnexia.Modules.Ai.Application.Abstractions;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Application.Options;
using Learnexia.Modules.Ai.Application.Services;
using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Kernel.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Learnexia.Modules.Ai.Infrastructure.Providers;

/// <summary>
/// Anthropic Message Batches adapter implementing <see cref="IAiBatchGateway"/> (P3-15).
/// Reuses the named "claude" <c>HttpClient</c> (fixed BaseAddress) with raw HTTP, like <see cref="ClaudeProvider"/>.
///
/// <para>Security rules:</para>
/// <list type="bullet">
///   <item>The <c>results_url</c> returned by the API is NEVER followed. The results URL is built here from the
///     client's configured base address and the validated batch id, so the API key can only reach that host.</item>
///   <item>The batch id is validated against a strict pattern before it is placed in a path.</item>
///   <item>The API key is attached per request, never logged, never placed in errors. Prompt content is never logged.</item>
///   <item>Results are streamed with per-line and total byte caps; oversized lines are skipped.</item>
/// </list>
/// Failures are returned as a typed <see cref="AiError"/> rather than thrown; the one exception is caller
/// cancellation, which is rethrown as <see cref="OperationCanceledException"/> by design. Output is UNSCREENED; callers must use
/// <c>ISafetyLayer.ScreenAsync</c> before persisting.
/// </summary>
public sealed class ClaudeBatchProvider : IAiBatchGateway
{
    private const string ApiKeyHeader      = "x-api-key";
    private const string BatchesEndpoint   = "v1/messages/batches";
    private const int    DefaultMaxTokens  = 1024;
    private const int    MaxLineChars      = 256 * 1024;        // per JSONL line
    private const long   MaxTotalCharsCeiling = 16L * 1024 * 1024;   // absolute ceiling for the whole results stream (L5)
    private const long   MinTotalChars        = 64L * 1024;
    private const int    CharsPerTokenHeadroom = 8;                  // generous chars-per-output-token (Arabic/JSON overhead)
    private const int    PerResultOverheadChars = 4096;


    private static readonly Regex CustomIdPattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex BatchIdPattern  = new("^[A-Za-z0-9_-]{1,128}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private const string ProviderName = "Claude";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration     _configuration;
    private readonly IAiModelRouter     _router;
    private readonly ILoggerManager     _logger;
    private readonly AiBatchOptions     _batchOptions;

    public ClaudeBatchProvider(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        IAiModelRouter router,
        ILoggerManager logger,
        IOptions<AiBatchOptions>? batchOptions = null)
    {
        _batchOptions      = batchOptions?.Value ?? new AiBatchOptions();
        _httpClientFactory = httpClientFactory;
        _configuration     = configuration;
        _router            = router;
        _logger            = logger;
    }

    // ── Submit ────────────────────────────────────────────────────────────────

    public async Task<AiBatchSubmission> SubmitBatchAsync(IReadOnlyList<AiBatchRequestItem> items, CancellationToken ct = default)
    {
        try
        {
            if (items is null || items.Count == 0)
                return AiBatchSubmission.Fail(new AiError(AiErrorKind.BadRequest, "Batch has no requests"));

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var requests = new List<object>(items.Count);
            foreach (var item in items)
            {
                if (item.CustomId is null || !CustomIdPattern.IsMatch(item.CustomId) || !seen.Add(item.CustomId))
                    return AiBatchSubmission.Fail(new AiError(AiErrorKind.BadRequest, "Batch request id is invalid"));

                var route = _router.Route(item.Request.Task, item.Request.TierHint);
                if (!string.Equals(route.ProviderName, ProviderName, StringComparison.OrdinalIgnoreCase))
                    return AiBatchSubmission.Fail(new AiError(AiErrorKind.BadRequest, "Batch requires the Claude provider"));

                requests.Add(new Dictionary<string, object>
                {
                    ["custom_id"] = item.CustomId,
                    ["params"]    = BuildParams(item.Request, route.ModelId),
                });
            }

            var (client, key) = CreateClient();
            if (client is null || key is null)
                return AiBatchSubmission.Fail(new AiError(AiErrorKind.Unavailable, "AI provider is not configured"));

            using var msg = new HttpRequestMessage(HttpMethod.Post, BatchesEndpoint)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new Dictionary<string, object> { ["requests"] = requests }),
                    Encoding.UTF8, "application/json"),
            };
            msg.Headers.TryAddWithoutValidation(ApiKeyHeader, key);

            using var response = await client.SendAsync(msg, ct);
            if (!response.IsSuccessStatusCode)
                return AiBatchSubmission.Fail(MapHttpError(response.StatusCode));

            var json = await response.Content.ReadAsStringAsync(ct);
            var parsed = JsonSerializer.Deserialize<BatchEnvelope>(json, JsonOpts);
            if (parsed?.Id is null || !BatchIdPattern.IsMatch(parsed.Id))
                return AiBatchSubmission.Fail(new AiError(AiErrorKind.InternalError, "AI batch response could not be parsed"));

            return AiBatchSubmission.Ok(parsed.Id);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return AiBatchSubmission.Fail(MapException(ex));
        }
    }

    // ── Poll ──────────────────────────────────────────────────────────────────

    public async Task<AiBatchPollResult> PollBatchAsync(string providerBatchId, CancellationToken ct = default)
    {
        try
        {
            if (providerBatchId is null || !BatchIdPattern.IsMatch(providerBatchId))
                return AiBatchPollResult.Fail(new AiError(AiErrorKind.BadRequest, "Batch id is invalid"));

            var (client, key) = CreateClient();
            if (client is null || key is null)
                return AiBatchPollResult.Fail(new AiError(AiErrorKind.Unavailable, "AI provider is not configured"));

            // Fixed relative paths resolved against the configured BaseAddress; the API-returned results_url is ignored.
            var statusPath  = $"{BatchesEndpoint}/{providerBatchId}";
            var resultsPath = $"{statusPath}/results";

            using var statusReq = new HttpRequestMessage(HttpMethod.Get, statusPath);
            statusReq.Headers.TryAddWithoutValidation(ApiKeyHeader, key);
            using var statusResp = await client.SendAsync(statusReq, ct);

            if (statusResp.StatusCode == HttpStatusCode.NotFound)
                return new AiBatchPollResult { Successed = true, Status = AiBatchStatus.NotFound };
            if (!statusResp.IsSuccessStatusCode)
                return AiBatchPollResult.Fail(MapHttpError(statusResp.StatusCode));

            var json = await statusResp.Content.ReadAsStringAsync(ct);
            var env = JsonSerializer.Deserialize<BatchEnvelope>(json, JsonOpts);
            if (env is null)
                return AiBatchPollResult.Fail(new AiError(AiErrorKind.InternalError, "AI batch response could not be parsed"));

            var counts = env.RequestCounts;
            var baseResult = new AiBatchPollResult
            {
                Successed      = true,
                SucceededCount = counts?.Succeeded ?? 0,
                ErroredCount   = counts?.Errored ?? 0,
                ExpiredCount   = counts?.Expired ?? 0,
                CanceledCount  = counts?.Canceled ?? 0,
            };

            if (!string.Equals(env.ProcessingStatus, "ended", StringComparison.OrdinalIgnoreCase))
                return baseResult with { Status = AiBatchStatus.InProgress };

            using var resReq = new HttpRequestMessage(HttpMethod.Get, resultsPath);
            resReq.Headers.TryAddWithoutValidation(ApiKeyHeader, key);
            using var resResp = await client.SendAsync(resReq, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resResp.IsSuccessStatusCode)
                return AiBatchPollResult.Fail(MapHttpError(resResp.StatusCode));

            await using var stream = await resResp.Content.ReadAsStreamAsync(ct);
            // L5: size cap derived from what we asked for (requests × max tokens, with headroom), under a hard ceiling.
            var requestTotal = (counts?.Succeeded ?? 0) + (counts?.Errored ?? 0) + (counts?.Expired ?? 0)
                             + (counts?.Canceled ?? 0) + (counts?.Processing ?? 0);
            var items = await ReadResultsAsync(stream, ComputeResultsCap(requestTotal), ct);
            if (items is null)
                return AiBatchPollResult.Fail(new AiError(AiErrorKind.InternalError, AiBatchErrorCodes.ResultsTooLarge));

            return baseResult with { Status = AiBatchStatus.Ended, Items = items };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return AiBatchPollResult.Fail(MapException(ex));
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>Cap = requests × (MaxTokensPerRequest × 8 + 4 KB), clamped to [64 KB, 16 M chars].</summary>
    private long ComputeResultsCap(int requestCount)
    {
        var maxTokens = Math.Max(1, _batchOptions.MaxTokensPerRequest);   // bound AiBatchOptions, clamped (same as the guard)
        var cap = (long)Math.Max(1, requestCount) * ((long)maxTokens * CharsPerTokenHeadroom + PerResultOverheadChars);
        return Math.Clamp(cap, MinTotalChars, MaxTotalCharsCeiling);
    }

    private (HttpClient? Client, string? Key) CreateClient()
    {
        var key = _configuration["Ai:Providers:Claude:ApiKey"];
        if (string.IsNullOrWhiteSpace(key)) return (null, null);

        var client = _httpClientFactory.CreateClient(ClaudeProvider.HttpClientName);
        if (client.BaseAddress is null) return (null, null);
        return (client, key);
    }

    private static Dictionary<string, object> BuildParams(AiRequest request, string modelId)
    {
        var messages = new List<object>();
        if (request.History is { Count: > 0 })
        {
            foreach (var m in request.History)
                messages.Add(new { role = m.Role == AiMessageRole.Assistant ? "assistant" : "user", content = m.Content });
        }
        messages.Add(new { role = "user", content = request.Prompt });

        var p = new Dictionary<string, object>
        {
            ["model"]      = modelId,
            ["max_tokens"] = request.MaxTokens ?? DefaultMaxTokens,
            ["messages"]   = messages,
        };

        if (!string.IsNullOrWhiteSpace(request.CacheableSystemPrompt))
        {
            p["system"] = new[]
            {
                new { type = "text", text = request.CacheableSystemPrompt, cache_control = new { type = "ephemeral" } },
            };
        }
        return p;
    }

    /// <summary>Streams the JSONL results with caps. Returns null when the total cap is exceeded.</summary>
    private async Task<List<AiBatchItemResult>?> ReadResultsAsync(Stream stream, long maxTotalChars, CancellationToken ct)
    {
        var results = new List<AiBatchItemResult>();
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 16 * 1024);
        var buffer = new char[8 * 1024];
        var line = new StringBuilder();
        var skipping = false;
        long total = 0;
        int read;

        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            total += read;
            if (total > maxTotalChars)
            {
                _logger.LogWarn("ClaudeBatchProvider: results stream exceeded total cap; aborting.");
                return null;
            }

            for (var i = 0; i < read; i++)
            {
                var c = buffer[i];
                if (c == '\n')
                {
                    if (!skipping) AddLine(line.ToString(), results);
                    line.Clear();
                    skipping = false;
                }
                else if (!skipping)
                {
                    line.Append(c);
                    if (line.Length > MaxLineChars)
                    {
                        _logger.LogWarn("ClaudeBatchProvider: skipping oversized result line.");
                        line.Clear();
                        skipping = true;
                    }
                }
            }
        }

        if (!skipping && line.Length > 0) AddLine(line.ToString(), results);
        return results;
    }

    private void AddLine(string raw, List<AiBatchItemResult> results)
    {
        var text = raw.Trim();
        if (text.Length == 0) return;

        try
        {
            var row = JsonSerializer.Deserialize<ResultLine>(text, JsonOpts);
            if (row?.CustomId is null || row.Result?.Type is null) return;

            switch (row.Result.Type)
            {
                case "succeeded":
                {
                    var msg = row.Result.Message;
                    var content = msg?.Content?.FirstOrDefault(b => b.Type == "text")?.Text;
                    if (string.IsNullOrEmpty(content))
                    {
                        results.Add(new AiBatchItemResult(row.CustomId, AiBatchItemOutcome.Errored, null, null,
                            new AiError(AiErrorKind.InternalError, "AI provider returned empty content")));
                        return;
                    }
                    var usage = new AiUsage
                    {
                        Provider         = ProviderName,
                        ModelId          = msg?.Model ?? string.Empty,
                        PromptTokens     = msg?.Usage?.InputTokens ?? 0,
                        CompletionTokens = msg?.Usage?.OutputTokens ?? 0,
                        EstimatedCostUsd = 0m,
                        WasCacheHit      = (msg?.Usage?.CacheReadInputTokens ?? 0) > 0,
                    };
                    results.Add(new AiBatchItemResult(row.CustomId, AiBatchItemOutcome.Succeeded, content, usage, null));
                    break;
                }
                case "errored":
                    results.Add(new AiBatchItemResult(row.CustomId, AiBatchItemOutcome.Errored, null, null,
                        new AiError(AiErrorKind.Unavailable, "AI batch request failed")));
                    break;
                case "expired":
                    results.Add(new AiBatchItemResult(row.CustomId, AiBatchItemOutcome.Expired, null, null,
                        new AiError(AiErrorKind.Timeout, "AI batch request expired")));
                    break;
                case "canceled":
                    results.Add(new AiBatchItemResult(row.CustomId, AiBatchItemOutcome.Canceled, null, null,
                        new AiError(AiErrorKind.Unavailable, "AI batch request canceled")));
                    break;
            }
        }
        catch (JsonException)
        {
            _logger.LogWarn("ClaudeBatchProvider: skipping unparsable result line.");
        }
    }

    private AiError MapHttpError(HttpStatusCode status)
    {
        _logger.LogWarn($"ClaudeBatchProvider: HTTP {(int)status}");
        return (int)status switch
        {
            429      => new AiError(AiErrorKind.RateLimited, "AI service rate-limited; retry later"),
            >= 500   => new AiError(AiErrorKind.Unavailable, "AI service temporarily unavailable"),
            401 or 403 => new AiError(AiErrorKind.BadRequest, "AI request authentication failed"),
            _        => new AiError(AiErrorKind.BadRequest, "AI request was rejected"),
        };
    }

    private AiError MapException(Exception ex)
    {
        _logger.LogWarn($"ClaudeBatchProvider: {ex.GetType().Name}");
        return ex switch
        {
            TaskCanceledException => new AiError(AiErrorKind.Timeout, "AI service timed out"),
            HttpRequestException  => new AiError(AiErrorKind.Unavailable, "AI service temporarily unavailable"),
            JsonException         => new AiError(AiErrorKind.InternalError, "AI batch response could not be parsed"),
            _                     => new AiError(AiErrorKind.InternalError, "AI batch call failed"),
        };
    }

    // ── Wire shapes ───────────────────────────────────────────────────────────

    private sealed class BatchEnvelope
    {
        [JsonPropertyName("id")] public string? Id { get; init; }
        [JsonPropertyName("processing_status")] public string? ProcessingStatus { get; init; }
        [JsonPropertyName("request_counts")] public Counts? RequestCounts { get; init; }
        // results_url is deliberately NOT mapped: it is never read or followed.
    }

    private sealed class Counts
    {
        [JsonPropertyName("succeeded")] public int Succeeded { get; init; }
        [JsonPropertyName("errored")] public int Errored { get; init; }
        [JsonPropertyName("expired")] public int Expired { get; init; }
        [JsonPropertyName("canceled")] public int Canceled { get; init; }
        [JsonPropertyName("processing")] public int Processing { get; init; }
    }

    private sealed class ResultLine
    {
        [JsonPropertyName("custom_id")] public string? CustomId { get; init; }
        [JsonPropertyName("result")] public ResultBody? Result { get; init; }
    }

    private sealed class ResultBody
    {
        [JsonPropertyName("type")] public string? Type { get; init; }
        [JsonPropertyName("message")] public MessageBody? Message { get; init; }
    }

    private sealed class MessageBody
    {
        [JsonPropertyName("model")] public string? Model { get; init; }
        [JsonPropertyName("content")] public ContentBlock[]? Content { get; init; }
        [JsonPropertyName("usage")] public UsageBody? Usage { get; init; }
    }

    private sealed class ContentBlock
    {
        [JsonPropertyName("type")] public string? Type { get; init; }
        [JsonPropertyName("text")] public string? Text { get; init; }
    }

    private sealed class UsageBody
    {
        [JsonPropertyName("input_tokens")] public int InputTokens { get; init; }
        [JsonPropertyName("output_tokens")] public int OutputTokens { get; init; }
        [JsonPropertyName("cache_read_input_tokens")] public int CacheReadInputTokens { get; init; }
    }
}
