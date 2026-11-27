using AIFileOrganizer.AI;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Scanning.Parsing;
using AIFileOrganizer.ViewModels;

namespace AIFileOrganizer.App.Services;

/// <summary>
/// Ephemeral per-item bridge connecting deep scan extraction directly to RoutedFileAnalysisService.
/// Enforces Local-Only blocking, pre-send cloud consent, and immediate buffer zeroing/cleanup.
/// </summary>
public sealed class EphemeralScanAnalysisBridge : IEphemeralExtractionConsumer
{
    private readonly RoutedFileAnalysisService _routedService;
    private readonly SettingsViewModel _settingsViewModel;

    public EphemeralScanAnalysisBridge(
        RoutedFileAnalysisService routedService,
        SettingsViewModel settingsViewModel)
    {
        _routedService = routedService;
        _settingsViewModel = settingsViewModel;
    }

    public async Task<IReadOnlyDictionary<string, string>?> ConsumeAsync(
        EphemeralExtractionHandoff handoff,
        ScanConfiguration configuration,
        CancellationToken cancellationToken)
    {
        // Note: Cloud batch disclosure/consent is passed explicitly by the caller once Phase 6 batch orchestration runs.
        // Without explicit batch consent, RoutedFileAnalysisService guarantees zero cloud transmissions.
        var policy = _settingsViewModel.BuildAnalysisRoutingPolicy();
        if (!policy.IsAnalysisEnabled)
        {
            return null;
        }

        using var input = new EphemeralAnalysisInput(
            correlationId: Guid.NewGuid(),
            leafFileName: handoff.Candidate.FileName,
            extension: handoff.Candidate.Extension,
            sizeBytes: handoff.Candidate.SizeBytes,
            modifiedUtc: handoff.Candidate.ModifiedUtc,
            detectedFamily: handoff.Extraction.Family,
            safeMetadata: handoff.Extraction.SafeMetadata,
            ephemeralTextExcerpt: handoff.Extraction.EphemeralText,
            ownedImageBytes: handoff.ImageBytes.IsEmpty ? null : handoff.ImageBytes.ToArray(),
            imageMimeType: handoff.ImageMimeType);

        var effectivePolicy = policy with
        {
            AllowVision = policy.AllowVision && configuration.EnableVisionAnalysis
        };

        var response = await _routedService
            .AnalyzeSingleAsync(input, effectivePolicy, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccess || response.Signal is null)
        {
            return new Dictionary<string, string>
            {
                ["ai_status"] = response.ErrorKind.ToString()
            };
        }

        var tags = new Dictionary<string, string>
        {
            ["ai_status"] = "Analyzed",
            ["ai_confidence"] = response.Signal.Confidence.ToString(),
            ["ai_abstained"] = response.Signal.IsAbstained ? "true" : "false"
        };

        if (!string.IsNullOrWhiteSpace(response.Signal.DetectedCategory))
        {
            tags["ai_category"] = response.Signal.DetectedCategory;
        }

        if (response.Signal.TopicLabels.Count > 0)
        {
            tags["ai_topics"] = string.Join(", ", response.Signal.TopicLabels);
        }

        return tags;
    }
}
