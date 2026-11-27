using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;

namespace AIFileOrganizer.Execution;

/// <summary>
/// Reconciles incomplete <see cref="OperationExecutionState.IntentPending"/> journal entries left by process termination
/// or crash. Strictly non-destructive: never retries moves blindly, never deletes sources, and never overwrites files.
/// Cleans only orphaned temporary `.afo-stage-*.part` staging files when the original source file is confirmed intact.
/// </summary>
public sealed class JournalRecoveryService : IJournalRecoveryService
{
    private readonly IOrganizationStore _store;

    public JournalRecoveryService(IOrganizationStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public async Task<IReadOnlyList<OperationJournalEntry>> RecoverIncompleteIntentsAsync(
        CancellationToken cancellationToken = default)
    {
        await _store.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var pending = await _store.ListIncompleteIntentEntriesAsync(cancellationToken).ConfigureAwait(false);
        if (pending.Count == 0)
        {
            return [];
        }

        var recovered = new List<OperationJournalEntry>(pending.Count);
        foreach (var entry in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            recovered.Add(await ReconcileSingleIntentAsync(entry).ConfigureAwait(false));
        }

        return recovered;
    }

    private async Task<OperationJournalEntry> ReconcileSingleIntentAsync(OperationJournalEntry entry)
    {
        var srcExists = File.Exists(entry.SourceCanonicalPath);
        var dstExists = File.Exists(entry.IntendedDestinationPath);
        var destDir = Path.GetDirectoryName(entry.IntendedDestinationPath);
        var now = DateTimeOffset.UtcNow;

        if (srcExists && !dstExists)
        {
            // Transfer never promoted to destination; safe to remove orphaned incomplete staging files if any.
            var cleanedStaging = TryCleanupOrphanedStagingFiles(destDir);
            var msg = cleanedStaging > 0
                ? $"Recovered from interruption prior to promote: source file remains intact; removed {cleanedStaging} orphaned staging temp file(s)."
                : "Recovered from interruption prior to file move: source file remains safely intact.";

            await _store.UpdateJournalOutcomeAsync(
                entry.JournalId,
                OperationExecutionState.InterruptedRecovered,
                actualDestinationPath: null,
                outcomeMessage: msg,
                destinationSnapshot: null,
                contentSha256: null,
                completedUtc: now,
                CancellationToken.None).ConfigureAwait(false);

            return entry with
            {
                State = OperationExecutionState.InterruptedRecovered,
                OutcomeMessage = msg,
                CompletedUtc = now
            };
        }

        if (!srcExists && dstExists)
        {
            // Crash occurred after promote/move and before journal outcome completion.
            var destSnap = WindowsFileTransferEngine.CaptureLiveSnapshot(entry.IntendedDestinationPath);
            var msg = "Recovered from interruption: file exists at intended destination while source is absent. Verify before acting (undo requires user verification).";

            await _store.UpdateJournalOutcomeAsync(
                entry.JournalId,
                OperationExecutionState.InterruptedRecovered,
                actualDestinationPath: entry.IntendedDestinationPath,
                outcomeMessage: msg,
                destinationSnapshot: destSnap,
                contentSha256: null,
                completedUtc: now,
                CancellationToken.None).ConfigureAwait(false);

            return entry with
            {
                State = OperationExecutionState.InterruptedRecovered,
                ActualDestinationPath = entry.IntendedDestinationPath,
                DestinationSnapshot = destSnap,
                OutcomeMessage = msg,
                CompletedUtc = now
            };
        }

        if (srcExists && dstExists)
        {
            var msg = "Recovered from interruption: both source and intended destination exist (partial cross-volume step or pre-existing file). No automatic deletion or overwrite performed.";
            await _store.UpdateJournalOutcomeAsync(
                entry.JournalId,
                OperationExecutionState.InterruptedRecovered,
                actualDestinationPath: null,
                outcomeMessage: msg,
                destinationSnapshot: null,
                contentSha256: null,
                completedUtc: now,
                CancellationToken.None).ConfigureAwait(false);

            return entry with
            {
                State = OperationExecutionState.InterruptedRecovered,
                OutcomeMessage = msg,
                CompletedUtc = now
            };
        }

        var missingMsg = "Recovered from interruption: neither source nor intended destination was found on disk.";
        await _store.UpdateJournalOutcomeAsync(
            entry.JournalId,
            OperationExecutionState.Failed,
            actualDestinationPath: null,
            outcomeMessage: missingMsg,
            destinationSnapshot: null,
            contentSha256: null,
            completedUtc: now,
            CancellationToken.None).ConfigureAwait(false);

        return entry with
        {
            State = OperationExecutionState.Failed,
            OutcomeMessage = missingMsg,
            CompletedUtc = now
        };
    }

    private static int TryCleanupOrphanedStagingFiles(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return 0;
        }

        var count = 0;
        try
        {
            foreach (var partFile in Directory.EnumerateFiles(directoryPath, ".afo-stage-*.part", SearchOption.TopDirectoryOnly))
            {
                File.Delete(partFile);
                count++;
            }
        }
        catch
        {
            // Best-effort cleanup of our own incomplete staging files only.
        }

        return count;
    }
}
