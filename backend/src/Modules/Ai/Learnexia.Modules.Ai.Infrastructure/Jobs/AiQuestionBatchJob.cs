using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hangfire;
using Learnexia.Modules.Ai.Application.Abstractions;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Application.Cache;
using Learnexia.Modules.Ai.Application.Options;
using Learnexia.Modules.Ai.Application.PromptBuilder;
using Learnexia.Modules.Ai.Application.Services;
using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Contracts.Learning;
using Learnexia.Shared.Kernel.Abstractions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Learnexia.Modules.Ai.Infrastructure.Jobs;

/// <summary>
/// P3-15 bulk, grounded question generation (the missing P3-06 Part A generator). Sends one dedicated prompt per
/// (skill, grade, language, type, slot) through the Message Batches API; finished items are parsed strictly, screened
/// (<c>ScreenAsync</c> with the grounding chunks), and handed to Learning ONLY through
/// <see cref="IAiQuestionDraftWriter"/>, which forces <c>Draft</c> + <c>GeneratedBy.AI</c>. Nothing is ever published.
///
/// <para>Skill and grade come from the TARGET, never from model output. No curriculum chunks = the skill is declined
/// (no LLM call, no row). Idempotent on the deterministic <c>GenerationKey</c> (existing keys are filtered before
/// submit, and the writer returns <c>Duplicate</c> on a repeat).</para>
///
/// <para><strong>Writer wiring:</strong> the production <see cref="IAiQuestionDraftWriter"/> lands in Batch 6. It is
/// resolved lazily from the scope (<c>GetService</c>, never a constructor dependency) so Development
/// <c>ValidateOnBuild</c> does not trip, and no placeholder implementation is registered. While it is absent the run
/// declines (<c>WRITER_UNAVAILABLE</c>) before spending anything.</para>
///
/// <para>Fail-soft, no content in logs, and the same Hangfire-per-job-scope shape as <see cref="AiCachePreWarmJob"/>.
/// <c>RunAsync</c>'s submit sequence is intentionally duplicated rather than put in a base class (rule #8).</para>
/// </summary>
public sealed class AiQuestionBatchJob
{
    private static readonly AiDraftQuestionType[] QuestionTypes =
        { AiDraftQuestionType.Mcq, AiDraftQuestionType.TrueFalse, AiDraftQuestionType.FillInBlank };

    private const int DifficultyLevels = 3;   // Easy=1, Medium=2, Hard=3 (Learning DifficultyLevel)
    // Grade ids are plain Learning Grade.Id values and no seam lists them, so the reader is probed over a small bounded
    // range; empty grades cost one cheap query. A node type of 0 is a Skill node.
    private const int MaxGradeIdProbe = 12;
    private const int SkillNodeType = 0;
    private static readonly int[] SubjectCodes = { 0, 1, 2, 3 };

    // Namespace for the deterministic moderation SourceEventId (stable forever, project-local).
    private const string SourceEventSeed = "ai.QuestionDraft:";

    private readonly IAiBatchGateway _gateway;
    private readonly ISafetyLayer _safety;
    private readonly IAiBatchJobStore _store;
    private readonly AiBatchGuard _guard;
    private readonly ICurriculumContextQuery _curriculum;
    private readonly QuestionGenerationPromptBuilder _promptBuilder;
    private readonly IPublisher _publisher;
    private readonly IKnowledgeNodeReader _nodes;
    private readonly IServiceProvider _services;
    private readonly AiBatchOptions _options;
    private readonly ILoggerManager _logger;

    public AiQuestionBatchJob(
        IAiBatchGateway gateway,
        ISafetyLayer safety,
        IAiBatchJobStore store,
        AiBatchGuard guard,
        ICurriculumContextQuery curriculum,
        QuestionGenerationPromptBuilder promptBuilder,
        IPublisher publisher,
        IKnowledgeNodeReader nodes,
        IServiceProvider services,
        IOptions<AiBatchOptions> options,
        ILoggerManager logger)
    {
        _gateway       = gateway;
        _safety        = safety;
        _store         = store;
        _guard         = guard;
        _curriculum    = curriculum;
        _promptBuilder = promptBuilder;
        _publisher     = publisher;
        _nodes         = nodes;
        _services      = services;
        _options       = options.Value;
        _logger        = logger;
    }

