using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;

namespace AIFileOrganizer.Execution;

/// <summary>
/// The sole production component authorized to move or rename user-selected files.
/// Enforces immutable SHA-256 <see cref="ApprovedExecutionPlan"/> verification, pre-operation TOCTOU revalidation
/// (source existence, containment, exclusions, drift check, destination policy, collision check), unconditional no-overwrite,
/// SQLite intent-before / outcome-after journaling, and honest partial-batch reporting.
/// </summary>
public sealed class FileExecutionService : IFileExecutionService
{
    private readonly IOrganizationStore _store;
    private readonly IFileTransferEngine _transferEngine;
    private readonly IDiskCollisionProbe _collisionProbe;
    private readonly ConflictAnalysisService _conflictService;
    private readonly ExecutionFaultHooks? _faultHooks;
    private readonly SemaphoreSlim _executionLock = new(1, 1);

    public FileExecutionService(
        IOrganizationStore store,
        IFileTransferEngine? transferEngine = null,
        IDiskCollisionProbe? collisionProbe = null,
        ExecutionFaultHooks? faultHooks = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _transferEngine = transferEngine ?? new WindowsFileTransferEngine(faultHooks);
        _collisionProbe = collisionProbe ?? new ReadOnlyDiskCollisionProbe();
        _conflictService = new ConflictAnalysisService(_collisionProbe);
        _faultHooks = faultHooks;
    }

    public async Task<ApplyExecutionSummary> ApplyAsync(
        ApprovedExecutionPlan approvedPlan,
        IReadOnlyList<ExclusionRule>? activeExclusions = null,
        IProgress<ApplyProgressSnapshot>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(approvedPlan);

        if (!ApprovalPlanBuilder.VerifyDigest(approvedPlan))
        {
            throw new InvalidOperationException(
                "Approved execution plan digest verification failed. Execution refused to prevent tampering or stale substitution.");
        }

        if (approvedPlan.Items.Count == 0)
        {
            throw new InvalidOperationException("Approved execution plan contains zero items.");
        }

        await _executionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _store.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

            var exclusions = activeExclusions ?? [];
            var exclusionEvaluator = new ExclusionRuleEvaluator(exclusions);
            var isDestinationExcluded = exclusionEvaluator.CreateDestinationPredicate();

            var journalEntries = new List<OperationJournalEntry>(approvedPlan.Items.Count);
            var succeeded = 0;
            var skipped = 0;
            var failed = 0;
            var wasCancelled = false;
            var total = approvedPlan.Items.Count;

            for (var i = 0; i < total; i++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    wasCancelled = true;
                    break;
                }

                var item = approvedPlan.Items[i];
                var sourceFileName = Path.GetFileName(item.SourceCanonicalPath);

                progress?.Report(new ApplyProgressSnapshot(
                    approvedPlan.ApprovalId, total, i, succeeded, skipped, failed,
                    "Revalidating & Journaling Intent", sourceFileName));

                var intentEntry = new OperationJournalEntry(
                    JournalId: Guid.NewGuid(),
                    ApprovalId: approvedPlan.ApprovalId,
                    PlanId: approvedPlan.PlanId,
                    ProposalId: item.ProposalId,
                    SourceCanonicalPath: item.SourceCanonicalPath,
                    IntendedDestinationPath: item.DestinationPath,
                    ActualDestinationPath: null,
                    Action: item.Action,
                    ConflictResolution: item.ConflictResolution,
                    State: OperationExecutionState.IntentPending,
                    OutcomeMessage: "Execution intent logged prior to filesystem checks.",
                    ExpectedSourceSnapshot: item.ExpectedSourceSnapshot,
                    DestinationSnapshot: null,
                    ContentSha256: null,
                    IsCrossVolume: item.IsCrossVolume,
                    CreatedUtc: DateTimeOffset.UtcNow,
                    CompletedUtc: null,
                    UndoneUtc: null);

                _faultHooks?.BeforeIntentPersist?.Invoke(item);
                await _store.InsertJournalIntentAsync(intentEntry, CancellationToken.None).ConfigureAwait(false);
                _faultHooks?.AfterIntentPersistBeforeTransfer?.Invoke(intentEntry);

                var completed = await ExecuteSingleItemAsync(
                    approvedPlan,
                    item,
                    intentEntry,
                    exclusionEvaluator,
                    isDestinationExcluded,
                    cancellationToken).ConfigureAwait(false);

                journalEntries.Add(completed);

                switch (completed.State)
                {
                    case OperationExecutionState.Succeeded:
                        succeeded++;
                        break;
                    case OperationExecutionState.SkippedDrift:
                    case OperationExecutionState.SkippedConflict:
                    case OperationExecutionState.SkippedInvalid:
                        skipped++;
                        break;
                    case OperationExecutionState.Failed:
                        failed++;
                        break;
                }

                progress?.Report(new ApplyProgressSnapshot(
                    approvedPlan.ApprovalId, total, i + 1, succeeded, skipped, failed,
                    completed.State.ToString(), sourceFileName));
            }

