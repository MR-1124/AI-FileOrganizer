using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace AIFileOrganizer.AI;

/// <summary>
/// Runtime routing policy enforced immediately before any provider dispatch.
/// </summary>
public sealed record AnalysisRoutingPolicy(
    bool LocalOnlyMode,
    bool IsAnalysisEnabled,
    string SelectedProviderId,
    string SelectedModelId,
    bool AllowVision,
    CloudDisclosureSummary? DisclosedScope,
    CloudBatchConsentToken? ConsentToken,
    CloudBatchManifest? ApprovedManifest = null)
{
    public static AnalysisRoutingPolicy DefaultLocalOnly { get; } = new(
        LocalOnlyMode: true,
        IsAnalysisEnabled: false,
        SelectedProviderId: AIProviderCatalog.OllamaProviderId,
        SelectedModelId: string.Empty,
        AllowVision: false,
        DisclosedScope: null,
        ConsentToken: null,
        ApprovedManifest: null);
}

/// <summary>
/// Enforces Local-Only hard blocking, manifest-bound per-batch cloud disclosure validation,
/// single-use manifest entry consumption, separate vision opt-in, zero automatic fallback,
/// and deterministic ephemeral cleanup.
/// </summary>
public sealed class RoutedFileAnalysisService
{
    private readonly IReadOnlyDictionary<string, IAIProvider> _providers;
    private readonly ILogger<RoutedFileAnalysisService>? _logger;
    private readonly ConcurrentDictionary<Guid, HashSet<int>> _consumedManifestEntries = new();
    private readonly object _consentConsumeLock = new();

    public RoutedFileAnalysisService(
        IEnumerable<IAIProvider> providers,
        ILogger<RoutedFileAnalysisService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _providers = providers.ToDictionary(p => p.ProviderId, StringComparer.OrdinalIgnoreCase);
        _logger = logger;
    }

    public async Task<IReadOnlyList<AIAnalysisResponse>> AnalyzeBatchAsync(
        IReadOnlyList<EphemeralAnalysisInput> inputs,
        AnalysisRoutingPolicy policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(policy);

        try
        {
            if (inputs.Count == 0)
            {
                return [];
            }

            if (!policy.IsAnalysisEnabled)
            {
                return Enumerable.Repeat(
                    Block(AIProviderErrorKind.UnsupportedCapability, "AI analysis is disabled."),
                    inputs.Count).ToList();
            }

            if (!_providers.TryGetValue(policy.SelectedProviderId, out var provider))
            {
                return Enumerable.Repeat(
                    Block(AIProviderErrorKind.Unavailable, $"Selected AI provider '{policy.SelectedProviderId}' is not registered."),
                    inputs.Count).ToList();
            }

            var isCloudProvider = !string.Equals(provider.ProviderId, AIProviderCatalog.OllamaProviderId, StringComparison.OrdinalIgnoreCase);
            if (isCloudProvider)
            {
                if (policy.LocalOnlyMode)
                {
                    return Enumerable.Repeat(
                        Block(AIProviderErrorKind.CloudBlockedByLocalOnly, "Cloud AI call blocked because Local-Only Mode is active."),
                        inputs.Count).ToList();
                }

                var headerCheck = ValidateCloudBatchEnvelope(policy, expectedItemCount: inputs.Count);
                if (headerCheck is not null)
                {
                    return Enumerable.Repeat(headerCheck, inputs.Count).ToList();
                }

                // Validate EVERY item in order against its exact manifest entry BEFORE sending any item over the network.
                var manifest = policy.ApprovedManifest!;
                var orderedEntries = manifest.Entries.OrderBy(e => e.Ordinal).ToList();
                for (var i = 0; i < inputs.Count; i++)
                {
                    if (orderedEntries[i].Ordinal != i)
                    {
                        return Enumerable.Repeat(
                            Block(AIProviderErrorKind.DisclosureRequired, "Approved cloud manifest ordinals are invalid."),
                            inputs.Count).ToList();
                    }

                    var itemBlock = ValidateCloudItemAgainstEntry(inputs[i], policy, orderedEntries[i]);
                    if (itemBlock is not null)
                    {
                        return Enumerable.Repeat(itemBlock, inputs.Count).ToList();
                    }
                }

                // Atomically reserve all manifest entries so this consent token cannot be replayed.
                if (!TryConsumeOrdinals(policy.ConsentToken!.ConsentId, Enumerable.Range(0, inputs.Count)))
                {
                    return Enumerable.Repeat(
                        Block(AIProviderErrorKind.DisclosureRequired,
                            "Cloud batch consent has already been used for this manifest. Fresh disclosure confirmation is required."),
                        inputs.Count).ToList();
                }
            }

            var results = new List<AIAnalysisResponse>(inputs.Count);
            foreach (var input in inputs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(await DispatchSingleUncheckedAsync(provider, input, policy, cancellationToken).ConfigureAwait(false));
            }

            return results;
        }
        finally
        {
            foreach (var input in inputs)
            {
                input.Dispose();
            }
        }
    }

