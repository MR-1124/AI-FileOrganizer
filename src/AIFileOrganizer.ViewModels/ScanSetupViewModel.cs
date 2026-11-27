using System.Collections.ObjectModel;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AIFileOrganizer.ViewModels;

/// <summary>
/// High-level state for the target folder/drive validation panel.
/// </summary>
public enum TargetSelectionState
{
    Empty = 0,
    Validating = 1,
    Valid = 2,
    PickerCancelled = 3,
    Error = 4
}

/// <summary>
/// ViewModel for the Phase 2 Scan & Scope configuration page.
/// Supports folder picking, drive selection, path validation, exclusion editing, and scan mode selection.
/// Never initiates recursive scanning, content extraction, or file mutations.
/// </summary>
public sealed partial class ScanSetupViewModel : ObservableObject
{
    private readonly IFolderPickerService _folderPickerService;
    private readonly IDirectoryMetadataService _directoryMetadataService;
    private readonly IFileScannerService? _scannerService;
    private readonly IScanSessionStore? _sessionStore;
    private readonly WorkbenchStateService? _workbenchState;
    private bool _suppressDriveSelectionSync;
    private CancellationTokenSource? _scanCts;

    public ScanSetupViewModel(
        IFolderPickerService folderPickerService,
        IDirectoryMetadataService directoryMetadataService,
        IFileScannerService? scannerService = null,
        IScanSessionStore? sessionStore = null,
        WorkbenchStateService? workbenchState = null)
    {
        _folderPickerService = folderPickerService ?? throw new ArgumentNullException(nameof(folderPickerService));
        _directoryMetadataService = directoryMetadataService ?? throw new ArgumentNullException(nameof(directoryMetadataService));
        _scannerService = scannerService;
        _sessionStore = sessionStore;
        _workbenchState = workbenchState;

        AvailableDrives = new ObservableCollection<DriveOption>(_directoryMetadataService.GetAvailableDrives());
        Exclusions = new ObservableCollection<ExclusionRuleViewModel>();
        DeepScanFamilies = new ObservableCollection<DeepScanFamilyViewModel>(
            DefaultConfigurationCatalog.CreateDeepScanFamilies().Select(f => new DeepScanFamilyViewModel(f)));

        LoadDefaultExclusions();

        if (_scannerService is not null)
        {
            ScanAvailabilityMessage =
                "Read-only scanning enabled (Surface & Deep modes). Zero user files are modified during scan.";
        }
    }

    public ObservableCollection<DriveOption> AvailableDrives { get; }

    public ObservableCollection<ExclusionRuleViewModel> Exclusions { get; }

