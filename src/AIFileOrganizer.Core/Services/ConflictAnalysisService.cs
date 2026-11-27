using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.Core.Services;

/// <summary>
/// Read-only filesystem collision probe used by <see cref="ConflictAnalysisService"/>.
/// </summary>
public interface IDiskCollisionProbe
{
    bool FileOrDirectoryExists(string fullPath);

    bool TryFindCaseInsensitiveSiblingCollision(
        string targetPath,
        string? excludeSourcePath,
        out string? existingEntryPath);
}

/// <summary>
/// Strictly read-only disk probe inspecting existing targets and case-insensitive sibling collisions.
/// </summary>
public sealed class ReadOnlyDiskCollisionProbe : IDiskCollisionProbe
{
    public bool FileOrDirectoryExists(string fullPath) =>
        File.Exists(fullPath) || Directory.Exists(fullPath);

    public bool TryFindCaseInsensitiveSiblingCollision(
        string targetPath,
        string? excludeSourcePath,
        out string? existingEntryPath)
    {
        existingEntryPath = null;
        var parentDir = Path.GetDirectoryName(targetPath);
        var fileName = Path.GetFileName(targetPath);

        if (string.IsNullOrWhiteSpace(parentDir) || string.IsNullOrWhiteSpace(fileName) || !Directory.Exists(parentDir))
        {
            return false;
        }

        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(parentDir))
            {
                if (!string.IsNullOrWhiteSpace(excludeSourcePath)
                    && string.Equals(entry, excludeSourcePath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var existingName = Path.GetFileName(entry);
                if (string.Equals(existingName, fileName, StringComparison.OrdinalIgnoreCase))
                {
                    existingEntryPath = entry;
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Surface inaccessible target directories cleanly in conflict detection / pre-apply revalidation.
            existingEntryPath = null;
            return false;
        }

        return false;
    }
}

/// <summary>
/// Evaluates non-destructive conflicts across a batch of staged proposals:
/// existing targets, case-only collisions, duplicate destinations in the batch, and rename cycles.
/// Overwrite is strictly unimplemented; collisions support Skip or deterministic KeepBoth suffixing.
/// </summary>
public sealed class ConflictAnalysisService
{
    private const int MaxKeepBothSuffixAttempts = 10_000;
    private readonly IDiskCollisionProbe _diskProbe;

    public ConflictAnalysisService(IDiskCollisionProbe? diskProbe = null)
    {
        _diskProbe = diskProbe ?? new ReadOnlyDiskCollisionProbe();
    }

    public IReadOnlyList<OrganizationProposal> AnalyzeConflicts(
        IReadOnlyList<OrganizationProposal> proposals,
        Func<string, string, bool>? isDestinationExcluded = null,
        int maxPathLength = ProposalPathPolicyValidator.DefaultMaxPathLength)
    {
        ArgumentNullException.ThrowIfNull(proposals);

        var updated = new List<OrganizationProposal>(proposals);

        // Step 1: Collect source -> proposed destination map for valid actionable rows.
        var activeIndices = new List<int>();
        for (var i = 0; i < updated.Count; i++)
        {
            var p = updated[i];
            if (p.IsStale || p.IsAbstained || p.Action == ProposalAction.NoChange
                || p.ValidationStatus != ProposalValidationStatus.Valid
                || string.IsNullOrWhiteSpace(p.ProposedDestinationPath))
            {
                updated[i] = p with
                {
                    ConflictKind = ConflictKind.None,
                    ConflictMessage = null,
                    EffectiveDestinationPath = p.Action == ProposalAction.NoChange ? null : p.ProposedDestinationPath
                };
                continue;
            }

            activeIndices.Add(i);
        }

        // Step 2: Detect rename cycles among all active actionable rows (e.g., A -> B and B -> A).
        var cycleIndices = DetectCycleIndices(updated, activeIndices);

        // Step 3: Track batch-internal destinations case-insensitively and check disk collisions.
        var destinationGroups = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var idx in activeIndices)
        {
            var rawTarget = updated[idx].ProposedDestinationPath!;
            if (!destinationGroups.TryGetValue(rawTarget, out var group))
            {
                group = [];
                destinationGroups[rawTarget] = group;
            }
            group.Add(idx);
        }

        // Reserve final effective paths cleanly in deterministic order so KeepBoth avoids both disk and earlier batch targets.
        var claimedEffectiveTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var idx in activeIndices)
        {
            var p = updated[idx];
            var baseTarget = p.ProposedDestinationPath!;
            var conflictKind = ConflictKind.None;
            string? conflictMessage = null;

            if (cycleIndices.Contains(idx))
            {
                conflictKind = ConflictKind.RenameCycle;
                conflictMessage = "Rename/move cycle detected among proposals (e.g., A -> B and B -> A). Resolve by skipping at least one item or editing a destination.";
            }
            else if (destinationGroups[baseTarget].Count > 1 && claimedEffectiveTargets.Contains(baseTarget))
            {
                conflictKind = ConflictKind.BatchInternalCollision;
                conflictMessage = $"Multiple proposals target '{baseTarget}' (case-insensitive collision).";
            }
            else if (destinationGroups[baseTarget].Count > 1)
            {
                // Also flag all duplicates in the batch group so the user sees the collision clearly.
                conflictKind = ConflictKind.BatchInternalCollision;
                conflictMessage = $"Multiple proposals target '{baseTarget}' (case-insensitive collision).";
            }

            // Check existing disk collision unless the target is currently occupied by another active proposal in the same batch moving away cleanly.
            if (conflictKind == ConflictKind.None)
            {
                var occupiedByAnotherActiveMovingSource = activeIndices.Any(otherIdx =>
                    otherIdx != idx
                    && !cycleIndices.Contains(otherIdx)
                    && updated[otherIdx].IsSelected
                    && updated[otherIdx].ConflictResolution != ConflictResolutionChoice.Skip
                    && string.Equals(updated[otherIdx].SourceCanonicalPath, baseTarget, StringComparison.OrdinalIgnoreCase));

                if (!occupiedByAnotherActiveMovingSource)
                {
                    if (_diskProbe.TryFindCaseInsensitiveSiblingCollision(baseTarget, p.SourceCanonicalPath, out var existingEntry))
                    {
                        var exactSameCase = string.Equals(existingEntry, baseTarget, StringComparison.Ordinal);
                        conflictKind = exactSameCase
                            ? ConflictKind.ExistingDestination
                            : ConflictKind.CaseOnlyCollision;
                        conflictMessage = exactSameCase
                            ? $"Destination file already exists: '{existingEntry}'. Overwrite is disabled; choose Skip or Keep Both."
                            : $"Case-insensitive sibling already exists on Windows filesystem: '{existingEntry}'. Choose Skip or Keep Both.";
                    }
                    else if (_diskProbe.FileOrDirectoryExists(baseTarget))
                    {
                        conflictKind = ConflictKind.ExistingDestination;
                        conflictMessage = $"Destination already exists: '{baseTarget}'. Overwrite is disabled; choose Skip or Keep Both.";
                    }
                }
            }

            if (conflictKind == ConflictKind.None)
            {
                claimedEffectiveTargets.Add(baseTarget);
                updated[idx] = p with
                {
                    ConflictKind = ConflictKind.None,
                    ConflictMessage = null,
                    ConflictResolution = ConflictResolutionChoice.None,
                    EffectiveDestinationPath = baseTarget
                };
                continue;
            }

            // Apply non-destructive resolution if selected.
            if (p.ConflictResolution == ConflictResolutionChoice.Skip)
            {
                updated[idx] = p with
                {
                    ConflictKind = conflictKind,
                    ConflictMessage = conflictMessage,
                    EffectiveDestinationPath = baseTarget,
                    IsSelected = false
                };
            }
            else if (p.ConflictResolution == ConflictResolutionChoice.KeepBoth)
            {
                if (TryComputeKeepBothPath(
                    p.SourceCanonicalPath,
                    p.DestinationRootPath,
                    baseTarget,
                    claimedEffectiveTargets,
                    isDestinationExcluded,
                    maxPathLength,
                    out var resolvedUniquePath,
                    out var keepBothError))
                {
                    claimedEffectiveTargets.Add(resolvedUniquePath);
                    updated[idx] = p with
                    {
                        ConflictKind = conflictKind,
                        ConflictMessage = $"{conflictMessage} Resolved via Keep Both -> '{Path.GetFileName(resolvedUniquePath)}'.",
                        EffectiveDestinationPath = resolvedUniquePath
                    };
                }
                else
                {
                    updated[idx] = p with
                    {
                        ConflictKind = conflictKind,
                        ConflictMessage = keepBothError ?? "Unable to compute a valid Keep Both destination path.",
                        ConflictResolution = ConflictResolutionChoice.None,
                        EffectiveDestinationPath = baseTarget
                    };
                }
            }
            else
            {
                // Unresolved conflict — claim baseTarget only to surface duplicate collisions consistently; approval stays blocked while selected.
                claimedEffectiveTargets.Add(baseTarget);
                updated[idx] = p with
                {
                    ConflictKind = conflictKind,
                    ConflictMessage = conflictMessage,
                    EffectiveDestinationPath = baseTarget
                };
            }
        }

        return updated;
    }

