using System.Text.Json;
using Learnexia.Modules.Learning.Application.Features.Questions.Validation;
using Learnexia.Modules.Learning.Domain.Entities;
using Learnexia.Modules.Learning.Domain.Enums;
using Learnexia.Modules.Learning.Domain.Services;
using Learnexia.Modules.Learning.Infrastructure.Persistence;
using Learnexia.Shared.Contracts.Learning;
using Learnexia.Shared.Kernel.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Npgsql;
using Resources;

namespace Learnexia.Modules.Learning.Infrastructure.Contracts;

/// <summary>
/// Implements <see cref="IAiQuestionDraftWriter"/> (P3-15-BE-5d): stores one AI-generated, already
/// safety-screened question as a <b>Draft</b>. Mirrors <see cref="PedagogicalTreeWriterAdapter"/>.
///
/// <para><b>Draft-only by construction:</b> <see cref="LifecycleState.Draft"/>, <see cref="GeneratedBy.AI"/> and
/// <c>IsActive=true</c> are set here and the DTO has no field to override them; publishing stays the explicit
/// P7-05 transition. <c>QualityState</c> keeps the entity default.</para>
///
/// <para><b>Target:</b> the lesson is resolved server-side from <c>SkillId</c> (never model output): an active,
/// non-deleted lesson carrying that skill, preferring one whose subject grade equals the DTO grade, then the
/// lowest id (deterministic). None → <see cref="AiQuestionDraftOutcome.TargetNotFound"/>.</para>
///
/// <para><b>Idempotency:</b> on <c>GenerationKey</c> (partial unique index). A pre-check plus a unique-violation
/// translation (inside Infrastructure) both return <see cref="AiQuestionDraftOutcome.Duplicate"/> with the existing id.</para>
///
/// <para>Expected conditions are encoded in the result; unexpected infrastructure failures are logged (a fixed
/// message plus the exception; never question text) and rethrown so the Ai job records the item as retryable.</para>
/// </summary>
public sealed class AiQuestionDraftWriterAdapter : IAiQuestionDraftWriter
{
    private const int SystemUserId = 0;
    private const int GenerationKeyLength = 64;
    private const int KeyLookupChunkSize = 500;

    // Mirrors the Ai-side AiQuestionOutputParser caps (defence in depth at the trust boundary).
    public const int MaxQuestionTextChars = 1_000;
    public const int MaxOptionChars = 300;
    public const int MaxAnswerChars = 300;
    public const int MaxOptions = 6;

    private const string PostgresUniqueViolation = "23505";
    private const string GenerationKeyIndexName = "UX_QuizQuestions_GenerationKey";
    private const string TrueOption = "True";
    private const string FalseOption = "False";

    private readonly LearningDbContext _db;
    private readonly IStringLocalizer<SharedResources> _localizer;
    private readonly ILoggerManager _logger;

    public AiQuestionDraftWriterAdapter(
        LearningDbContext db,
        IStringLocalizer<SharedResources> localizer,
        ILoggerManager logger)
    {
        _db = db;
        _localizer = localizer;
        _logger = logger;
    }

    public async Task<AiQuestionDraftResult> CreateDraftAsync(AiQuestionDraftDto draft, CancellationToken ct = default)
    {
        try
        {
            if (draft is null || !TryNormalize(draft, out var normalized))
                return new AiQuestionDraftResult(AiQuestionDraftOutcome.Invalid, null);

            // Idempotency pre-check (soft-deleted rows still occupy the unique index, so ignore query filters).
            var existingId = await FindByKeyAsync(draft.GenerationKey, ct);
            if (existingId.HasValue)
                return new AiQuestionDraftResult(AiQuestionDraftOutcome.Duplicate, existingId);

            var lessonId = await ResolveLessonIdAsync(draft.SkillId, draft.GradeId, ct);
            if (lessonId is null)
                return new AiQuestionDraftResult(AiQuestionDraftOutcome.TargetNotFound, null);

            var maxOrder = await _db.QuizQuestions
                .Where(q => q.LessonId == lessonId.Value)
                .MaxAsync(q => (int?)q.SequenceOrder, ct) ?? -1;

            var question = new QuizQuestion
            {
                LessonId       = lessonId.Value,
                SkillId        = draft.SkillId,
                QuestionType   = normalized.Type,
                QuestionText   = normalized.Text,
                Options        = normalized.OptionsJson,
                CorrectAnswer  = normalized.CorrectAnswerJson,
                Difficulty     = normalized.Difficulty,
                SequenceOrder  = maxOrder + 1,
                GenerationKey  = draft.GenerationKey,
                // Forced — no caller override exists.
                GeneratedBy    = GeneratedBy.AI,
                LifecycleState = LifecycleState.Draft,
                IsActive       = true,
            };

            _db.QuizQuestions.Add(question);
            try
            {
                await _db.SaveChangesAsync(SystemUserId);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // Race with a concurrent writer of the same key: detach ours and return the winner.
                _db.Entry(question).State = EntityState.Detached;
                var winner = await FindByKeyAsync(draft.GenerationKey, ct);
                if (!winner.HasValue) throw;   // key vanished again: retryable, not a terminal Invalid
                return new AiQuestionDraftResult(AiQuestionDraftOutcome.Duplicate, winner);
            }

            return new AiQuestionDraftResult(AiQuestionDraftOutcome.Created, question.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "P3-15 AiQuestionDraftWriter: CreateDraft failed.");
            throw;
        }
    }

