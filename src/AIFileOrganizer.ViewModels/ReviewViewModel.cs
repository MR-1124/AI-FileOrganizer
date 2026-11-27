using System.Collections.ObjectModel;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AIFileOrganizer.ViewModels;

public enum ProposalFilterKind
{
    All = 0,
    MovesAndRenames = 1,
    ConflictsOnly = 2,
    LowOrAbstain = 3,
    SelectedOnly = 4
}

/// <summary>
/// Row ViewModel wrapping an <see cref="OrganizationProposal"/> for Review & Apply inspection,
/// inline destination editing with live path-policy validation, and non-destructive conflict choice.
/// </summary>
public sealed partial class ProposalItemViewModel : ObservableObject
{
    private readonly ReviewViewModel _owner;
    private bool _suppressCallbacks;

    internal ProposalItemViewModel(OrganizationProposal model, ReviewViewModel owner)
    {
        Model = model;
        _owner = owner;
        _suppressCallbacks = true;
        IsSelected = model.IsSelected;
        EditableDestinationPath = model.EffectiveDestinationPath ?? model.ProposedDestinationPath ?? string.Empty;
        _suppressCallbacks = false;
    }

    public OrganizationProposal Model { get; private set; }

    public Guid ProposalId => Model.ProposalId;
    public string SourceCanonicalPath => Model.SourceCanonicalPath;
    public string SourceRelativePath => Model.SourceRelativePath;
    public string SourceFileName => Model.SourceFileName;
    public ProposalAction Action => Model.Action;
    public string ActionBadgeText => Model.Action.ToString();
    public string ReasonSummary => Model.ReasonSummary;
    public string EvidenceSummary => Model.EvidenceSummary;
    public ProposalConfidence Confidence => Model.Confidence;
    public string ConfidenceBadgeText => Model.IsAbstained ? "Abstained" : Model.Confidence.ToString();
    public ProposalValidationStatus ValidationStatus => Model.ValidationStatus;
    public string? ValidationMessage => Model.ValidationMessage;
    public ConflictKind ConflictKind => Model.ConflictKind;
    public string? ConflictMessage => Model.ConflictMessage;
    public ConflictResolutionChoice ConflictResolution => Model.ConflictResolution;
    public bool HasConflict => Model.ConflictKind != ConflictKind.None;
    public bool HasUnresolvedConflict => Model.ConflictKind != ConflictKind.None && Model.ConflictResolution == ConflictResolutionChoice.None;
    public bool IsInvalidOrBlocked => Model.ValidationStatus is not (ProposalValidationStatus.Valid or ProposalValidationStatus.Abstained);
    public bool CanSelect => Model.Action != ProposalAction.NoChange && Model.ValidationStatus == ProposalValidationStatus.Valid && !Model.IsAbstained && !Model.IsStale;
    public bool IsCrossVolume => Model.IsCrossVolume;
    public bool IsAbstained => Model.IsAbstained;

    public string DisplayedDestination =>
        Model.Action == ProposalAction.NoChange
            ? "(No Change)"
            : Model.EffectiveDestinationPath ?? Model.ProposedDestinationPath ?? "(None)";

    public string ConflictBadgeText => Model.ConflictKind switch
    {
        ConflictKind.None => string.Empty,
        _ when Model.ConflictResolution != ConflictResolutionChoice.None => $"{Model.ConflictKind} ({Model.ConflictResolution})",
        _ => $"{Model.ConflictKind} (Needs Skip / Keep Both)"
    };

    public string WarningOrValidationSummary
    {
        get
        {
            var parts = new List<string>();
            if (Model.IsStale) parts.Add("Stale plan — regenerate proposals.");
            if (Model.IsCrossVolume) parts.Add("Cross-volume move (copy + SHA-256 verify).");
            if (Model.ValidationStatus != ProposalValidationStatus.Valid && !string.IsNullOrWhiteSpace(Model.ValidationMessage))
                parts.Add(Model.ValidationMessage);
            if (!string.IsNullOrWhiteSpace(Model.ConflictMessage))
                parts.Add(Model.ConflictMessage);
            return parts.Count == 0 ? "Validated and ready." : string.Join(" · ", parts);
        }
    }

