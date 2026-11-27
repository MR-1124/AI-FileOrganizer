using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.Core.Services;

/// <summary>
/// Persistence contract for staged organization plans, proposals, and the operation execution journal.
/// Stores strictly metadata, sanitized rationales, and filesystem operation audit records — never raw file text or keys.
/// </summary>
public interface IOrganizationStore
{
    Task EnsureInitializedAsync(CancellationToken cancellationToken = default);

    Task SavePlanAsync(OrganizationPlanRecord plan, CancellationToken cancellationToken = default);

    Task<OrganizationPlanRecord?> GetLatestPlanForSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);

    Task<OrganizationPlanRecord?> GetPlanAsync(Guid planId, CancellationToken cancellationToken = default);

    Task MarkPlansStaleForSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);

    Task UpdateProposalsAsync(Guid planId, IReadOnlyList<OrganizationProposal> proposals, CancellationToken cancellationToken = default);

    Task InsertJournalIntentAsync(OperationJournalEntry entry, CancellationToken cancellationToken = default);

    Task UpdateJournalOutcomeAsync(
        Guid journalId,
        OperationExecutionState state,
        string? actualDestinationPath,
        string? outcomeMessage,
        SourceDriftFingerprint? destinationSnapshot,
        string? contentSha256,
        DateTimeOffset completedUtc,
        CancellationToken cancellationToken = default);

    Task UpdateJournalUndoAsync(
        Guid journalId,
        OperationExecutionState state,
        string? outcomeMessage,
        DateTimeOffset undoneUtc,
        CancellationToken cancellationToken = default);

    Task<OperationJournalEntry?> GetJournalEntryAsync(Guid journalId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OperationJournalEntry>> ListJournalEntriesAsync(
        Guid? approvalId = null,
        int limit = 200,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OperationJournalEntry>> ListIncompleteIntentEntriesAsync(
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Reconciles any incomplete <see cref="OperationExecutionState.IntentPending"/> journal entries left by an
/// unexpected interruption on startup or History open. Never retries moves blindly or overwrites files.
/// </summary>
public interface IJournalRecoveryService
{
    Task<IReadOnlyList<OperationJournalEntry>> RecoverIncompleteIntentsAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Dedicated execution engine — the ONLY component permitted to modify user-selected files on disk.
/// Must require a verified immutable <see cref="ApprovedExecutionPlan"/>, revalidate source and destination immediately
/// before each operation, journal intent and outcomes in SQLite, and never overwrite or delete user files.
/// </summary>
public interface IFileExecutionService
{
    Task<ApplyExecutionSummary> ApplyAsync(
        ApprovedExecutionPlan approvedPlan,
        IReadOnlyList<ExclusionRule>? activeExclusions = null,
        IProgress<ApplyProgressSnapshot>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Evaluates and executes safe reversal of previously applied journal operations.
/// Never overwrites an occupied original path or silently reverses externally altered destinations.
/// </summary>
public interface IUndoService
{
    UndoEligibilityResult EvaluateUndoEligibility(OperationJournalEntry entry);

    Task<UndoOperationResult> UndoEntryAsync(Guid journalId, CancellationToken cancellationToken = default);

    Task<UndoOperationResult> UndoBatchAsync(Guid approvalId, CancellationToken cancellationToken = default);
}
