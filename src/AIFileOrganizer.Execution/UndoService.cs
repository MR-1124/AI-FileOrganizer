using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;

namespace AIFileOrganizer.Execution;

/// <summary>
/// Evaluates reversal preconditions and executes safe non-overwriting undo of completed journal operations.
/// Blocks undo whenever the destination was externally altered/removed, original path is occupied, or volume is unavailable.
/// </summary>
public sealed class UndoService : IUndoService
{
    private readonly IOrganizationStore _store;
    private readonly IFileTransferEngine _transferEngine;
    private readonly IDiskCollisionProbe _collisionProbe;
    private readonly ExecutionFaultHooks? _faultHooks;

    public UndoService(
        IOrganizationStore store,
        IFileTransferEngine? transferEngine = null,
        IDiskCollisionProbe? collisionProbe = null,
        ExecutionFaultHooks? faultHooks = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _transferEngine = transferEngine ?? new WindowsFileTransferEngine(faultHooks);
        _collisionProbe = collisionProbe ?? new ReadOnlyDiskCollisionProbe();
        _faultHooks = faultHooks;
    }

    public UndoEligibilityResult EvaluateUndoEligibility(OperationJournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (entry.State == OperationExecutionState.Undone)
        {
            return new UndoEligibilityResult(false, "Already undone.");
        }

        if (entry.State != OperationExecutionState.Succeeded || string.IsNullOrWhiteSpace(entry.ActualDestinationPath))
        {
            return new UndoEligibilityResult(false, $"Only succeeded operations can be undone (current state: {entry.State}).");
        }

        if (entry.DestinationSnapshot is null)
        {
            return new UndoEligibilityResult(false, "Destination verification snapshot is missing.");
        }

        var liveDest = WindowsFileTransferEngine.CaptureLiveSnapshot(entry.ActualDestinationPath);
        if (liveDest is null)
        {
            return new UndoEligibilityResult(false, $"Destination file no longer exists at '{entry.ActualDestinationPath}'.");
        }

        if (!entry.DestinationSnapshot.Matches(liveDest, out var destMismatch))
        {
            return new UndoEligibilityResult(false, $"Destination file was modified after apply: {destMismatch}");
        }

        if (!string.IsNullOrWhiteSpace(entry.ContentSha256))
        {
            try
            {
                var currentHash = WindowsFileTransferEngine.ComputeFileSha256(entry.ActualDestinationPath, CancellationToken.None);
                if (!string.Equals(currentHash, entry.ContentSha256, StringComparison.Ordinal))
                {
                    return new UndoEligibilityResult(false, "Destination file content hash changed after cross-volume apply.");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new UndoEligibilityResult(false, $"Unable to read destination file for integrity check: {ex.Message}");
            }
        }

        // Check that original source path is completely unoccupied (overwrite is unconditionally disabled).
        if (_collisionProbe.FileOrDirectoryExists(entry.SourceCanonicalPath)
            || _collisionProbe.TryFindCaseInsensitiveSiblingCollision(entry.SourceCanonicalPath, entry.ActualDestinationPath, out _))
        {
            return new UndoEligibilityResult(false,
                $"Cannot undo safely: original source path is already occupied ('{entry.SourceCanonicalPath}').");
        }

        var isCrossVolume = !_transferEngine.AreSameVolume(entry.ActualDestinationPath, entry.SourceCanonicalPath);
        if (isCrossVolume && !_transferEngine.HasSufficientDestinationSpace(entry.SourceCanonicalPath, liveDest.SizeBytes, out var volError))
        {
            return new UndoEligibilityResult(false, volError ?? "Original volume is unavailable or lacks free space for safe undo.");
        }

        return new UndoEligibilityResult(true,
            isCrossVolume ? "Eligible for verified cross-volume undo." : "Eligible for safe same-volume undo.");
    }

    public async Task<UndoOperationResult> UndoEntryAsync(Guid journalId, CancellationToken cancellationToken = default)
    {
        await _store.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var entry = await _store.GetJournalEntryAsync(journalId, cancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            return new UndoOperationResult(false, 0, 1, "Journal entry not found.", []);
        }

        var updated = await UndoSingleInternalAsync(entry, cancellationToken).ConfigureAwait(false);
        var ok = updated.State == OperationExecutionState.Undone;
        return new UndoOperationResult(
            Succeeded: ok,
            RevertedCount: ok ? 1 : 0,
            BlockedOrFailedCount: ok ? 0 : 1,
            Message: updated.OutcomeMessage ?? (ok ? "Undo succeeded." : "Undo blocked."),
            UpdatedEntries: [updated]);
    }

    public async Task<UndoOperationResult> UndoBatchAsync(Guid approvalId, CancellationToken cancellationToken = default)
    {
        await _store.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var entries = await _store.ListJournalEntriesAsync(approvalId, limit: 5000, cancellationToken).ConfigureAwait(false);

        // Reverse completion order so chained moves undo cleanly in reverse.
        var succeededEntries = entries
            .Where(e => e.State == OperationExecutionState.Succeeded)
            .OrderByDescending(e => e.CompletedUtc ?? e.CreatedUtc)
            .ToList();

        if (succeededEntries.Count == 0)
        {
            return new UndoOperationResult(false, 0, 0, "No reversible succeeded items found in this batch.", []);
        }

        var updatedList = new List<OperationJournalEntry>(succeededEntries.Count);
        var reverted = 0;
        var blocked = 0;

        foreach (var entry in succeededEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var updated = await UndoSingleInternalAsync(entry, cancellationToken).ConfigureAwait(false);
            updatedList.Add(updated);
            if (updated.State == OperationExecutionState.Undone)
            {
                reverted++;
            }
            else
            {
                blocked++;
            }
        }

        var summary = blocked == 0
            ? $"Undid all {reverted} operation(s) safely."
            : $"Undid {reverted} operation(s); {blocked} blocked or failed (original paths preserved).";

        return new UndoOperationResult(blocked == 0 && reverted > 0, reverted, blocked, summary, updatedList);
    }

    private async Task<OperationJournalEntry> UndoSingleInternalAsync(OperationJournalEntry entry, CancellationToken cancellationToken)
    {
        var check = EvaluateUndoEligibility(entry);
        if (!check.CanUndo)
        {
            var blockedUtc = DateTimeOffset.UtcNow;
            await _store.UpdateJournalUndoAsync(entry.JournalId, OperationExecutionState.UndoFailed, check.Reason, blockedUtc, CancellationToken.None)
                .ConfigureAwait(false);
            return entry with { State = OperationExecutionState.UndoFailed, OutcomeMessage = check.Reason, UndoneUtc = blockedUtc };
        }

        var currentDest = entry.ActualDestinationPath!;
        var isCrossVolume = !_transferEngine.AreSameVolume(currentDest, entry.SourceCanonicalPath);

        _faultHooks?.BeforeUndoTransfer?.Invoke(entry);

        var transfer = _transferEngine.ExecuteNonOverwritingTransfer(
            currentDest,
            entry.SourceCanonicalPath,
            isCrossVolume,
            cancellationToken);

        var doneUtc = DateTimeOffset.UtcNow;
        if (!transfer.Succeeded)
        {
            var err = $"Undo failed safely (file left at destination): {transfer.ErrorMessage}";
            await _store.UpdateJournalUndoAsync(entry.JournalId, OperationExecutionState.UndoFailed, err, doneUtc, CancellationToken.None)
                .ConfigureAwait(false);
            return entry with { State = OperationExecutionState.UndoFailed, OutcomeMessage = err, UndoneUtc = doneUtc };
        }

        var okMsg = $"Undone cleanly back to '{entry.SourceCanonicalPath}'.";
        await _store.UpdateJournalUndoAsync(entry.JournalId, OperationExecutionState.Undone, okMsg, doneUtc, CancellationToken.None)
            .ConfigureAwait(false);
        return entry with { State = OperationExecutionState.Undone, OutcomeMessage = okMsg, UndoneUtc = doneUtc };
    }
}