    public string AccessibilityRowName =>
        $"{ActionBadgeText}: {SourceFileName} to {DisplayedDestination}. Confidence {ConfidenceBadgeText}. {WarningOrValidationSummary}";

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    public partial string EditableDestinationPath { get; set; }

    partial void OnIsSelectedChanged(bool value)
    {
        if (_suppressCallbacks) return;
        _owner.HandleRowSelectionChanged(this, value);
    }

    partial void OnEditableDestinationPathChanged(string value)
    {
        if (_suppressCallbacks) return;
        _owner.HandleRowDestinationEdited(this, value);
    }

    internal void UpdateModel(OrganizationProposal updated, bool syncEditorText = false)
    {
        Model = updated;
        _suppressCallbacks = true;
        IsSelected = updated.IsSelected;
        if (syncEditorText)
        {
            EditableDestinationPath = updated.EffectiveDestinationPath ?? updated.ProposedDestinationPath ?? string.Empty;
        }
        _suppressCallbacks = false;

        OnPropertyChanged(nameof(Model));
        OnPropertyChanged(nameof(Action));
        OnPropertyChanged(nameof(ActionBadgeText));
        OnPropertyChanged(nameof(ReasonSummary));
        OnPropertyChanged(nameof(EvidenceSummary));
        OnPropertyChanged(nameof(Confidence));
        OnPropertyChanged(nameof(ConfidenceBadgeText));
        OnPropertyChanged(nameof(ValidationStatus));
        OnPropertyChanged(nameof(ValidationMessage));
        OnPropertyChanged(nameof(ConflictKind));
        OnPropertyChanged(nameof(ConflictMessage));
        OnPropertyChanged(nameof(ConflictResolution));
        OnPropertyChanged(nameof(HasConflict));
        OnPropertyChanged(nameof(HasUnresolvedConflict));
        OnPropertyChanged(nameof(IsInvalidOrBlocked));
        OnPropertyChanged(nameof(CanSelect));
        OnPropertyChanged(nameof(IsCrossVolume));
        OnPropertyChanged(nameof(IsAbstained));
        OnPropertyChanged(nameof(DisplayedDestination));
        OnPropertyChanged(nameof(ConflictBadgeText));
        OnPropertyChanged(nameof(WarningOrValidationSummary));
        OnPropertyChanged(nameof(AccessibilityRowName));
    }
}

/// <summary>
/// ViewModel for the Review & Apply split-pane workbench:
/// filtering, live path-edit validation, non-destructive Skip/Keep Both conflict resolution,
/// immutable snapshot generation, and explicit confirmed apply execution.
/// </summary>
public sealed partial class ReviewViewModel : ObservableObject
{
    private readonly WorkbenchStateService _workbenchState;
    private readonly IOrganizationStore? _organizationStore;
    private readonly IFileExecutionService? _executionService;
    private readonly IDiskCollisionProbe _collisionProbe;
    private readonly List<ProposalItemViewModel> _allRows = [];
    private bool _suppressPlanChangedReload;

    public ReviewViewModel(
        WorkbenchStateService workbenchState,
        IOrganizationStore? organizationStore = null,
        IFileExecutionService? executionService = null,
        IDiskCollisionProbe? collisionProbe = null)
    {
        _workbenchState = workbenchState ?? throw new ArgumentNullException(nameof(workbenchState));
        _organizationStore = organizationStore;
        _executionService = executionService;
        _collisionProbe = collisionProbe ?? new ReadOnlyDiskCollisionProbe();

        FilteredProposals = new ObservableCollection<ProposalItemViewModel>();
        FilterOptions =
        [
            ProposalFilterKind.All,
            ProposalFilterKind.MovesAndRenames,
            ProposalFilterKind.ConflictsOnly,
            ProposalFilterKind.LowOrAbstain,
            ProposalFilterKind.SelectedOnly
        ];

        _workbenchState.PlanChanged += (_, _) =>
        {
            if (!_suppressPlanChangedReload)
            {
                LoadPlan(_workbenchState.CurrentPlan);
            }
        };
        LoadPlan(_workbenchState.CurrentPlan);
    }

