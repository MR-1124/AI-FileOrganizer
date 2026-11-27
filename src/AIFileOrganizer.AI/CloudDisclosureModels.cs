using System.Security.Cryptography;
using System.Text;
using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.AI;

/// <summary>
/// Bounded optional preview item displayed inside the user-controlled disclosure dialog.
/// </summary>
public sealed record CloudDisclosurePreviewItem(
    string LeafFileName,
    string PayloadKind,
    string BoundedExcerptPreview);

/// <summary>
/// Privacy-preserving descriptor for a single item prior to cloud manifest creation.
/// Contains zero full directory paths and zero raw file contents.
/// </summary>
public sealed record CloudBatchManifestItem(
    Guid CorrelationId,
    string LeafFileName,
    string Extension,
    long SizeBytes,
    DateTimeOffset ModifiedUtc,
    DeepScanFamily? FileFamily,
    bool AllowTextExcerpt,
    bool AllowImage,
    IReadOnlyList<string>? SafeMetadataKeys = null);

/// <summary>
/// Immutable per-item manifest entry binding exact item identity, order, and allowed payload categories.
/// Uses a privacy-preserving SHA-256 <see cref="ItemIdentityHash"/> instead of full directory paths.
/// </summary>
public sealed record CloudBatchManifestEntry(
    int Ordinal,
    Guid CorrelationId,
    string ItemIdentityHash,
    DeepScanFamily? FileFamily,
    bool AllowTextExcerpt,
    bool AllowImage,
    IReadOnlyList<string> AllowedMetadataFields);

