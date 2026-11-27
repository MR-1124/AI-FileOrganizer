namespace AIFileOrganizer.Core.Models;

/// <summary>
/// Represents the active execution stage of a scan session.
/// </summary>
public enum ScanStage
{
    Initializing = 0,
    Enumerating = 1,
    Inspecting = 2,
    Completed = 3,
    Cancelled = 4,
    Failed = 5
}

/// <summary>
/// Persisted lifecycle status of a scan session.
/// </summary>
public enum ScanSessionStatus
{
    Running = 0,
    Paused = 1,
    Completed = 2,
    Cancelled = 3,
    Failed = 4
}

/// <summary>
/// Typed outcome for content sniffing and deep extraction of a scanned file.
/// </summary>
public enum ExtractionStatus
{
    NotRequested = 0,
    Success = 1,
    Partial = 2,
    Unsupported = 3,
    Encrypted = 4,
    Corrupt = 5,
    Timeout = 6,
    AccessDenied = 7,
    Cancelled = 8,
    Error = 9
}

/// <summary>
/// Persisted metadata summary of a scan session.
/// </summary>
public sealed record ScanSessionRecord(
    Guid SessionId,
    string RootPath,
    ScanMode Mode,
    IReadOnlyList<ExclusionRule> Exclusions,
    IReadOnlyList<DeepScanFamily> EnabledFamilies,
    ScanSessionStatus Status,
    ScanStage Stage,
    long DiscoveredCount,
    long ProcessedCount,
    long SkippedCount,
    long ErrorCount,
    DateTimeOffset StartedUtc,
    DateTimeOffset? CompletedUtc,
    string? ErrorMessage);

/// <summary>
/// Persisted file-inventory row containing metadata and safe structural extraction status only.
/// Never stores extracted text bodies, raw file bytes, or GPS coordinates.
/// Note: Size, timestamps, and attributes help detect drift later, but do not alone prove content identity.
/// </summary>
public sealed record ScannedFileRecord(
    Guid ItemId,
    Guid SessionId,
    string RelativePath,
    string CanonicalPath,
    string FileName,
    string Extension,
    long SizeBytes,
    DateTimeOffset CreatedUtc,
    DateTimeOffset ModifiedUtc,
    FileAttributes Attributes,
    bool IsReparsePoint,
    DeepScanFamily? DetectedFamily,
    ExtractionStatus ExtractionStatus,
    string? SafeMetadataJson,
    string? StatusReason);

/// <summary>
/// Progress snapshot emitted during scanning.
/// When <see cref="IsTotalKnown"/> is false, UI must render an indeterminate progress indicator without an ETA.
/// </summary>
public sealed record ScanProgressSnapshot(
    Guid SessionId,
    ScanStage Stage,
    ScanSessionStatus Status,
    bool IsTotalKnown,
    long DiscoveredCount,
    long ProcessedCount,
    long SkippedCount,
    long ErrorCount,
    string? CurrentRelativePath);

/// <summary>
/// Final summary returned when a scan run finishes or is cancelled.
/// </summary>
public sealed record ScanRunResult(
    ScanSessionRecord Session,
    bool WasCancelled,
    string? ErrorMessage = null);
