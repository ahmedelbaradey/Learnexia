namespace Learnexia.Modules.Ai.Application.Batch;

/// <summary>Hard, non-configurable bounds for the offline batch jobs (defence in depth behind <c>Ai:Batch</c> options).</summary>
public static class AiBatchLimits
{
    /// <summary>Upper bound for <c>QuestionsPerSkill</c> from an admin trigger or from config.</summary>
    public const int MaxQuestionsPerSkill = 10;

    /// <summary>Upper bound for the Practice pool size read from settings (bad config must not explode the target list).</summary>
    public const int MaxPracticePoolSize = 20;

    /// <summary>The provider keeps batch results ~29 days; retention is clamped to 1..this.</summary>
    public const int MaxResultRetentionDays = 29;

    /// <summary>Poller fails a job after this many CONSECUTIVE persistent poll errors (auth/bad-request/oversized results).</summary>
    public const int MaxConsecutivePollErrors = 3;

    /// <summary>Per-chunk character cap for grounding chunks carried in an item payload.</summary>
    public const int MaxChunkChars = 1200;

    /// <summary>Maximum grounding chunks carried in an item payload.</summary>
    public const int MaxChunksPerItem = 5;
}
