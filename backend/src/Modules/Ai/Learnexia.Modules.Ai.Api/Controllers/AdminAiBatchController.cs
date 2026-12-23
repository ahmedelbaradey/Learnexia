using Learnexia.Modules.Ai.Api.Bases;
using Learnexia.Modules.Ai.Application.Features.AdminBatch.Commands.TriggerPreWarm;
using Learnexia.Modules.Ai.Application.Features.AdminBatch.Commands.TriggerQuestions;
using Learnexia.Modules.Ai.Application.Features.AdminBatch.Queries.GetJob;
using Learnexia.Modules.Ai.Application.Features.AdminBatch.Queries.GetJobs;
using Learnexia.Shared.Kernel.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Learnexia.Modules.Ai.Api.Controllers;

/// <summary>
/// Admin-only controls for the offline AI batch jobs (P3-15 BE-11), modelled on the ReEmbed trigger and
/// <see cref="AdminAiSafetyController"/>.
///
/// <para>Security: every action requires <see cref="AuthorizationPolicies.AdminOnly"/> (anonymous 401, non-admin 403).
/// Triggers take a BOUNDED scope (validated) and are refused with a localized error while <c>Ai:Batch:Enabled</c> is
/// false. Reads return counts and status only — never items, prompts or model output.</para>
/// </summary>
[Route("api/Admin/Ai/Batch")]
[ApiController]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
public class AdminAiBatchController : AppControllerBase
{
    /// <summary>POST api/Admin/Ai/Batch/PreWarm — enqueue one cache pre-warm run (bounded scope).</summary>
    [HttpPost("PreWarm")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> TriggerPreWarm([FromBody] TriggerAiBatchPreWarmCommand command, CancellationToken ct)
        => NewResult(await Mediator.Send(command, ct));

    /// <summary>POST api/Admin/Ai/Batch/Questions — enqueue one bulk Draft-question generation run (bounded scope).</summary>
    [HttpPost("Questions")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> TriggerQuestions([FromBody] TriggerAiBatchQuestionsCommand command, CancellationToken ct)
        => NewResult(await Mediator.Send(command, ct));

    /// <summary>GET api/Admin/Ai/Batch/Jobs — paged (newest first) job list: status and counts only.</summary>
    [HttpGet("Jobs")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetJobs([FromQuery] GetAiBatchJobsQuery query, CancellationToken ct)
        => NewResult(await Mediator.Send(query, ct));

    /// <summary>GET api/Admin/Ai/Batch/Jobs/{id} — one job: status and counts only.</summary>
    [HttpGet("Jobs/{id:long}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetJob([FromRoute] long id, CancellationToken ct)
        => NewResult(await Mediator.Send(new GetAiBatchJobQuery(id), ct));
}
