using System.Collections.ObjectModel;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AIFileOrganizer.ViewModels;

public sealed class JournalItemViewModel
{
    public JournalItemViewModel(OperationJournalEntry entry, UndoEligibilityResult undoCheck)
    {
        Entry = entry;
        CanUndo = undoCheck.CanUndo;
        UndoReason = undoCheck.Reason;
    }

    public OperationJournalEntry Entry { get; }
    public Guid JournalId => Entry.JournalId;
    public Guid ApprovalId => Entry.ApprovalId;
    public string SourcePath => Entry.SourceCanonicalPath;
    public string TargetPath => Entry.ActualDestinationPath ?? Entry.IntendedDestinationPath;
    public string StateText => Entry.State.ToString();
    public string OutcomeMessage => Entry.OutcomeMessage ?? string.Empty;
    public bool CanUndo { get; }
    public string UndoReason { get; }
    public string TimestampText => (Entry.UndoneUtc ?? Entry.CompletedUtc ?? Entry.CreatedUtc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string AccessibilityName => $"{StateText}: {Path.GetFileName(SourcePath)} -> {TargetPath}. {UndoReason}";
}

/// <summary>
/// ViewModel for History & Undo: loads SQLite operation journal entries, evaluates live Undo safety preconditions,
/// and supports per-item and reversible batch Undo without overwriting occupied original paths.
/// </summary>
public sealed partial class HistoryViewModel : ObservableObject
{
    private readonly IOrganizationStore? _store;
    private readonly IUndoService? _undoService;
    private readonly WorkbenchStateService? _workbenchState;
    private readonly IJournalRecoveryService? _recoveryService;

    public HistoryViewModel(
        IOrganizationStore? store = null,
        IUndoService? undoService = null,
        WorkbenchStateService? workbenchState = null,
        IJournalRecoveryService? recoveryService = null)
    {
        _store = store;
        _undoService = undoService;
        _workbenchState = workbenchState;
        _recoveryService = recoveryService;

        Entries = new ObservableCollection<JournalItemViewModel>();
        if (_workbenchState is not null)
        {
            _workbenchState.JournalUpdated += (_, _) => _ = RefreshAsync();
        }
    }

    public ObservableCollection<JournalItemViewModel> Entries { get; }

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string StatusMessage { get; private set; } =
        "Operation journal shows applied, skipped, failed, and undone operations.";

    [ObservableProperty]
    public partial int ReversibleCount { get; private set; }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (_store is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            if (_recoveryService is not null)
            {
                await _recoveryService.RecoverIncompleteIntentsAsync();
            }

            var rawEntries = await _store.ListJournalEntriesAsync(approvalId: null, limit: 250);
            Entries.Clear();

            foreach (var entry in rawEntries)
            {
                var check = _undoService is not null
                    ? _undoService.EvaluateUndoEligibility(entry)
                    : new UndoEligibilityResult(false, "Undo service unavailable.");
                Entries.Add(new JournalItemViewModel(entry, check));
            }

            ReversibleCount = Entries.Count(e => e.CanUndo);
            StatusMessage = Entries.Count == 0
                ? "No executed file operations recorded yet."
                : $"Loaded {Entries.Count} journal entry(ies) ({ReversibleCount} currently eligible for safe undo).";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task UndoEntryAsync(JournalItemViewModel? item)
    {
        if (item is null || _undoService is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _undoService.UndoEntryAsync(item.JournalId);
            StatusMessage = result.Message;
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task UndoLatestBatchAsync()
    {
        if (_undoService is null || Entries.Count == 0)
        {
            return;
        }

        var latestReversibleApprovalId = Entries.FirstOrDefault(e => e.CanUndo)?.ApprovalId;
        if (!latestReversibleApprovalId.HasValue)
        {
            StatusMessage = "No reversible succeeded batch found to undo.";
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _undoService.UndoBatchAsync(latestReversibleApprovalId.Value);
            StatusMessage = result.Message;
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }
}