    public async Task<AIAnalysisResponse> AnalyzeSingleAsync(
        EphemeralAnalysisInput input,
        AnalysisRoutingPolicy policy,
        CancellationToken cancellationToken = default,
        int? expectedOrdinal = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(policy);

        try
        {
            if (!policy.IsAnalysisEnabled)
            {
                return Block(AIProviderErrorKind.UnsupportedCapability, "AI analysis is disabled.");
            }

            if (!_providers.TryGetValue(policy.SelectedProviderId, out var provider))
            {
                return Block(AIProviderErrorKind.Unavailable, $"Selected AI provider '{policy.SelectedProviderId}' is not registered.");
            }

            var isCloudProvider = !string.Equals(provider.ProviderId, AIProviderCatalog.OllamaProviderId, StringComparison.OrdinalIgnoreCase);
            if (isCloudProvider)
            {
                if (policy.LocalOnlyMode)
                {
                    return Block(AIProviderErrorKind.CloudBlockedByLocalOnly,
                        "Cloud AI call blocked because Local-Only Mode is active.");
                }

                var headerCheck = ValidateCloudBatchEnvelope(policy, expectedItemCount: null);
                if (headerCheck is not null)
                {
                    return headerCheck;
                }

                var manifest = policy.ApprovedManifest!;
                CloudBatchManifestEntry? matchedEntry;
                if (expectedOrdinal.HasValue)
                {
                    matchedEntry = manifest.Entries.FirstOrDefault(e => e.Ordinal == expectedOrdinal.Value);
                }
                else
                {
                    var itemHash = CloudBatchManifest.ComputeItemIdentityHash(
                        input.LeafFileName,
                        input.Extension,
                        input.SizeBytes,
                        input.ModifiedUtc,
                        input.DetectedFamily);
                    matchedEntry = manifest.Entries.FirstOrDefault(e =>
                        e.CorrelationId == input.CorrelationId &&
                        string.Equals(e.ItemIdentityHash, itemHash, StringComparison.Ordinal));
                }

                if (matchedEntry is null)
                {
                    return Block(AIProviderErrorKind.DisclosureRequired,
                        "Cloud transmission blocked: item does not match any entry in the approved batch manifest.");
                }

                var itemCheck = ValidateCloudItemAgainstEntry(input, policy, matchedEntry);
                if (itemCheck is not null)
                {
                    return itemCheck;
                }

                if (!TryConsumeOrdinals(policy.ConsentToken!.ConsentId, [matchedEntry.Ordinal]))
                {
                    return Block(AIProviderErrorKind.DisclosureRequired,
                        "Cloud batch consent entry has already been consumed. Fresh disclosure confirmation is required.");
                }
            }

            return await DispatchSingleUncheckedAsync(provider, input, policy, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            input.Dispose();
        }
    }

    private async Task<AIAnalysisResponse> DispatchSingleUncheckedAsync(
        IAIProvider provider,
        EphemeralAnalysisInput input,
        AnalysisRoutingPolicy policy,
        CancellationToken cancellationToken)
    {
        bool allowVisionForItem = policy.AllowVision && !input.ImageBytes.IsEmpty;
        var request = new FileAnalysisRequest(
            CorrelationId: input.CorrelationId,
            ModelId: policy.SelectedModelId,
            LeafFileName: input.LeafFileName,
            Extension: input.Extension,
            SizeBytes: input.SizeBytes,
            ModifiedUtc: input.ModifiedUtc,
            DetectedFamily: input.DetectedFamily,
            SafeMetadata: input.SafeMetadata,
            EphemeralTextExcerpt: input.EphemeralTextExcerpt,
            EphemeralImageBytes: allowVisionForItem ? input.ImageBytes : ReadOnlyMemory<byte>.Empty,
            ImageMimeType: allowVisionForItem ? input.ImageMimeType : null,
            AllowVision: allowVisionForItem);

        // Never fall back to another provider if this provider fails.
        var response = await provider.AnalyzeFileAsync(request, cancellationToken).ConfigureAwait(false);
        _logger?.LogInformation(
            "Routed analysis finished CorrelationId={CorrelationId} Provider={Provider} Success={Success} ErrorKind={ErrorKind}",
            input.CorrelationId, provider.ProviderId, response.IsSuccess, response.ErrorKind);

        return response;
    }

    private static AIAnalysisResponse? ValidateCloudBatchEnvelope(
        AnalysisRoutingPolicy policy,
        int? expectedItemCount)
    {
        if (policy.DisclosedScope is null || policy.ConsentToken is null || policy.ApprovedManifest is null)
        {
            return Block(AIProviderErrorKind.DisclosureRequired,
                "Cloud transmission blocked: an immutable batch manifest and explicit pre-send disclosure confirmation are required.");
        }

        if (!CloudBatchManifest.VerifyDigest(policy.ApprovedManifest))
        {
            return Block(AIProviderErrorKind.DisclosureRequired,
                "Cloud transmission blocked: batch manifest digest verification failed.");
        }

        if (!CloudDisclosureSummary.VerifyScopeFingerprint(policy.DisclosedScope))
        {
            return Block(AIProviderErrorKind.DisclosureRequired,
                "Cloud transmission blocked: disclosure scope fingerprint verification failed.");
        }

        if (policy.ApprovedManifest.ManifestId != policy.DisclosedScope.ManifestId
            || policy.ApprovedManifest.ManifestId != policy.ConsentToken.ManifestId
            || !string.Equals(policy.ApprovedManifest.ManifestDigest, policy.DisclosedScope.ManifestDigest, StringComparison.Ordinal)
            || !string.Equals(policy.ApprovedManifest.ManifestDigest, policy.ConsentToken.ManifestDigest, StringComparison.Ordinal))
        {
            return Block(AIProviderErrorKind.DisclosureRequired,
                "Cloud batch consent does not match the approved batch manifest. Fresh confirmation is required.");
        }

        if (!string.Equals(policy.DisclosedScope.ProviderId, policy.SelectedProviderId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(policy.DisclosedScope.ModelId, policy.SelectedModelId, StringComparison.Ordinal))
        {
            return Block(AIProviderErrorKind.DisclosureRequired,
                "Cloud provider or model changed since disclosure. Fresh confirmation is required.");
        }

        if (!string.Equals(policy.DisclosedScope.ScopeFingerprint, policy.ConsentToken.ScopeFingerprint, StringComparison.Ordinal))
        {
            return Block(AIProviderErrorKind.DisclosureRequired,
                "Cloud batch consent does not match the current disclosure scope.");
        }

        if (expectedItemCount.HasValue && policy.ApprovedManifest.Entries.Count != expectedItemCount.Value)
        {
            return Block(AIProviderErrorKind.DisclosureRequired,
                $"Batch item count changed ({expectedItemCount.Value} submitted vs {policy.ApprovedManifest.Entries.Count} approved). Fresh disclosure confirmation is required.");
        }

        return null;
    }

    private static AIAnalysisResponse? ValidateCloudItemAgainstEntry(
        EphemeralAnalysisInput input,
        AnalysisRoutingPolicy policy,
        CloudBatchManifestEntry entry)
    {
        if (input.CorrelationId != entry.CorrelationId)
        {
            return Block(AIProviderErrorKind.DisclosureRequired,
                "Batch item substitution detected (correlation ID mismatch against approved manifest).");
        }

        var actualHash = CloudBatchManifest.ComputeItemIdentityHash(
            input.LeafFileName,
            input.Extension,
            input.SizeBytes,
            input.ModifiedUtc,
            input.DetectedFamily);

        if (!string.Equals(actualHash, entry.ItemIdentityHash, StringComparison.Ordinal)
            || input.DetectedFamily != entry.FileFamily)
        {
            return Block(AIProviderErrorKind.DisclosureRequired,
                "Batch item substitution or metadata modification detected against approved manifest.");
        }

        if (!string.IsNullOrWhiteSpace(input.EphemeralTextExcerpt)
            && (!policy.DisclosedScope!.IncludesTextExcerpts || !entry.AllowTextExcerpt))
        {
            return Block(AIProviderErrorKind.DisclosureRequired,
                "Text excerpt blocked: approved manifest entry did not authorize text excerpts for this item.");
        }

        if (policy.AllowVision && !input.ImageBytes.IsEmpty)
        {
            if (!policy.DisclosedScope!.IncludesImages || !policy.ConsentToken!.AllowsImages || !entry.AllowImage)
            {
                return Block(AIProviderErrorKind.DisclosureRequired,
                    "Image upload blocked: approved manifest or vision consent did not authorize image transmission for this item.");
            }
        }

        foreach (var metadataKey in input.SafeMetadata.Keys)
        {
            if (!entry.AllowedMetadataFields.Contains(metadataKey, StringComparer.Ordinal))
            {
                return Block(AIProviderErrorKind.DisclosureRequired,
                    $"Metadata field '{metadataKey}' was not disclosed in the approved batch manifest.");
            }
        }

        return null;
    }

    private bool TryConsumeOrdinals(Guid consentId, IEnumerable<int> ordinals)
    {
        lock (_consentConsumeLock)
        {
            var consumed = _consumedManifestEntries.GetOrAdd(consentId, _ => []);
            var list = ordinals.ToList();
            if (list.Any(o => consumed.Contains(o)))
            {
                return false;
            }

            foreach (var o in list)
            {
                consumed.Add(o);
            }

            return true;
        }
    }

    private static AIAnalysisResponse Block(AIProviderErrorKind kind, string message) =>
        new(false, kind, null, message);
}
