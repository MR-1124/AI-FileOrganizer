using AIFileOrganizer.AI;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AIFileOrganizer.ViewModels;

/// <summary>
/// ViewModel driving the mandatory pre-send cloud disclosure confirmation flow.
/// Keeps sensitive previews collapsed by default and requires separate image opt-in confirmation.
/// </summary>
public sealed partial class CloudDisclosureViewModel : ObservableObject
{
    public CloudDisclosureViewModel(CloudDisclosureSummary summary)
    {
        Summary = summary ?? throw new ArgumentNullException(nameof(summary));
        FileFamiliesSummary = summary.FileFamilies.Count == 0
            ? "None"
            : string.Join(", ", summary.FileFamilies);
        MetadataFieldsSummary = string.Join(", ", summary.MetadataFieldsIncluded);
    }

    public CloudDisclosureSummary Summary { get; }

    public string FileFamiliesSummary { get; }

    public string MetadataFieldsSummary { get; }

    public string TextPayloadBadge => Summary.IncludesTextExcerpts
        ? "Included (bounded sanitized snippets)"
        : "Not included (metadata only)";

    public string ImagePayloadBadge => Summary.IncludesImages
        ? "Included (requires separate image confirmation below)"
        : "Not included";

    public string ExcludedGuaranteeText =>
        $"Excluded files omitted from payload: {Summary.ExcludedFilesCount} (excluded paths are never transmitted).";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirm))]
    public partial bool IsBatchConfirmed { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirm))]
    public partial bool IsVisionUploadConfirmed { get; set; }

    [ObservableProperty]
    public partial bool IsPreviewExpanded { get; set; }

    public bool HasPreviewSamples => Summary.BoundedPreviewSamples.Count > 0;

    public bool RequiresSeparateVisionConfirmation => Summary.IncludesImages;

    public bool CanConfirm => IsBatchConfirmed && (!RequiresSeparateVisionConfirmation || IsVisionUploadConfirmed);

    public CloudBatchConsentToken? IssuedConsentToken { get; private set; }

    public bool WasCancelled { get; private set; }

    [RelayCommand]
    private void Confirm()
    {
        if (!CanConfirm)
        {
            return;
        }

        WasCancelled = false;
        IssuedConsentToken = new CloudBatchConsentToken(
            ConsentId: Guid.NewGuid(),
            ManifestId: Summary.ManifestId,
            ManifestDigest: Summary.ManifestDigest,
            ScopeFingerprint: Summary.ScopeFingerprint,
            ConfirmedUtc: DateTimeOffset.UtcNow,
            AllowsImages: Summary.IncludesImages && IsVisionUploadConfirmed);
    }

    [RelayCommand]
    private void Cancel()
    {
        WasCancelled = true;
        IssuedConsentToken = null;
    }
}
