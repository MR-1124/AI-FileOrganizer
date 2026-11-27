using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using AIFileOrganizer.Execution;
using AIFileOrganizer.Persistence;
using AIFileOrganizer.ViewModels;
using Microsoft.Data.Sqlite;

namespace AIFileOrganizer.UnitTests;

public sealed class Phase7HardeningViewModelTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _sourceDir;
    private readonly string _dbPath;

    public Phase7HardeningViewModelTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-p7-vm-{Guid.NewGuid():N}");
        _sourceDir = Path.Combine(_tempRoot, "Src");
        _dbPath = Path.Combine(_tempRoot, "p7vm.db");
        Directory.CreateDirectory(_sourceDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ReviewViewModel_ApplyApprovedPlan_SealsSha256IntoConfirmationAndDetectsSameSizeSwap()
    {
        var fixedUtc = new DateTime(2025, 8, 10, 9, 0, 0, DateTimeKind.Utc);
        var f = Path.Combine(_sourceDir, "memo.txt");
        File.WriteAllText(f, "ORIGINAL_MEMO_18");
        File.SetLastWriteTimeUtc(f, fixedUtc);

        var sessionId = Guid.NewGuid();
        var item = new ScannedFileRecord(
            Guid.NewGuid(), sessionId, "memo.txt", f, "memo.txt", ".txt",
            new FileInfo(f).Length, new DateTimeOffset(File.GetCreationTimeUtc(f), TimeSpan.Zero),
            new DateTimeOffset(fixedUtc, TimeSpan.Zero), FileAttributes.Normal, false,
            DeepScanFamily.PlainAndStructuredText, ExtractionStatus.Success, null, null);
        var session = new ScanSessionRecord(
            sessionId, _sourceDir, ScanMode.Surface, [], [DeepScanFamily.PlainAndStructuredText],
            ScanSessionStatus.Completed, ScanStage.Completed, 1, 1, 0, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

        var workbench = new WorkbenchStateService();
        var orgStore = new SqliteOrganizationStore(_dbPath);
        var planId = Guid.NewGuid();
        var dest = Path.Combine(_sourceDir, "TextAndCode", "memo.txt");
        var snap = WindowsFileTransferEngine.CaptureLiveSnapshot(f)!;
        Assert.Null(snap.ContentSha256); // Surface scan snapshot had zero content read!

        var prop = new OrganizationProposal(
            Guid.NewGuid(), planId, sessionId, item.ItemId, f, "memo.txt", "memo.txt",
            DeepScanFamily.PlainAndStructuredText, _sourceDir, dest, ProposalAction.Move,
            "Sort text", "Metadata", ProposalConfidence.High, false, null,
            ProposalValidationStatus.Valid, "Valid", ConflictKind.None, null, ConflictResolutionChoice.None,
            dest, IsSelected: true, IsUserEdited: false, IsStale: false, IsCrossVolume: false, snap);

        workbench.SetCompletedScanSession(session, [item], []);
        workbench.SetOrganizationPlan(new OrganizationPlanRecord(
            planId, sessionId, _sourceDir, _sourceDir, "Sort", "fp", false, DateTimeOffset.UtcNow, [prop]));

        var executor = new FileExecutionService(orgStore);
        var reviewVm = new ReviewViewModel(workbench, orgStore, executor)
        {
            ApplyConfirmationPrompter = confirmVm =>
            {
                // Pre-approval SHA-256 sealing ran before dialog presentation!
                Assert.Equal(1, confirmVm.HashedVerificationCount);
                Assert.Equal(0, confirmVm.UnhashedVerificationCount);
                Assert.Contains("SHA-256", confirmVm.VerificationPostureText);

                // Simulate silent same-size, same-timestamp replacement while confirmation dialog is open!
                File.WriteAllText(f, "REPLACED_MEMO_18");
                File.SetLastWriteTimeUtc(f, fixedUtc);

                confirmVm.ConfirmApplyCommand.Execute(null);
                return Task.FromResult(confirmVm.IsConfirmed);
            }
        };

        await reviewVm.ApplyApprovedPlanCommand.ExecuteAsync(null);

        Assert.NotNull(workbench.LastApplySummary);
        Assert.Equal(0, workbench.LastApplySummary!.SucceededCount);
        Assert.Equal(1, workbench.LastApplySummary.SkippedCount);
        Assert.Equal("REPLACED_MEMO_18", File.ReadAllText(f));
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public async Task HistoryViewModel_Refresh_ReconcilesInterruptedIntentPendingEntriesSafely()
    {
        var f = Path.Combine(_sourceDir, "crashed.txt");
        File.WriteAllText(f, "SAFE_SOURCE");
        var d = Path.Combine(_sourceDir, "Sorted", "crashed.txt");

        var orgStore = new SqliteOrganizationStore(_dbPath);
        await orgStore.EnsureInitializedAsync();

        var snap = WindowsFileTransferEngine.CaptureLiveSnapshot(f)!;
        await orgStore.InsertJournalIntentAsync(new OperationJournalEntry(
            JournalId: Guid.NewGuid(),
            ApprovalId: Guid.NewGuid(),
            PlanId: Guid.NewGuid(),
            ProposalId: Guid.NewGuid(),
            SourceCanonicalPath: f,
            IntendedDestinationPath: d,
            ActualDestinationPath: null,
            Action: ProposalAction.Move,
            ConflictResolution: ConflictResolutionChoice.None,
            State: OperationExecutionState.IntentPending,
            OutcomeMessage: "Interrupted mid-run",
            ExpectedSourceSnapshot: snap,
            DestinationSnapshot: null,
            ContentSha256: null,
            IsCrossVolume: false,
            CreatedUtc: DateTimeOffset.UtcNow,
            CompletedUtc: null,
            UndoneUtc: null));

        var recovery = new JournalRecoveryService(orgStore);
        var historyVm = new HistoryViewModel(orgStore, new UndoService(orgStore), recoveryService: recovery);

        await historyVm.RefreshCommand.ExecuteAsync(null);

        var row = Assert.Single(historyVm.Entries);
        Assert.Equal(OperationExecutionState.InterruptedRecovered, row.Entry.State);
        Assert.False(row.CanUndo);
        Assert.True(File.Exists(f));
        Assert.False(File.Exists(d));
    }
}
