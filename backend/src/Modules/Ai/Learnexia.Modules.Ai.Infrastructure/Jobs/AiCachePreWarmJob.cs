using System.Text.Json;
using Hangfire;
using Learnexia.Modules.Ai.Application.Abstractions;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Application.Cache;
using Learnexia.Modules.Ai.Application.PromptBuilder;
using Learnexia.Modules.Ai.Application.Services;
using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Contracts.AiTutor;
using Learnexia.Shared.Contracts.Learning;
using Learnexia.Shared.Kernel.Abstractions;
using Learnexia.Shared.Kernel.Settings;

namespace Learnexia.Modules.Ai.Infrastructure.Jobs;

/// <summary>
/// P3-15 offline cache pre-warm. Generates Practice responses (Explain pre-warm is disabled — runtime key mismatch) through the Message Batches API and
/// writes them to <c>ai.AiResponseCache</c> under the EXACT keys the runtime handlers look up, so the first student
/// request is a cache HIT (zero gateway calls).
///
/// <para><strong>Two phases.</strong> <see cref="RunAsync"/> (Hangfire entry): resolve targets → drop keys already cached
/// or in flight → ground via <see cref="ICurriculumContextQuery"/> (no chunks = no LLM call) → guardrails
/// (<see cref="AiBatchGuard"/>) → job row <c>Pending</c> → submit → <c>Submitted</c>. Results are processed later by
/// <see cref="AiBatchPollJob"/> through <see cref="ProcessResultAsync"/>: <c>ScreenAsync</c> → insert-if-absent.</para>
///
/// <para><strong>Fail-soft:</strong> nothing escapes <see cref="RunAsync"/> or <see cref="ProcessResultAsync"/>; every
/// failure is a stable code. Logs carry counts and codes only — never keys, prompt text or model output.</para>
///
/// <para><strong>Targets (P-2):</strong> <see cref="ResolveTargetsAsync"/> resolves Practice targets by Learning
/// <c>Skill.Id</c> through the Shared.Contracts <c>IKnowledgeNodeReader</c> (<c>KnowledgeNodeSummaryDto.SkillId</c>). Explain stays
/// deliberately disabled (no Concept/lesson-subject seam; fixed by the separate runtime cache-key story).
/// <see cref="RunTargetsAsync"/> also accepts explicit targets (used by the parity integration test).</para>
///
/// <para>Registered Transient; Hangfire's ASP.NET Core activator resolves it inside a per-job DI scope, which is why the
/// scoped dependencies are constructor-injected. No base class / registry (CLAUDE.md rule #8).</para>
/// </summary>
public sealed class AiCachePreWarmJob
{
    // Age proxy for the prompt: the runtime reads Age from the JWT; grade 4 ↔ age 10, so age = grade + 6.
    private const int AgeOffsetFromGrade = 6;
    // Hard cap on one generated cache entry (defence in depth; the runtime has no cap but also never sees raw batch output).
    private const int MaxContentChars = 12_000;

    // Grade ids are plain Learning Grade.Id values and no seam lists them, so the reader is probed over a small bounded
    // range; empty grades cost one cheap query. A node type of 0 is a Skill node.
    private const int MaxGradeIdProbe = 12;
    private const int SkillNodeType = 0;
    private static readonly int[] SubjectCodes = { 0, 1, 2, 3 };

    private readonly IAiBatchGateway _gateway;
    private readonly ISafetyLayer _safety;
    private readonly IAiResponseCache _cache;
    private readonly IAiBatchJobStore _store;
    private readonly AiBatchGuard _guard;
    private readonly ICurriculumContextQuery _curriculum;
    private readonly IPromptBuilder _promptBuilder;
    private readonly IGlobalSettingsProvider _settings;
    private readonly IKnowledgeNodeReader _nodes;
    private readonly ILoggerManager _logger;

