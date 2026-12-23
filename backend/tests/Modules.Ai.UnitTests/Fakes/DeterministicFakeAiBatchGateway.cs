using Learnexia.Modules.Ai.Application.Abstractions;
using Learnexia.Shared.Contracts.Ai;

namespace Modules.Ai.UnitTests.Fakes;

/// <summary>
/// TEST-ONLY deterministic <see cref="IAiBatchGateway"/> (P3-15). Never registered in production DI.
/// Mirrors <c>Ai.EvalTests/Fakes/DeterministicFakeAiGateway</c>. The Learnexia.IntegrationTests project
/// link-compiles this file so both suites share one fake.
///
/// Scriptable: N polls report InProgress before Ended; per-custom_id canned content or error; results are
/// returned in reverse (shuffled) order so callers must match by <c>CustomId</c>, never by position.
/// </summary>
public sealed class DeterministicFakeAiBatchGateway : IAiBatchGateway
{
    private readonly object _gate = new();
    private readonly Dictionary<string, AiBatchItemResult> _scripted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _batches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _pollCounts = new(StringComparer.Ordinal);
    private int _nextId;

    /// <summary>Number of polls that return InProgress before the batch ends. Default 0.</summary>
    public int PollsBeforeEnded { get; set; }

    /// <summary>When set, SubmitBatchAsync fails with this error.</summary>
    public AiError? SubmitError { get; set; }

    /// <summary>When set, PollBatchAsync fails with this error.</summary>
    public AiError? PollError { get; set; }

    /// <summary>Content used for any custom_id without an explicit script.</summary>
    public string DefaultContent { get; set; } = "fake-content";

    public int SubmitCallCount { get; private set; }
    public int PollCallCount { get; private set; }
    public List<IReadOnlyList<AiBatchRequestItem>> SubmittedBatches { get; } = new();

    public void ScriptContent(string customId, string content) =>
        _scripted[customId] = new AiBatchItemResult(customId, AiBatchItemOutcome.Succeeded, content, FakeUsage(), null);

    public void ScriptError(string customId, AiBatchItemOutcome outcome = AiBatchItemOutcome.Errored) =>
        _scripted[customId] = new AiBatchItemResult(customId, outcome, null, null,
            new AiError(AiErrorKind.Unavailable, "fake scripted error"));

    public Task<AiBatchSubmission> SubmitBatchAsync(IReadOnlyList<AiBatchRequestItem> items, CancellationToken ct = default)
    {
        lock (_gate)
        {
            SubmitCallCount++;
            SubmittedBatches.Add(items);
            if (SubmitError is not null)
                return Task.FromResult(AiBatchSubmission.Fail(SubmitError));

            var id = $"msgbatch_fake{++_nextId}";
            _batches[id] = items.Select(i => i.CustomId).ToList();
            _pollCounts[id] = 0;
            return Task.FromResult(AiBatchSubmission.Ok(id));
        }
    }

    public Task<AiBatchPollResult> PollBatchAsync(string providerBatchId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            PollCallCount++;
            if (PollError is not null)
                return Task.FromResult(AiBatchPollResult.Fail(PollError));
            if (!_batches.TryGetValue(providerBatchId, out var ids))
                return Task.FromResult(new AiBatchPollResult { Successed = true, Status = AiBatchStatus.NotFound });

            if (_pollCounts[providerBatchId]++ < PollsBeforeEnded)
                return Task.FromResult(new AiBatchPollResult { Successed = true, Status = AiBatchStatus.InProgress });

            var results = ids
                .Select(id => _scripted.TryGetValue(id, out var r)
                    ? r
                    : new AiBatchItemResult(id, AiBatchItemOutcome.Succeeded, DefaultContent, FakeUsage(), null))
                .Reverse()
                .ToList();

            return Task.FromResult(new AiBatchPollResult
            {
                Successed      = true,
                Status         = AiBatchStatus.Ended,
                SucceededCount = results.Count(r => r.Outcome == AiBatchItemOutcome.Succeeded),
                ErroredCount   = results.Count(r => r.Outcome == AiBatchItemOutcome.Errored),
                ExpiredCount   = results.Count(r => r.Outcome == AiBatchItemOutcome.Expired),
                CanceledCount  = results.Count(r => r.Outcome == AiBatchItemOutcome.Canceled),
                Items          = results,
            });
        }
    }

    private static AiUsage FakeUsage() =>
        new() { Provider = "Fake", ModelId = "fake-batch", PromptTokens = 10, CompletionTokens = 20 };
}
