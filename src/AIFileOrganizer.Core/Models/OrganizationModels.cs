using System.Security.Cryptography;
using System.Text;

namespace AIFileOrganizer.Core.Models;

/// <summary>
/// Non-destructive file actions supported in Phase 6 (v1). Delete and Overwrite are intentionally absent.
/// </summary>
public enum ProposalAction
{
    NoChange = 0,
    Move = 1,
    Rename = 2,
    MoveAndRename = 3
}

/// <summary>
/// Confidence tier recorded on an organization proposal.
/// </summary>
public enum ProposalConfidence
{
    Abstain = 0,
    Low = 1,
    Medium = 2,
    High = 3
}

/// <summary>
/// Deterministic validation outcome from <see cref="Services.ProposalPathPolicyValidator"/>.
/// </summary>
public enum ProposalValidationStatus
{
    Valid = 0,
    Abstained = 1,
    InvalidPath = 2,
    OutOfScope = 3,
    ExcludedDestination = 4,
    AliasedToSource = 5,
    PathTooLong = 6,
    Stale = 7
}

/// <summary>
/// Deterministic conflict categories detected before explicit approval.
/// </summary>
public enum ConflictKind
{
    None = 0,
    ExistingDestination = 1,
    CaseOnlyCollision = 2,
    BatchInternalCollision = 3,
    RenameCycle = 4,
    SourceMissingOrInvalid = 5
}

/// <summary>
/// Non-destructive conflict resolution choices allowed in v1. Overwrite is intentionally absent.
/// </summary>
public enum ConflictResolutionChoice
{
    None = 0,
    Skip = 1,
    KeepBoth = 2
}

/// <summary>
/// Source file state snapshot captured during review and optionally strengthened at approval time
/// with a bounded SHA-256 content hash to detect in-place TOCTOU modifications that preserve size and mtime.
/// </summary>
public sealed record SourceDriftFingerprint(
    long SizeBytes,
    DateTimeOffset ModifiedUtc,
    DateTimeOffset CreatedUtc,
    FileAttributes Attributes,
    bool IsReparsePoint,
    string? ContentSha256 = null,
    string? HashOmittedReason = null)
{
    public bool Matches(SourceDriftFingerprint actual, out string? mismatchReason)
    {
        ArgumentNullException.ThrowIfNull(actual);

        if (actual.IsReparsePoint)
        {
            mismatchReason = "Source became a reparse point or symbolic link after review.";
            return false;
        }

        if (SizeBytes != actual.SizeBytes)
        {
            mismatchReason = $"Source file size changed since review ({SizeBytes} bytes -> {actual.SizeBytes} bytes).";
            return false;
        }

        // Compare ticks normalized to UTC within 1ms tolerance for filesystem timestamp round-trips.
        if (Math.Abs((ModifiedUtc.UtcDateTime - actual.ModifiedUtc.UtcDateTime).Ticks) > TimeSpan.TicksPerMillisecond)
        {
            mismatchReason = $"Source modified timestamp changed since review ({ModifiedUtc:O} -> {actual.ModifiedUtc:O}).";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(ContentSha256)
            && !string.IsNullOrWhiteSpace(actual.ContentSha256)
            && !string.Equals(ContentSha256, actual.ContentSha256, StringComparison.Ordinal))
        {
            mismatchReason = "Source file content SHA-256 digest changed since approval even though size and timestamp matched.";
            return false;
        }

        mismatchReason = null;
        return true;
    }

    public static SourceDriftFingerprint FromScannedFile(ScannedFileRecord item) =>
        new(item.SizeBytes, item.ModifiedUtc, item.CreatedUtc, item.Attributes, item.IsReparsePoint);
}

/// <summary>
/// Single staged organization proposal containing only review/execution metadata and zero raw extracted text.
/// </summary>
public sealed record OrganizationProposal(
    Guid ProposalId,
    Guid PlanId,
    Guid SessionId,
    Guid SourceItemId,
    string SourceCanonicalPath,
    string SourceRelativePath,
    string SourceFileName,
    DeepScanFamily? FileFamily,
    string DestinationRootPath,
    string? ProposedDestinationPath,
    ProposalAction Action,
    string ReasonSummary,
    string EvidenceSummary,
    ProposalConfidence Confidence,
    bool IsAbstained,
    string? AbstentionReason,
    ProposalValidationStatus ValidationStatus,
    string? ValidationMessage,
    ConflictKind ConflictKind,
    string? ConflictMessage,
    ConflictResolutionChoice ConflictResolution,
    string? EffectiveDestinationPath,
    bool IsSelected,
    bool IsUserEdited,
    bool IsStale,
    bool IsCrossVolume,
    SourceDriftFingerprint SourceSnapshot);