    /// <summary>Hangfire entry point (scheduled with <c>new AiBatchRunScope()</c>, or enqueued by the admin trigger).</summary>
    [AutomaticRetry(Attempts = 0)]   // a failed/denied run is simply retried by the next schedule; never by Hangfire's retry loop
    [DisableConcurrentExecution(timeoutInSeconds: 300)]
    public async Task RunAsync(AiBatchRunScope scope, CancellationToken ct = default)
    {
        try
        {
            // L3: cheap guard (enabled, key, valid config, in-flight room) BEFORE target resolution / retrieval / prompts.
            var pre = await _guard.PreCheckAsync(ct);
            if (!pre.Allowed)
            {
                _logger.LogInfo($"P3-15 QuestionGen: nothing to do code={pre.ErrorCode}.");
                return;
            }

            var targets = await ResolveTargetsAsync(scope, ct);
            var summary = await RunTargetsAsync(targets, scope, ct);
            _logger.LogInfo(
                $"P3-15 QuestionGen: targets={summary.Targets} existing={summary.SkippedExisting} inFlight={summary.SkippedInFlight} " +
                $"noContext={summary.SkippedNoContext} submitted={summary.Submitted} batches={summary.BatchesCreated} code={summary.ErrorCode ?? "none"}.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "P3-15 QuestionGen: run failed (fail-soft).");
        }
    }

    /// <summary>
    /// Resolves question targets by Learning <c>Skill.Id</c> via the Shared.Contracts reader (module isolation: Ai never
    /// sees Learning internals). Nodes with a null <c>SkillId</c> are skipped; only their COUNT is logged.
    /// </summary>
    public async Task<IReadOnlyList<AiQuestionTarget>> ResolveTargetsAsync(AiBatchRunScope scope, CancellationToken ct)
    {
        var languages = scope.Language is { } l ? new[] { l } : new[] { TutorLanguage.Ar, TutorLanguage.En };
        var subjects  = scope.SubjectCode is { } sc ? new[] { sc } : SubjectCodes;
        var grades    = scope.GradeId is { } g ? new[] { g } : Enumerable.Range(1, MaxGradeIdProbe).ToArray();

        var targets = new List<AiQuestionTarget>();
        var skippedNoSkill = 0;
        foreach (var subject in subjects)
        foreach (var grade in grades)
        {
            var nodes = await _nodes.GetNodesForSubjectAsync(subject, grade, ct);
            foreach (var node in nodes.Where(n => n.NodeType == SkillNodeType))
            {
                if (node.SkillId is not { } skillId) { skippedNoSkill++; continue; }
                foreach (var language in languages)
                    targets.AddRange(ExpandSlots(skillId, node.GradeId, node.GradeNumber, node.SubjectCode, language, scope.QuestionsPerSkill));
            }
        }

        if (skippedNoSkill > 0)
            _logger.LogInfo($"P3-15 QuestionGen: skipped {skippedNoSkill} skill node(s) with no SkillId.");
        return targets;
    }

    /// <summary>Expands one skill/language into its question slots (types cycle MCQ → TrueFalse → FillInBlank; Matching is never generated).</summary>
    public IEnumerable<AiQuestionTarget> ExpandSlots(
        int skillId, int gradeId, int gradeNumber, int subjectCode, TutorLanguage language, int? questionsPerSkill)
    {
        var count = Math.Clamp(questionsPerSkill ?? _options.QuestionsPerSkill, 1, AiBatchLimits.MaxQuestionsPerSkill);
        for (var slot = 0; slot < count; slot++)
            yield return new AiQuestionTarget(skillId, gradeId, gradeNumber, subjectCode, language, QuestionTypes[slot % QuestionTypes.Length], slot);
    }

    public async Task<AiBatchRunSummary> RunTargetsAsync(IReadOnlyList<AiQuestionTarget> targets, AiBatchRunScope scope, CancellationToken ct)
    {
        var writer = _services.GetService<IAiQuestionDraftWriter>();
        if (writer is null)
        {
            _logger.LogWarn("P3-15 QuestionGen: no IAiQuestionDraftWriter registered — declining the run.");
            return new AiBatchRunSummary(targets.Count, 0, 0, 0, 0, 0, AiBatchErrorCodes.WriterUnavailable);
        }

        var keyed = new Dictionary<string, AiQuestionTarget>(StringComparer.Ordinal);
        foreach (var t in targets)
            keyed.TryAdd(AiPreWarmKeys.ForQuestion(t.SkillId, t.GradeId, t.Language, t.QuestionType, t.Slot), t);
        if (keyed.Count == 0)
            return new AiBatchRunSummary(targets.Count, 0, 0, 0, 0, 0, null);

        var allKeys  = keyed.Keys.ToList();
        var existing = await writer.GetExistingGenerationKeysAsync(allKeys, ct);
        var inFlight = await _store.GetInFlightKeysAsync(allKeys, ct);
        var backedOff = await _store.GetBackedOffKeysAsync(allKeys, _guard.BackoffMaxFailures, _guard.BackoffSinceUtc, ct);
        var remaining = allKeys.Where(k => !existing.Contains(k) && !inFlight.Contains(k) && !backedOff.Contains(k)).ToList();
        var skippedExisting = allKeys.Count(existing.Contains);
        var skippedInFlight = allKeys.Count(k => !existing.Contains(k) && inFlight.Contains(k));
        var skippedBackoff = allKeys.Count(k => !existing.Contains(k) && !inFlight.Contains(k) && backedOff.Contains(k));

        if (remaining.Count > _guard.MaxItemsPerRun)
            remaining = remaining.Take(_guard.MaxItemsPerRun).ToList();

        var chunkCache = new Dictionary<(int Skill, int Grade), List<AiBatchChunk>>();
        var built = new List<(string Key, AiQuestionTarget Target, AiRequest Request, List<AiBatchChunk> Chunks, int Difficulty)>();
        var noContext = 0;
        foreach (var key in remaining)
        {
            var t = keyed[key];
            var chunks = await GetBoundedChunksAsync(chunkCache, t, ct);
            var subject = (Subject)(t.SubjectCode + 1);
            if (chunks.Count == 0 || !Enum.IsDefined(subject)) { noContext++; continue; }

            var difficulty = (t.Slot % DifficultyLevels) + 1;
            var request = _promptBuilder.Build(new QuestionPromptInput(
                subject, t.GradeNumber, t.Language, t.QuestionType, difficulty, chunks, _guard.MaxTokensPerRequest));
            built.Add((key, t, request, chunks, difficulty));
        }
        if (built.Count == 0)
            return new AiBatchRunSummary(targets.Count, skippedExisting, skippedInFlight, noContext, 0, 0, null, skippedBackoff);

        var totalChars = built.Sum(b => (long)b.Request.Prompt.Length + (b.Request.CacheableSystemPrompt?.Length ?? 0));
        var decision = await _guard.CheckAsync(AiTaskKind.QuestionGeneration, built.Count, totalChars, ct);
        if (!decision.Allowed)
        {
            _logger.LogWarn($"P3-15 QuestionGen: run aborted by guardrail code={decision.ErrorCode}.");
            return new AiBatchRunSummary(targets.Count, skippedExisting, skippedInFlight, noContext, 0, 0, decision.ErrorCode, skippedBackoff);
        }

        var submitted = 0;
        var batches = 0;
        foreach (var slice in built.Chunk(_guard.MaxItemsPerBatch))
        {
            if (await SubmitSliceAsync(slice, decision, built.Count, scope, ct))
            {
                submitted += slice.Length;
                batches++;
            }
        }
        return new AiBatchRunSummary(targets.Count, skippedExisting, skippedInFlight, noContext, submitted, batches, null, skippedBackoff);
    }

    /// <summary>
    /// Parses, screens and hands ONE finished item to Learning as a Draft. Idempotent on the GenerationKey.
    /// Never throws. Model text only reaches <c>ScreenAsync</c> and the writer after it has passed.
    /// </summary>
    public async Task<AiBatchItemOutcomeRecord> ProcessResultAsync(
        AiBatchJob job, AiBatchJobItem item, AiBatchItemResult result, CancellationToken ct)
    {
        try
        {
            var payload = Deserialize(item.PayloadJson);
            if (payload is null || payload.QuestionType is not { } type || payload.SkillId <= 0 || item.ItemKind != AiBatchItemKind.Question)
                return new AiBatchItemOutcomeRecord(AiBatchItemStatus.RejectedInvalid, null, AiBatchErrorCodes.PayloadInvalid);

            // Strict bounded parse: the declared type must be the TARGET type; the answer must be valid for it.
            if (!AiQuestionOutputParser.TryParse(result.Content, type, out var parsed) || parsed is null)
                return new AiBatchItemOutcomeRecord(AiBatchItemStatus.RejectedInvalid, null, AiBatchErrorCodes.ContentInvalid);

            // FR-AI-4 screen over everything a student/reviewer will see, grounded on the target's own chunks.
            var toScreen = new StringBuilder(parsed.QuestionText);
            foreach (var o in parsed.Options) toScreen.Append('\n').Append(o);
            toScreen.Append('\n').Append(parsed.CorrectAnswer);

            var chunks = payload.Chunks?.Select(c => new CurriculumContextChunk(c.Id, c.Text)).ToList();
            var safe = await _safety.ScreenAsync(toScreen.ToString(), payload.Language, AiTaskKind.QuestionGeneration, chunks, ct);
            ct.ThrowIfCancellationRequested();   // I4: cancellation is not a safety rejection; leave the item retryable
            if (!safe.Allowed)
                return new AiBatchItemOutcomeRecord(AiBatchItemStatus.RejectedSafety, null, AiBatchErrorCodes.SafetyRejected);

            var writer = _services.GetService<IAiQuestionDraftWriter>();
            if (writer is null)
                return new AiBatchItemOutcomeRecord(AiBatchItemStatus.PersistFailed, null, AiBatchErrorCodes.WriterUnavailable);

            var draft = new AiQuestionDraftDto(
                SkillId:       payload.SkillId,
                GradeId:       payload.GradeId,
                Language:      payload.Language,
                QuestionType:  type,
                QuestionText:  parsed.QuestionText,
                Options:       JsonSerializer.Serialize(parsed.Options),
                CorrectAnswer: JsonSerializer.Serialize(parsed.CorrectAnswer),
                Difficulty:    payload.Difficulty ?? 1,
                GenerationKey: item.IdempotencyKey);

            var created = await writer.CreateDraftAsync(draft, ct);
            switch (created.Outcome)
            {
                case AiQuestionDraftOutcome.Created:
                case AiQuestionDraftOutcome.Duplicate when created.QuestionId.HasValue:
                    // Also on Duplicate: moderation dedups on the deterministic SourceEventId, so this heals a lost publish.
                    await PublishDraftedAsync(item.IdempotencyKey, created.QuestionId!.Value, payload, ct);
                    return created.Outcome == AiQuestionDraftOutcome.Created
                        ? new AiBatchItemOutcomeRecord(AiBatchItemStatus.Persisted, created.QuestionId.ToString())
                        : new AiBatchItemOutcomeRecord(AiBatchItemStatus.SkippedDuplicate, created.QuestionId.ToString());
                case AiQuestionDraftOutcome.TargetNotFound:
                    return new AiBatchItemOutcomeRecord(AiBatchItemStatus.RejectedInvalid, null, AiBatchErrorCodes.TargetNotFound);
                default:
                    return new AiBatchItemOutcomeRecord(AiBatchItemStatus.RejectedInvalid, null, AiBatchErrorCodes.ContentInvalid);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "P3-15 QuestionGen: item processing failed (fail-soft).");
            return new AiBatchItemOutcomeRecord(AiBatchItemStatus.PersistFailed, null, AiBatchErrorCodes.ItemException);
        }
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    /// <summary>Deterministic moderation SourceEventId derived from the GenerationKey.</summary>
    public static Guid SourceEventIdFor(string generationKey) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(SourceEventSeed + generationKey)).AsSpan(0, 16));

