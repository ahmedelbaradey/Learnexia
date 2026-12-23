namespace Learnexia.Modules.Ai.Domain.Entities;

/// <summary>What a batch job produces. Persisted as smallint.</summary>
public enum AiBatchJobKind : short
{
    CachePreWarm = 1,
    QuestionGeneration = 2
}

/// <summary>Lifecycle of an <see cref="AiBatchJob"/>. Persisted as smallint.</summary>
public enum AiBatchJobStatus : short
{
    /// <summary>Row written before the provider call (orphan-sweep target).</summary>
    Pending = 0,
    Submitted = 1,
    Ended = 2,
    Processing = 3,
    Completed = 4,
    Failed = 5,
    Expired = 6,
    Canceled = 7
}

/// <summary>Kind of item inside a batch. Explain/Practice mirror <c>AiCacheEntryType</c>.</summary>
public enum AiBatchItemKind : short
{
    Explain = 1,
    WhyWrong = 3,
    Practice = 4,
    Question = 10
}

/// <summary>Per-item outcome. <see cref="Submitted"/> is the only in-flight state. Persisted as smallint.</summary>
public enum AiBatchItemStatus : short
{
    Submitted = 0,
    Persisted = 1,
    SkippedDuplicate = 2,
    RejectedSafety = 3,
    RejectedInvalid = 4,
    ProviderErrored = 5,
    Expired = 6,
    Canceled = 7,
    PersistFailed = 8
}
