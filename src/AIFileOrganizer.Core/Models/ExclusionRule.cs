namespace AIFileOrganizer.Core.Models;

/// <summary>
/// Classifies the origin and behavior of an exclusion rule.
/// </summary>
public enum ExclusionKind
{
    SystemDirectory = 0,
    FileAttribute = 1,
    ReparsePoint = 2,
    WorkspaceNoise = 3,
    CustomPathOrGlob = 4
}

/// <summary>
/// Represents a visible, toggleable exclusion rule applied during scan configuration.
/// </summary>
public sealed record ExclusionRule(
    Guid Id,
    string Pattern,
    ExclusionKind Kind,
    string Description,
    bool IsDefault,
    bool IsEnabled);