    public ObservableCollection<ProposalItemViewModel> FilteredProposals { get; }

    public IReadOnlyList<ProposalFilterKind> FilterOptions { get; }

    /// <summary>
    /// Optional UI callback showing ApplyConfirmationDialog and returning true only when the user confirms the immutable plan.
    /// </summary>
    public Func<ApplyConfirmationViewModel, Task<bool>>? ApplyConfirmationPrompter { get; set; }

    [ObservableProperty]
    public partial ProposalItemViewModel? SelectedRow { get; set; }

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial ProposalFilterKind ActiveFilter { get; set; } = ProposalFilterKind.All;

    [ObservableProperty]
    public partial bool HasPlan { get; private set; }

    [ObservableProperty]
    public partial bool IsPlanStale { get; private set; }

    [ObservableProperty]
    public partial int TotalCount { get; private set; }

    [ObservableProperty]
    public partial int SelectedCount { get; private set; }

    [ObservableProperty]
    public partial int SkippedOrNoChangeCount { get; private set; }

    [ObservableProperty]
    public partial int ConflictCount { get; private set; }

    [ObservableProperty]
    public partial int UnresolvedConflictCount { get; private set; }

    [ObservableProperty]
    public partial int InvalidSelectedCount { get; private set; }

    [ObservableProperty]
    public partial bool IsApplying { get; private set; }

    [ObservableProperty]
    public partial string ApprovalGateMessage { get; private set; } =
        "No staged plan loaded yet. Generate proposals in Organize & Prompt.";

    [ObservableProperty]
    public partial string ApplyStatusMessage { get; private set; } =
        "Nothing has been modified on disk.";

    public bool CanApplySelected
    {
        get
        {
            if (IsApplying || _workbenchState.CurrentPlan is null)
            {
                return false;
            }

            var plan = BuildImmutableSnapshot(out _);
            return plan is not null;
        }
    }

    public string SummaryBarText =>
        $"Total: {TotalCount} · Selected: {SelectedCount} · Skipped / NoChange: {SkippedOrNoChangeCount} · Conflicts: {ConflictCount} (Unresolved: {UnresolvedConflictCount})";

    partial void OnSearchQueryChanged(string value) => RefreshFilteredView();
    partial void OnActiveFilterChanged(ProposalFilterKind value) => RefreshFilteredView();

    public void LoadPlan(OrganizationPlanRecord? plan)
    {
        _allRows.Clear();
        FilteredProposals.Clear();
        SelectedRow = null;

        if (plan is null)
        {
            HasPlan = false;
            IsPlanStale = false;
            UpdateMetrics();
            return;
        }

        HasPlan = true;
        IsPlanStale = plan.IsStale;

        foreach (var p in plan.Proposals)
        {
            _allRows.Add(new ProposalItemViewModel(p, this));
        }

        RefreshFilteredView();
        SelectedRow = FilteredProposals.FirstOrDefault();
        UpdateMetrics();
    }

    internal void HandleRowSelectionChanged(ProposalItemViewModel row, bool requestedSelection)
    {
        _workbenchState.InvalidateApprovalPlan();
        var updated = row.Model;
        if (requestedSelection && !row.CanSelect && row.ConflictKind == ConflictKind.None)
        {
            updated = updated with { IsSelected = false };
        }
        else if (requestedSelection && updated.ConflictResolution == ConflictResolutionChoice.Skip)
        {
            // Re-selecting a previously Skip-resolved item requires fresh conflict choice.
            updated = updated with { IsSelected = true, ConflictResolution = ConflictResolutionChoice.None };
        }
        else
        {
            updated = updated with { IsSelected = requestedSelection };
        }

        row.UpdateModel(updated);
        ReanalyzeConflictsAndPersist();
    }

