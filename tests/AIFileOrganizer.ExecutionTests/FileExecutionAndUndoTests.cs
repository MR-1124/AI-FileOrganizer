using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using AIFileOrganizer.Execution;
using AIFileOrganizer.Persistence;
using Microsoft.Data.Sqlite;

namespace AIFileOrganizer.ExecutionTests;

public sealed class FileExecutionAndUndoTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _sourceRoot;
    private readonly string _destRoot;
    private readonly string _dbPath;

    public FileExecutionAndUndoTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-p6-exec-{Guid.NewGuid():N}");
        _sourceRoot = Path.Combine(_tempRoot, "Source");
        _destRoot = Path.Combine(_tempRoot, "Sorted");
        _dbPath = Path.Combine(_tempRoot, "exec.db");
        Directory.CreateDirectory(_sourceRoot);
        Directory.CreateDirectory(_destRoot);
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
    public async Task ApplyAsync_SameVolumeMoveKeepBothAndUndo_WorksEndToEndWithJournal()
    {
        var f1 = Path.Combine(_sourceRoot, "invoice.txt");
        var f2 = Path.Combine(_sourceRoot, "dup.txt");
        File.WriteAllText(f1, "INVOICE_BODY");
        File.WriteAllText(f2, "NEW_DUP_CONTENT");

        var existingDup = Path.Combine(_destRoot, "Docs", "dup.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(existingDup)!);
        File.WriteAllText(existingDup, "ORIGINAL_DEST_DO_NOT_OVERWRITE");

        var p1Dest = Path.Combine(_destRoot, "Finance", "invoice.txt");
        var planId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();

        var p1 = BuildProposal(planId, sessionId, f1, p1Dest, ConflictResolutionChoice.None);
        var p2 = BuildProposal(planId, sessionId, f2, existingDup, ConflictResolutionChoice.KeepBoth);
        var analyzed = new ConflictAnalysisService().AnalyzeConflicts([p1, p2]);

        var planRecord = new OrganizationPlanRecord(planId, sessionId, _sourceRoot, _destRoot, "Organize", "fp", false, DateTimeOffset.UtcNow, analyzed);
        var approved = ApprovalPlanBuilder.BuildImmutablePlan(planRecord, analyzed, out var err);
        Assert.NotNull(approved);
        Assert.Null(err);

        var store = new SqliteOrganizationStore(_dbPath);
        var executor = new FileExecutionService(store);
        var summary = await executor.ApplyAsync(approved!);

        Assert.True(summary.IsFullSuccess);
        Assert.Equal(2, summary.SucceededCount);
        Assert.True(File.Exists(p1Dest));
        Assert.False(File.Exists(f1));
        Assert.Equal("ORIGINAL_DEST_DO_NOT_OVERWRITE", File.ReadAllText(existingDup));

        var keptBothPath = Path.Combine(_destRoot, "Docs", "dup (1).txt");
        Assert.True(File.Exists(keptBothPath));
        Assert.Equal("NEW_DUP_CONTENT", File.ReadAllText(keptBothPath));

        // Safe undo reverses both moves
        var undoService = new UndoService(store);
        Assert.All(summary.Entries, e => Assert.True(undoService.EvaluateUndoEligibility(e).CanUndo));

        var undoResult = await undoService.UndoBatchAsync(approved.ApprovalId);
        Assert.True(undoResult.Succeeded);
        Assert.Equal(2, undoResult.RevertedCount);
        Assert.True(File.Exists(f1));
        Assert.True(File.Exists(f2));
        Assert.False(File.Exists(p1Dest));
        Assert.False(File.Exists(keptBothPath));
        Assert.Equal("ORIGINAL_DEST_DO_NOT_OVERWRITE", File.ReadAllText(existingDup));
    }

    [Fact]
    public async Task ApplyAsync_DetectsSourceDriftAndLivePreApplyCollision_AndHonorsPartialBatchFailures()
    {
        var driftedFile = Path.Combine(_sourceRoot, "drifted.txt");
        var collideFile = Path.Combine(_sourceRoot, "collide.txt");
        var okFile = Path.Combine(_sourceRoot, "ok.txt");
        var failFile = Path.Combine(_sourceRoot, "iofail.txt");

        File.WriteAllText(driftedFile, "initial");
        File.WriteAllText(collideFile, "collide");
        File.WriteAllText(okFile, "ok");
        File.WriteAllText(failFile, "fail");

        var planId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var proposals = new[]
        {
            BuildProposal(planId, sessionId, driftedFile, Path.Combine(_destRoot, "drifted.txt")),
            BuildProposal(planId, sessionId, collideFile, Path.Combine(_destRoot, "collide.txt")),
            BuildProposal(planId, sessionId, okFile, Path.Combine(_destRoot, "ok.txt")),
            BuildProposal(planId, sessionId, failFile, Path.Combine(_destRoot, "iofail.txt"))
        };

        var planRecord = new OrganizationPlanRecord(planId, sessionId, _sourceRoot, _destRoot, "Organize", "fp", false, DateTimeOffset.UtcNow, proposals);
        var approved = ApprovalPlanBuilder.BuildImmutablePlan(planRecord, proposals, out _)!;

        // Simulate TOCTOU drift on drifted.txt AND external creation of dest\collide.txt AFTER approval!
        File.WriteAllText(driftedFile, "MODIFIED_AFTER_APPROVAL_LONGER_CONTENT");
        File.WriteAllText(Path.Combine(_destRoot, "collide.txt"), "LATE_ARRIVAL_TARGET");

        var store = new SqliteOrganizationStore(_dbPath);
        var fakeEngine = new SelectiveFailTransferEngine(failOnSourcePath: failFile);
        var executor = new FileExecutionService(store, fakeEngine);

        var summary = await executor.ApplyAsync(approved);

        Assert.False(summary.IsFullSuccess);
        Assert.True(summary.IsPartialSuccess);
        Assert.Equal(1, summary.SucceededCount);
        Assert.Equal(2, summary.SkippedCount);
        Assert.Equal(1, summary.FailedCount);

        var driftedEntry = summary.Entries.Single(e => e.SourceCanonicalPath == driftedFile);
        var collideEntry = summary.Entries.Single(e => e.SourceCanonicalPath == collideFile);
        var okEntry = summary.Entries.Single(e => e.SourceCanonicalPath == okFile);
        var failEntry = summary.Entries.Single(e => e.SourceCanonicalPath == failFile);

        Assert.Equal(OperationExecutionState.SkippedDrift, driftedEntry.State);
        Assert.Equal(OperationExecutionState.SkippedConflict, collideEntry.State);
        Assert.Equal(OperationExecutionState.Succeeded, okEntry.State);
        Assert.Equal(OperationExecutionState.Failed, failEntry.State);

        // Late-arriving target was NEVER overwritten, drifted/failed sources preserved
        Assert.Equal("LATE_ARRIVAL_TARGET", File.ReadAllText(Path.Combine(_destRoot, "collide.txt")));
        Assert.True(File.Exists(driftedFile));
        Assert.True(File.Exists(failFile));
    }

    [Fact]
    public async Task ApplyAsync_TamperedPlanDigest_IsRefusedImmediately()
    {
        var f = Path.Combine(_sourceRoot, "a.txt");
        File.WriteAllText(f, "data");
        var planId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var prop = BuildProposal(planId, sessionId, f, Path.Combine(_destRoot, "a.txt"));
        var planRecord = new OrganizationPlanRecord(planId, sessionId, _sourceRoot, _destRoot, "Sort", "fp", false, DateTimeOffset.UtcNow, [prop]);
        var approved = ApprovalPlanBuilder.BuildImmutablePlan(planRecord, [prop], out _)!;

        var tampered = approved with
        {
            Items = [approved.Items[0] with { DestinationPath = Path.Combine(_destRoot, "hijacked.txt") }]
        };

        var executor = new FileExecutionService(new SqliteOrganizationStore(_dbPath));
        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ApplyAsync(tampered));
        Assert.True(File.Exists(f));
    }

    [Fact]
    public async Task UndoService_BlocksUndoWhenDestinationModifiedMissingOrOriginalOccupied()
    {
        var f1 = Path.Combine(_sourceRoot, "one.txt");
        var f2 = Path.Combine(_sourceRoot, "two.txt");
        File.WriteAllText(f1, "ONE");
        File.WriteAllText(f2, "TWO");

        var d1 = Path.Combine(_destRoot, "one.txt");
        var d2 = Path.Combine(_destRoot, "two.txt");
        var planId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var props = new[]
        {
            BuildProposal(planId, sessionId, f1, d1),
            BuildProposal(planId, sessionId, f2, d2)
        };

        var planRecord = new OrganizationPlanRecord(planId, sessionId, _sourceRoot, _destRoot, "Sort", "fp", false, DateTimeOffset.UtcNow, props);
        var approved = ApprovalPlanBuilder.BuildImmutablePlan(planRecord, props, out _)!;

        var store = new SqliteOrganizationStore(_dbPath);
        var summary = await new FileExecutionService(store).ApplyAsync(approved);

        // 1. Modify d1 externally -> undo must be blocked!
        File.WriteAllText(d1, "EXTERNALLY_MODIFIED_BY_USER_LONGER");

        // 2. Recreate original f2 -> undo must be blocked (no overwrite)!
        File.WriteAllText(f2, "OCCUPYING_ORIGINAL_PATH");

        var undo = new UndoService(store);
        var e1 = summary.Entries.Single(e => e.SourceCanonicalPath == f1);
        var e2 = summary.Entries.Single(e => e.SourceCanonicalPath == f2);

        var check1 = undo.EvaluateUndoEligibility(e1);
        var check2 = undo.EvaluateUndoEligibility(e2);

        Assert.False(check1.CanUndo);
        Assert.Contains("modified", check1.Reason, StringComparison.OrdinalIgnoreCase);

        Assert.False(check2.CanUndo);
        Assert.Contains("occupied", check2.Reason, StringComparison.OrdinalIgnoreCase);

        var res1 = await undo.UndoEntryAsync(e1.JournalId);
        Assert.False(res1.Succeeded);
        Assert.Equal("OCCUPYING_ORIGINAL_PATH", File.ReadAllText(f2));
    }

    [Fact]
    public async Task CrossVolumeExecution_UsesCopySha256VerifyFinalizeAndSupportsVerifiedUndo()
    {
        var f = Path.Combine(_sourceRoot, "cross.bin");
        File.WriteAllBytes(f, [1, 2, 3, 4, 5, 6, 7, 8]);
        var d = Path.Combine(_destRoot, "cross_dest.bin");

        var planId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var prop = BuildProposal(planId, sessionId, f, d) with { IsCrossVolume = true };
        var planRecord = new OrganizationPlanRecord(planId, sessionId, _sourceRoot, _destRoot, "Sort", "fp", false, DateTimeOffset.UtcNow, [prop]);
        var approved = ApprovalPlanBuilder.BuildImmutablePlan(planRecord, [prop], out _)!;

        var store = new SqliteOrganizationStore(_dbPath);
        var simCrossVolume = new SimulatedCrossVolumeEngine();
        var summary = await new FileExecutionService(store, simCrossVolume).ApplyAsync(approved);

        Assert.True(summary.IsFullSuccess);
        var entry = Assert.Single(summary.Entries);
        Assert.NotNull(entry.ContentSha256);
        Assert.True(File.Exists(d));
        Assert.False(File.Exists(f));
        Assert.Empty(Directory.GetFiles(_destRoot, "*.part"));

        // Corrupt destination content WITHOUT altering file length -> hash check on cross-volume undo blocks reversal!
        var origTs = File.GetLastWriteTimeUtc(d);
        File.WriteAllBytes(d, [9, 9, 9, 9, 9, 9, 9, 9]);
        File.SetLastWriteTimeUtc(d, origTs);

        var undo = new UndoService(store, simCrossVolume);
        var check = undo.EvaluateUndoEligibility(entry);
        Assert.False(check.CanUndo);
        Assert.Contains("hash", check.Reason, StringComparison.OrdinalIgnoreCase);
    }

    private static OrganizationProposal BuildProposal(
        Guid planId,
        Guid sessionId,
        string sourcePath,
        string destPath,
        ConflictResolutionChoice resolution = ConflictResolutionChoice.None)
    {
        var snap = WindowsFileTransferEngine.CaptureLiveSnapshot(sourcePath)!;
        return new OrganizationProposal(
            Guid.NewGuid(), planId, sessionId, Guid.NewGuid(),
            sourcePath, Path.GetFileName(sourcePath), Path.GetFileName(sourcePath),
            DeepScanFamily.PlainAndStructuredText, Path.GetDirectoryName(Path.GetDirectoryName(destPath)!) ?? destPath,
            destPath, ProposalAction.Move, "Reason", "Evidence", ProposalConfidence.High,
            false, null, ProposalValidationStatus.Valid, "Valid",
            ConflictKind.None, null, resolution, destPath,
            IsSelected: true, IsUserEdited: false, IsStale: false, IsCrossVolume: false,
            SourceSnapshot: snap);
    }

    private sealed class SelectiveFailTransferEngine(string failOnSourcePath) : IFileTransferEngine
    {
        private readonly WindowsFileTransferEngine _inner = new();
        public bool AreSameVolume(string a, string b) => _inner.AreSameVolume(a, b);
        public bool HasSufficientDestinationSpace(string dest, long bytes, out string? err) =>
            _inner.HasSufficientDestinationSpace(dest, bytes, out err);

        public FileTransferOutcome ExecuteNonOverwritingTransfer(string src, string dst, bool crossVol, CancellationToken ct)
        {
            if (string.Equals(src, failOnSourcePath, StringComparison.OrdinalIgnoreCase))
            {
                return new FileTransferOutcome(false, null, null, "Simulated I/O sharing violation");
            }
            return _inner.ExecuteNonOverwritingTransfer(src, dst, crossVol, ct);
        }
    }

    private sealed class SimulatedCrossVolumeEngine : IFileTransferEngine
    {
        private readonly WindowsFileTransferEngine _inner = new();
        public bool AreSameVolume(string a, string b) => false; // Forces cross-volume verified copy-hash-finalize path!
        public bool HasSufficientDestinationSpace(string dest, long bytes, out string? err) =>
            _inner.HasSufficientDestinationSpace(dest, bytes, out err);
        public FileTransferOutcome ExecuteNonOverwritingTransfer(string src, string dst, bool crossVol, CancellationToken ct) =>
            _inner.ExecuteNonOverwritingTransfer(src, dst, isCrossVolume: true, ct);
    }
}