    private async Task PublishDraftedAsync(string generationKey, int questionId, AiBatchItemPayload payload, CancellationToken ct)
    {
        try
        {
            await _publisher.Publish(new AiQuestionDraftedIntegrationEvent(
                EventId:        Guid.NewGuid(),
                SourceEventId:  SourceEventIdFor(generationKey),
                QuestionId:     questionId,
                SkillId:        payload.SkillId,
                GradeId:        payload.GradeId,
                Language:       payload.Language == TutorLanguage.Ar ? "ar" : "en",
                GeneratedAtUtc: DateTime.UtcNow), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fail-soft: the Draft exists; a re-run re-publishes idempotently.
            _logger.LogWarn($"P3-15 QuestionGen: moderation publish failed ({ex.GetType().Name}); fail-soft.");
        }
    }

    private async Task<List<AiBatchChunk>> GetBoundedChunksAsync(
        Dictionary<(int, int), List<AiBatchChunk>> cache, AiQuestionTarget t, CancellationToken ct)
    {
        if (cache.TryGetValue((t.SkillId, t.GradeId), out var hit)) return hit;
        List<AiBatchChunk> bounded;
        try
        {
            var chunks = await _curriculum.GetChunksAsync(t.SkillId, t.GradeId, ct);
            bounded = chunks
                .Where(c => !string.IsNullOrWhiteSpace(c.Text))
                .Take(AiBatchLimits.MaxChunksPerItem)
                .Select(c => new AiBatchChunk
                {
                    Id   = c.ChunkId,
                    Text = c.Text.Length > AiBatchLimits.MaxChunkChars ? c.Text[..AiBatchLimits.MaxChunkChars] : c.Text,
                })
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarn($"P3-15 QuestionGen: curriculum retrieval failed ({ex.GetType().Name}); treating as no context.");
            bounded = new List<AiBatchChunk>();
        }
        cache[(t.SkillId, t.GradeId)] = bounded;
        return bounded;
    }

    private async Task<bool> SubmitSliceAsync(
        (string Key, AiQuestionTarget Target, AiRequest Request, List<AiBatchChunk> Chunks, int Difficulty)[] slice,
        AiBatchGuardDecision decision, int totalItems, AiBatchRunScope scope, CancellationToken ct)
    {
        var job = new AiBatchJob
        {
            JobKind           = AiBatchJobKind.QuestionGeneration,
            ModelId           = decision.ModelId,
            RequestCount      = slice.Length,
            EstimatedCostUsd  = decision.EstimatedCostUsd * slice.Length / totalItems,
            TriggerSource     = scope.Source.ToString(),
            TriggeredByUserId = scope.TriggeredByUserId,
            ScopeJson         = JsonSerializer.Serialize(scope),
        };
        var items = slice.Select(s => new AiBatchJobItem
        {
            CustomId       = s.Key,
            IdempotencyKey = s.Key,
            ItemKind       = AiBatchItemKind.Question,
            PayloadJson    = JsonSerializer.Serialize(new AiBatchItemPayload
            {
                Language          = s.Target.Language,
                SkillId           = s.Target.SkillId,
                GradeId           = s.Target.GradeId,
                GradeNumber       = s.Target.GradeNumber,
                SubjectCode       = s.Target.SubjectCode,
                QuestionType      = s.Target.QuestionType,
                Slot              = s.Target.Slot,
                Difficulty        = s.Difficulty,
                Chunks            = s.Chunks,
                PromptVersion     = AiPreWarmKeys.PromptVersion,
                CurriculumVersion = AiPreWarmKeys.CurriculumVersion,
            }),
        }).ToList();

        var created = await _store.CreatePendingAsync(job, items, ct);
        if (created.Outcome != AiBatchCreateOutcome.Created)
        {
            _logger.LogWarn($"P3-15 QuestionGen: job not created outcome={created.Outcome}; keys will be retried next run.");
            return false;
        }

        var submission = await _gateway.SubmitBatchAsync(
            slice.Select(s => new AiBatchRequestItem(s.Key, s.Request)).ToList(), ct);
        if (!submission.Successed || submission.ProviderBatchId is null)
        {
            _logger.LogWarn($"P3-15 QuestionGen: submit failed code={AiBatchErrorCodes.FromProviderError(submission.Error)}.");
            await _store.FinalizeAsync(created.JobId, AiBatchJobStatus.Failed, AiBatchErrorCodes.SubmitFailed,
                AiBatchItemStatus.Canceled, null, ct);
            return false;
        }

        if (!await _store.MarkSubmittedAsync(created.JobId, submission.ProviderBatchId, ct))
            _logger.LogWarn("P3-15 QuestionGen: provider accepted a batch but the job row could not be marked Submitted (orphan risk, bounded cost).");
        return true;
    }

    private static AiBatchItemPayload? Deserialize(string json)
    {
        try { return JsonSerializer.Deserialize<AiBatchItemPayload>(json); }
        catch (JsonException) { return null; }
    }
}
