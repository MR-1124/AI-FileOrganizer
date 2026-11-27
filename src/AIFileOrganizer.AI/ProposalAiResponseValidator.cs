using System.Text.Json;
using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.AI;

/// <summary>
/// Parsed and untrusted-output-sanitized model proposal before deterministic path-policy validation.
/// </summary>
public sealed record ParsedProposalSuggestion(
    bool IsValidSchema,
    string? RelativeDestinationPath,
    ProposalAction Action,
    string ReasonSummary,
    ProposalConfidence Confidence,
    bool IsAbstained,
    string? AbstentionReason,
    string? SchemaRejectionReason);

/// <summary>
/// Strict validator for untrusted AI JSON proposal responses.
/// Rejects extra properties, forbidden Delete/Overwrite verbs, traversal/rooted/UNC escapes, and unsafe text.
/// </summary>
public static class ProposalAiResponseValidator
{
    private static readonly HashSet<string> AllowedProperties = new(StringComparer.Ordinal)
    {
        "relativeDestinationPath",
        "action",
        "reasonSummary",
        "confidence",
        "isAbstained",
        "abstentionReason"
    };

    public static ParsedProposalSuggestion ParseUntrustedJson(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return Reject("AI response was empty.");
        }

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Reject("AI proposal response must be a JSON object.");
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!AllowedProperties.Contains(prop.Name))
                {
                    return Reject($"Disallowed property '{prop.Name}' in AI proposal response.");
                }
            }

            if (!doc.RootElement.TryGetProperty("action", out var actionEl) || actionEl.ValueKind != JsonValueKind.String)
            {
                return Reject("Missing string 'action' field.");
            }

            var actionRaw = actionEl.GetString()?.Trim() ?? string.Empty;
            ProposalAction action;
            switch (actionRaw)
            {
                case "NoChange":
                    action = ProposalAction.NoChange;
                    break;
                case "Move":
                    action = ProposalAction.Move;
                    break;
                case "Rename":
                    action = ProposalAction.Rename;
                    break;
                case "MoveAndRename":
                    action = ProposalAction.MoveAndRename;
                    break;
                default:
                    return Reject($"Forbidden or unknown action '{actionRaw}'. Only Move, Rename, MoveAndRename, and NoChange are permitted.");
            }

            if (!doc.RootElement.TryGetProperty("confidence", out var confEl) || confEl.ValueKind != JsonValueKind.String)
            {
                return Reject("Missing string 'confidence' field.");
            }

            if (!Enum.TryParse<ProposalConfidence>(confEl.GetString(), ignoreCase: false, out var confidence))
            {
                return Reject("Invalid 'confidence' tier.");
            }

            var isAbstained = doc.RootElement.TryGetProperty("isAbstained", out var absEl)
                && absEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                && absEl.GetBoolean();

            string? relPath = null;
            if (doc.RootElement.TryGetProperty("relativeDestinationPath", out var pathEl))
            {
                if (pathEl.ValueKind == JsonValueKind.String)
                {
                    relPath = pathEl.GetString()?.Trim();
                }
                else if (pathEl.ValueKind != JsonValueKind.Null)
                {
                    return Reject("Invalid 'relativeDestinationPath' field type.");
                }
            }

            var reason = doc.RootElement.TryGetProperty("reasonSummary", out var reasonEl) && reasonEl.ValueKind == JsonValueKind.String
                ? SemanticSignalValidator.SanitizeText(reasonEl.GetString(), 220)
                : "No rationale provided.";

            var abstainReason = doc.RootElement.TryGetProperty("abstentionReason", out var absReasonEl) && absReasonEl.ValueKind == JsonValueKind.String
                ? SemanticSignalValidator.SanitizeText(absReasonEl.GetString(), 180)
                : null;

            if (SemanticSignalValidator.ContainsSuspiciousPathDirective(reason))
            {
                return Reject("AI rationale contained an unsafe path/system directive.");
            }

            if (confidence == ProposalConfidence.Abstain || isAbstained || action == ProposalAction.NoChange)
            {
                return new ParsedProposalSuggestion(
                    IsValidSchema: true,
                    RelativeDestinationPath: null,
                    Action: ProposalAction.NoChange,
                    ReasonSummary: string.IsNullOrWhiteSpace(reason) ? "Abstained due to insufficient evidence." : reason,
                    Confidence: confidence == ProposalConfidence.Abstain ? ProposalConfidence.Abstain : confidence,
                    IsAbstained: true,
                    AbstentionReason: string.IsNullOrWhiteSpace(abstainReason) ? reason : abstainReason,
                    SchemaRejectionReason: null);
            }

            if (string.IsNullOrWhiteSpace(relPath))
            {
                return Reject("Actionable proposal omitted 'relativeDestinationPath'.");
            }

            // Reject absolute/drive-rooted/UNC or traversal hints at schema gate as well as path policy gate.
            if (Path.IsPathRooted(relPath)
                || relPath.StartsWith(@"\\", StringComparison.Ordinal)
                || relPath.StartsWith("//", StringComparison.Ordinal)
                || relPath.Contains(':', StringComparison.Ordinal)
                || relPath.Contains("..", StringComparison.Ordinal))
            {
                return Reject("AI attempted a rooted, UNC, drive-letter, or traversal destination path.");
            }

            return new ParsedProposalSuggestion(
                IsValidSchema: true,
                RelativeDestinationPath: relPath,
                Action: action,
                ReasonSummary: string.IsNullOrWhiteSpace(reason) ? "Suggested by AI analysis." : reason,
                Confidence: confidence,
                IsAbstained: false,
                AbstentionReason: null,
                SchemaRejectionReason: null);
        }
        catch (JsonException)
        {
            return Reject("AI proposal response was not valid JSON.");
        }
    }

    private static ParsedProposalSuggestion Reject(string message) =>
        new(
            IsValidSchema: false,
            RelativeDestinationPath: null,
            Action: ProposalAction.NoChange,
            ReasonSummary: message,
            Confidence: ProposalConfidence.Abstain,
            IsAbstained: true,
            AbstentionReason: message,
            SchemaRejectionReason: message);
}