    internal void HandleRowDestinationEdited(ProposalItemViewModel row, string rawNewPath)
    {
        _workbenchState.InvalidateApprovalPlan();
        var plan = _workbenchState.CurrentPlan;
        if (plan is null)
        {
            return;
        }

        var excl = new ExclusionRuleEvaluator(_workbenchState.ActiveExclusions).CreateDestinationPredicate();
        var validation = ProposalPathPolicyValidator.ValidateProposedPath(
            row.SourceCanonicalPath,
            plan.DestinationRootPath,
            rawNewPath,
            excl);

        var updated = validation.IsValid
            ? row.Model with
            {
                ProposedDestinationPath = validation.NormalizedDestinationPath,
                EffectiveDestinationPath = validation.NormalizedDestinationPath,
                Action = validation.ComputedAction,
                ValidationStatus = ProposalValidationStatus.Valid,
                ValidationMessage = validation.Message,
                IsAbstained = false,
                AbstentionReason = null,
                IsCrossVolume = validation.IsCrossVolume,
                IsUserEdited = true,
                ConflictResolution = ConflictResolutionChoice.None,
                IsSelected = validation.ComputedAction != ProposalAction.NoChange
            }
            : row.Model with
            {
                ProposedDestinationPath = rawNewPath,
                EffectiveDestinationPath = null,
                Action = ProposalAction.NoChange,
                ValidationStatus = validation.Status,
                ValidationMessage = validation.Message,
                IsUserEdited = true,
                IsSelected = false
            };

        row.UpdateModel(updated, syncEditorText: false);
        ReanalyzeConflictsAndPersist();
    }

    [RelayCommand]
    private void SetRowConflictSkip(ProposalItemViewModel? row)
    {
        row ??= SelectedRow;
        if (row is null) return;

        _workbenchState.InvalidateApprovalPlan();
        row.UpdateModel(row.Model with
        {
            ConflictResolution = ConflictResolutionChoice.Skip,
            IsSelected = false
        });
        ReanalyzeConflictsAndPersist();
    }

    [RelayCommand]
    private void SetRowConflictKeepBoth(ProposalItemViewModel? row)
    {
        row ??= SelectedRow;
        if (row is null) return;

        _workbenchState.InvalidateApprovalPlan();
        row.UpdateModel(row.Model with
        {
            ConflictResolution = ConflictResolutionChoice.KeepBoth,
            IsSelected = true
        });
        ReanalyzeConflictsAndPersist();
    }

    [RelayCommand]
    private void MarkRowNoChange(ProposalItemViewModel? row)
    {
        row ??= SelectedRow;
        if (row is null) return;

        _workbenchState.InvalidateApprovalPlan();
        row.UpdateModel(row.Model with
        {
            Action = ProposalAction.NoChange,
            ProposedDestinationPath = null,
            EffectiveDestinationPath = null,
            IsSelected = false,
            ConflictKind = ConflictKind.None,
            ConflictResolution = ConflictResolutionChoice.None,
            ValidationStatus = ProposalValidationStatus.Valid,
            ValidationMessage = "Marked No Change by user."
        }, syncEditorText: true);
        ReanalyzeConflictsAndPersist();
    }

    [RelayCommand]
    private void SelectAllValid()
    {
        _workbenchState.InvalidateApprovalPlan();
        foreach (var row in _allRows)
        {
            if (row.CanSelect && row.ConflictResolution != ConflictResolutionChoice.Skip)
            {
                row.UpdateModel(row.Model with { IsSelected = true });
            }
        }
        ReanalyzeConflictsAndPersist();
    }

    [RelayCommand]
    private void DeselectAll()
    {
        _workbenchState.InvalidateApprovalPlan();
        foreach (var row in _allRows)
        {
            row.UpdateModel(row.Model with { IsSelected = false });
        }
        ReanalyzeConflictsAndPersist();
    }

    [RelayCommand]
    private void ResolveAllConflictsSkip()
    {
        _workbenchState.InvalidateApprovalPlan();
        foreach (var row in _allRows.Where(r => r.HasConflict))
        {
            row.UpdateModel(row.Model with { ConflictResolution = ConflictResolutionChoice.Skip, IsSelected = false });
        }
        ReanalyzeConflictsAndPersist();
    }

