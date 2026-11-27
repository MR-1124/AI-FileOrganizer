using System.Collections.ObjectModel;
using AIFileOrganizer.AI;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AIFileOrganizer.ViewModels;

public sealed record InstructionTemplateOption(string Title, string InstructionText);

/// <summary>
/// ViewModel for Organize & Prompt: selects destination root (defaulting to scan root),
/// manages user organization instructions, enforces cloud disclosure with manifest binding,
/// and generates validated staged proposals without mutating the filesystem.
/// </summary>
public sealed partial class OrganizeViewModel : ObservableObject
{
    private readonly ProposalGenerationService _proposalGenerator;
    private readonly IFolderPickerService _folderPicker;
    private readonly IDirectoryMetadataService _directoryMetadataService;
    private readonly SettingsViewModel _settingsViewModel;
    private readonly WorkbenchStateService _workbenchState;
    private CancellationTokenSource? _generateCts;

    public OrganizeViewModel(
        ProposalGenerationService proposalGenerator,
        IFolderPickerService folderPicker,
        IDirectoryMetadataService directoryMetadataService,
        SettingsViewModel settingsViewModel,
        WorkbenchStateService workbenchState)
    {
        _proposalGenerator = proposalGenerator ?? throw new ArgumentNullException(nameof(proposalGenerator));
        _folderPicker = folderPicker ?? throw new ArgumentNullException(nameof(folderPicker));
        _directoryMetadataService = directoryMetadataService ?? throw new ArgumentNullException(nameof(directoryMetadataService));
        _settingsViewModel = settingsViewModel ?? throw new ArgumentNullException(nameof(settingsViewModel));
        _workbenchState = workbenchState ?? throw new ArgumentNullException(nameof(workbenchState));

        InstructionTemplates = new ObservableCollection<InstructionTemplateOption>
        {
            new("By Category & Year", "Group documents, images, text files, and archives by category and year."),
            new("Invoices & Receipts", "Organize invoices, tax documents, and receipts under Finance/ by year."),
            new("Media by Date", "Group photos and audio/video files by year and month."),
            new("Normalize with Dates", "Group by category and normalize filenames with YYYY-MM-DD_ prefix.")
        };

        _workbenchState.SessionChanged += (_, _) => SyncFromActiveSession();
        SyncFromActiveSession();
    }

    public ObservableCollection<InstructionTemplateOption> InstructionTemplates { get; }