    public AiCachePreWarmJob(
        IAiBatchGateway gateway,
        ISafetyLayer safety,
        IAiResponseCache cache,
        IAiBatchJobStore store,
        AiBatchGuard guard,
        ICurriculumContextQuery curriculum,
        IPromptBuilder promptBuilder,
        IGlobalSettingsProvider settings,
        IKnowledgeNodeReader nodes,
        ILoggerManager logger)
    {
        _gateway       = gateway;
        _safety        = safety;
        _cache         = cache;
        _store         = store;
        _guard         = guard;
        _curriculum    = curriculum;
        _promptBuilder = promptBuilder;
        _settings      = settings;
        _nodes         = nodes;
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
                _logger.LogInfo($"P3-15 PreWarm: nothing to do code={pre.ErrorCode}.");
                return;
            }

            // Explain is NEVER submitted from the scheduled run or the admin trigger (see ResolveTargetsAsync); the filter
            // is defence in depth so no future resolver change can enable it by accident.
            var targets = (await ResolveTargetsAsync(scope, ct)).Where(t => t.Kind == AiBatchItemKind.Practice).ToList();
            var summary = await RunTargetsAsync(targets, scope, ct);
            _logger.LogInfo(
                $"P3-15 PreWarm: targets={summary.Targets} existing={summary.SkippedExisting} inFlight={summary.SkippedInFlight} " +
                $"noContext={summary.SkippedNoContext} submitted={summary.Submitted} batches={summary.BatchesCreated} code={summary.ErrorCode ?? "none"}.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "P3-15 PreWarm: run failed (fail-soft).");
        }
    }

    /// <summary>
    /// Resolves Practice targets by Learning <c>Skill.Id</c> (the id the runtime keys on) via the Shared.Contracts reader.
    /// Nodes with a null <c>SkillId</c> (standalone concepts/checkpoints) are skipped; only their COUNT is logged.
    ///
    /// <para><strong>Explain is intentionally DISABLED:</strong> its runtime key needs a <c>ConceptId</c> and a lesson Subject
    /// row id that no seam exposes, and the runtime key itself is inconsistent (lead decision: fixed by the separate runtime
    /// cache-key bugfix story, no Concept seam here). The Explain key/prompt code is kept and parity-tested, but this resolver
    /// never emits Explain targets.</para>
    /// </summary>
    public async Task<IReadOnlyList<AiPreWarmTarget>> ResolveTargetsAsync(AiBatchRunScope scope, CancellationToken ct)
    {
        var languages = scope.Language is { } l ? new[] { l } : new[] { TutorLanguage.Ar, TutorLanguage.En };
        var subjects  = scope.SubjectCode is { } sc ? new[] { sc } : SubjectCodes;
        var grades    = scope.GradeId is { } g ? new[] { g } : Enumerable.Range(1, MaxGradeIdProbe).ToArray();
        var pool      = Math.Clamp(PracticePoolSize, 1, AiBatchLimits.MaxPracticePoolSize);   // L4: bad config must not explode the target list

        var targets = new List<AiPreWarmTarget>();
        var skippedNoSkill = 0;
        foreach (var subject in subjects)
        foreach (var grade in grades)
        {
            var nodes = await _nodes.GetNodesForSubjectAsync(subject, grade, ct);
            foreach (var node in nodes.Where(n => n.NodeType == SkillNodeType))
            {
                if (node.SkillId is not { } skillId) { skippedNoSkill++; continue; }
                foreach (var language in languages)
                    for (var v = 0; v < pool; v++)
                        targets.Add(new AiPreWarmTarget(AiBatchItemKind.Practice, skillId, node.GradeId, node.GradeNumber, node.SubjectCode, language, v));
            }
        }

        if (skippedNoSkill > 0)
            _logger.LogInfo($"P3-15 PreWarm: skipped {skippedNoSkill} skill node(s) with no SkillId.");
        return targets;
    }

    /// <summary>The runtime Practice pool size (same setting the SimilarExample handler uses).</summary>
    public int PracticePoolSize =>
        _settings.GetInt(AiPreWarmKeys.PracticePoolSizeSettingKey, AiPreWarmKeys.DefaultPracticePoolSize);

    /// <summary>Submits batches for <paramref name="targets"/>. Never throws (except caller cancellation, handled by <see cref="RunAsync"/>).</summary>
    public async Task<AiBatchRunSummary> RunTargetsAsync(IReadOnlyList<AiPreWarmTarget> targets, AiBatchRunScope scope, CancellationToken ct)
    {
        // 1. Keys exactly as the runtime computes them; drop unsupported/invalid targets and duplicates.
        var keyed = new Dictionary<string, AiPreWarmTarget>(StringComparer.Ordinal);
        foreach (var t in targets)
        {
            var key = KeyFor(t);
            if (key is not null) keyed.TryAdd(key, t);
        }
        if (keyed.Count == 0)
            return new AiBatchRunSummary(targets.Count, 0, 0, 0, 0, 0, null);

        // 2. Skip keys that already have a row (any status, incl. invalidated) or are in flight.
        var allKeys  = keyed.Keys.ToList();
        var existing = await _cache.GetExistingKeysAsync(allKeys, ct);
        var inFlight = await _store.GetInFlightKeysAsync(allKeys, ct);
        var backedOff = await _store.GetBackedOffKeysAsync(allKeys, _guard.BackoffMaxFailures, _guard.BackoffSinceUtc, ct);
        var remaining = allKeys.Where(k => !existing.Contains(k) && !inFlight.Contains(k) && !backedOff.Contains(k)).ToList();
        var skippedExisting = allKeys.Count(existing.Contains);
        var skippedInFlight = allKeys.Count(k => !existing.Contains(k) && inFlight.Contains(k));
        var skippedBackoff = allKeys.Count(k => !existing.Contains(k) && !inFlight.Contains(k) && backedOff.Contains(k));

        // 3. Cap before spending anything on retrieval/prompt building.
        if (remaining.Count > _guard.MaxItemsPerRun)
            remaining = remaining.Take(_guard.MaxItemsPerRun).ToList();

        // 4. Ground + build prompts. No curriculum chunks = decline: no LLM call, no row.
        var chunkCache = new Dictionary<(int Skill, int Grade), IReadOnlyList<CurriculumContextChunk>>();
        var built = new List<(string Key, AiPreWarmTarget Target, AiRequest Request)>();
        var noContext = 0;
        foreach (var key in remaining)
        {
            var t = keyed[key];
            var chunks = await GetChunksAsync(chunkCache, t, ct);
            if (chunks.Count == 0) { noContext++; continue; }

            var request = BuildRequest(t, chunks);
            if (request is null) { noContext++; continue; }
            built.Add((key, t, request with { MaxTokens = Math.Min(request.MaxTokens ?? int.MaxValue, _guard.MaxTokensPerRequest) }));
        }
        if (built.Count == 0)
            return new AiBatchRunSummary(targets.Count, skippedExisting, skippedInFlight, noContext, 0, 0, null, skippedBackoff);

        // 5. Guardrails: one method, stable code. Denied = abort the whole run, nothing is written.
        var totalChars = built.Sum(b => (long)b.Request.Prompt.Length + (b.Request.CacheableSystemPrompt?.Length ?? 0));
        var decision = await _guard.CheckAsync(built[0].Request.Task, built.Count, totalChars, ct);
        if (!decision.Allowed)
        {
            _logger.LogWarn($"P3-15 PreWarm: run aborted by guardrail code={decision.ErrorCode}.");
            return new AiBatchRunSummary(targets.Count, skippedExisting, skippedInFlight, noContext, 0, 0, decision.ErrorCode, skippedBackoff);
        }

        // 6. One provider batch per MaxRequestsPerBatch slice.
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
    /// Screens and persists ONE finished item. Idempotent (insert-if-absent). Returns the item's terminal outcome;
    /// never throws. UNSCREENED model text only ever reaches <c>ScreenAsync</c>; only the screened result is cached.
    /// </summary>
    public async Task<AiBatchItemOutcomeRecord> ProcessResultAsync(
        AiBatchJob job, AiBatchJobItem item, AiBatchItemResult result, CancellationToken ct)
    {
        try
        {
            var payload = Deserialize(item.PayloadJson);
            var content = result.Content;
            if (payload is null || item.ItemKind is not (AiBatchItemKind.Explain or AiBatchItemKind.Practice))
                return new AiBatchItemOutcomeRecord(AiBatchItemStatus.RejectedInvalid, null, AiBatchErrorCodes.PayloadInvalid);
            if (string.IsNullOrWhiteSpace(content) || content.Length > MaxContentChars)
                return new AiBatchItemOutcomeRecord(AiBatchItemStatus.RejectedInvalid, null, AiBatchErrorCodes.ContentInvalid);

            // Same FR-AI-4 screen as runtime (all enabled checks, fail-closed); batch has no regeneration loop.
            var safe = await _safety.ScreenAsync(content, payload.Language, AiTaskKind.Explain, groundingChunks: null, ct);
            // I4: ScreenAsync is fail-closed and reports caller cancellation as "Blocked". That is a shutdown, not a safety
            // verdict: surface it so the item stays Submitted (retryable) instead of being recorded as RejectedSafety.
            ct.ThrowIfCancellationRequested();
            if (!safe.Allowed || safe.Content is null)
                return new AiBatchItemOutcomeRecord(AiBatchItemStatus.RejectedSafety, null, AiBatchErrorCodes.SafetyRejected);

            // R5 gate identical to runtime: auto-approve only at/above the confidence threshold.
            var threshold = _settings.GetDecimal("ai.cache.autoApprovalConfidence", 0.85m);
            var review = safe.Confidence >= threshold ? AiCacheReviewStatusDto.Approved : AiCacheReviewStatusDto.PendingReview;

            var entry = new AiCacheWriteEntry(
                CacheKey:          item.IdempotencyKey,
                Response:          safe.Content,
                Type:              item.ItemKind == AiBatchItemKind.Explain ? AiCacheEntryTypeDto.Explain : AiCacheEntryTypeDto.Practice,
                SkillKey:          payload.SkillId.ToString(),
                QuestionId:        null,
                CurriculumVersion: payload.CurriculumVersion ?? AiPreWarmKeys.CurriculumVersion,
                PromptVersion:     payload.PromptVersion ?? AiPreWarmKeys.PromptVersion,
                ModelVersion:      job.ModelId,
                ReviewStatus:      review,
                Confidence:        safe.Confidence);

            return await _cache.TryInsertIfAbsentAsync(entry, ct) switch
            {
                AiCacheInsertResult.Inserted => new AiBatchItemOutcomeRecord(AiBatchItemStatus.Persisted, item.IdempotencyKey),
                AiCacheInsertResult.Skipped  => new AiBatchItemOutcomeRecord(AiBatchItemStatus.SkippedDuplicate),
                _                            => new AiBatchItemOutcomeRecord(AiBatchItemStatus.PersistFailed, null, AiBatchErrorCodes.PersistFailed),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "P3-15 PreWarm: item processing failed (fail-soft).");
            return new AiBatchItemOutcomeRecord(AiBatchItemStatus.PersistFailed, null, AiBatchErrorCodes.ItemException);
        }
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    /// <summary>The runtime cache key for a target, or null when the target cannot be keyed (wrong kind / missing Explain ids).</summary>
    public static string? KeyFor(AiPreWarmTarget t) => t.Kind switch
    {
        AiBatchItemKind.Practice => AiPreWarmKeys.ForPractice(t.SkillId, t.VariationIndex, t.GradeNumber, t.Language),
        AiBatchItemKind.Explain when t.SubjectRowId is { } sid && t.ConceptId is { } cid =>
            AiPreWarmKeys.ForExplain(sid, cid, t.GradeNumber, t.Language),
        _ => null,
    };

    private async Task<IReadOnlyList<CurriculumContextChunk>> GetChunksAsync(
        Dictionary<(int, int), IReadOnlyList<CurriculumContextChunk>> cache, AiPreWarmTarget t, CancellationToken ct)
    {
        if (cache.TryGetValue((t.SkillId, t.GradeId), out var hit)) return hit;
        IReadOnlyList<CurriculumContextChunk> chunks;
        try { chunks = await _curriculum.GetChunksAsync(t.SkillId, t.GradeId, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarn($"P3-15 PreWarm: curriculum retrieval failed ({ex.GetType().Name}); treating as no context.");
            chunks = Array.Empty<CurriculumContextChunk>();
        }
        cache[(t.SkillId, t.GradeId)] = chunks;
        return chunks;
    }

    /// <summary>Same <see cref="IPromptBuilder"/> / <see cref="PromptContext"/> shape as the runtime handler; student-less (StudentId 0).</summary>
    private AiRequest? BuildRequest(AiPreWarmTarget t, IReadOnlyList<CurriculumContextChunk> chunks)
    {
        var subject = (Subject)(t.SubjectCode + 1);   // Learning SubjectCode 0..3 → Ai Subject 1..4
        if (!Enum.IsDefined(subject)) return null;

        var context = new LearningContext(
            Chunks:       chunks.Select(c => new ChunkDto(c.ChunkId, c.Text)).ToList(),
            QuestionText: null,
            WrongAnswer:  null,
            SkillId:      t.SkillId,
            QuestionId:   t.Kind == AiBatchItemKind.Explain ? t.ConceptId : null,
            GradeId:      t.GradeId,
            SubjectId:    (int)subject,
            Language:     t.Language);

        var prompt = _promptBuilder.Build(new PromptContext(
            StudentId: 0,
            Intent:    t.Kind == AiBatchItemKind.Explain ? HelperIntent.Explain : HelperIntent.SimilarExample,
            Subject:   subject,
            Grade:     t.GradeNumber,
            Age:       t.GradeNumber + AgeOffsetFromGrade,
            Language:  t.Language,
            WeakAreas: null,
            Context:   context));

        return prompt is PromptBuilderResult.Success ok ? ok.Request : null;
    }

    private async Task<bool> SubmitSliceAsync(
        (string Key, AiPreWarmTarget Target, AiRequest Request)[] slice,
        AiBatchGuardDecision decision, int totalItems, AiBatchRunScope scope, CancellationToken ct)
    {
        var job = new AiBatchJob
        {
            JobKind           = AiBatchJobKind.CachePreWarm,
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
            ItemKind       = s.Target.Kind,
            PayloadJson    = JsonSerializer.Serialize(new AiBatchItemPayload
            {
                Language          = s.Target.Language,
                SkillId           = s.Target.SkillId,
                GradeId           = s.Target.GradeId,
                GradeNumber       = s.Target.GradeNumber,
                SubjectCode       = s.Target.SubjectCode,
                KeySubjectId      = s.Target.Kind == AiBatchItemKind.Explain ? s.Target.SubjectRowId : AiPreWarmKeys.PracticeRuntimeSubjectId,
                ConceptId         = s.Target.ConceptId,
                VariationIndex    = s.Target.VariationIndex,
                PromptVersion     = AiPreWarmKeys.PromptVersion,
                CurriculumVersion = AiPreWarmKeys.CurriculumVersion,
            }),
        }).ToList();

        var created = await _store.CreatePendingAsync(job, items, ct);
        if (created.Outcome != AiBatchCreateOutcome.Created)
        {
            _logger.LogWarn($"P3-15 PreWarm: job not created outcome={created.Outcome}; keys will be retried next run.");
            return false;
        }

        var submission = await _gateway.SubmitBatchAsync(
            slice.Select(s => new AiBatchRequestItem(s.Key, s.Request)).ToList(), ct);
        if (!submission.Successed || submission.ProviderBatchId is null)
        {
            _logger.LogWarn($"P3-15 PreWarm: submit failed code={AiBatchErrorCodes.FromProviderError(submission.Error)}.");
            await _store.FinalizeAsync(created.JobId, AiBatchJobStatus.Failed, AiBatchErrorCodes.SubmitFailed,
                AiBatchItemStatus.Canceled, null, ct);
            return false;
        }

        if (!await _store.MarkSubmittedAsync(created.JobId, submission.ProviderBatchId, ct))
            _logger.LogWarn("P3-15 PreWarm: provider accepted a batch but the job row could not be marked Submitted (orphan risk, bounded cost).");
        return true;
    }

    private static AiBatchItemPayload? Deserialize(string json)
    {
        try { return JsonSerializer.Deserialize<AiBatchItemPayload>(json); }
        catch (JsonException) { return null; }
    }
}
