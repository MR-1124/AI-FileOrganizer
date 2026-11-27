namespace AIFileOrganizer.ViewModels;

/// <summary>
/// Describes a planned workflow view that is intentionally gated in Phase 2.
/// </summary>
public sealed record StagePlaceholderInfo(
    string PageTitle,
    string PhaseLabel,
    string Summary,
    IReadOnlyList<string> PlannedCapabilities,
    string SafetyReminder);

public static class StagePlaceholderCatalog
{
    public static StagePlaceholderInfo Organize { get; } = new(
        PageTitle: "Organize & Prompt",
        PhaseLabel: "Planned for Phases 4–5",
        Summary: "Describe how you want your scanned inventory organized using local AI (Ollama / Gemma 4 E4B) or opt-in cloud providers with explicit data disclosure.",
        PlannedCapabilities:
        [
            "Summarize scanned file counts and deep-extraction eligibility.",
            "Enter plain-language organization instructions or choose starter templates.",
            "Enforce Local-Only mode or present a Pre-Send Cloud Disclosure dialog before transmitting any data.",
            "Generate strict JSON-schema proposals validated against path-policy rules."
        ],
        SafetyReminder: "AI providers never receive filesystem tools and cannot move, rename, or delete files.");

    public static StagePlaceholderInfo Review { get; } = new(
        PageTitle: "Review & Apply",
        PhaseLabel: "Planned for Phase 6",
        Summary: "Inspect every proposed destination, rationale, confidence score, and collision warning in a split-pane workbench before explicitly approving changes.",
        PlannedCapabilities:
        [
            "Filter proposals by action, confidence, abstention, or conflict.",
            "Edit proposed destination paths inline with live path-policy revalidation.",
            "Resolve destination collisions non-destructively (Skip or Keep Both — no overwrite in v1).",
            "Require an explicit Final Approval confirmation before running TOCTOU-revalidated moves."
        ],
        SafetyReminder: "No file on disk is modified until you explicitly approve a validated selection.");

    public static StagePlaceholderInfo History { get; } = new(
        PageTitle: "History & Undo",
        PhaseLabel: "Planned for Phase 6",
        Summary: "Review completed batches, per-file results, and execute safe-only reversals from the local SQLite operation journal.",
        PlannedCapabilities:
        [
            "Inspect per-operation status (Succeeded, Skipped, Failed) and drift reasons.",
            "Undo eligible moves where destination and original path preconditions remain intact.",
            "Surface clear explanations when cross-volume moves or external edits restrict undo."
        ],
        SafetyReminder: "Phase 2 contains no file execution or journaling engine.");
}
