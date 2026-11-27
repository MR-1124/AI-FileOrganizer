using System.Security.Cryptography;
using System.Text;
using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.Core.Services;

/// <summary>
/// Builds and verifies an immutable SHA-256-sealed execution plan from explicitly reviewed and conflict-resolved proposals.
/// Any edit, selection toggle, conflict change, or plan regeneration invalidates prior confirmation.
/// </summary>
public static class ApprovalPlanBuilder
{
    public static ApprovedExecutionPlan? BuildImmutablePlan(
        OrganizationPlanRecord plan,
        IReadOnlyList<OrganizationProposal> currentProposals,
        out string? blockReason)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(currentProposals);

        if (plan.IsStale || currentProposals.Any(p => p.IsStale))
        {
            blockReason = "Proposals are stale because the instruction, destination root, or scan inventory changed. Regenerate proposals before approving.";
            return null;
        }

        var selectedActionable = currentProposals
            .Where(p => p.IsSelected && p.Action != ProposalAction.NoChange)
            .ToList();

        if (selectedActionable.Count == 0)
        {
            blockReason = "Select at least one valid move or rename proposal before approving.";
            return null;
        }

        foreach (var item in selectedActionable)
        {
            if (item.PlanId != plan.PlanId)
            {
                blockReason = "Proposal set contains items from a different plan.";
                return null;
            }

            if (item.IsAbstained)
            {
                blockReason = $"Cannot approve abstained proposal for '{item.SourceFileName}'. Deselect it or edit a valid destination.";
                return null;
            }

            if (item.ValidationStatus != ProposalValidationStatus.Valid)
            {
                blockReason = $"Cannot approve invalid proposal for '{item.SourceFileName}': {item.ValidationMessage}";
                return null;
            }

            if (item.ConflictKind != ConflictKind.None && item.ConflictResolution == ConflictResolutionChoice.None)
            {
                blockReason = $"Unresolved conflict for '{item.SourceFileName}': choose Skip or Keep Both before approving.";
                return null;
            }

            if (item.ConflictResolution != ConflictResolutionChoice.Skip
                && string.IsNullOrWhiteSpace(item.EffectiveDestinationPath))
            {
                blockReason = $"Missing resolved destination path for '{item.SourceFileName}'.";
                return null;
            }
        }

        // Order acyclic dependency chains so leaf moves execute before sources moving into their vacated paths.
        var ordered = OrderAcyclicDependencies(selectedActionable);

        var executionItems = ordered.Select(p =>
        {
            var dest = p.EffectiveDestinationPath ?? p.ProposedDestinationPath!;
            var recheck = ProposalPathPolicyValidator.ValidateProposedPath(
                p.SourceCanonicalPath,
                plan.DestinationRootPath,
                dest);

            var action = recheck.IsValid ? recheck.ComputedAction : p.Action;

            return new ApprovedExecutionItem(
                ProposalId: p.ProposalId,
                SourceItemId: p.SourceItemId,
                SourceCanonicalPath: p.SourceCanonicalPath,
                DestinationPath: dest,
                Action: action,
                ConflictResolution: p.ConflictResolution,
                ExpectedSourceSnapshot: p.SourceSnapshot,
                IsCrossVolume: p.IsCrossVolume);
        }).ToList();

        var digest = ComputePlanDigest(
            plan.PlanId,
            plan.SessionId,
            plan.SourceRootPath,
            plan.DestinationRootPath,
            plan.InventoryFingerprint,
            executionItems);