/// <summary>
/// Immutable manifest created before pre-send cloud disclosure.
/// Binds every item's order, privacy-preserving identity digest, and permitted payload categories.
/// </summary>
public sealed record CloudBatchManifest(
    Guid ManifestId,
    IReadOnlyList<CloudBatchManifestEntry> Entries,
    IReadOnlyList<string> MetadataFieldsIncluded,
    bool IncludesTextExcerpts,
    bool IncludesImages,
    string ManifestDigest)
{
    public static readonly IReadOnlyList<string> BaseMetadataFields =
    [
        "leafFileName",
        "extension",
        "sizeBytes",
        "modifiedUtc",
        "detectedFamily"
    ];

    public static string ComputeItemIdentityHash(
        string leafFileName,
        string extension,
        long sizeBytes,
        DateTimeOffset modifiedUtc,
        DeepScanFamily? fileFamily)
    {
        var canonical = string.Join('|',
            leafFileName ?? string.Empty,
            extension ?? string.Empty,
            sizeBytes.ToString(),
            modifiedUtc.ToUniversalTime().ToString("O"),
            fileFamily?.ToString() ?? "None");

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    public static CloudBatchManifest Create(
        IReadOnlyList<CloudBatchManifestItem> items,
        bool includesTextExcerpts,
        bool includesImages,
        Guid? manifestId = null)
    {
        ArgumentNullException.ThrowIfNull(items);

        var id = manifestId ?? Guid.NewGuid();
        var entries = new List<CloudBatchManifestEntry>(items.Count);
        var allMetadataFields = new SortedSet<string>(BaseMetadataFields, StringComparer.Ordinal);

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var entryFields = new SortedSet<string>(BaseMetadataFields, StringComparer.Ordinal);
            if (item.SafeMetadataKeys is not null)
            {
                foreach (var key in item.SafeMetadataKeys)
                {
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        var trimmed = key.Trim();
                        entryFields.Add(trimmed);
                        allMetadataFields.Add(trimmed);
                    }
                }
            }

            var itemHash = ComputeItemIdentityHash(
                item.LeafFileName,
                item.Extension,
                item.SizeBytes,
                item.ModifiedUtc,
                item.FileFamily);

            entries.Add(new CloudBatchManifestEntry(
                Ordinal: i,
                CorrelationId: item.CorrelationId,
                ItemIdentityHash: itemHash,
                FileFamily: item.FileFamily,
                AllowTextExcerpt: includesTextExcerpts && item.AllowTextExcerpt,
                AllowImage: includesImages && item.AllowImage,
                AllowedMetadataFields: entryFields.ToList()));
        }

        var batchMetadataFields = allMetadataFields.ToList();
        var actualIncludesText = includesTextExcerpts && entries.Any(e => e.AllowTextExcerpt);
        var actualIncludesImages = includesImages && entries.Any(e => e.AllowImage);

        var digest = ComputeManifestDigest(
            id,
            entries,
            batchMetadataFields,
            actualIncludesText,
            actualIncludesImages);

        return new CloudBatchManifest(
            ManifestId: id,
            Entries: entries,
            MetadataFieldsIncluded: batchMetadataFields,
            IncludesTextExcerpts: actualIncludesText,
            IncludesImages: actualIncludesImages,
            ManifestDigest: digest);
    }

    public static CloudBatchManifest FromAnalysisInputs(
        IReadOnlyList<EphemeralAnalysisInput> inputs,
        bool includesTextExcerpts,
        bool includesImages,
        Guid? manifestId = null)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        var items = inputs.Select(input => new CloudBatchManifestItem(
            CorrelationId: input.CorrelationId,
            LeafFileName: input.LeafFileName,
            Extension: input.Extension,
            SizeBytes: input.SizeBytes,
            ModifiedUtc: input.ModifiedUtc,
            FileFamily: input.DetectedFamily,
            AllowTextExcerpt: includesTextExcerpts && !string.IsNullOrWhiteSpace(input.EphemeralTextExcerpt),
            AllowImage: includesImages && !input.ImageBytes.IsEmpty,
            SafeMetadataKeys: input.SafeMetadata.Keys.ToList())).ToList();

        return Create(items, includesTextExcerpts, includesImages, manifestId);
    }

    public static string ComputeManifestDigest(
        Guid manifestId,
        IReadOnlyList<CloudBatchManifestEntry> entries,
        IReadOnlyList<string> metadataFieldsIncluded,
        bool includesTextExcerpts,
        bool includesImages)
    {
        var sb = new StringBuilder();
        sb.Append(manifestId.ToString("D")).Append('|')
            .Append(includesTextExcerpts ? "text:1" : "text:0").Append('|')
            .Append(includesImages ? "img:1" : "img:0").Append('|')
            .Append(string.Join(',', metadataFieldsIncluded.OrderBy(k => k, StringComparer.Ordinal))).Append('|')
            .Append(entries.Count);

        foreach (var entry in entries.OrderBy(e => e.Ordinal))
        {
            sb.Append("||")
                .Append(entry.Ordinal).Append(':')
                .Append(entry.CorrelationId.ToString("D")).Append(':')
                .Append(entry.ItemIdentityHash).Append(':')
                .Append(entry.FileFamily?.ToString() ?? "None").Append(':')
                .Append(entry.AllowTextExcerpt ? '1' : '0').Append(':')
                .Append(entry.AllowImage ? '1' : '0').Append(':')
                .Append(string.Join(',', entry.AllowedMetadataFields.OrderBy(k => k, StringComparer.Ordinal)));
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    public static bool VerifyDigest(CloudBatchManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var expected = ComputeManifestDigest(
            manifest.ManifestId,
            manifest.Entries,
            manifest.MetadataFieldsIncluded,
            manifest.IncludesTextExcerpts,
            manifest.IncludesImages);
        return string.Equals(expected, manifest.ManifestDigest, StringComparison.Ordinal);
    }
}

/// <summary>
/// Pre-send disclosure summary presented to the user before any cloud analysis batch.
/// Binds provider, model, payload scope, and immutable <see cref="CloudBatchManifest"/> digest.
/// </summary>
public sealed record CloudDisclosureSummary(
    Guid ManifestId,
    string ManifestDigest,
    string ProviderId,
    string ProviderDisplayName,
    string ModelId,
    string OfficialEndpoint,
    int ItemCount,
    int ExcludedFilesCount,
    IReadOnlyList<DeepScanFamily> FileFamilies,
    IReadOnlyList<string> MetadataFieldsIncluded,
    bool IncludesTextExcerpts,
    bool IncludesImages,
    long EstimatedPayloadBytes,
    IReadOnlyList<CloudDisclosurePreviewItem> BoundedPreviewSamples,
    string ScopeFingerprint)
{
    public static CloudDisclosureSummary Create(
        AIProviderDescriptor provider,
        string modelId,
        CloudBatchManifest manifest,
        int excludedFilesCount,
        long estimatedPayloadBytes,
        IReadOnlyList<CloudDisclosurePreviewItem>? previewSamples = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(manifest);

        var sortedFamilies = manifest.Entries
            .Where(e => e.FileFamily.HasValue)
            .Select(e => e.FileFamily!.Value)
            .Distinct()
            .OrderBy(f => (int)f)
            .ToList();

        var sortedMetadata = manifest.MetadataFieldsIncluded
            .Distinct(StringComparer.Ordinal)
            .OrderBy(m => m, StringComparer.Ordinal)
            .ToList();

        var fingerprint = ComputeScopeFingerprint(
            manifest.ManifestId,
            manifest.ManifestDigest,
            provider.ProviderId,
            modelId,
            manifest.Entries.Count,
            sortedFamilies,
            sortedMetadata,
            manifest.IncludesTextExcerpts,
            manifest.IncludesImages);

        return new CloudDisclosureSummary(
            ManifestId: manifest.ManifestId,
            ManifestDigest: manifest.ManifestDigest,
            ProviderId: provider.ProviderId,
            ProviderDisplayName: provider.DisplayName,
            ModelId: modelId,
            OfficialEndpoint: provider.OfficialEndpointDisplay,
            ItemCount: manifest.Entries.Count,
            ExcludedFilesCount: excludedFilesCount,
            FileFamilies: sortedFamilies,
            MetadataFieldsIncluded: sortedMetadata,
            IncludesTextExcerpts: manifest.IncludesTextExcerpts,
            IncludesImages: manifest.IncludesImages,
            EstimatedPayloadBytes: estimatedPayloadBytes,
            BoundedPreviewSamples: previewSamples ?? [],
            ScopeFingerprint: fingerprint);
    }

    public static string ComputeScopeFingerprint(
        Guid manifestId,
        string manifestDigest,
        string providerId,
        string modelId,
        int itemCount,
        IReadOnlyList<DeepScanFamily> fileFamilies,
        IReadOnlyList<string> metadataFieldsIncluded,
        bool includesTextExcerpts,
        bool includesImages)
    {
        var raw = string.Join('|',
            manifestId.ToString("D"),
            manifestDigest,
            providerId.Trim().ToLowerInvariant(),
            modelId.Trim(),
            itemCount.ToString(),
            string.Join(',', fileFamilies.OrderBy(f => (int)f).Select(f => f.ToString())),
            string.Join(',', metadataFieldsIncluded.OrderBy(m => m, StringComparer.Ordinal)),
            includesTextExcerpts ? "text:1" : "text:0",
            includesImages ? "img:1" : "img:0");

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash);
    }

    public static bool VerifyScopeFingerprint(CloudDisclosureSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        var expected = ComputeScopeFingerprint(
            summary.ManifestId,
            summary.ManifestDigest,
            summary.ProviderId,
            summary.ModelId,
            summary.ItemCount,
            summary.FileFamilies,
            summary.MetadataFieldsIncluded,
            summary.IncludesTextExcerpts,
            summary.IncludesImages);
        return string.Equals(expected, summary.ScopeFingerprint, StringComparison.Ordinal);
    }
}

/// <summary>
/// Explicit confirmation token issued only when a user confirms a specific <see cref="CloudDisclosureSummary"/>
/// and its bound <see cref="CloudBatchManifest"/>.
/// Invalidated automatically whenever manifest, provider, model, item list, metadata fields, text scope, or vision scope changes.
/// </summary>
public sealed record CloudBatchConsentToken(
    Guid ConsentId,
    Guid ManifestId,
    string ManifestDigest,
    string ScopeFingerprint,
    DateTimeOffset ConfirmedUtc,
    bool AllowsImages);