    public bool TryComputeKeepBothPath(
        string sourceCanonicalPath,
        string destinationRootPath,
        string baseDestinationPath,
        ISet<string> alreadyClaimedPaths,
        Func<string, string, bool>? isDestinationExcluded,
        int maxPathLength,
        out string uniqueDestinationPath,
        out string? errorMessage)
    {
        var dir = Path.GetDirectoryName(baseDestinationPath) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(baseDestinationPath);
        var ext = Path.GetExtension(baseDestinationPath);

        for (var n = 1; n <= MaxKeepBothSuffixAttempts; n++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({n}){ext}");

            if (alreadyClaimedPaths.Contains(candidate))
            {
                continue;
            }

            if (_diskProbe.FileOrDirectoryExists(candidate)
                || _diskProbe.TryFindCaseInsensitiveSiblingCollision(candidate, sourceCanonicalPath, out _))
            {
                continue;
            }

            var validation = ProposalPathPolicyValidator.ValidateProposedPath(
                sourceCanonicalPath,
                destinationRootPath,
                candidate,
                isDestinationExcluded,
                maxPathLength);

            if (!validation.IsValid || string.IsNullOrWhiteSpace(validation.NormalizedDestinationPath))
            {
                errorMessage = $"Keep Both candidate failed path policy: {validation.Message}";
                uniqueDestinationPath = string.Empty;
                return false;
            }

            uniqueDestinationPath = validation.NormalizedDestinationPath;
            errorMessage = null;
            return true;
        }

        uniqueDestinationPath = string.Empty;
        errorMessage = $"Exceeded {MaxKeepBothSuffixAttempts} collision suffix attempts.";
        return false;
    }

    private static HashSet<int> DetectCycleIndices(IReadOnlyList<OrganizationProposal> proposals, IReadOnlyList<int> activeIndices)
    {
        var cycles = new HashSet<int>();
        var activeBySource = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

        foreach (var idx in activeIndices)
        {
            var src = proposals[idx].SourceCanonicalPath;
            if (!activeBySource.TryGetValue(src, out var list))
            {
                list = [];
                activeBySource[src] = list;
            }
            list.Add(idx);
        }

        foreach (var startIdx in activeIndices)
        {
            var visited = new HashSet<int>();
            var current = startIdx;

            while (true)
            {
                if (!visited.Add(current))
                {
                    if (current == startIdx && visited.Count >= 2)
                    {
                        foreach (var v in visited)
                        {
                            cycles.Add(v);
                        }
                    }
                    break;
                }

                var target = proposals[current].ProposedDestinationPath;
                if (string.IsNullOrWhiteSpace(target) || !activeBySource.TryGetValue(target, out var nextCandidates))
                {
                    break;
                }

                // Follow deterministic next hop.
                current = nextCandidates[0];
            }
        }

        return cycles;
    }
}