    [RelayCommand]
    private void ResolveAllConflictsKeepBoth()
    {
        _workbenchState.InvalidateApprovalPlan();
        foreach (var row in _allRows.Where(r => r.HasConflict))
        {
            row.UpdateModel(row.Model with { ConflictResolution = ConflictResolutionChoice.KeepBoth, IsSelected = true });
        }
        ReanalyzeConflictsAndPersist();
    }

    public ApprovedExecutionPlan? BuildImmutableSnapshot(out string? blockReason)
    {
        var plan = _workbenchState.CurrentPlan;
        if (plan is null)
        {
            blockReason = "No organization plan loaded.";
            return null;
        }

        var models = _allRows.Select(r => r.Model).ToList();
        return ApprovalPlanBuilder.BuildImmutablePlan(plan, models, out blockReason);
    }

    [RelayCommand]
    private async Task ApplyApprovedPlanAsync(CancellationToken cancellationToken)
    {
        if (_executionService is null)
        {
            ApplyStatusMessage = "Execution service is not registered.";
            return;
        }

        var immutableSnapshot = BuildImmutableSnapshot(out var blockReason);
        if (immutableSnapshot is null)
        {
            ApprovalGateMessage = blockReason ?? "Cannot apply plan.";
            return;
        }

        ApplyStatusMessage = "Sealing bounded SHA-256 source fingerprints prior to confirmation…";
        var sealedSnapshot = await ApprovalPlanBuilder.SealWithSourceContentHashesAsync(
            immutableSnapshot,
            ApprovalPlanBuilder.DefaultMaxPreApprovalHashBytes,
            cancellationToken);

        _workbenchState.SetPendingApprovalPlan(sealedSnapshot);
        var confirmVm = new ApplyConfirmationViewModel(sealedSnapshot);

        if (ApplyConfirmationPrompter is null)
        {
            _workbenchState.InvalidateApprovalPlan();
            ApplyStatusMessage = "Explicit confirmation dialog is required before applying changes.";
            return;
        }

        var confirmed = await ApplyConfirmationPrompter(confirmVm);
        if (!confirmed || !confirmVm.IsConfirmed)
        {
            _workbenchState.InvalidateApprovalPlan();
            ApplyStatusMessage = "Apply cancelled by user. Zero files touched.";
            return;
        }

        await ExecuteConfirmedSnapshotAsync(sealedSnapshot, cancellationToken);
    }

    public async Task<ApplyExecutionSummary?> ExecuteConfirmedSnapshotAsync(
        ApprovedExecutionPlan confirmedPlan,
        CancellationToken cancellationToken = default)
    {
        if (_executionService is null)
        {
            ApplyStatusMessage = "Execution service is not registered.";
            return null;
        }

        if (_workbenchState.PendingApprovalPlan is null
            || _workbenchState.PendingApprovalPlan.ApprovalId != confirmedPlan.ApprovalId
            || !string.Equals(_workbenchState.PendingApprovalPlan.PlanDigest, confirmedPlan.PlanDigest, StringComparison.Ordinal))
        {
            ApplyStatusMessage = "Approval invalidated: staged proposals or selection changed after confirmation.";
            return null;
        }

        IsApplying = true;
        OnPropertyChanged(nameof(CanApplySelected));
        ApplyStatusMessage = $"Applying {confirmedPlan.Items.Count} approved operation(s) with pre-op TOCTOU revalidation…";

        try
        {
            var progress = new Progress<ApplyProgressSnapshot>(p =>
            {
                ApplyStatusMessage = $"{p.CurrentStage}: {p.ProcessedItems}/{p.TotalItems} (Succeeded {p.SucceededCount}, Skipped {p.SkippedCount}, Failed {p.FailedCount})";
            });

            var summary = await _executionService.ApplyAsync(
                confirmedPlan,
                _workbenchState.ActiveExclusions,
                progress,
                cancellationToken);

            _workbenchState.RecordApplyCompleted(summary);
            ApplyStatusMessage = summary.IsFullSuccess
                ? $"Completed cleanly: {summary.SucceededCount} file(s) organized and journaled."
                : summary.FailureSummary ?? $"Finished with {summary.SucceededCount} succeeded, {summary.SkippedCount} skipped, {summary.FailedCount} failed.";
            return summary;
        }
        catch (OperationCanceledException)
        {
            ApplyStatusMessage = "Apply cancelled. Completed operations are recorded in History & Undo.";
            return null;
        }
        catch (Exception ex)
        {
            ApplyStatusMessage = $"Apply stopped safely: {ex.Message}";
            return null;
        }
        finally
        {
            IsApplying = false;
            OnPropertyChanged(nameof(CanApplySelected));
        }
    }