    public ObservableCollection<DeepScanFamilyViewModel> DeepScanFamilies { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoading))]
    [NotifyPropertyChangedFor(nameof(IsEmptyState))]
    [NotifyPropertyChangedFor(nameof(HasValidatedTarget))]
    [NotifyPropertyChangedFor(nameof(HasValidationError))]
    [NotifyPropertyChangedFor(nameof(IsPickerCancelled))]
    [NotifyPropertyChangedFor(nameof(ScopeSummaryText))]
    [NotifyPropertyChangedFor(nameof(CanStartLiveScan))]
    public partial TargetSelectionState SelectionState { get; private set; } = TargetSelectionState.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScopeSummaryText))]
    public partial string? ValidatedTargetPath { get; private set; }

    [ObservableProperty]
    public partial string? ValidatedDriveFormat { get; private set; }

    [ObservableProperty]
    public partial bool IsDriveRootTarget { get; private set; }

    [ObservableProperty]
    public partial string TargetStatusMessage { get; private set; } =
        "No folder or drive selected yet. Choose a folder or drive to verify directory access and configure scan scope.";

    [ObservableProperty]
    public partial string PathInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial DriveOption? SelectedDrive { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSurfaceMode))]
    [NotifyPropertyChangedFor(nameof(IsDeepMode))]
    [NotifyPropertyChangedFor(nameof(ScanModeSummary))]
    [NotifyPropertyChangedFor(nameof(ScopeSummaryText))]
    public partial ScanMode SelectedScanMode { get; set; } = ScanMode.Surface;

    [ObservableProperty]
    public partial bool EnableVisionAnalysis { get; set; }

    [ObservableProperty]
    public partial string NewExclusionPattern { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasExclusionInputError))]
    public partial string? ExclusionInputError { get; private set; }

    [ObservableProperty]
    public partial string ScanAvailabilityMessage { get; private set; } =
        "Phase 2 shell only: scanning, content extraction, AI proposals, and file changes are disabled until Phases 3–6.";

    public bool IsLoading => SelectionState == TargetSelectionState.Validating;

    public bool IsEmptyState => SelectionState == TargetSelectionState.Empty;

    public bool HasValidatedTarget => SelectionState == TargetSelectionState.Valid;

    public bool HasValidationError => SelectionState == TargetSelectionState.Error;

    public bool IsPickerCancelled => SelectionState == TargetSelectionState.PickerCancelled;

    public bool HasExclusionInputError => !string.IsNullOrWhiteSpace(ExclusionInputError);

    public bool IsSurfaceMode
    {
        get => SelectedScanMode == ScanMode.Surface;
        set
        {
            if (value)
            {
                SelectedScanMode = ScanMode.Surface;
            }
        }
    }

    public bool IsDeepMode
    {
        get => SelectedScanMode == ScanMode.Deep;
        set
        {
            if (value)
            {
                SelectedScanMode = ScanMode.Deep;
            }
        }
    }

    public bool CanExecuteScanInCurrentPhase => false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartLiveScan))]
    public partial bool IsScanning { get; private set; }

    [ObservableProperty]
    public partial bool IsScanPaused { get; private set; }

    [ObservableProperty]
    public partial bool IsIndeterminateProgress { get; private set; }

    [ObservableProperty]
    public partial double ScanProgressPercent { get; private set; }

    [ObservableProperty]
    public partial string ScanStageText { get; private set; } = "Idle";

    [ObservableProperty]
    public partial long DiscoveredCount { get; private set; }

    [ObservableProperty]
    public partial long ProcessedCount { get; private set; }

    [ObservableProperty]
    public partial long SkippedCount { get; private set; }

    [ObservableProperty]
    public partial long ErrorCount { get; private set; }

    [ObservableProperty]
    public partial bool HasCompletedScan { get; private set; }

    public bool CanStartLiveScan => _scannerService is not null && HasValidatedTarget && !IsScanning;

    [RelayCommand]
    private async Task StartScanAsync()
    {
        if (_scannerService is null || !HasValidatedTarget || IsScanning)
        {
            return;
        }

        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        IsScanning = true;
        IsScanPaused = false;
        HasCompletedScan = false;
        IsIndeterminateProgress = true;
        ScanProgressPercent = 0;
        ScanStageText = "Discovering Paths…";
        DiscoveredCount = 0;
        ProcessedCount = 0;
        SkippedCount = 0;
        ErrorCount = 0;

        try
        {
            var config = BuildConfigurationSnapshot();
            var progress = new Progress<ScanProgressSnapshot>(snap =>
            {
                IsIndeterminateProgress = !snap.IsTotalKnown;
                DiscoveredCount = snap.DiscoveredCount;
                ProcessedCount = snap.ProcessedCount;
                SkippedCount = snap.SkippedCount;
                ErrorCount = snap.ErrorCount;
                ScanStageText = snap.Stage.ToString();
                if (snap.IsTotalKnown && snap.DiscoveredCount > 0)
                {
                    ScanProgressPercent = Math.Clamp(100.0 * snap.ProcessedCount / snap.DiscoveredCount, 0, 100);
                }
            });

            var result = await _scannerService.RunScanAsync(config, progress, null, null, _scanCts.Token);
            if (_sessionStore is not null)
            {
                var allItems = new List<ScannedFileRecord>();
                const int pageSize = 1000;
                for (var offset = 0; ; offset += pageSize)
                {
                    var page = await _sessionStore.GetSessionItemsPageAsync(result.Session.SessionId, offset, pageSize);
                    if (page.Count == 0) break;
                    allItems.AddRange(page);
                    if (page.Count < pageSize) break;
                }

                _workbenchState?.SetCompletedScanSession(result.Session, allItems, config.ActiveExclusions);
            }

            HasCompletedScan = result.Session.Status == ScanSessionStatus.Completed;
            ScanStageText = result.WasCancelled
                ? "Cancelled cleanly"
                : $"Completed ({result.Session.ProcessedCount} inspected)";
            ScanAvailabilityMessage = result.WasCancelled
                ? "Scan cancelled cleanly; no user files were modified."
                : $"Scan complete: {result.Session.ProcessedCount} file(s) ready for Organize & Prompt.";
        }
        catch (Exception ex)
        {
            ScanStageText = $"Scan error: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
            IsScanPaused = false;
            IsIndeterminateProgress = false;
        }
    }

    [RelayCommand]
    private void CancelScan()
    {
        _scanCts?.Cancel();
    }

    [RelayCommand]
    private void ProceedToOrganize()
    {
        _workbenchState?.RequestNavigation(NavigationDestination.Organize);
    }

    public string ScanModeSummary => SelectedScanMode == ScanMode.Surface
        ? "Surface Scan: inspects names, paths, extensions, sizes, and timestamps only. Zero file contents read."
        : "Deep Scan: extracts bounded text & metadata for selected families (enabled in Phase 3).";

    public string ScopeSummaryText
    {
        get
        {
            var target = string.IsNullOrWhiteSpace(ValidatedTargetPath)
                ? "None selected"
                : ValidatedTargetPath;
            var activeCount = Exclusions.Count(e => e.IsEnabled);
            return $"Target: {target} | Mode: {SelectedScanMode} | Active exclusions: {activeCount}";
        }
    }

    partial void OnSelectedDriveChanged(DriveOption? value)
    {
        if (_suppressDriveSelectionSync || value is null)
        {
            return;
        }

        PathInput = value.RootPath;
        _ = ValidatePathInternalAsync(value.RootPath);
    }

    [RelayCommand]
    private void RefreshDrives()
    {
        _suppressDriveSelectionSync = true;
        try
        {
            var previousRoot = SelectedDrive?.RootPath;
            AvailableDrives.Clear();
            foreach (var drive in _directoryMetadataService.GetAvailableDrives())
            {
                AvailableDrives.Add(drive);
            }

            if (!string.IsNullOrEmpty(previousRoot))
            {
                SelectedDrive = AvailableDrives.FirstOrDefault(
                    d => string.Equals(d.RootPath, previousRoot, StringComparison.OrdinalIgnoreCase));
            }
        }
        finally
        {
            _suppressDriveSelectionSync = false;
        }
    }

    [RelayCommand]
    private async Task BrowseFolderAsync(CancellationToken cancellationToken)
    {
        var previousState = SelectionState;
        var previousPath = ValidatedTargetPath;
        var previousFormat = ValidatedDriveFormat;
        var previousIsDriveRoot = IsDriveRootTarget;

        SelectionState = TargetSelectionState.Validating;
        TargetStatusMessage = "Opening Windows folder picker…";

        FolderPickResult pickResult;
        try
        {
            pickResult = await _folderPickerService.PickFolderAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            RestoreCancelledPickerState(previousState, previousPath, previousFormat, previousIsDriveRoot);
            return;
        }
        catch (Exception ex)
        {
            SelectionState = TargetSelectionState.Error;
            TargetStatusMessage = $"Unable to open folder picker: {ex.Message}";
            return;
        }

        if (pickResult.IsCancelled)
        {
            RestoreCancelledPickerState(previousState, previousPath, previousFormat, previousIsDriveRoot);
            return;
        }

        if (!string.IsNullOrWhiteSpace(pickResult.ErrorMessage))
        {
            SelectionState = TargetSelectionState.Error;
            TargetStatusMessage = pickResult.ErrorMessage;
            return;
        }

        PathInput = pickResult.SelectedPath ?? string.Empty;
        await ValidatePathInternalAsync(pickResult.SelectedPath, cancellationToken);
    }

    [RelayCommand]
    private Task ApplyPathInputAsync(CancellationToken cancellationToken)
    {
        return ValidatePathInternalAsync(PathInput, cancellationToken);
    }

    [RelayCommand]
    private void ClearTarget()
    {
        _suppressDriveSelectionSync = true;
        try
        {
            SelectedDrive = null;
        }
        finally
        {
            _suppressDriveSelectionSync = false;
        }

        PathInput = string.Empty;
        ValidatedTargetPath = null;
        ValidatedDriveFormat = null;
        IsDriveRootTarget = false;
        SelectionState = TargetSelectionState.Empty;
        TargetStatusMessage =
            "Selection cleared. Choose a folder or drive to verify directory access and configure scan scope.";
    }

    [RelayCommand]
    private void AddCustomExclusion()
    {
        var trimmed = NewExclusionPattern?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            ExclusionInputError = "Enter a folder name, path, or glob pattern (for example: *.tmp or Archive_Old).";
            return;
        }

        if (Exclusions.Any(e => string.Equals(e.Pattern, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            ExclusionInputError = $"Exclusion '{trimmed}' is already listed.";
            return;
        }

        ExclusionInputError = null;
        Exclusions.Add(new ExclusionRuleViewModel(new ExclusionRule(
            Id: Guid.NewGuid(),
            Pattern: trimmed,
            Kind: ExclusionKind.CustomPathOrGlob,
            Description: "User-added exclusion pattern",
            IsDefault: false,
            IsEnabled: true)));

        NewExclusionPattern = string.Empty;
        OnPropertyChanged(nameof(ScopeSummaryText));
    }

    [RelayCommand]
    private void RemoveExclusion(ExclusionRuleViewModel? rule)
    {
        if (rule is null || !rule.CanRemove)
        {
            return;
        }

        Exclusions.Remove(rule);
        OnPropertyChanged(nameof(ScopeSummaryText));
    }

    [RelayCommand]
    private void ResetExclusions()
    {
        ExclusionInputError = null;
        NewExclusionPattern = string.Empty;
        LoadDefaultExclusions();
        OnPropertyChanged(nameof(ScopeSummaryText));
    }

    [RelayCommand]
    private void NotifyScanUnavailable()
    {
        ScanAvailabilityMessage =
            "Scan execution is not implemented in Phase 2. This shell validates configuration only; recursive scanning begins in Phase 3.";
    }

    public ScanConfiguration BuildConfigurationSnapshot()
    {
        var enabledFamilies = SelectedScanMode == ScanMode.Deep
            ? DeepScanFamilies.Where(f => f.IsEnabled).Select(f => f.Family).ToList()
            : [];

        var activeExclusions = Exclusions
            .Where(e => e.IsEnabled)
            .Select(e => e.ToModel())
            .ToList();

        return new ScanConfiguration(
            TargetPath: ValidatedTargetPath,
            Mode: SelectedScanMode,
            EnabledFamilies: enabledFamilies,
            EnableVisionAnalysis: SelectedScanMode == ScanMode.Deep && EnableVisionAnalysis,
            ActiveExclusions: activeExclusions);
    }

    private async Task ValidatePathInternalAsync(
        string? rawPath,
        CancellationToken cancellationToken = default)
    {
        SelectionState = TargetSelectionState.Validating;
        TargetStatusMessage = "Checking directory metadata and permissions…";

        TargetValidationResult result;
        try
        {
            result = await _directoryMetadataService.ValidateDirectoryAsync(rawPath, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            SelectionState = TargetSelectionState.Empty;
            TargetStatusMessage = "Path check cancelled.";
            return;
        }
        catch (Exception ex)
        {
            SelectionState = TargetSelectionState.Error;
            TargetStatusMessage = $"Unexpected error while inspecting folder metadata: {ex.Message}";
            return;
        }

        switch (result.Status)
        {
            case TargetValidationStatus.Valid:
                ValidatedTargetPath = result.CanonicalPath;
                ValidatedDriveFormat = result.DriveFormat;
                IsDriveRootTarget = result.IsDriveRoot;
                PathInput = result.CanonicalPath ?? string.Empty;
                SelectionState = TargetSelectionState.Valid;
                TargetStatusMessage = result.Message;
                SyncDriveSelection(result.CanonicalPath);
                break;

            case TargetValidationStatus.Empty:
                ValidatedTargetPath = null;
                ValidatedDriveFormat = null;
                IsDriveRootTarget = false;
                SelectionState = TargetSelectionState.Empty;
                TargetStatusMessage = result.Message;
                break;

            default:
                ValidatedTargetPath = null;
                ValidatedDriveFormat = null;
                IsDriveRootTarget = false;
                SelectionState = TargetSelectionState.Error;
                TargetStatusMessage = result.Message;
                break;
        }
    }

    private void RestoreCancelledPickerState(
        TargetSelectionState previousState,
        string? previousPath,
        string? previousFormat,
        bool previousIsDriveRoot)
    {
        ValidatedTargetPath = previousPath;
        ValidatedDriveFormat = previousFormat;
        IsDriveRootTarget = previousIsDriveRoot;

        if (previousState == TargetSelectionState.Valid && !string.IsNullOrWhiteSpace(previousPath))
        {
            SelectionState = TargetSelectionState.Valid;
            TargetStatusMessage = $"Folder selection cancelled. Keeping validated target: {previousPath}";
        }
        else
        {
            SelectionState = TargetSelectionState.PickerCancelled;
            TargetStatusMessage = "Folder selection was cancelled. Choose a folder or drive when ready.";
        }
    }

    private void SyncDriveSelection(string? canonicalPath)
    {
        _suppressDriveSelectionSync = true;
        try
        {
            if (string.IsNullOrWhiteSpace(canonicalPath))
            {
                SelectedDrive = null;
                return;
            }

            SelectedDrive = AvailableDrives.FirstOrDefault(
                d => string.Equals(d.RootPath, canonicalPath, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _suppressDriveSelectionSync = false;
        }
    }

    private void LoadDefaultExclusions()
    {
        Exclusions.Clear();
        foreach (var rule in DefaultConfigurationCatalog.CreateDefaultExclusions())
        {
            var vm = new ExclusionRuleViewModel(rule);
            vm.PropertyChanged += (_, _) => OnPropertyChanged(nameof(ScopeSummaryText));
            Exclusions.Add(vm);
        }
    }
}