            string? failureSummary = null;
            if (wasCancelled)
            {
                failureSummary = $"Apply cancelled after {succeeded} succeeded, {skipped} skipped, {failed} failed out of {total}.";
            }
            else if (failed > 0 || skipped > 0)
            {
                failureSummary = $"{succeeded} succeeded, {skipped} skipped, {failed} failed out of {total} approved items.";
            }

            return new ApplyExecutionSummary(
                ApprovalId: approvedPlan.ApprovalId,
                TotalApprovedCount: total,
                SucceededCount: succeeded,
                SkippedCount: skipped,
                FailedCount: failed,
                WasCancelled: wasCancelled,
                FailureSummary: failureSummary,
                Entries: journalEntries);
        }
        finally
        {
            _executionLock.Release();
        }
    }

    private async Task<OperationJournalEntry> ExecuteSingleItemAsync(
        ApprovedExecutionPlan plan,
        ApprovedExecutionItem item,
        OperationJournalEntry intentEntry,
        ExclusionRuleEvaluator exclusionEvaluator,
        Func<string, string, bool> isDestinationExcluded,
        CancellationToken cancellationToken)
    {
        if (item.ConflictResolution == ConflictResolutionChoice.Skip || item.Action == ProposalAction.NoChange)
        {
            return await CompleteOutcomeAsync(
                intentEntry,
                OperationExecutionState.SkippedConflict,
                actualDest: null,
                outcomeMessage: "Skipped per approved non-destructive conflict resolution.",
                destSnapshot: null,
                sha256: null).ConfigureAwait(false);
        }

        // 1. Pre-apply source revalidation (existence, containment, exclusions, reparse, TOCTOU drift check).
        string normalizedSource;
        try
        {
            normalizedSource = Path.GetFullPath(item.SourceCanonicalPath);
        }
        catch (Exception ex)
        {
            return await CompleteOutcomeAsync(
                intentEntry,
                OperationExecutionState.SkippedInvalid,
                null, $"Invalid source path: {ex.Message}", null, null).ConfigureAwait(false);
        }

        if (!ProposalPathPolicyValidator.IsWithinRoot(
            normalizedSource,
            ProposalPathPolicyValidator.NormalizeRootPath(plan.SourceRootPath)))
        {
            return await CompleteOutcomeAsync(
                intentEntry,
                OperationExecutionState.SkippedInvalid,
                null, "Source file is outside the approved scan root.", null, null).ConfigureAwait(false);
        }

        var liveSourceSnap = WindowsFileTransferEngine.CaptureLiveSnapshot(normalizedSource);
        if (liveSourceSnap is null)
        {
            return await CompleteOutcomeAsync(
                intentEntry,
                OperationExecutionState.SkippedDrift,
                null, "Source file no longer exists on disk.", null, null).ConfigureAwait(false);
        }

        var relSource = Path.GetRelativePath(plan.SourceRootPath, normalizedSource);
        if (exclusionEvaluator.ShouldExclude(
            normalizedSource,
            relSource,
            Path.GetFileName(normalizedSource),
            liveSourceSnap.Attributes,
            isDirectory: false,
            out var exclReason))
        {
            return await CompleteOutcomeAsync(
                intentEntry,
                OperationExecutionState.SkippedInvalid,
                null, $"Source excluded by safety policy: {exclReason}", null, null).ConfigureAwait(false);
        }

        if (!item.ExpectedSourceSnapshot.Matches(liveSourceSnap, out var driftReason))
        {
            return await CompleteOutcomeAsync(
                intentEntry,
                OperationExecutionState.SkippedDrift,
                null, $"Pre-apply drift detected: {driftReason}", null, null).ConfigureAwait(false);
        }

        // If approval sealed a SHA-256 content hash, verify live source bytes right before moving so
        // in-place edits or swaps that preserved size and ModifiedUtc are caught cleanly.
        if (!string.IsNullOrWhiteSpace(item.ExpectedSourceSnapshot.ContentSha256))
        {
            string liveSha256;
            try
            {
                liveSha256 = WindowsFileTransferEngine.ComputeFileSha256(normalizedSource, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return await CompleteOutcomeAsync(
                    intentEntry,
                    OperationExecutionState.SkippedDrift,
                    null, $"Unable to read source for pre-apply SHA-256 verification: {ex.Message}", null, null).ConfigureAwait(false);
            }

            liveSourceSnap = liveSourceSnap with { ContentSha256 = liveSha256 };
            if (!item.ExpectedSourceSnapshot.Matches(liveSourceSnap, out var hashDriftReason))
            {
                return await CompleteOutcomeAsync(
                    intentEntry,
                    OperationExecutionState.SkippedDrift,
                    null, $"Pre-apply drift detected: {hashDriftReason}", null, null).ConfigureAwait(false);
            }
        }

        // 2. Pre-apply destination path-policy & collision revalidation.
        var pathCheck = ProposalPathPolicyValidator.ValidateProposedPath(
            normalizedSource,
            plan.DestinationRootPath,
            item.DestinationPath,
            isDestinationExcluded);

        if (!pathCheck.IsValid || string.IsNullOrWhiteSpace(pathCheck.NormalizedDestinationPath))
        {
            return await CompleteOutcomeAsync(
                intentEntry,
                OperationExecutionState.SkippedInvalid,
                null, $"Pre-apply destination validation failed: {pathCheck.Message}", null, null).ConfigureAwait(false);
        }

        var finalDest = pathCheck.NormalizedDestinationPath;

        // Re-verify live collision right before moving (handles files created between Review and Apply!).
        if (_collisionProbe.FileOrDirectoryExists(finalDest)
            || _collisionProbe.TryFindCaseInsensitiveSiblingCollision(finalDest, normalizedSource, out _))
        {
            if (item.ConflictResolution == ConflictResolutionChoice.KeepBoth)
            {
                if (_conflictService.TryComputeKeepBothPath(
                    normalizedSource,
                    plan.DestinationRootPath,
                    finalDest,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    isDestinationExcluded,
                    ProposalPathPolicyValidator.DefaultMaxPathLength,
                    out var freshUnique,
                    out var keepErr))
                {
                    finalDest = freshUnique;
                }
                else
                {
                    return await CompleteOutcomeAsync(
                        intentEntry,
                        OperationExecutionState.SkippedConflict,
                        null, keepErr ?? "Unable to allocate collision-free Keep Both path before apply.", null, null).ConfigureAwait(false);
                }
            }
            else
            {
                return await CompleteOutcomeAsync(
                    intentEntry,
                    OperationExecutionState.SkippedConflict,
                    null,
                    $"Pre-apply collision detected at '{finalDest}'. Overwrite is unconditionally disabled.",
                    null, null).ConfigureAwait(false);
            }
        }

        // 3. Verify live cross-volume condition and destination volume readiness.
        var liveCrossVolume = !_transferEngine.AreSameVolume(normalizedSource, finalDest);
        if (liveCrossVolume && !_transferEngine.HasSufficientDestinationSpace(finalDest, liveSourceSnap.SizeBytes, out var spaceReason))
        {
            return await CompleteOutcomeAsync(
                intentEntry,
                OperationExecutionState.Failed,
                null, spaceReason ?? "Cross-volume destination volume is unavailable or lacks free space.", null, null).ConfigureAwait(false);
        }

        // 4. Execute non-overwriting transfer.
        var outcome = _transferEngine.ExecuteNonOverwritingTransfer(
            normalizedSource,
            finalDest,
            liveCrossVolume,
            cancellationToken);

        _faultHooks?.AfterTransferBeforeOutcomePersist?.Invoke(intentEntry);

        if (!outcome.Succeeded)
        {
            return await CompleteOutcomeAsync(
                intentEntry,
                OperationExecutionState.Failed,
                null,
                outcome.ErrorMessage ?? "File transfer failed.",
                outcome.DestinationSnapshot,
                outcome.ContentSha256).ConfigureAwait(false);
        }

        return await CompleteOutcomeAsync(
            intentEntry,
            OperationExecutionState.Succeeded,
            actualDest: finalDest,
            outcomeMessage: liveCrossVolume
                ? $"Cross-volume move succeeded with SHA-256 verification ({outcome.ContentSha256?[..12]}...)."
                : "Move/rename completed safely.",
            destSnapshot: outcome.DestinationSnapshot,
            sha256: outcome.ContentSha256).ConfigureAwait(false);
    }

    private async Task<OperationJournalEntry> CompleteOutcomeAsync(
        OperationJournalEntry intent,
        OperationExecutionState state,
        string? actualDest,
        string outcomeMessage,
        SourceDriftFingerprint? destSnapshot,
        string? sha256)
    {
        var completedUtc = DateTimeOffset.UtcNow;
        await _store.UpdateJournalOutcomeAsync(
            intent.JournalId,
            state,
            actualDest,
            outcomeMessage,
            destSnapshot,
            sha256,
            completedUtc,
            CancellationToken.None).ConfigureAwait(false);

        return intent with
        {
            State = state,
            ActualDestinationPath = actualDest,
            OutcomeMessage = outcomeMessage,
            DestinationSnapshot = destSnapshot,
            ContentSha256 = sha256 ?? intent.ContentSha256,
            CompletedUtc = completedUtc
        };
    }
}
