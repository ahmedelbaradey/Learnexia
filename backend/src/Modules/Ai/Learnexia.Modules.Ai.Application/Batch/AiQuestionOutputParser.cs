using System.Text.Json;
using Learnexia.Shared.Contracts.Learning;

namespace Learnexia.Modules.Ai.Application.Batch;

/// <summary>A question the model produced, after strict bounded parsing. Still UNSCREENED.</summary>
public sealed record ParsedAiQuestion(string QuestionText, IReadOnlyList<string> Options, string CorrectAnswer);

/// <summary>
/// Strict, bounded parser for the model's question JSON (P3-15). Model output is untrusted: every field is
/// length-capped well under the Learning column limits, the declared type must equal the TARGET type (model output can
/// never change what was asked for), and the correct answer must be valid for the type. Anything else is rejected —
/// never repaired. A pure static function (no pattern, no I/O).
/// </summary>
public static class AiQuestionOutputParser
{
    public const int MaxJsonChars = 8_000;
    public const int MaxQuestionTextChars = 1_000;
    public const int MaxOptionChars = 300;
    public const int MaxAnswerChars = 300;
    public const int MinMcqOptions = 3;
    public const int MaxMcqOptions = 6;
    private const int MaxJsonDepth = 6;
    private const string BlankMarker = "__";

    public static bool TryParse(string? content, AiDraftQuestionType expectedType, out ParsedAiQuestion? question)
    {
        question = null;
        if (string.IsNullOrWhiteSpace(content)) return false;

        // Tolerate markdown fences / stray prose around the object, but only ever parse ONE bounded object.
        var start = content.IndexOf('{');
        var end   = content.LastIndexOf('}');
        if (start < 0 || end <= start) return false;
        var json = content.AsSpan(start, end - start + 1);
        if (json.Length > MaxJsonChars) return false;

        try
        {
            using var doc = JsonDocument.Parse(json.ToString(), new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            if (!TryString(root, "questionText", MaxQuestionTextChars, out var text)) return false;
            if (!TryString(root, "type", 32, out var type) ||
                !string.Equals(type, TypeName(expectedType), StringComparison.OrdinalIgnoreCase)) return false;
            if (!TryString(root, "correctAnswer", MaxAnswerChars, out var answer)) return false;

            var options = new List<string>();
            if (root.TryGetProperty("options", out var opts) && opts.ValueKind != JsonValueKind.Null)
            {
                if (opts.ValueKind != JsonValueKind.Array || opts.GetArrayLength() > MaxMcqOptions) return false;
                foreach (var o in opts.EnumerateArray())
                {
                    if (o.ValueKind != JsonValueKind.String) return false;
                    var v = Clean(o.GetString(), MaxOptionChars);
                    if (v is null) return false;
                    options.Add(v);
                }
            }

            switch (expectedType)
            {
                case AiDraftQuestionType.Mcq:
                    if (options.Count is < MinMcqOptions or > MaxMcqOptions) return false;
                    if (options.Distinct(StringComparer.OrdinalIgnoreCase).Count() != options.Count) return false;
                    var match = options.Where(o => string.Equals(o, answer, StringComparison.Ordinal)).ToList();
                    if (match.Count != 1) return false;
                    answer = match[0];
                    break;

                case AiDraftQuestionType.TrueFalse:
                    if (options.Count != 0) return false;
                    answer = answer.ToLowerInvariant();
                    if (answer is not ("true" or "false")) return false;
                    break;

                case AiDraftQuestionType.FillInBlank:
                    if (options.Count != 0 || !text.Contains(BlankMarker, StringComparison.Ordinal)) return false;
                    break;

                default:
                    return false;
            }

            question = new ParsedAiQuestion(text, options, answer);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string TypeName(AiDraftQuestionType type) => type switch
    {
        AiDraftQuestionType.Mcq         => "MCQ",
        AiDraftQuestionType.TrueFalse   => "TrueFalse",
        AiDraftQuestionType.FillInBlank => "FillInBlank",
        _ => string.Empty,
    };

    private static bool TryString(JsonElement root, string name, int max, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String) return false;
        var v = Clean(el.GetString(), max);
        if (v is null) return false;
        value = v;
        return true;
    }

    /// <summary>Trims; rejects empty, over-length, or control-character content (newlines/tabs allowed in text).</summary>
    private static string? Clean(string? raw, int max)
    {
        var v = raw?.Trim();
        if (string.IsNullOrEmpty(v) || v.Length > max) return null;
        foreach (var c in v)
        {
            if (char.IsControl(c) && c is not ('\n' or '\r' or '\t')) return null;
            // I2: bidi overrides/embeddings (U+202A-202E) and isolates (U+2066-2069) can visually spoof text. ZWNJ/ZWJ
            // (U+200C/U+200D) and LRM/RLM stay allowed — Arabic shaping needs them.
            if (c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069') return null;
        }
        return v;
    }
}
