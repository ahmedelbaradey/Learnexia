using Learnexia.Modules.Ai.Application.Abstractions;
using FluentAssertions;
using Learnexia.Shared.Contracts.Ai;
using Modules.Ai.UnitTests.Fakes;
using Xunit;

namespace Modules.Ai.UnitTests;

/// <summary>P3-15 BE-3: the test-only fake gateway is scriptable and deterministic.</summary>
public sealed class DeterministicFakeAiBatchGatewayTests
{
    private static AiBatchRequestItem Item(string id) =>
        new(id, new AiRequest { Prompt = "p", Task = AiTaskKind.Explain });

    [Fact]
    public async Task Polls_InProgress_NTimes_ThenEnded_WithShuffledOrderAndScriptedResults()
    {
        var fake = new DeterministicFakeAiBatchGateway { PollsBeforeEnded = 2 };
        fake.ScriptContent("b", "scripted");
        fake.ScriptError("c");

        var sub = await fake.SubmitBatchAsync(new[] { Item("a"), Item("b"), Item("c") });
        sub.Successed.Should().BeTrue();

        (await fake.PollBatchAsync(sub.ProviderBatchId!)).Status.Should().Be(AiBatchStatus.InProgress);
        (await fake.PollBatchAsync(sub.ProviderBatchId!)).Status.Should().Be(AiBatchStatus.InProgress);
        var ended = await fake.PollBatchAsync(sub.ProviderBatchId!);

        ended.Status.Should().Be(AiBatchStatus.Ended);
        ended.Items.Select(i => i.CustomId).Should().Equal("c", "b", "a"); // reversed = not submission order
        ended.Items.Single(i => i.CustomId == "b").Content.Should().Be("scripted");
        ended.Items.Single(i => i.CustomId == "c").Outcome.Should().Be(AiBatchItemOutcome.Errored);
        ended.Items.Single(i => i.CustomId == "a").Content.Should().Be("fake-content");
        ended.SucceededCount.Should().Be(2);
        ended.ErroredCount.Should().Be(1);
    }

    [Fact]
    public async Task SubmitError_And_PollError_AreTypedNotThrown_AndUnknownBatchIsNotFound()
    {
        var fake = new DeterministicFakeAiBatchGateway { SubmitError = new AiError(AiErrorKind.RateLimited, "x") };
        (await fake.SubmitBatchAsync(new[] { Item("a") })).Successed.Should().BeFalse();

        fake.SubmitError = null;
        fake.PollError = new AiError(AiErrorKind.Unavailable, "x");
        var sub = await fake.SubmitBatchAsync(new[] { Item("a") });
        (await fake.PollBatchAsync(sub.ProviderBatchId!)).Successed.Should().BeFalse();

        fake.PollError = null;
        (await fake.PollBatchAsync("msgbatch_unknown")).Status.Should().Be(AiBatchStatus.NotFound);
    }
}
