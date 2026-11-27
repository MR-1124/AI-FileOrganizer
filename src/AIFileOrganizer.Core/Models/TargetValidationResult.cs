namespace AIFileOrganizer.Core.Models;

/// <summary>
/// Validation outcome for a selected target folder or drive root.
/// </summary>
public enum TargetValidationStatus
{
    Empty = 0,
    Valid = 1,
    NotFound = 2,
    AccessDenied = 3,
    InvalidFormat = 4
}

/// <summary>
/// Result of validating a folder or drive path using directory metadata only.
/// </summary>
public sealed record TargetValidationResult(
    TargetValidationStatus Status,
    string? CanonicalPath,
    string? DriveFormat,
    bool IsDriveRoot,
    bool IsReparsePoint,
    string Message)
{
    public bool IsValid => Status == TargetValidationStatus.Valid;
}