    /// <summary>
    /// Optional UI callback invoked when Cloud AI is active to show CloudDisclosureDialog and return user consent.
    /// </summary>
    public Func<CloudDisclosureSummary, Task<CloudBatchConsentToken?>>? CloudDisclosurePrompter { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveSession))]
    [NotifyPropertyChangedFor(nameof(CanGenerateProposals))]
    public partial Guid? ActiveSessionId { get; private set; }

    [ObservableProperty]
    public partial string SessionSummaryText { get; private set; } =
        "No completed scan loaded yet. Run a Surface or Deep Scan first in Scan & Scope.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGenerateProposals))]
    public partial string DestinationRootPath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DestinationStatusMessage { get; private set; } =
        "Defaults to the scanned folder root. Browse to choose a separate destination folder if desired.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGenerateProposals))]
    public partial string InstructionText { get; set; } =
        "Group documents, images, text files, and archives by category and year.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGenerateProposals))]
    public partial bool IsGenerating { get; private set; }

    [ObservableProperty]
    public partial bool HasGeneratedPlan { get; private set; }

    [ObservableProperty]
    public partial string GenerationStatusMessage { get; private set; } =
        "Ready to generate non-destructive proposals.";

    public string ActiveAiPostureLabel => _settingsViewModel.ActivePostureSummary;

    public bool HasActiveSession => ActiveSessionId.HasValue && _workbenchState.ActiveSessionItems.Count > 0;

    public bool CanGenerateProposals =>
        HasActiveSession
        && !IsGenerating
        && !string.IsNullOrWhiteSpace(DestinationRootPath)
        && !string.IsNullOrWhiteSpace(InstructionText);

    partial void OnDestinationRootPathChanged(string value)
    {
        if (_workbenchState.CurrentPlan is not null
            && !string.Equals(_workbenchState.CurrentPlan.DestinationRootPath, value?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            _workbenchState.MarkCurrentPlanStale();
        }
    }

    partial void OnInstructionTextChanged(string value)
    {
        if (_workbenchState.CurrentPlan is not null
            && !string.Equals(_workbenchState.CurrentPlan.Instruction, value?.Trim(), StringComparison.Ordinal))
        {
            _workbenchState.MarkCurrentPlanStale();
        }
    }

    public void RefreshPosture() => OnPropertyChanged(nameof(ActiveAiPostureLabel));

    [RelayCommand]
    private void ApplyTemplate(InstructionTemplateOption? template)
    {
        if (template is null)
        {
            return;
        }

        InstructionText = template.InstructionText;
    }

    [RelayCommand]
    private async Task BrowseDestinationFolderAsync(CancellationToken cancellationToken)
    {
        var pick = await _folderPicker.PickFolderAsync(cancellationToken);
        if (pick.IsCancelled || string.IsNullOrWhiteSpace(pick.SelectedPath))
        {
            return;
        }

        var validation = await _directoryMetadataService.ValidateDirectoryAsync(pick.SelectedPath, cancellationToken);
        if (validation.Status == TargetValidationStatus.Valid && !string.IsNullOrWhiteSpace(validation.CanonicalPath))
        {
            DestinationRootPath = validation.CanonicalPath;
            DestinationStatusMessage = $"Destination root validated: {validation.CanonicalPath}";
        }
        else
        {
            DestinationStatusMessage = $"Destination path error: {validation.Message}";
        }
    }

    [RelayCommand]
    private void ResetDestinationToScanRoot()
    {
        if (_workbenchState.ActiveSession is not null)
        {
            DestinationRootPath = _workbenchState.ActiveSession.RootPath;
            DestinationStatusMessage = "Destination root set to active scan root.";
        }
    }

    [RelayCommand]
    private async Task GenerateProposalsAsync()
    {
        var session = _workbenchState.ActiveSession;
        var items = _workbenchState.ActiveSessionItems;
        if (session is null || items.Count == 0)
        {
            GenerationStatusMessage = "No scanned items available. Complete a scan first.";
            return;
        }

        if (string.IsNullOrWhiteSpace(DestinationRootPath))
        {
            GenerationStatusMessage = "Choose a valid destination root before generating proposals.";
            return;
        }

        var dirValidation = await _directoryMetadataService.ValidateDirectoryAsync(DestinationRootPath);
        if (dirValidation.Status != TargetValidationStatus.Valid || string.IsNullOrWhiteSpace(dirValidation.CanonicalPath))
        {
            GenerationStatusMessage = $"Invalid destination root: {dirValidation.Message}";
            return;
        }

        DestinationRootPath = dirValidation.CanonicalPath;
        _generateCts?.Cancel();
        _generateCts = new CancellationTokenSource();
        IsGenerating = true;
        GenerationStatusMessage = "Evaluating scan inventory, semantic signals, path policy, and conflicts…";

        try
        {
            var policy = await PrepareRoutingPolicyWithDisclosureAsync(session, items);
            if (policy is null)
            {
                GenerationStatusMessage = "Cloud disclosure cancelled or unconfirmed. Switched/kept safe without transmitting data.";
                return;
            }

            var plan = await _proposalGenerator.GeneratePlanAsync(
                new ProposalGenerationOptions(
                    SessionId: session.SessionId,
                    SourceRootPath: session.RootPath,
                    DestinationRootPath: DestinationRootPath,
                    Instruction: InstructionText,
                    ScannedItems: items,
                    ActiveExclusions: _workbenchState.ActiveExclusions,
                    RoutingPolicy: policy),
                _generateCts.Token);

            _workbenchState.SetOrganizationPlan(plan);
            HasGeneratedPlan = true;

            var actionable = plan.Proposals.Count(p => p.Action != ProposalAction.NoChange);
            var conflicts = plan.Proposals.Count(p => p.ConflictKind != ConflictKind.None);
            var abstained = plan.Proposals.Count(p => p.IsAbstained);

            GenerationStatusMessage =
                $"Generated {plan.Proposals.Count} proposal(s): {actionable} actionable move/rename, {conflicts} conflict(s), {abstained} abstained. Zero files modified.";
        }
        catch (OperationCanceledException)
        {
            GenerationStatusMessage = "Proposal generation cancelled cleanly. Zero files touched.";
        }
        catch (Exception ex)
        {
            GenerationStatusMessage = $"Proposal generation failed safely: {ex.Message}";
        }
        finally
        {
            IsGenerating = false;
        }
    }

    [RelayCommand]
    private void CancelGeneration()
    {
        _generateCts?.Cancel();
    }

    [RelayCommand]
    private void OpenReviewWorkbench()
    {
        _workbenchState.RequestNavigation(NavigationDestination.Review);
    }

    private async Task<AnalysisRoutingPolicy?> PrepareRoutingPolicyWithDisclosureAsync(
        ScanSessionRecord session,
        IReadOnlyList<ScannedFileRecord> items)
    {
        var basePolicy = _settingsViewModel.BuildAnalysisRoutingPolicy();
        var isCloud = !basePolicy.LocalOnlyMode
            && basePolicy.IsAnalysisEnabled
            && !string.Equals(basePolicy.SelectedProviderId, AIProviderCatalog.OllamaProviderId, StringComparison.OrdinalIgnoreCase);

        if (!isCloud)
        {
            return basePolicy;
        }

        // Only build cloud disclosure for items not yet enriched and eligible
        var pendingItems = items
            .Where(i => i.ExtractionStatus is not (ExtractionStatus.Corrupt or ExtractionStatus.Encrypted or ExtractionStatus.AccessDenied or ExtractionStatus.Error))
            .Where(i => string.IsNullOrWhiteSpace(i.SafeMetadataJson) || !i.SafeMetadataJson.Contains("\"ai_category\"", StringComparison.Ordinal))
            .ToList();

        if (pendingItems.Count == 0)
        {
            // All eligible items already have persisted local/prior metadata signals; no cloud call needed!
            return basePolicy with { IsAnalysisEnabled = false };
        }

        var descriptor = AIProviderCatalog.FindCloudProvider(basePolicy.SelectedProviderId);
        if (descriptor is null)
        {
            return null;
        }

        // Build immutable Phase 6A CloudBatchManifest (metadata-only during proposal generation, zero full paths, zero raw content)
        var manifestItems = pendingItems.Select(i => new CloudBatchManifestItem(
            CorrelationId: i.ItemId,
            LeafFileName: i.FileName,
            Extension: i.Extension,
            SizeBytes: i.SizeBytes,
            ModifiedUtc: i.ModifiedUtc,
            FileFamily: i.DetectedFamily,
            AllowTextExcerpt: false,
            AllowImage: false,
            SafeMetadataKeys: null)).ToList();

        var manifest = CloudBatchManifest.Create(manifestItems, includesTextExcerpts: false, includesImages: false);
        var previewSamples = pendingItems
            .Take(5)
            .Select(i => new CloudDisclosurePreviewItem(i.FileName, "MetadataOnly", $"{i.Extension} · {i.SizeBytes} bytes"))
            .ToList();

        var summary = CloudDisclosureSummary.Create(
            descriptor,
            basePolicy.SelectedModelId,
            manifest,
            excludedFilesCount: (int)session.SkippedCount,
            estimatedPayloadBytes: pendingItems.Count * 160L,
            previewSamples);

        if (CloudDisclosurePrompter is null)
        {
            // Without explicit interactive user confirmation, cloud calls remain blocked.
            return null;
        }

        var consent = await CloudDisclosurePrompter(summary);
        if (consent is null)
        {
            return null;
        }

        return basePolicy with
        {
            DisclosedScope = summary,
            ConsentToken = consent,
            ApprovedManifest = manifest
        };
    }

    private void SyncFromActiveSession()
    {
        var session = _workbenchState.ActiveSession;
        var items = _workbenchState.ActiveSessionItems;
        if (session is null)
        {
            ActiveSessionId = null;
            SessionSummaryText = "No completed scan loaded yet. Run a Surface or Deep Scan first in Scan & Scope.";
            return;
        }

        ActiveSessionId = session.SessionId;
        if (string.IsNullOrWhiteSpace(DestinationRootPath))
        {
            DestinationRootPath = session.RootPath;
        }

        var familyBreakdown = items
            .GroupBy(i => i.DetectedFamily?.ToString() ?? "Other/Unsupported")
            .OrderByDescending(g => g.Count())
            .Select(g => $"{g.Count()} {g.Key}");

        SessionSummaryText =
            $"Scan root: {session.RootPath} · {items.Count} item(s) ready ({string.Join(", ", familyBreakdown)}) · Skipped: {session.SkippedCount}";
    }
}
