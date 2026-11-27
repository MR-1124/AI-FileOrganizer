using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.ViewModels;

/// <summary>
/// Shared session & plan coordinator connecting Scan -> Organize -> Review -> History across the workbench.
/// Automatically invalidates any pending execution approval whenever the active session or proposal plan changes.
/// </summary>
public sealed class WorkbenchStateService
{
    public ScanSessionRecord? ActiveSession { get; private set; }

    public IReadOnlyList<ScannedFileRecord> ActiveSessionItems { get; private set; } = [];

    public IReadOnlyList<ExclusionRule> ActiveExclusions { get; private set; } = [];

    public OrganizationPlanRecord? CurrentPlan { get; private set; }

    public ApprovedExecutionPlan? PendingApprovalPlan { get; private set; }

    public ApplyExecutionSummary? LastApplySummary { get; private set; }

    public event EventHandler? SessionChanged;

    public event EventHandler? PlanChanged;

    public event EventHandler? JournalUpdated;

    public event EventHandler<NavigationDestination>? NavigationRequested;

    public void SetCompletedScanSession(
        ScanSessionRecord session,
        IReadOnlyList<ScannedFileRecord> items,
        IReadOnlyList<ExclusionRule> exclusions)
    {
        ActiveSession = session;
        ActiveSessionItems = items;
        ActiveExclusions = exclusions;
        InvalidateApprovalPlan();

        if (CurrentPlan is not null && CurrentPlan.SessionId != session.SessionId)
        {
            CurrentPlan = CurrentPlan with { IsStale = true };
        }

        SessionChanged?.Invoke(this, EventArgs.Empty);
        PlanChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetOrganizationPlan(OrganizationPlanRecord plan)
    {
        CurrentPlan = plan;
        InvalidateApprovalPlan();
        PlanChanged?.Invoke(this, EventArgs.Empty);
    }

    public void MarkCurrentPlanStale()
    {
        if (CurrentPlan is null || CurrentPlan.IsStale)
        {
            return;
        }

        var staleProposals = CurrentPlan.Proposals
            .Select(p => p with { IsStale = true })
            .ToList();
        CurrentPlan = CurrentPlan with { IsStale = true, Proposals = staleProposals };
        InvalidateApprovalPlan();
        PlanChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetPendingApprovalPlan(ApprovedExecutionPlan? plan)
    {
        PendingApprovalPlan = plan;
    }

    public void InvalidateApprovalPlan()
    {
        PendingApprovalPlan = null;
    }

    public void RecordApplyCompleted(ApplyExecutionSummary summary)
    {
        LastApplySummary = summary;
        InvalidateApprovalPlan();
        JournalUpdated?.Invoke(this, EventArgs.Empty);
    }

    public void NotifyJournalChanged()
    {
        JournalUpdated?.Invoke(this, EventArgs.Empty);
    }

    public void RequestNavigation(NavigationDestination destination)
    {
        NavigationRequested?.Invoke(this, destination);
    }
}