    [RelayCommand]
    private void ViewHistory()
    {
        _workbenchState.RequestNavigation(NavigationDestination.History);
    }

    private void ReanalyzeConflictsAndPersist()
    {
        var plan = _workbenchState.CurrentPlan;
        if (plan is null)
        {
            UpdateMetrics();
            return;
        }

        var excl = new ExclusionRuleEvaluator(_workbenchState.ActiveExclusions).CreateDestinationPredicate();
        var reanalyzed = new ConflictAnalysisService(_collisionProbe)
            .AnalyzeConflicts(_allRows.Select(r => r.Model).ToList(), excl);

        for (var i = 0; i < _allRows.Count && i < reanalyzed.Count; i++)
        {
            _allRows[i].UpdateModel(reanalyzed[i], syncEditorText: false);
        }

        _suppressPlanChangedReload = true;
        try
        {
            _workbenchState.SetOrganizationPlan(plan with { Proposals = reanalyzed });
        }
        finally
        {
            _suppressPlanChangedReload = false;
        }

        if (_organizationStore is not null)
        {
            _ = _organizationStore.UpdateProposalsAsync(plan.PlanId, reanalyzed);
        }

        UpdateMetrics();
    }

    private void RefreshFilteredView()
    {
        var currentSelectedId = SelectedRow?.ProposalId;
        var q = SearchQuery?.Trim() ?? string.Empty;

        var filtered = _allRows.Where(row =>
        {
            if (!string.IsNullOrEmpty(q))
            {
                var matchesQuery = row.SourceRelativePath.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || row.DisplayedDestination.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || row.ReasonSummary.Contains(q, StringComparison.OrdinalIgnoreCase);
                if (!matchesQuery) return false;
            }

            return ActiveFilter switch
            {
                ProposalFilterKind.MovesAndRenames => row.Action != ProposalAction.NoChange,
                ProposalFilterKind.ConflictsOnly => row.HasConflict,
                ProposalFilterKind.LowOrAbstain => row.IsAbstained || row.Confidence <= ProposalConfidence.Low,
                ProposalFilterKind.SelectedOnly => row.IsSelected,
                _ => true
            };
        }).ToList();

        FilteredProposals.Clear();
        foreach (var item in filtered)
        {
            FilteredProposals.Add(item);
        }

        if (currentSelectedId.HasValue)
        {
            SelectedRow = FilteredProposals.FirstOrDefault(r => r.ProposalId == currentSelectedId.Value);
        }
        SelectedRow ??= FilteredProposals.FirstOrDefault();
    }

    private void UpdateMetrics()
    {
        TotalCount = _allRows.Count;
        SelectedCount = _allRows.Count(r => r.IsSelected && r.Action != ProposalAction.NoChange);
        SkippedOrNoChangeCount = _allRows.Count(r => !r.IsSelected || r.Action == ProposalAction.NoChange || r.ConflictResolution == ConflictResolutionChoice.Skip);
        ConflictCount = _allRows.Count(r => r.HasConflict);
        UnresolvedConflictCount = _allRows.Count(r => r.IsSelected && r.HasUnresolvedConflict);
        InvalidSelectedCount = _allRows.Count(r => r.IsSelected && r.IsInvalidOrBlocked);

        _ = BuildImmutableSnapshot(out var blockReason);
        ApprovalGateMessage = blockReason ?? $"Ready: {SelectedCount} operation(s) ready for explicit confirmation (no overwrite or delete).";

        OnPropertyChanged(nameof(SummaryBarText));
        OnPropertyChanged(nameof(CanApplySelected));
    }
}

