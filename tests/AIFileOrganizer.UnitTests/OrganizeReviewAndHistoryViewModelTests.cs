using AIFileOrganizer.AI;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using AIFileOrganizer.Execution;
using AIFileOrganizer.Persistence;
using AIFileOrganizer.ViewModels;
using Microsoft.Data.Sqlite;

namespace AIFileOrganizer.UnitTests;

public sealed class OrganizeReviewAndHistoryViewModelTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _sourceDir;
    private readonly string _dbPath;

    public OrganizeReviewAndHistoryViewModelTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-p6-vm-{Guid.NewGuid():N}");
        _sourceDir = Path.Combine(_tempRoot, "Workspace");
        _dbPath = Path.Combine(_tempRoot, "vm.db");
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
    public async Task EndToEndViewModelFlow_SelectionEditConflictApprovalGateApplyAndUndo()
    {
        var invoicePath = Path.Combine(_sourceDir, "2025_invoice.pdf");
        var notePath = Path.Combine(_sourceDir, "readme.txt");
        var existingConflictTarget = Path.Combine(_sourceDir, "TextAndCode", "2025", "readme.txt");

        var fixedTs = new DateTime(2025, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(invoicePath, "INVOICE");
        File.WriteAllText(notePath, "NOTE_NEW");
        File.SetLastWriteTimeUtc(invoicePath, fixedTs);
        File.SetLastWriteTimeUtc(notePath, fixedTs);
        Directory.CreateDirectory(Path.GetDirectoryName(existingConflictTarget)!);
        File.WriteAllText(existingConflictTarget, "EXISTING_DEST");

        var sessionId = Guid.NewGuid();
        var items = new[]
        {
            new ScannedFileRecord(
                Guid.NewGuid(), sessionId, "2025_invoice.pdf", invoicePath, "2025_invoice.pdf", ".pdf",
                new FileInfo(invoicePath).Length, new DateTimeOffset(File.GetCreationTimeUtc(invoicePath), TimeSpan.Zero), new DateTimeOffset(fixedTs, TimeSpan.Zero),
                FileAttributes.Normal, false, DeepScanFamily.PdfDocuments, ExtractionStatus.Success, null, null),
            new ScannedFileRecord(
                Guid.NewGuid(), sessionId, "readme.txt", notePath, "readme.txt", ".txt",
                new FileInfo(notePath).Length, new DateTimeOffset(File.GetCreationTimeUtc(notePath), TimeSpan.Zero), new DateTimeOffset(fixedTs, TimeSpan.Zero),
                FileAttributes.Normal, false, DeepScanFamily.PlainAndStructuredText, ExtractionStatus.Success, null, null)
        };

        var session = new ScanSessionRecord(
            sessionId, _sourceDir, ScanMode.Surface, [], [DeepScanFamily.PdfDocuments, DeepScanFamily.PlainAndStructuredText],
            ScanSessionStatus.Completed, ScanStage.Completed, 2, 2, 0, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

        var workbench = new WorkbenchStateService();
        workbench.SetCompletedScanSession(session, items, []);

        var orgStore = new SqliteOrganizationStore(_dbPath);
        var settingsVm = new SettingsViewModel();
        var generator = new ProposalGenerationService(organizationStore: orgStore);

        var organizeVm = new OrganizeViewModel(
            generator,
            new StubPicker(_sourceDir),
            new DirectoryMetadataService(),
            settingsVm,
            workbench);

        Assert.Equal(_sourceDir, organizeVm.DestinationRootPath);
        organizeVm.InstructionText = "Organize by category and year";
        await organizeVm.GenerateProposalsCommand.ExecuteAsync(null);

        Assert.True(organizeVm.HasGeneratedPlan);

        var executor = new FileExecutionService(orgStore);
        var undoService = new UndoService(orgStore);
        var reviewVm = new ReviewViewModel(workbench, orgStore, executor);
        var historyVm = new HistoryViewModel(orgStore, undoService, workbench);

        Assert.Equal(2, reviewVm.TotalCount);
        Assert.Equal(1, reviewVm.ConflictCount);
        Assert.Equal(1, reviewVm.UnresolvedConflictCount);
        Assert.False(reviewVm.CanApplySelected); // Blocked until conflict resolved!

        // Test invalid inline destination edit -> blocked & deselected
        var invoiceRow = reviewVm.FilteredProposals.Single(r => r.SourceFileName == "2025_invoice.pdf");
        invoiceRow.EditableDestinationPath = @"..\..\escape.pdf";
        Assert.False(invoiceRow.IsSelected);
        Assert.Equal(ProposalValidationStatus.InvalidPath, invoiceRow.ValidationStatus);
        Assert.False(reviewVm.CanApplySelected);

        // Edit back to valid path inside destination root
        var validCustomDest = Path.Combine(_sourceDir, "CustomFinance", "2025_invoice.pdf");
        invoiceRow.EditableDestinationPath = validCustomDest;
        Assert.Equal(ProposalValidationStatus.Valid, invoiceRow.ValidationStatus);
        Assert.True(invoiceRow.IsSelected);

        // Resolve conflict via Keep Both
        var noteRow = reviewVm.FilteredProposals.Single(r => r.SourceFileName == "readme.txt");
        reviewVm.SetRowConflictKeepBothCommand.Execute(noteRow);
        Assert.Equal(0, reviewVm.UnresolvedConflictCount);
        Assert.True(reviewVm.CanApplySelected);

        // Build snapshot, then mutate selection -> prior pending approval MUST be rejected!
        var staleSnapshot = reviewVm.BuildImmutableSnapshot(out _)!;
        workbench.SetPendingApprovalPlan(staleSnapshot);
        reviewVm.DeselectAllCommand.Execute(null); // invalidates approval!
        var cancelledApply = await reviewVm.ExecuteConfirmedSnapshotAsync(staleSnapshot);
        Assert.Null(cancelledApply);
        Assert.Contains("invalidated", reviewVm.ApplyStatusMessage, StringComparison.OrdinalIgnoreCase);

        // Re-select and confirm cleanly via prompter
        reviewVm.SelectAllValidCommand.Execute(null);
        Assert.True(reviewVm.CanApplySelected);

        reviewVm.ApplyConfirmationPrompter = confirmVm =>
        {
            Assert.Equal(2, confirmVm.ActionableCount);
            Assert.Equal(1, confirmVm.KeepBothCount);
            confirmVm.ConfirmApplyCommand.Execute(null);
            return Task.FromResult(confirmVm.IsConfirmed);
        };

        await reviewVm.ApplyApprovedPlanCommand.ExecuteAsync(null);

        Assert.True(File.Exists(validCustomDest));
        Assert.True(File.Exists(Path.Combine(_sourceDir, "TextAndCode", "2025", "readme (1).txt")));
        Assert.Equal("EXISTING_DEST", File.ReadAllText(existingConflictTarget));

        await historyVm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(2, historyVm.Entries.Count);
        Assert.Equal(2, historyVm.ReversibleCount);

        await historyVm.UndoLatestBatchCommand.ExecuteAsync(null);
        Assert.Equal(0, historyVm.ReversibleCount);
        Assert.True(File.Exists(invoicePath));
        Assert.True(File.Exists(notePath));
    }

    [Fact]
    public async Task OrganizeViewModel_WithCloudOptInAndCancelledDisclosure_NeverCallsCloudProvider()
    {
        var cloudCalls = 0;
        var spyCloud = new SpyCloudProvider(AIProviderCatalog.OpenAiProviderId, _ =>
        {
            cloudCalls++;
            return Task.FromResult(new AIAnalysisResponse(true, AIProviderErrorKind.None,
                new FileSemanticSignal("Desc", "Finance", ["Tax"], AnalysisConfidence.High, false, null), null));
        });

        var settingsVm = new SettingsViewModel(cloudProviders: [spyCloud])
        {
            IsLocalOnlyMode = false,
            IsCloudAnalysisEnabled = true
        };

        var file = Path.Combine(_sourceDir, "sample.txt");
        File.WriteAllText(file, "content");
        var sessionId = Guid.NewGuid();
        var item = new ScannedFileRecord(
            Guid.NewGuid(), sessionId, "sample.txt", file, "sample.txt", ".txt",
            7, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, FileAttributes.Normal, false,
            DeepScanFamily.PlainAndStructuredText, ExtractionStatus.Success, null, null);
        var session = new ScanSessionRecord(
            sessionId, _sourceDir, ScanMode.Surface, [], [DeepScanFamily.PlainAndStructuredText],
            ScanSessionStatus.Completed, ScanStage.Completed, 1, 1, 0, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

        var workbench = new WorkbenchStateService();
        workbench.SetCompletedScanSession(session, [item], []);

        var router = new RoutedFileAnalysisService([spyCloud]);
        var generator = new ProposalGenerationService(router);
        var organizeVm = new OrganizeViewModel(
            generator, new StubPicker(_sourceDir), new DirectoryMetadataService(), settingsVm, workbench)
        {
            CloudDisclosurePrompter = summary =>
            {
                Assert.NotEqual(Guid.Empty, summary.ManifestId);
                Assert.False(string.IsNullOrWhiteSpace(summary.ManifestDigest));
                return Task.FromResult<CloudBatchConsentToken?>(null); // User cancels!
            }
        };

        await organizeVm.GenerateProposalsCommand.ExecuteAsync(null);

        Assert.Equal(0, cloudCalls);
        Assert.False(organizeVm.HasGeneratedPlan);
        Assert.Contains("cancelled", organizeVm.GenerationStatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class StubPicker(string path) : IFolderPickerService
    {
        public Task<FolderPickResult> PickFolderAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new FolderPickResult(false, path));
    }

    private sealed class SpyCloudProvider(string id, Func<FileAnalysisRequest, Task<AIAnalysisResponse>> analyze) : IAIProvider
    {
        public string ProviderId => id;
        public Task<ProviderHealthResult> CheckHealthAsync(CancellationToken ct = default)
            => Task.FromResult(new ProviderHealthResult(true, AIProviderErrorKind.None, "OK", []));
        public Task<IReadOnlyList<LocalModelInfo>> ListModelsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LocalModelInfo>>([]);
        public Task<ProviderCapabilities> GetCapabilitiesAsync(string modelId, CancellationToken ct = default)
            => Task.FromResult(new ProviderCapabilities(id, id, modelId, false, true, false, true, 128000, 0, true));
        public Task<AIAnalysisResponse> AnalyzeFileAsync(FileAnalysisRequest request, CancellationToken ct = default)
            => analyze(request);
    }
}
