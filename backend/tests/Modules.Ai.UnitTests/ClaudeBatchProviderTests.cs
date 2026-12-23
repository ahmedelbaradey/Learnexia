using System.Net;
using System.Text;
using System.Text.Json;
using Learnexia.Modules.Ai.Application.Abstractions;
using FluentAssertions;
using Learnexia.Modules.Ai.Application.Services;
using Learnexia.Modules.Ai.Infrastructure.Providers;
using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Kernel.Abstractions;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Modules.Ai.UnitTests;

/// <summary>P3-15 BE-2: ClaudeBatchProvider request/response mapping against a stubbed HttpMessageHandler.</summary>
public sealed class ClaudeBatchProviderTests
{
    private const string ApiKey = "sk-test-secret-key";
    private static readonly Uri BaseUri = new("https://api.anthropic.com/");

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public List<(HttpMethod Method, Uri Uri, string? Key, string Body)> Calls { get; } = new();

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            request.Headers.TryGetValues("x-api-key", out var keys);
            Calls.Add((request.Method, request.RequestUri!, keys?.FirstOrDefault(), body));
            return _respond(request);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static ClaudeBatchProvider Create(StubHandler handler, string? apiKey = ApiKey, Mock<ILoggerManager>? logger = null)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("claude"))
            .Returns(() => new HttpClient(handler, disposeHandler: false) { BaseAddress = BaseUri });

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Ai:Providers:Claude:ApiKey"] = apiKey })
            .Build();

        var router = new Mock<IAiModelRouter>();
        router.Setup(r => r.Route(It.IsAny<AiTaskKind>(), It.IsAny<AiModelTier?>()))
            .Returns(new RouteResult("Claude", "claude-sonnet-4-6"));

        return new ClaudeBatchProvider(factory.Object, config, router.Object, (logger ?? new Mock<ILoggerManager>()).Object);
    }

    private static AiBatchRequestItem Item(string id, string prompt = "secret prompt text") =>
        new(id, new AiRequest
        {
            Prompt = prompt,
            Task = AiTaskKind.Explain,
            CacheableSystemPrompt = "system text",
            MaxTokens = 321,
        });

    // ── Submit ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Submit_BuildsBatchBody_WithCustomIdModelCacheControl_AndPerCallKey()
    {
        var handler = new StubHandler(_ => Json("""{"id":"msgbatch_abc123","processing_status":"in_progress"}"""));
        var sut = Create(handler);

        var result = await sut.SubmitBatchAsync(new[] { Item("id-1"), Item("id-2") });

        result.Successed.Should().BeTrue();
        result.ProviderBatchId.Should().Be("msgbatch_abc123");

        var call = handler.Calls.Single();
        call.Method.Should().Be(HttpMethod.Post);
        call.Uri.AbsolutePath.Should().Be("/v1/messages/batches");
        call.Key.Should().Be(ApiKey);

        using var doc = JsonDocument.Parse(call.Body);
        var reqs = doc.RootElement.GetProperty("requests");
        reqs.GetArrayLength().Should().Be(2);
        var first = reqs[0];
        first.GetProperty("custom_id").GetString().Should().Be("id-1");
        var p = first.GetProperty("params");
        p.GetProperty("model").GetString().Should().Be("claude-sonnet-4-6");
        p.GetProperty("max_tokens").GetInt32().Should().Be(321);
        p.GetProperty("system")[0].GetProperty("cache_control").GetProperty("type").GetString().Should().Be("ephemeral");
        p.GetProperty("messages")[0].GetProperty("content").GetString().Should().Be("secret prompt text");
    }

    [Theory]
    [InlineData(401, AiErrorKind.BadRequest)]
    [InlineData(429, AiErrorKind.RateLimited)]
    [InlineData(500, AiErrorKind.Unavailable)]
    [InlineData(503, AiErrorKind.Unavailable)]
    public async Task Submit_MapsHttpErrorsToTypedErrors_WithoutThrowing(int status, AiErrorKind expected)
    {
        var sut = Create(new StubHandler(_ => Json("{\"error\":\"provider body\"}", (HttpStatusCode)status)));

        var result = await sut.SubmitBatchAsync(new[] { Item("a") });

        result.Successed.Should().BeFalse();
        result.Error!.Kind.Should().Be(expected);
        result.Error.SafeMessage.Should().NotContain("provider body");
    }

    [Fact]
    public async Task Submit_NoApiKey_FailsWithoutHttpCall()
    {
        var handler = new StubHandler(_ => Json("{}"));
        var sut = Create(handler, apiKey: "");

        var result = await sut.SubmitBatchAsync(new[] { Item("a") });

        result.Successed.Should().BeFalse();
        result.Error!.Kind.Should().Be(AiErrorKind.Unavailable);
        handler.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("bad/slash")]
    [InlineData("")]
    public async Task Submit_InvalidCustomId_Rejected(string customId)
    {
        var handler = new StubHandler(_ => Json("{}"));
        var result = await Create(handler).SubmitBatchAsync(new[] { Item(customId) });

        result.Successed.Should().BeFalse();
        handler.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Submit_ResponseWithMaliciousBatchId_Rejected()
    {
        var sut = Create(new StubHandler(_ => Json("""{"id":"../../evil"}""")));
        var result = await sut.SubmitBatchAsync(new[] { Item("a") });
        result.Successed.Should().BeFalse();
    }

    [Fact]
    public async Task Submit_NeverLogsKeyOrPromptContent()
    {
        var logger = new Mock<ILoggerManager>();
        var logged = new List<string>();
        logger.Setup(l => l.LogWarn(It.IsAny<string>())).Callback<string>(logged.Add);
        logger.Setup(l => l.LogInfo(It.IsAny<string>())).Callback<string>(logged.Add);
        var sut = Create(new StubHandler(_ => Json("{}", HttpStatusCode.TooManyRequests)), logger: logger);

        await sut.SubmitBatchAsync(new[] { Item("a") });

        logged.Should().NotBeEmpty();
        logged.Should().OnlyContain(m => !m.Contains(ApiKey) && !m.Contains("secret prompt text"));
    }

    // ── Poll ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Poll_InProgress_ReturnsCountsWithoutFetchingResults()
    {
        var handler = new StubHandler(_ => Json(
            """{"id":"msgbatch_x","processing_status":"in_progress","request_counts":{"succeeded":2,"errored":1,"expired":0,"canceled":0}}"""));

        var result = await Create(handler).PollBatchAsync("msgbatch_x");

        result.Successed.Should().BeTrue();
        result.Status.Should().Be(AiBatchStatus.InProgress);
        result.SucceededCount.Should().Be(2);
        result.ErroredCount.Should().Be(1);
        handler.Calls.Should().ContainSingle();
    }

    [Fact]
    public async Task Poll_Ended_ParsesJsonlResults_MatchedByCustomId()
    {
        const string results =
            """
            {"custom_id":"b","result":{"type":"errored","error":{"type":"x"}}}
            {"custom_id":"a","result":{"type":"succeeded","message":{"model":"claude-sonnet-4-6","content":[{"type":"text","text":"hello"}],"usage":{"input_tokens":11,"output_tokens":22,"cache_read_input_tokens":5}}}}
            {"custom_id":"c","result":{"type":"expired"}}
            {"custom_id":"d","result":{"type":"canceled"}}
            """;
        var handler = new StubHandler(req => req.RequestUri!.AbsolutePath.EndsWith("/results")
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(results) }
            : Json("""{"id":"msgbatch_x","processing_status":"ended","request_counts":{"succeeded":1,"errored":1,"expired":1,"canceled":1}}"""));

        var result = await Create(handler).PollBatchAsync("msgbatch_x");

        result.Status.Should().Be(AiBatchStatus.Ended);
        result.Items.Should().HaveCount(4);
        var a = result.Items.Single(i => i.CustomId == "a");
        a.Outcome.Should().Be(AiBatchItemOutcome.Succeeded);
        a.Content.Should().Be("hello");
        a.Usage!.PromptTokens.Should().Be(11);
        a.Usage.CompletionTokens.Should().Be(22);
        a.Usage.WasCacheHit.Should().BeTrue();
        result.Items.Single(i => i.CustomId == "b").Outcome.Should().Be(AiBatchItemOutcome.Errored);
        result.Items.Single(i => i.CustomId == "c").Outcome.Should().Be(AiBatchItemOutcome.Expired);
        result.Items.Single(i => i.CustomId == "d").Outcome.Should().Be(AiBatchItemOutcome.Canceled);
    }

    [Fact]
    public async Task Poll_NeverFollowsResultsUrl_BuildsFixedResultsPathOnConfiguredHost()
    {
        var handler = new StubHandler(req => req.RequestUri!.AbsolutePath.EndsWith("/results")
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") }
            : Json("""{"id":"msgbatch_x","processing_status":"ended","results_url":"https://evil.example.com/steal?x=1","request_counts":{"succeeded":0,"errored":0,"expired":0,"canceled":0}}"""));

        var result = await Create(handler).PollBatchAsync("msgbatch_x");

        result.Status.Should().Be(AiBatchStatus.Ended);
        handler.Calls.Should().HaveCount(2);
        handler.Calls.Should().OnlyContain(c => c.Uri.Host == BaseUri.Host);
        handler.Calls.Should().NotContain(c => c.Uri.ToString().Contains("evil"));
        handler.Calls[1].Uri.AbsolutePath.Should().Be("/v1/messages/batches/msgbatch_x/results");
        handler.Calls.Should().OnlyContain(c => c.Key == ApiKey);
    }

    [Theory]
    [InlineData("../secrets")]
    [InlineData("a/b")]
    [InlineData("x?y=1")]
    [InlineData("")]
    public async Task Poll_InvalidBatchId_RejectedBeforeAnyHttpCall(string batchId)
    {
        var handler = new StubHandler(_ => Json("{}"));
        var result = await Create(handler).PollBatchAsync(batchId);

        result.Successed.Should().BeFalse();
        handler.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Poll_NotFound_ReportedAsStatusNotError()
    {
        var result = await Create(new StubHandler(_ => Json("{}", HttpStatusCode.NotFound))).PollBatchAsync("msgbatch_gone");

        result.Successed.Should().BeTrue();
        result.Status.Should().Be(AiBatchStatus.NotFound);
    }

    [Theory]
    [InlineData(401, AiErrorKind.BadRequest)]
    [InlineData(429, AiErrorKind.RateLimited)]
    [InlineData(502, AiErrorKind.Unavailable)]
    public async Task Poll_MapsHttpErrors(int status, AiErrorKind expected)
    {
        var result = await Create(new StubHandler(_ => Json("{}", (HttpStatusCode)status))).PollBatchAsync("msgbatch_x");

        result.Successed.Should().BeFalse();
        result.Error!.Kind.Should().Be(expected);
    }

    [Fact]
    public async Task Poll_OversizedLine_IsSkipped_OthersStillParsed()
    {
        var huge = new string('x', 300 * 1024);
        var results =
            "{\"custom_id\":\"big\",\"result\":{\"type\":\"succeeded\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"" + huge + "\"}]}}}\n" +
            "{\"custom_id\":\"ok\",\"result\":{\"type\":\"succeeded\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"fine\"}]}}}\n";
        var handler = new StubHandler(req => req.RequestUri!.AbsolutePath.EndsWith("/results")
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(results) }
            : Json("""{"id":"msgbatch_x","processing_status":"ended","request_counts":{"succeeded":40}}"""));   // cap derives from the request count (L5)

        var result = await Create(handler).PollBatchAsync("msgbatch_x");

        result.Items.Should().ContainSingle(i => i.CustomId == "ok");
        result.Items.Should().NotContain(i => i.CustomId == "big");
    }
}