/// <summary>
/// Plan-level snapshot persisted in SQLite linking proposals to a scan session and user instruction.
/// </summary>
public sealed record OrganizationPlanRecord(
    Guid PlanId,
    Guid SessionId,
    string SourceRootPath,
    string DestinationRootPath,
    string Instruction,
    string InventoryFingerprint,
    bool IsStale,
    DateTimeOffset CreatedUtc,
    IReadOnlyList<OrganizationProposal> Proposals)
{
    public static string ComputeInventoryFingerprint(
        Guid sessionId,
        string sourceRootPath,
        string destinationRootPath,
        string instruction,
        IReadOnlyList<ScannedFileRecord> items)
    {
        var sb = new StringBuilder();
        sb.Append(sessionId.ToString("D")).Append('|')
            .Append(sourceRootPath.Trim().ToUpperInvariant()).Append('|')
            .Append(destinationRootPath.Trim().ToUpperInvariant()).Append('|')
            .Append(instruction.Trim()).Append('|')
            .Append(items.Count);

        foreach (var item in items.OrderBy(i => i.ItemId))
        {
            sb.Append("||")
                .Append(item.ItemId.ToString("D")).Append(':')
                .Append(item.RelativePath).Append(':')
                .Append(item.SizeBytes).Append(':')
                .Append(item.ModifiedUtc.ToUniversalTime().ToString("O"));
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }
}

/// <summary>
/// Single immutable item bound inside an explicitly confirmed <see cref="ApprovedExecutionPlan"/>.
/// </summary>
public sealed record ApprovedExecutionItem(
    Guid ProposalId,
    Guid SourceItemId,
    string SourceCanonicalPath,
    string DestinationPath,
    ProposalAction Action,
    ConflictResolutionChoice ConflictResolution,
    SourceDriftFingerprint ExpectedSourceSnapshot,
    bool IsCrossVolume);

/// <summary>
/// Immutable execution snapshot produced at explicit confirmation time.
/// Bound by SHA-256 <see cref="PlanDigest"/> so post-confirmation edits or substitutions cannot execute.
/// </summary>
public sealed record ApprovedExecutionPlan(
    Guid ApprovalId,
    Guid PlanId,
    Guid SessionId,
    string SourceRootPath,
    string DestinationRootPath,
    string InventoryFingerprint,
    string PlanDigest,
    DateTimeOffset ApprovedUtc,
    IReadOnlyList<ApprovedExecutionItem> Items);

/// <summary>
/// Lifecycle state of an execution journal entry stored in SQLite.
/// </summary>
public enum OperationExecutionState
{
    IntentPending = 0,
    Succeeded = 1,
    SkippedDrift = 2,
    SkippedConflict = 3,
    SkippedInvalid = 4,
    Failed = 5,
    Undone = 6,
    UndoFailed = 7,
    InterruptedRecovered = 8
}

/// <summary>
/// Persisted audit journal entry recording pre-operation intent, outcome, hashes/snapshots, and undo state.
/// </summary>
public sealed record OperationJournalEntry(
    Guid JournalId,
    Guid ApprovalId,
    Guid PlanId,
    Guid ProposalId,
    string SourceCanonicalPath,
    string IntendedDestinationPath,
    string? ActualDestinationPath,
    ProposalAction Action,
    ConflictResolutionChoice ConflictResolution,
    OperationExecutionState State,
    string? OutcomeMessage,
    SourceDriftFingerprint ExpectedSourceSnapshot,
    SourceDriftFingerprint? DestinationSnapshot,
    string? ContentSha256,
    bool IsCrossVolume,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? CompletedUtc,
    DateTimeOffset? UndoneUtc);

/// <summary>
/// Progress telemetry emitted while applying an <see cref="ApprovedExecutionPlan"/>.
/// </summary>
public sealed record ApplyProgressSnapshot(
    Guid ApprovalId,
    int TotalItems,
    int ProcessedItems,
    int SucceededCount,
    int SkippedCount,
    int FailedCount,
    string CurrentStage,
    string? CurrentSourceFileName);

/// <summary>
/// Honest batch outcome returned after executing an <see cref="ApprovedExecutionPlan"/>.
/// </summary>
public sealed record ApplyExecutionSummary(
    Guid ApprovalId,
    int TotalApprovedCount,
    int SucceededCount,
    int SkippedCount,
    int FailedCount,
    bool WasCancelled,
    string? FailureSummary,
    IReadOnlyList<OperationJournalEntry> Entries)
{
    public bool IsFullSuccess => !WasCancelled && FailedCount == 0 && SkippedCount == 0 && SucceededCount == TotalApprovedCount;
    public bool IsPartialSuccess => SucceededCount > 0 && (FailedCount > 0 || SkippedCount > 0 || WasCancelled);
}

/// <summary>
/// Deterministic assessment of whether a journaled operation can currently be safely undone.
/// </summary>
public sealed record UndoEligibilityResult(
    bool CanUndo,
    string Reason);

/// <summary>
/// Outcome returned by single-item or batch undo.
/// </summary>
public sealed record UndoOperationResult(
    bool Succeeded,
    int RevertedCount,
    int BlockedOrFailedCount,
    string Message,
    IReadOnlyList<OperationJournalEntry> UpdatedEntries);
