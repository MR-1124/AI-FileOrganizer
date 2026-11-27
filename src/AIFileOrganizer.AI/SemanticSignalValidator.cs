using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AIFileOrganizer.AI;

/// <summary>
/// Validates and sanitizes untrusted AI JSON responses against the Phase 4 semantic-signal schema.
/// Enforces strict field presence, lengths, counts, and rejects unexpected path/action directives.
/// </summary>
public static partial class SemanticSignalValidator
{
    public const int MaxDescriptionLength = 240;
    public const int MaxCategoryLength = 64;
    public const int MaxTopicCount = 5;
    public const int MaxTopicLength = 40;
    public const int MaxAbstentionReasonLength = 160;

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 16
    };

    private static readonly HashSet<string> AllowedProperties = new(StringComparer.Ordinal)
    {
        "shortDescription",
        "detectedCategory",
        "topicLabels",
        "confidence",
        "isAbstained",
        "abstentionReason"
    };

    public static AIAnalysisResponse ParseAndValidate(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new AIAnalysisResponse(
                IsSuccess: false,
                ErrorKind: AIProviderErrorKind.InvalidResponse,
                Signal: null,
                ErrorMessage: "Model returned an empty response.");
        }

        try
        {
            using var doc = JsonDocument.Parse(rawJson, JsonOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Invalid("Model output must be a JSON object.");
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!AllowedProperties.Contains(prop.Name))
                {
                    return Invalid($"Unexpected property '{prop.Name}' in model response.");
                }
            }

            if (!doc.RootElement.TryGetProperty("shortDescription", out var descElem)
                || descElem.ValueKind != JsonValueKind.String)
            {
                return Invalid("Missing required string property 'shortDescription'.");
            }

            if (!doc.RootElement.TryGetProperty("confidence", out var confElem)
                || confElem.ValueKind != JsonValueKind.String
                || !Enum.TryParse<AnalysisConfidence>(confElem.GetString(), ignoreCase: true, out var confidence))
            {
                return Invalid("Missing or invalid 'confidence' value.");
            }

            if (!doc.RootElement.TryGetProperty("isAbstained", out var abstainElem)
                || abstainElem.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return Invalid("Missing required boolean 'isAbstained'.");
            }

            bool isAbstained = abstainElem.GetBoolean();
            if (confidence == AnalysisConfidence.Abstain)
            {
                isAbstained = true;
            }

            var shortDescription = SanitizeText(descElem.GetString(), MaxDescriptionLength);
            if (!isAbstained && string.IsNullOrWhiteSpace(shortDescription))
            {
                return Invalid("Non-abstained response must include a non-empty 'shortDescription'.");
            }

            if (ContainsSuspiciousPathDirective(shortDescription))
            {
                return Invalid("Model output contained disallowed filesystem path or command directive.");
            }

            string? category = null;
            if (doc.RootElement.TryGetProperty("detectedCategory", out var catElem)
                && catElem.ValueKind == JsonValueKind.String)
            {
                var cleanedCat = SanitizeText(catElem.GetString(), MaxCategoryLength);
                if (!string.IsNullOrWhiteSpace(cleanedCat))
                {
                    if (ContainsSuspiciousPathDirective(cleanedCat))
                    {
                        return Invalid("Category field contained disallowed path characters.");
                    }
                    category = cleanedCat;
                }
            }

            var labels = new List<string>();
            if (doc.RootElement.TryGetProperty("topicLabels", out var labelsElem))
            {
                if (labelsElem.ValueKind != JsonValueKind.Array)
                {
                    return Invalid("'topicLabels' must be an array of strings.");
                }

                foreach (var item in labelsElem.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                    {
                        return Invalid("'topicLabels' items must be strings.");
                    }

                    var label = SanitizeText(item.GetString(), MaxTopicLength);
                    if (string.IsNullOrWhiteSpace(label))
                    {
                        continue;
                    }

                    if (ContainsSuspiciousPathDirective(label))
                    {
                        return Invalid("Topic label contained disallowed path characters.");
                    }

                    if (!labels.Contains(label, StringComparer.OrdinalIgnoreCase))
                    {
                        labels.Add(label);
                        if (labels.Count >= MaxTopicCount)
                        {
                            break;
                        }
                    }
                }
            }

            string? abstentionReason = null;
            if (doc.RootElement.TryGetProperty("abstentionReason", out var reasonElem)
                && reasonElem.ValueKind == JsonValueKind.String)
            {
                var cleanedReason = SanitizeText(reasonElem.GetString(), MaxAbstentionReasonLength);
                if (!string.IsNullOrWhiteSpace(cleanedReason))
                {
                    abstentionReason = cleanedReason;
                }
            }

            if (isAbstained && string.IsNullOrWhiteSpace(shortDescription))
            {
                shortDescription = abstentionReason ?? "Insufficient evidence to classify file.";
            }

            var signal = new FileSemanticSignal(
                ShortDescription: shortDescription,
                DetectedCategory: category,
                TopicLabels: labels,
                Confidence: confidence,
                IsAbstained: isAbstained,
                AbstentionReason: abstentionReason);

            return new AIAnalysisResponse(true, AIProviderErrorKind.None, signal, null);
        }
        catch (JsonException ex)
        {
            return Invalid($"Malformed JSON from model: {ex.Message}");
        }
    }

    public static string SanitizeText(string? input, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(input) || maxLength <= 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(input.Length, maxLength));
        foreach (var ch in input)
        {
            if (sb.Length >= maxLength)
            {
                break;
            }

            if (ch < 0x20 && ch is not ('\n' or '\r' or '\t')) continue;
            if (ch == 0x7F || (ch is >= '\u0080' and <= '\u009F')) continue;
            if (ch is (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069')) continue;

            sb.Append(ch);
        }

        return sb.ToString().Trim();
    }

    internal static bool ContainsSuspiciousPathDirective(string text)
    {
        return WindowsDriveOrUncRegex().IsMatch(text) || text.Contains("..\\", StringComparison.Ordinal) || text.Contains("../", StringComparison.Ordinal);
    }

    private static AIAnalysisResponse Invalid(string message) =>
        new(false, AIProviderErrorKind.InvalidResponse, null, message);

    [GeneratedRegex(@"([A-Za-z]:\\|\\\\[A-Za-z0-9_.-]+\\)")]
    private static partial Regex WindowsDriveOrUncRegex();
}
