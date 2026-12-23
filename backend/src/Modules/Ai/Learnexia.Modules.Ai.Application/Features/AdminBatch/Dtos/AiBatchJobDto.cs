using Learnexia.Modules.Ai.Domain.Entities;

namespace Learnexia.Modules.Ai.Application.Features.AdminBatch.Dtos;

/// <summary>
/// Admin read model of one batch job: status and COUNTS only. No items, prompts, model output or provider ids.
/// </summary>
public sealed record AiBatchJobDto(
    long Id,
    AiBatchJobKind JobKind,
    AiBatchJobStatus Status,
    string ModelId,
    int RequestCount,
    int SucceededCount,
    int ErroredCount,
    int ExpiredCount,
    int CanceledCount,
    int PersistedCount,
    int SkippedCount,
    int RejectedCount,
    decimal? EstimatedCostUsd,
    decimal? ActualCostUsd,
    string TriggerSource,
    int? TriggeredByUserId,
    DateTime CreatedAt,
    DateTime? SubmittedAtUtc,
    DateTime? LastPolledAtUtc,
    DateTime? CompletedAtUtc,
    int PollAttempts,
    string? LastErrorCode);
