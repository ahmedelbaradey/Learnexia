namespace Learnexia.Modules.Ai.Application.Options;

/// <summary>
/// P3-15 offline batch pre-generation options. Bound from <c>Ai:Batch</c>.
/// Everything is OFF by default: with <see cref="Enabled"/> = false no job is scheduled and no
/// provider call is ever made. Empty cron = that job is not scheduled.
/// </summary>
public sealed class AiBatchOptions
{
    public const string SectionName = "Ai:Batch";

    /// <summary>Master switch. Default false (dormant).</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>Cron for the batch poller. Default every 5 minutes (only scheduled when Enabled).</summary>
    public string PollCron { get; set; } = "*/5 * * * *";

    /// <summary>Cron for the cache pre-warm job. Empty = not scheduled.</summary>
    public string PreWarmCron { get; set; } = string.Empty;

    /// <summary>Cron for the question-generation job. Empty = not scheduled.</summary>
    public string QuestionGenCron { get; set; } = string.Empty;

    /// <summary>Maximum requests in a single provider batch.</summary>
    public int MaxRequestsPerBatch { get; set; } = 500;

    /// <summary>Maximum batches submitted by one run.</summary>
    public int MaxBatchesPerRun { get; set; } = 1;

    /// <summary>Maximum batches in flight (Submitted/Processing) at once across runs.</summary>
    public int MaxInFlightBatches { get; set; } = 2;

    /// <summary>Hard ceiling for <c>max_tokens</c> per request.</summary>
    public int MaxTokensPerRequest { get; set; } = 1024;

    /// <summary>Worst-case estimated cost ceiling (USD) per run; the run aborts when exceeded.</summary>
    public decimal MaxEstimatedCostUsdPerRun { get; set; } = 5m;

    /// <summary>Cumulative worst-case cost ceiling (USD) over any rolling 24 hours, across all runs (M3). Default 10.</summary>
    public decimal MaxEstimatedCostUsdPerDay { get; set; } = 10m;

    /// <summary>A key whose items ended rejected/failed at least this many times inside <see cref="KeyBackoffWindowDays"/> is skipped (M3). Default 2.</summary>
    public int KeyBackoffMaxFailures { get; set; } = 2;

    /// <summary>Look-back window (days) for the per-key back-off. Default 7.</summary>
    public int KeyBackoffWindowDays { get; set; } = 7;

    /// <summary>Multiplier applied to list prices (the batch discount). Default 0.5.</summary>
    public decimal PriceMultiplier { get; set; } = 0.5m;

    /// <summary>Days after submission after which an unfinished batch is marked Failed (provider keeps results ~29 days).</summary>
    public int ResultRetentionDays { get; set; } = 28;

    /// <summary>Question drafts requested per skill per run.</summary>
    public int QuestionsPerSkill { get; set; } = 5;

    /// <summary>Model used when <see cref="AllowedModels"/> is empty (config supplied nothing).</summary>
    public const string DefaultAllowedModel = "claude-sonnet-4-6";

    /// <summary>
    /// Model ids permitted for batch runs. Starts EMPTY on purpose: .NET configuration binding appends to a
    /// non-empty list, so a non-empty default could never be narrowed by config (and would duplicate).
    /// Use <see cref="GetAllowedModels"/>, which falls back to <see cref="DefaultAllowedModel"/> when empty.
    /// </summary>
    public List<string> AllowedModels { get; set; } = new();

    /// <summary>The effective allow-list: the configured models, or Sonnet only when none are configured.</summary>
    public IReadOnlyList<string> GetAllowedModels() =>
        AllowedModels.Count > 0 ? AllowedModels : new[] { DefaultAllowedModel };
}
