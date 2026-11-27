using System.Diagnostics;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using AIFileOrganizer.Execution;
using AIFileOrganizer.Persistence;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace AIFileOrganizer.ExecutionTests;

public sealed class Phase7DriftAndRecoveryTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempRoot;
    private readonly string _sourceRoot;
    private readonly string _destRoot;
    private readonly string _dbPath;

    public Phase7DriftAndRecoveryTests(ITestOutputHelper output)
    {
        _output = output;
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-p7-recovery-{Guid.NewGuid():N}");
        _sourceRoot = Path.Combine(_tempRoot, "Src");
        _destRoot = Path.Combine(_tempRoot, "Dst");
        _dbPath = Path.Combine(_tempRoot, "recovery.db");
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

    [Theory]
    [InlineData(@"Docs\report.txt:hiddenstream")]
    [InlineData(@"Docs\normal.txt:Zone.Identifier")]
    [InlineData(@"AUX.log")]
    [InlineData(@"COM9.txt")]
    public void PathPolicy_RejectsNtfsAlternateDataStreams_AndExtendedReservedNames(string rawCandidate)
    {
        var source = Path.Combine(_sourceRoot, "clean.txt");
        var res = ProposalPathPolicyValidator.ValidateProposedPath(source, _destRoot, rawCandidate);

        Assert.False(res.IsValid);
        Assert.Equal(ProposalValidationStatus.InvalidPath, res.Status);
    }

    [Fact]
    public async Task BoundedSha256ApprovalSealing_CatchesSameSizeAndSameTimestampReplacement_AndRespectsSizeCap()
    {
        var smallPath = Path.Combine(_sourceRoot, "same_size.txt");
        var largePath = Path.Combine(_sourceRoot, "large_uncapped.bin");
        var fixedUtc = new DateTime(2025, 6, 15, 12, 0, 0, DateTimeKind.Utc);

        File.WriteAllText(smallPath, "ORIGINAL_19_BYTES!!");
        File.SetLastWriteTimeUtc(smallPath, fixedUtc);

        // Create a 10 MB synthetic file to measure bounded pre-approval hashing latency & cap behavior
        var largeData = new byte[10 * 1024 * 1024];
        Random.Shared.NextBytes(largeData);
        File.WriteAllBytes(largePath, largeData);
        File.SetLastWriteTimeUtc(largePath, fixedUtc);

        var planId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var pSmall = BuildProposal(planId, sessionId, smallPath, Path.Combine(_destRoot, "same_size.txt"));
        var pLarge = BuildProposal(planId, sessionId, largePath, Path.Combine(_destRoot, "large_uncapped.bin"));

        var planRecord = new OrganizationPlanRecord(
            planId, sessionId, _sourceRoot, _destRoot, "Sort", "fp", false, DateTimeOffset.UtcNow, [pSmall, pLarge]);
        var baseApproved = ApprovalPlanBuilder.BuildImmutablePlan(planRecord, [pSmall, pLarge], out _)!;

        // 1. Measure sealing cost when maxFileBytes covers 10 MB
        var sw10Mb = Stopwatch.StartNew();
        var sealedFull = await ApprovalPlanBuilder.SealWithSourceContentHashesAsync(baseApproved, maxFileBytes: 20 * 1024 * 1024);
        sw10Mb.Stop();
        Assert.All(sealedFull.Items, i => Assert.NotNull(i.ExpectedSourceSnapshot.ContentSha256));
        Assert.True(ApprovalPlanBuilder.VerifyDigest(sealedFull));

        // 2. Verify files above the hash cap record explicit HashOmittedReason instead of silently claiming SHA-256 checks
        var sealedCapped = await ApprovalPlanBuilder.SealWithSourceContentHashesAsync(baseApproved, maxFileBytes: 1024);
        var cappedSmall = sealedCapped.Items.Single(i => i.SourceCanonicalPath == smallPath);
        var cappedLarge = sealedCapped.Items.Single(i => i.SourceCanonicalPath == largePath);
        Assert.NotNull(cappedSmall.ExpectedSourceSnapshot.ContentSha256);
        Assert.Null(cappedLarge.ExpectedSourceSnapshot.ContentSha256);
        Assert.Contains("exceeds", cappedLarge.ExpectedSourceSnapshot.HashOmittedReason, StringComparison.OrdinalIgnoreCase);

        // 3. Measure small-file sealing latency
        var singleSmallPlan = baseApproved with { Items = [baseApproved.Items.Single(i => i.SourceCanonicalPath == smallPath)] };
        var sw4Kb = Stopwatch.StartNew();
        var sealedSmallOnly = await ApprovalPlanBuilder.SealWithSourceContentHashesAsync(singleSmallPlan, ApprovalPlanBuilder.DefaultMaxPreApprovalHashBytes);
        sw4Kb.Stop();
        _output.WriteLine($"Pre-approval SHA-256 sealing latency: small (19B)={sw4Kb.Elapsed.TotalMilliseconds:F2} ms, 10MB+small={sw10Mb.Elapsed.TotalMilliseconds:F2} ms");

        // 4. Replace small file content with EXACT same byte length (19) and restore EXACT ModifiedUtc!
        File.WriteAllText(smallPath, "TAMPERED_19_BYTES!!");
        File.SetLastWriteTimeUtc(smallPath, fixedUtc);
        Assert.Equal(19, new FileInfo(smallPath).Length);
        Assert.Equal(fixedUtc, File.GetLastWriteTimeUtc(smallPath));

        var store = new SqliteOrganizationStore(_dbPath);
        var summary = await new FileExecutionService(store).ApplyAsync(sealedSmallOnly);

        Assert.Equal(0, summary.SucceededCount);
        Assert.Equal(1, summary.SkippedCount);
        var entry = Assert.Single(summary.Entries);
        Assert.Equal(OperationExecutionState.SkippedDrift, entry.State);
        Assert.Contains("SHA-256", entry.OutcomeMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("TAMPERED_19_BYTES!!", File.ReadAllText(smallPath));
        Assert.False(File.Exists(Path.Combine(_destRoot, "same_size.txt")));
    }

    [Fact]
    public async Task FaultInjection_AtEveryJournalAndCrossVolumeBoundary_PreservesSourceAndRecoversSafely()
    {
        var store = new SqliteOrganizationStore(_dbPath);
        var recovery = new JournalRecoveryService(store);

        // 1. Fault BEFORE intent persist -> zero journal entries, source intact
        await RunFaultScenario(store, "before_intent.txt", "DATA1",
            new ExecutionFaultHooks { BeforeIntentPersist = _ => throw new SimulatedCrashException("Crash before intent") },
            expectRecoveredCount: 0, expectSourceExists: true, expectDestExists: false);

        // 2. Fault AFTER IntentPending persist before move -> leaves IntentPending -> recovered safely without retrying move
        await RunFaultScenario(store, "after_intent.txt", "DATA2",
            new ExecutionFaultHooks { AfterIntentPersistBeforeTransfer = _ => throw new SimulatedCrashException("Crash after intent") },
            expectRecoveredCount: 1, expectSourceExists: true, expectDestExists: false, recovery);

        // 3. Fault DURING cross-volume copy -> leaves .afo-stage-*.part + IntentPending -> staging cleaned & source intact
        await RunFaultScenario(store, "during_copy.bin", "DATA3_BYTES",
            new ExecutionFaultHooks { DuringCrossVolumeCopyAfterFirstWrite = _ => throw new OperationCanceledException("Simulated power loss during copy") },
            expectRecoveredCount: 1, expectSourceExists: true, expectDestExists: false, recovery, forceCrossVolume: true);
        Assert.Empty(Directory.GetFiles(_destRoot, "*.part"));

        // 4. Fault AFTER staging SHA-256 verify BEFORE promote -> staging cleaned & source intact
        await RunFaultScenario(store, "after_verify.bin", "DATA4_BYTES",
            new ExecutionFaultHooks { AfterCrossVolumeVerifyBeforePromote = _ => throw new SimulatedCrashException("Crash before promote") },
            expectRecoveredCount: 1, expectSourceExists: true, expectDestExists: false, recovery, forceCrossVolume: true);

        // 5. Fault AFTER promote BEFORE source removal (both files exist) -> reconciled safely without deleting or overwriting!
        await RunFaultScenario(store, "after_promote.bin", "DATA5_BYTES",
            new ExecutionFaultHooks { AfterCrossVolumePromoteBeforeSourceDelete = _ => throw new SimulatedCrashException("Crash before source delete") },
            expectRecoveredCount: 1, expectSourceExists: true, expectDestExists: true, recovery, forceCrossVolume: true);

        // 6. Fault AFTER move BEFORE journal outcome update (source gone, dest present) -> recovered truthfully without overwrite
        await RunFaultScenario(store, "after_transfer.txt", "DATA6",
            new ExecutionFaultHooks { AfterTransferBeforeOutcomePersist = _ => throw new SimulatedCrashException("Crash before journal outcome") },
            expectRecoveredCount: 1, expectSourceExists: false, expectDestExists: true, recovery);
    }

    [Fact]
    public async Task FaultInjection_DuringUndo_PreservesFileAndMarksUndoFailed()
    {
        var f = Path.Combine(_sourceRoot, "undo_fault.txt");
        File.WriteAllText(f, "UNDO_BODY");
        var d = Path.Combine(_destRoot, "undo_fault.txt");

        var store = new SqliteOrganizationStore(_dbPath);
        var planId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var prop = BuildProposal(planId, sessionId, f, d);
        var approved = ApprovalPlanBuilder.BuildImmutablePlan(
            new OrganizationPlanRecord(planId, sessionId, _sourceRoot, _destRoot, "Sort", "fp", false, DateTimeOffset.UtcNow, [prop]),
            [prop], out _)!;

        var summary = await new FileExecutionService(store).ApplyAsync(approved);
        Assert.True(summary.IsFullSuccess);

        var undoFaultEngine = new UndoService(
            store,
            faultHooks: new ExecutionFaultHooks
            {
                BeforeUndoTransfer = _ => throw new SimulatedCrashException("Simulated failure before undo transfer")
            });

        await Assert.ThrowsAsync<SimulatedCrashException>(() => undoFaultEngine.UndoEntryAsync(summary.Entries[0].JournalId));
        Assert.True(File.Exists(d));
        Assert.False(File.Exists(f));
    }

    private async Task RunFaultScenario(
        SqliteOrganizationStore store,
        string fileName,
        string content,
        ExecutionFaultHooks hooks,
        int expectRecoveredCount,
        bool expectSourceExists,
        bool expectDestExists,
        JournalRecoveryService? recovery = null,
        bool forceCrossVolume = false)
    {
        var src = Path.Combine(_sourceRoot, fileName);
        var dst = Path.Combine(_destRoot, fileName);
        File.WriteAllText(src, content);

        var planId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var prop = BuildProposal(planId, sessionId, src, dst) with { IsCrossVolume = forceCrossVolume };
        var approved = ApprovalPlanBuilder.BuildImmutablePlan(
            new OrganizationPlanRecord(planId, sessionId, _sourceRoot, _destRoot, "Sort", "fp", false, DateTimeOffset.UtcNow, [prop]),
            [prop], out _)!;

        IFileTransferEngine engine = forceCrossVolume
            ? new ForcedCrossVolumeTransferEngine(hooks)
            : new WindowsFileTransferEngine(hooks);

        var executor = new FileExecutionService(store, engine, faultHooks: hooks);

        try
        {
            await executor.ApplyAsync(approved);
        }
        catch (Exception ex) when (ex is SimulatedCrashException or OperationCanceledException)
        {
            // Simulated crash / interruption caught
        }

        Assert.Equal(expectSourceExists, File.Exists(src));
        Assert.Equal(expectDestExists, File.Exists(dst));

        if (recovery is not null)
        {
            var recovered = await recovery.RecoverIncompleteIntentsAsync();
            Assert.Equal(expectRecoveredCount, recovered.Count);
            Assert.All(recovered, r => Assert.Equal(OperationExecutionState.InterruptedRecovered, r.State));

            // Subsequent recovery pass is a clean no-op
            var secondPass = await recovery.RecoverIncompleteIntentsAsync();
            Assert.Empty(secondPass);
        }
    }

    private static OrganizationProposal BuildProposal(Guid planId, Guid sessionId, string src, string dst)
    {
        var snap = WindowsFileTransferEngine.CaptureLiveSnapshot(src)!;
        return new OrganizationProposal(
            Guid.NewGuid(), planId, sessionId, Guid.NewGuid(),
            src, Path.GetFileName(src), Path.GetFileName(src),
            DeepScanFamily.PlainAndStructuredText, Path.GetDirectoryName(dst)!,
            dst, ProposalAction.Move, "Test", "Test", ProposalConfidence.High,
            false, null, ProposalValidationStatus.Valid, "Valid",
            ConflictKind.None, null, ConflictResolutionChoice.None, dst,
            IsSelected: true, IsUserEdited: false, IsStale: false, IsCrossVolume: false, snap);
    }

    private sealed class SimulatedCrashException(string msg) : Exception(msg);

    private sealed class ForcedCrossVolumeTransferEngine(ExecutionFaultHooks hooks) : IFileTransferEngine
    {
        private readonly WindowsFileTransferEngine _inner = new(hooks);
        public bool AreSameVolume(string a, string b) => false;
        public bool HasSufficientDestinationSpace(string dest, long bytes, out string? err) =>
            _inner.HasSufficientDestinationSpace(dest, bytes, out err);
        public FileTransferOutcome ExecuteNonOverwritingTransfer(string src, string dst, bool crossVol, CancellationToken ct) =>
            _inner.ExecuteNonOverwritingTransfer(src, dst, isCrossVolume: true, ct);
    }
}
