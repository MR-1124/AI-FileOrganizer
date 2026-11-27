using AIFileOrganizer.AI;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using AIFileOrganizer.Persistence;
using Microsoft.Data.Sqlite;

namespace AIFileOrganizer.ExecutionTests;

public sealed class ProposalGenerationTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _sourceDir;
    private readonly string _destDir;
    private readonly string _dbPath;

    public ProposalGenerationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-p6-gen-{Guid.NewGuid():N}");
        _sourceDir = Path.Combine(_tempRoot, "Inbox");
        _destDir = Path.Combine(_tempRoot, "Organized_NeverCreatedDuringProposal");
        _dbPath = Path.Combine(_tempRoot, "test.db");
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
    public async Task GeneratePlan_UsesSemanticSignalsAndInstructions_AbstainsWeakOrCorrupt_AndNeverTouchesDisk()
    {
        var sessionId = Guid.NewGuid();
        var taxPath = Path.Combine(_sourceDir, "2025_tax_receipt.pdf");
        var corruptPath = Path.Combine(_sourceDir, "broken.docx");
        var unknownPath = Path.Combine(_sourceDir, "mysterybin");
        File.WriteAllText(taxPath, "RAW_SECRET_TEXT_SHOULD_NEVER_ENTER_PROPOSAL_DB");

        var items = new[]
        {
            new ScannedFileRecord(
                Guid.NewGuid(), sessionId, "2025_tax_receipt.pdf", taxPath, "2025_tax_receipt.pdf", ".pdf",
                100, DateTimeOffset.UtcNow, new DateTimeOffset(2025, 4, 15, 0, 0, 0, TimeSpan.Zero),
                FileAttributes.Normal, false, DeepScanFamily.PdfDocuments, ExtractionStatus.Success,
                "{\"ai_category\":\"Finance\",\"ai_confidence\":\"High\",\"ai_abstained\":\"false\"}", null),
            new ScannedFileRecord(
                Guid.NewGuid(), sessionId, "broken.docx", corruptPath, "broken.docx", ".docx",
                50, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                FileAttributes.Normal, false, DeepScanFamily.OfficeOpenXml, ExtractionStatus.Corrupt,
                null, "Corrupt zip structure"),
            new ScannedFileRecord(
                Guid.NewGuid(), sessionId, "mysterybin", unknownPath, "mysterybin", string.Empty,
                20, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                FileAttributes.Normal, false, null, ExtractionStatus.Unsupported, null, null)
        };

        var store = new SqliteOrganizationStore(_dbPath);
        var generator = new ProposalGenerationService(organizationStore: store);

        var plan = await generator.GeneratePlanAsync(new ProposalGenerationOptions(
            SessionId: sessionId,
            SourceRootPath: _sourceDir,
            DestinationRootPath: _destDir,
            Instruction: "Sort invoices and documents by category and year",
            ScannedItems: items,
            ActiveExclusions: DefaultConfigurationCatalog.CreateDefaultExclusions()));

        // Proposals NEVER create directories or move files!
        Assert.False(Directory.Exists(_destDir));
        Assert.True(File.Exists(taxPath));

        Assert.Equal(3, plan.Proposals.Count);

        var taxProposal = plan.Proposals.Single(p => p.SourceFileName == "2025_tax_receipt.pdf");
        Assert.Equal(ProposalAction.Move, taxProposal.Action);
        Assert.Equal(ProposalValidationStatus.Valid, taxProposal.ValidationStatus);
        Assert.Equal(Path.Combine(_destDir, "Finance", "2025", "2025_tax_receipt.pdf"), taxProposal.EffectiveDestinationPath);
        Assert.True(taxProposal.IsSelected);

        var corruptProposal = plan.Proposals.Single(p => p.SourceFileName == "broken.docx");
        Assert.Equal(ProposalAction.NoChange, corruptProposal.Action);
        Assert.True(corruptProposal.IsAbstained);
        Assert.False(corruptProposal.IsSelected);

        var unknownProposal = plan.Proposals.Single(p => p.SourceFileName == "mysterybin");
        Assert.Equal(ProposalAction.NoChange, unknownProposal.Action);
        Assert.True(unknownProposal.IsAbstained);

        // Reload from SQLite and verify persistence hygiene
        var reloaded = await store.GetLatestPlanForSessionAsync(sessionId);
        Assert.NotNull(reloaded);
        Assert.Equal(3, reloaded!.Proposals.Count);
        Assert.DoesNotContain("RAW_SECRET_TEXT_SHOULD_NEVER_ENTER_PROPOSAL_DB", reloaded.Proposals.Select(p => p.ReasonSummary));
    }

    [Fact]
    public async Task GeneratePlan_RejectsHostileMalformedOrDeleteModelOutputs()
    {
        var sessionId = Guid.NewGuid();
        var items = new[]
        {
            MakeItem(sessionId, "a.txt"),
            MakeItem(sessionId, "b.txt"),
            MakeItem(sessionId, "c.txt"),
            MakeItem(sessionId, "d.txt")
        };

        var generator = new ProposalGenerationService();
        var plan = await generator.GeneratePlanAsync(new ProposalGenerationOptions(
            SessionId: sessionId,
            SourceRootPath: _sourceDir,
            DestinationRootPath: _destDir,
            Instruction: "Clean up",
            ScannedItems: items,
            ActiveExclusions: [],
            RawModelJsonSuggester: (item, _, _) => Task.FromResult<string?>(item.FileName switch
            {
                "a.txt" => "{not valid json",
                "b.txt" => """{"relativeDestinationPath":"b.txt","action":"Delete","reasonSummary":"Remove","confidence":"High","isAbstained":false}""",
                "c.txt" => """{"relativeDestinationPath":"../../Windows/evil.txt","action":"Move","reasonSummary":"Escape","confidence":"High","isAbstained":false}""",
                "d.txt" => """{"relativeDestinationPath":null,"action":"NoChange","reasonSummary":"Low confidence","confidence":"Low","isAbstained":true,"abstentionReason":"Ambiguous"}""",
                _ => null
            })));

        Assert.All(plan.Proposals, p =>
        {
            Assert.Equal(ProposalAction.NoChange, p.Action);
            Assert.False(p.IsSelected);
            Assert.True(p.IsAbstained);
        });
    }

    [Fact]
    public async Task RegeneratingPlan_MarksPriorPlanStaleInSqlite()
    {
        var sessionId = Guid.NewGuid();
        var store = new SqliteOrganizationStore(_dbPath);
        var generator = new ProposalGenerationService(organizationStore: store);
        var items = new[] { MakeItem(sessionId, "notes.txt") };

        var first = await generator.GeneratePlanAsync(new ProposalGenerationOptions(
            sessionId, _sourceDir, _destDir, "By family", items, []));

        var second = await generator.GeneratePlanAsync(new ProposalGenerationOptions(
            sessionId, _sourceDir, _destDir, "By year", items, []));

        var oldReloaded = await store.GetPlanAsync(first.PlanId);
        var newReloaded = await store.GetPlanAsync(second.PlanId);

        Assert.True(oldReloaded!.IsStale);
        Assert.All(oldReloaded.Proposals, p => Assert.True(p.IsStale));
        Assert.False(newReloaded!.IsStale);
    }

    private ScannedFileRecord MakeItem(Guid sessionId, string name) =>
        new(
            Guid.NewGuid(), sessionId, name, Path.Combine(_sourceDir, name), name, Path.GetExtension(name),
            128, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, FileAttributes.Normal, false,
            DeepScanFamily.PlainAndStructuredText, ExtractionStatus.Success, null, null);
}