        blockReason = null;
        return new ApprovedExecutionPlan(
            ApprovalId: Guid.NewGuid(),
            PlanId: plan.PlanId,
            SessionId: plan.SessionId,
            SourceRootPath: plan.SourceRootPath,
            DestinationRootPath: plan.DestinationRootPath,
            InventoryFingerprint: plan.InventoryFingerprint,
            PlanDigest: digest,
            ApprovedUtc: DateTimeOffset.UtcNow,
            Items: executionItems);
    }

    public const long DefaultMaxPreApprovalHashBytes = 128L * 1024 * 1024;

    /// <summary>
    /// Disclosed pre-approval strengthening step: computes bounded read-only SHA-256 digests
    /// for actionable selected sources up to <paramref name="maxFileBytes"/> so same-volume TOCTOU checks
    /// detect in-place edits that preserve byte length and ModifiedUtc.
    /// Surface Scan itself never opens file contents.
    /// </summary>
    public static async Task<ApprovedExecutionPlan> SealWithSourceContentHashesAsync(
        ApprovedExecutionPlan plan,
        long maxFileBytes = DefaultMaxPreApprovalHashBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var sealedItems = new List<ApprovedExecutionItem>(plan.Items.Count);
        var buffer = new byte[81_920];

        foreach (var item in plan.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (item.ConflictResolution == ConflictResolutionChoice.Skip || item.Action == ProposalAction.NoChange)
            {
                sealedItems.Add(item);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(item.ExpectedSourceSnapshot.ContentSha256))
            {
                sealedItems.Add(item);
                continue;
            }

            var updatedSnapshot = item.ExpectedSourceSnapshot;
            try
            {
                var info = new FileInfo(item.SourceCanonicalPath);
                if (!info.Exists)
                {
                    updatedSnapshot = updatedSnapshot with { HashOmittedReason = "Source missing at approval sealing." };
                }
                else if (info.Length > maxFileBytes)
                {
                    updatedSnapshot = updatedSnapshot with
                    {
                        HashOmittedReason = $"Size ({info.Length} bytes) exceeds {maxFileBytes / (1024 * 1024)} MB pre-approval hash cap; verified by size/timestamp only."
                    };
                }
                else
                {
                    await using var stream = new FileStream(
                        item.SourceCanonicalPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        buffer.Length,
                        useAsync: true);
                    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    int read;
                    while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        hasher.AppendData(buffer, 0, read);
                    }

                    var shaHex = Convert.ToHexString(hasher.GetHashAndReset());
                    updatedSnapshot = updatedSnapshot with { ContentSha256 = shaHex, HashOmittedReason = null };
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                updatedSnapshot = updatedSnapshot with
                {
                    HashOmittedReason = $"Pre-approval content hash skipped ({ex.GetType().Name}); verified by size/timestamp only."
                };
            }

            sealedItems.Add(item with { ExpectedSourceSnapshot = updatedSnapshot });
        }

        var sealedDigest = ComputePlanDigest(
            plan.PlanId,
            plan.SessionId,
            plan.SourceRootPath,
            plan.DestinationRootPath,
            plan.InventoryFingerprint,
            sealedItems);

        return plan with
        {
            Items = sealedItems,
            PlanDigest = sealedDigest
        };
    }

    public static bool VerifyDigest(ApprovedExecutionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var expected = ComputePlanDigest(
            plan.PlanId,
            plan.SessionId,
            plan.SourceRootPath,
            plan.DestinationRootPath,
            plan.InventoryFingerprint,
            plan.Items);
        return string.Equals(expected, plan.PlanDigest, StringComparison.Ordinal);
    }

    public static string ComputePlanDigest(
        Guid planId,
        Guid sessionId,
        string sourceRootPath,
        string destinationRootPath,
        string inventoryFingerprint,
        IReadOnlyList<ApprovedExecutionItem> items)
    {
        var sb = new StringBuilder();
        sb.Append(planId.ToString("D")).Append('|')
            .Append(sessionId.ToString("D")).Append('|')
            .Append(sourceRootPath.Trim().ToUpperInvariant()).Append('|')
            .Append(destinationRootPath.Trim().ToUpperInvariant()).Append('|')
            .Append(inventoryFingerprint).Append('|')
            .Append(items.Count);

        foreach (var item in items)
        {
            sb.Append("||")
                .Append(item.ProposalId.ToString("D")).Append(':')
                .Append(item.SourceItemId.ToString("D")).Append(':')
                .Append(item.SourceCanonicalPath.ToUpperInvariant()).Append(':')
                .Append(item.DestinationPath.ToUpperInvariant()).Append(':')
                .Append(item.Action).Append(':')
                .Append(item.ConflictResolution).Append(':')
                .Append(item.ExpectedSourceSnapshot.SizeBytes).Append(':')
                .Append(item.ExpectedSourceSnapshot.ModifiedUtc.ToUniversalTime().ToString("O")).Append(':')
                .Append(item.ExpectedSourceSnapshot.ContentSha256 ?? string.Empty);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static List<OrganizationProposal> OrderAcyclicDependencies(IReadOnlyList<OrganizationProposal> items)
    {
        // Execute items whose destination is NOT currently another approved item's source first.
        var bySource = items
            .Where(i => i.ConflictResolution != ConflictResolutionChoice.Skip)
            .ToDictionary(i => i.SourceCanonicalPath, i => i, StringComparer.OrdinalIgnoreCase);

        var remaining = new List<OrganizationProposal>(items);
        var result = new List<OrganizationProposal>(items.Count);

        while (remaining.Count > 0)
        {
            var progressed = false;
            for (var i = 0; i < remaining.Count; i++)
            {
                var candidate = remaining[i];
                var dest = candidate.EffectiveDestinationPath ?? candidate.ProposedDestinationPath ?? string.Empty;
                if (candidate.ConflictResolution == ConflictResolutionChoice.Skip
                    || !bySource.TryGetValue(dest, out var blockingSourceItem)
                    || blockingSourceItem.ProposalId == candidate.ProposalId)
                {
                    result.Add(candidate);
                    bySource.Remove(candidate.SourceCanonicalPath);
                    remaining.RemoveAt(i);
                    progressed = true;
                    break;
                }
            }

            if (!progressed)
            {
                // Cycle fallback: append remaining deterministically (pre-apply collision check will safely handle/skip).
                result.AddRange(remaining);
                break;
            }
        }

        return result;
    }
}