/// <summary>
/// ViewModel backing the explicit Final Approval Confirmation dialog bound to an immutable <see cref="ApprovedExecutionPlan"/>.
/// </summary>
public sealed partial class ApplyConfirmationViewModel : ObservableObject
{
    public ApplyConfirmationViewModel(ApprovedExecutionPlan approvedPlan)
    {
        ApprovedPlan = approvedPlan ?? throw new ArgumentNullException(nameof(approvedPlan));
        TotalCount = approvedPlan.Items.Count;
        ActionableCount = approvedPlan.Items.Count(i => i.ConflictResolution != ConflictResolutionChoice.Skip && i.Action != ProposalAction.NoChange);
        MoveCount = approvedPlan.Items.Count(i => i.ConflictResolution != ConflictResolutionChoice.Skip && i.Action == ProposalAction.Move);
        RenameCount = approvedPlan.Items.Count(i => i.ConflictResolution != ConflictResolutionChoice.Skip && i.Action == ProposalAction.Rename);
        MoveAndRenameCount = approvedPlan.Items.Count(i => i.ConflictResolution != ConflictResolutionChoice.Skip && i.Action == ProposalAction.MoveAndRename);
        KeepBothCount = approvedPlan.Items.Count(i => i.ConflictResolution == ConflictResolutionChoice.KeepBoth);
        SkipCount = approvedPlan.Items.Count(i => i.ConflictResolution == ConflictResolutionChoice.Skip);
        CrossVolumeCount = approvedPlan.Items.Count(i => i.ConflictResolution != ConflictResolutionChoice.Skip && i.IsCrossVolume);

        var actionable = approvedPlan.Items.Where(i => i.ConflictResolution != ConflictResolutionChoice.Skip && i.Action != ProposalAction.NoChange).ToList();
        HashedVerificationCount = actionable.Count(i => !string.IsNullOrWhiteSpace(i.ExpectedSourceSnapshot.ContentSha256));
        UnhashedVerificationCount = actionable.Count - HashedVerificationCount;
    }

    public ApprovedExecutionPlan ApprovedPlan { get; }
    public int TotalCount { get; }
    public int ActionableCount { get; }
    public int MoveCount { get; }
    public int RenameCount { get; }
    public int MoveAndRenameCount { get; }
    public int KeepBothCount { get; }
    public int SkipCount { get; }
    public int CrossVolumeCount { get; }
    public int HashedVerificationCount { get; }
    public int UnhashedVerificationCount { get; }

    public string SummaryHeadline =>
        $"No files have been modified yet. Confirm to execute these {ActionableCount} file change(s) ({TotalCount} approved row(s) total).";

    public string BreakdownText =>
        $"Moves: {MoveCount} · Renames: {RenameCount} · Move+Rename: {MoveAndRenameCount} · Keep Both suffixes: {KeepBothCount} · Cross-volume verified copies: {CrossVolumeCount}";

    public string VerificationPostureText => UnhashedVerificationCount == 0
        ? $"Drift check: {HashedVerificationCount} file(s) sealed with bounded SHA-256 + size + modified timestamp."
        : $"Drift check: {HashedVerificationCount} file(s) sealed with SHA-256 + size/timestamp; {UnhashedVerificationCount} file(s) checked by size/timestamp only (exceeded 128 MB hash bound or skipped).";

    public string SafetyGuaranteeText =>
        "Every source and destination is revalidated immediately before moving. Overwrite and delete are strictly disabled.";

    [ObservableProperty]
    public partial bool IsConfirmed { get; set; }

    [RelayCommand]
    private void ConfirmApply()
    {
        IsConfirmed = true;
    }

    [RelayCommand]
    private void CancelApply()
    {
        IsConfirmed = false;
    }
}
