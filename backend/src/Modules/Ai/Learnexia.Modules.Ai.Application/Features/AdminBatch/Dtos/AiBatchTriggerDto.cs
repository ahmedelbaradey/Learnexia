using Learnexia.Modules.Ai.Domain.Entities;

namespace Learnexia.Modules.Ai.Application.Features.AdminBatch.Dtos;

/// <summary>Returned when an admin trigger is accepted: the background-job id to look the run up by.</summary>
public sealed record AiBatchTriggerDto(string BackgroundJobId, AiBatchJobKind JobKind);
