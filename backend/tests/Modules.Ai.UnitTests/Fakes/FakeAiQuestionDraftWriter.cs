using Learnexia.Shared.Contracts.Learning;

namespace Modules.Ai.UnitTests.Fakes;

/// <summary>
/// TEST-ONLY fake of <see cref="IAiQuestionDraftWriter"/> (P3-15). The production writer lands in Batch 6; this lets the
/// Ai-side question job be exercised without Learning. Mimics the contract: idempotent on GenerationKey, never throws.
/// </summary>
public sealed class FakeAiQuestionDraftWriter : IAiQuestionDraftWriter
{
    private readonly Dictionary<string, int> _byKey = new(StringComparer.Ordinal);
    private int _nextId = 100;

    public List<AiQuestionDraftDto> Created { get; } = new();

    /// <summary>When set, every create returns this outcome (QuestionId null) instead of storing.</summary>
    public AiQuestionDraftOutcome? ForcedOutcome { get; set; }

    public void SeedExisting(string generationKey) => _byKey[generationKey] = _nextId++;

    public Task<AiQuestionDraftResult> CreateDraftAsync(AiQuestionDraftDto draft, CancellationToken ct = default)
    {
        if (ForcedOutcome is { } forced)
            return Task.FromResult(new AiQuestionDraftResult(forced, null));

        if (_byKey.TryGetValue(draft.GenerationKey, out var existing))
            return Task.FromResult(new AiQuestionDraftResult(AiQuestionDraftOutcome.Duplicate, existing));

        var id = _nextId++;
        _byKey[draft.GenerationKey] = id;
        Created.Add(draft);
        return Task.FromResult(new AiQuestionDraftResult(AiQuestionDraftOutcome.Created, id));
    }

    public Task<IReadOnlySet<string>> GetExistingGenerationKeysAsync(IReadOnlyCollection<string> generationKeys, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlySet<string>>(generationKeys.Where(_byKey.ContainsKey).ToHashSet(StringComparer.Ordinal));
}