    public async Task<IReadOnlySet<string>> GetExistingGenerationKeysAsync(
        IReadOnlyCollection<string> generationKeys,
        CancellationToken ct = default)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (generationKeys is null || generationKeys.Count == 0)
            return result;

        try
        {
            var distinct = generationKeys.Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal).ToList();
            foreach (var chunk in distinct.Chunk(KeyLookupChunkSize))
            {
                var found = await _db.QuizQuestions
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(q => q.GenerationKey != null && chunk.Contains(q.GenerationKey))
                    .Select(q => q.GenerationKey!)
                    .ToListAsync(ct);
                result.UnionWith(found);
            }
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "P3-15 AiQuestionDraftWriter: GetExistingGenerationKeys failed.");
            throw;
        }
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private async Task<int?> FindByKeyAsync(string key, CancellationToken ct)
        => await _db.QuizQuestions
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(q => q.GenerationKey == key)
            .Select(q => (int?)q.Id)
            .FirstOrDefaultAsync(ct);

    private async Task<int?> ResolveLessonIdAsync(int skillId, int gradeId, CancellationToken ct)
        => await _db.Lessons
            .AsNoTracking()
            .Where(l => l.SkillId == skillId && l.IsActive)
            .OrderBy(l => l.Unit.Subject.GradeId == gradeId ? 0 : 1)
            .ThenBy(l => l.Id)
            .Select(l => (int?)l.Id)
            .FirstOrDefaultAsync(ct);

    private static bool IsUniqueViolation(DbUpdateException ex)
        => ex.InnerException is PostgresException { SqlState: PostgresUniqueViolation, ConstraintName: GenerationKeyIndexName };

    /// <summary>
    /// True for bidi override/embedding/isolate controls (U+202A-202E, U+2066-2069) and other control characters
    /// (newline/tab allowed). ZWNJ/ZWJ (U+200C/U+200D, needed for Arabic/Persian shaping) are NOT rejected.
    /// </summary>
    private static bool HasUnsafeChars(string value)
    {
        foreach (var c in value)
        {
            if (c is (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069')) return true;
            if (char.IsControl(c) && c is not ('\n' or '\r' or '\t')) return true;
        }
        return false;
    }

    private readonly record struct Normalized(
        QuestionType Type, string Text, string OptionsJson, string CorrectAnswerJson, DifficultyLevel Difficulty);

    /// <summary>Validates + normalizes the DTO. False = Invalid (never throws for bad content).</summary>
    private bool TryNormalize(AiQuestionDraftDto d, out Normalized normalized)
    {
        normalized = default;

        if (string.IsNullOrEmpty(d.GenerationKey) || d.GenerationKey.Length != GenerationKeyLength) return false;
        if (!d.GenerationKey.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;   // lowercase hex
        if (d.SkillId <= 0 || d.GradeId <= 0) return false;
        if (d.Difficulty is < 1 or > 3) return false;

        var text = d.QuestionText?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxQuestionTextChars || HasUnsafeChars(text)) return false;

        QuestionType type;
        switch (d.QuestionType)
        {
            case AiDraftQuestionType.Mcq:         type = QuestionType.MCQ; break;
            case AiDraftQuestionType.TrueFalse:   type = QuestionType.TrueFalse; break;
            case AiDraftQuestionType.FillInBlank: type = QuestionType.FillInBlank; break;
            default: return false; // Matching / unknown are not AI-draftable.
        }

        // CorrectAnswer arrives JSON-encoded (a JSON string); decode to the raw value.
        string? answer;
        try
        {
            using var doc = JsonDocument.Parse(d.CorrectAnswer ?? string.Empty);
            if (doc.RootElement.ValueKind != JsonValueKind.String) return false;
            answer = doc.RootElement.GetString();
        }
        catch (JsonException) { return false; }
        answer = answer?.Trim();
        if (string.IsNullOrEmpty(answer) || answer.Length > MaxAnswerChars || HasUnsafeChars(answer)) return false;

        // Options must be a JSON array of strings.
        List<string> options;
        try
        {
            options = JsonSerializer.Deserialize<List<string>>(d.Options ?? string.Empty) ?? new List<string>();
        }
        catch (JsonException) { return false; }
        if (options.Count > MaxOptions || options.Any(o => string.IsNullOrWhiteSpace(o) || o.Length > MaxOptionChars || HasUnsafeChars(o))) return false;

        // MCQ options must be distinct (case/whitespace-insensitive): AnswerComparator is case-insensitive, so
        // "Paris"/"paris" would both grade correct.
        if (type == QuestionType.MCQ &&
            options.Select(o => o.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != options.Count) return false;

        switch (type)
        {
            case QuestionType.TrueFalse:
                answer = answer.ToLowerInvariant();
                options = new List<string> { TrueOption, FalseOption };   // normalized, mirrors the seeder
                break;
            case QuestionType.FillInBlank:
                options = new List<string>();
                break;
        }

        var optionsJson = JsonSerializer.Serialize(options);
        var correctJson = JsonSerializer.Serialize(answer);

        if (QuizQuestionTypeValidation.Validate(type, optionsJson, answer, _localizer) is not null) return false;
        // Self-check: the stored answer must grade the raw answer as correct (what a student would submit).
        if (!AnswerComparator.AreEqual(type, answer, correctJson)) return false;

        normalized = new Normalized(type, text, optionsJson, correctJson, (DifficultyLevel)d.Difficulty);
        return true;
    }
}
