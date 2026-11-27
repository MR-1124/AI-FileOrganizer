namespace AIFileOrganizer.Core.Models;

/// <summary>
/// Immutable snapshot of the user's configured scan scope (configuration only; no execution in Phase 2).
/// </summary>
public sealed record ScanConfiguration(
    string? TargetPath,
    ScanMode Mode,
    IReadOnlyList<DeepScanFamily> EnabledFamilies,
    bool EnableVisionAnalysis,
    IReadOnlyList<ExclusionRule> ActiveExclusions);
