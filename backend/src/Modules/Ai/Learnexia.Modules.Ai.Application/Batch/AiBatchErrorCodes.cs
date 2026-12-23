using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Shared.Contracts.Ai;

namespace Learnexia.Modules.Ai.Application.Batch;

/// <summary>
/// Stable machine codes persisted in <c>LastErrorCode</c> / item <c>ErrorCode</c> and used by the guardrails.
/// Technical identifiers only — never provider bodies, never user-facing text.
/// </summary>
public static class AiBatchErrorCodes
{
    public const string Disabled            = "BATCH_DISABLED";
    public const string ProviderUnavailable = "PROVIDER_UNAVAILABLE";
    public const string ModelNotAllowed     = "MODEL_NOT_ALLOWED";
    public const string MaxInFlight         = "MAX_IN_FLIGHT";
    public const string CapExceeded         = "CAP_EXCEEDED";
    public const string CostCeiling         = "COST_CEILING";
    public const string DailyCostCeiling    = "DAILY_COST_CEILING";
    public const string InvalidConfig       = "INVALID_CONFIG";
    public const string ResultsTooLarge     = "RESULTS_TOO_LARGE";
    public const string PricingUnknown      = "PRICING_UNKNOWN";
    public const string SubmitFailed        = "SUBMIT_FAILED";
    public const string OrphanSubmit        = "ORPHAN_SUBMIT";
    public const string RetentionExceeded   = "RETENTION_EXCEEDED";
    public const string BatchNotFound       = "BATCH_NOT_FOUND";
    public const string PayloadInvalid      = "PAYLOAD_INVALID";
    public const string ContentInvalid      = "CONTENT_INVALID";
    public const string SafetyRejected      = "SAFETY_REJECTED";
    public const string PersistFailed       = "PERSIST_FAILED";
    public const string TargetNotFound      = "TARGET_NOT_FOUND";
    public const string WriterUnavailable   = "WRITER_UNAVAILABLE";
    public const string PollFailedPersistent = "POLL_FAILED_PERSISTENT";

    /// <summary>Prefix of the in-flight consecutive-poll-error counter kept in <c>LastErrorCode</c> (<c>POLL_ERR_2</c>).</summary>
    public const string PollErrorPrefix = "POLL_ERR_";

    /// <summary>Reads the consecutive persistent-poll-error count out of a job's <c>LastErrorCode</c> (0 when absent).</summary>
    public static int ConsecutivePollErrors(string? lastErrorCode) =>
        lastErrorCode is not null && lastErrorCode.StartsWith(PollErrorPrefix, StringComparison.Ordinal) &&
        int.TryParse(lastErrorCode.AsSpan(PollErrorPrefix.Length), out var n) ? n : 0;

    public const string ItemException       = "ITEM_EXCEPTION";

    /// <summary>Maps a typed provider error to a stable item/job code (never the provider's own message).</summary>
    public static string FromProviderError(AiError? error) =>
        error is null ? "PROVIDER_ERROR" : $"PROVIDER_{error.Kind.ToString().ToUpperInvariant()}";
}

/// <summary>Result of processing one batch item: its terminal status plus an opaque reference / stable error code.</summary>
public sealed record AiBatchItemOutcomeRecord(AiBatchItemStatus Status, string? ResultRef = null, string? ErrorCode = null);
