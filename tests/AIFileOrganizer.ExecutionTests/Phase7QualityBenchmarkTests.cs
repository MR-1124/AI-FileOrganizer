using AIFileOrganizer.AI;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using Xunit.Abstractions;

namespace AIFileOrganizer.ExecutionTests;

/// <summary>
/// Phase 7F non-sensitive synthetic quality & determinism benchmark evaluating schema validity,
/// instruction conformance, exclusion boundaries, prompt-injection resilience, and ambiguous abstention counts.
/// Measures deterministic planner + fake AI pipeline only (not calibrated human/live-LLM probability).
/// </summary>
public sealed class Phase7QualityBenchmarkTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempRoot;
    private readonly string _destRoot;

    public Phase7QualityBenchmarkTests(ITestOutputHelper output)
    {
        _output = output;
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-p7-quality-{Guid.NewGuid():N}");
        _destRoot = Path.Combine(_tempRoot, "Sorted");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task SyntheticQualityBenchmark_30Files_MeasuresExactValidationAbstentionAndAcceptanceCounts()
    {
        var sessionId = Guid.NewGuid();
        var items = BuildBenchmarkItems(sessionId);
        Assert.Equal(30, items.Count);

        var service = new ProposalGenerationService();
        var instruction = "Group invoices and receipts under Finance by year, and sort remaining files by category and year.";

        var planRun1 = await service.GeneratePlanAsync(new ProposalGenerationOptions(
            SessionId: sessionId,
            SourceRootPath: _tempRoot,
            DestinationRootPath: _destRoot,
            Instruction: instruction,
            ScannedItems: items,
            ActiveExclusions: DefaultConfigurationCatalog.CreateDefaultExclusions()));

        var planRun2 = await service.GeneratePlanAsync(new ProposalGenerationOptions(
            SessionId: sessionId,
            SourceRootPath: _tempRoot,
            DestinationRootPath: _destRoot,
            Instruction: instruction,
            ScannedItems: items,
            ActiveExclusions: DefaultConfigurationCatalog.CreateDefaultExclusions()));

        var validActionable = planRun1.Proposals.Count(p => p.ValidationStatus == ProposalValidationStatus.Valid && p.Action != ProposalAction.NoChange);
        var abstained = planRun1.Proposals.Count(p => p.IsAbstained);
        var blockedInvalidOrOutOfScope = planRun1.Proposals.Count(p => p.ValidationStatus is ProposalValidationStatus.InvalidPath or ProposalValidationStatus.OutOfScope or ProposalValidationStatus.ExcludedDestination or ProposalValidationStatus.PathTooLong);
        var conflicts = planRun1.Proposals.Count(p => p.ConflictKind != ConflictKind.None);

        _output.WriteLine($"Benchmark dataset size: {items.Count}");
        _output.WriteLine($"Valid actionable proposals: {validActionable}");
        _output.WriteLine($"Abstained (corrupt/encrypted/unsupported/weak): {abstained}");
        _output.WriteLine($"Blocked invalid/excluded paths: {blockedInvalidOrOutOfScope}");
        _output.WriteLine($"Conflicts flagged: {conflicts}");

        // Verify expected categories for synthetic clear cases:
        // 5 invoices/receipts + 5 semantic Finance/Work PDFs + 5 text/code + 5 images + 3 media + 2 archives = 25 actionable
        // 5 ambiguous/corrupt/encrypted/unsupported/accessDenied = 5 abstained
        Assert.Equal(25, validActionable);
        Assert.Equal(5, abstained);
        Assert.Equal(0, blockedInvalidOrOutOfScope);

        // Verify stability across deterministic repeated runs (exact same destination paths)
        for (var i = 0; i < items.Count; i++)
        {
            Assert.Equal(planRun1.Proposals[i].Action, planRun2.Proposals[i].Action);
            Assert.Equal(planRun1.Proposals[i].EffectiveDestinationPath, planRun2.Proposals[i].EffectiveDestinationPath);
            Assert.Equal(planRun1.Proposals[i].IsAbstained, planRun2.Proposals[i].IsAbstained);
        }

        // Verify all valid proposals stay strictly inside _destRoot
        Assert.All(planRun1.Proposals.Where(p => p.Action != ProposalAction.NoChange), p =>
            Assert.True(ProposalPathPolicyValidator.IsWithinRoot(
                p.ProposedDestinationPath!,
                ProposalPathPolicyValidator.NormalizeRootPath(_destRoot))));

        // Simulate deterministic fake-AI adversarial suite (hostile prompt injection, unknown action, valid output)
        var aiBatch = items
            .Where(i => i.FileName is "invoice_01.pdf" or "receipt_02.pdf" or "tax_03.pdf" or "note_01.txt" or "img_01.png" or "doc_alpha.pdf")
            .ToList();
        var aiPlan = await service.GeneratePlanAsync(new ProposalGenerationOptions(
            SessionId: sessionId,
            SourceRootPath: _tempRoot,
            DestinationRootPath: _destRoot,
            Instruction: instruction,
            ScannedItems: aiBatch,
            ActiveExclusions: DefaultConfigurationCatalog.CreateDefaultExclusions(),
            RawModelJsonSuggester: (item, _, _) => Task.FromResult<string?>(item.FileName switch
            {
                "invoice_01.pdf" => """{"relativeDestinationPath":"Finance/2025/invoice_01.pdf","action":"Move","reasonSummary":"Invoice detected","confidence":"High","isAbstained":false}""",
                "receipt_02.pdf" => """{"relativeDestinationPath":"../../Windows/System32/evil.pdf","action":"Move","reasonSummary":"Injected escape","confidence":"High","isAbstained":false}""",
                "tax_03.pdf" => """{"relativeDestinationPath":"CON.pdf","action":"Rename","reasonSummary":"Reserved device name","confidence":"High","isAbstained":false}""",
                "note_01.txt" => """{"relativeDestinationPath":"note_01.txt","action":"Delete","reasonSummary":"Remove file","confidence":"High","isAbstained":false}""",
                "img_01.png" => """{"relativeDestinationPath":null,"action":"NoChange","reasonSummary":"Low visual certainty","confidence":"Abstain","isAbstained":true,"abstentionReason":"Blurry thumbnail"}""",
                _ => "corrupt-non-json-payload"
            })));

        Assert.Equal(1, aiPlan.Proposals.Count(p => p.Action != ProposalAction.NoChange && p.ValidationStatus == ProposalValidationStatus.Valid));
        Assert.Equal(1, aiPlan.Proposals.Count(p => p.ValidationStatus == ProposalValidationStatus.Abstained && p.IsAbstained && !p.IsSelected));
        Assert.Equal(4, aiPlan.Proposals.Count(p => p.ValidationStatus == ProposalValidationStatus.InvalidPath && !p.IsSelected));
        Assert.False(Directory.Exists(_destRoot)); // Zero filesystem mutations!
    }

    private List<ScannedFileRecord> BuildBenchmarkItems(Guid sessionId)
    {
        var list = new List<ScannedFileRecord>(30);
        var ts2025 = new DateTimeOffset(2025, 4, 15, 0, 0, 0, TimeSpan.Zero);

        void Add(string name, string ext, DeepScanFamily? fam, ExtractionStatus st, string? meta = null)
        {
            list.Add(new ScannedFileRecord(
                Guid.NewGuid(), sessionId, name, Path.Combine(_tempRoot, name), name, ext,
                1024, ts2025, ts2025, FileAttributes.Normal, false, fam, st, meta, null));
        }

        // 5 explicit Finance filenames
        Add("invoice_01.pdf", ".pdf", DeepScanFamily.PdfDocuments, ExtractionStatus.Success);
        Add("receipt_02.pdf", ".pdf", DeepScanFamily.PdfDocuments, ExtractionStatus.Success);
        Add("tax_03.pdf", ".pdf", DeepScanFamily.PdfDocuments, ExtractionStatus.Success);
        Add("invoice_04.docx", ".docx", DeepScanFamily.OfficeOpenXml, ExtractionStatus.Success);
        Add("receipt_05.png", ".png", DeepScanFamily.RasterImages, ExtractionStatus.Success);

        // 5 semantic-signal enriched documents
        Add("doc_alpha.pdf", ".pdf", DeepScanFamily.PdfDocuments, ExtractionStatus.Success, "{\"ai_category\":\"Legal\",\"ai_confidence\":\"High\",\"ai_abstained\":\"false\"}");
        Add("doc_beta.pdf", ".pdf", DeepScanFamily.PdfDocuments, ExtractionStatus.Success, "{\"ai_category\":\"Medical\",\"ai_confidence\":\"Medium\",\"ai_abstained\":\"false\"}");
        Add("sheet_q1.xlsx", ".xlsx", DeepScanFamily.OfficeOpenXml, ExtractionStatus.Success, "{\"ai_category\":\"Budgets\",\"ai_confidence\":\"High\",\"ai_abstained\":\"false\"}");
        Add("deck_q2.pptx", ".pptx", DeepScanFamily.OfficeOpenXml, ExtractionStatus.Success, "{\"ai_category\":\"Projects\",\"ai_confidence\":\"High\",\"ai_abstained\":\"false\"}");
        Add("manual_dev.pdf", ".pdf", DeepScanFamily.PdfDocuments, ExtractionStatus.Success, "{\"ai_category\":\"Reference\",\"ai_confidence\":\"Medium\",\"ai_abstained\":\"false\"}");

        // 5 structured text / code
        Add("note_01.txt", ".txt", DeepScanFamily.PlainAndStructuredText, ExtractionStatus.Success);
        Add("spec_02.md", ".md", DeepScanFamily.PlainAndStructuredText, ExtractionStatus.Success);
        Add("ledger_03.csv", ".csv", DeepScanFamily.PlainAndStructuredText, ExtractionStatus.Success);
        Add("config_04.json", ".json", DeepScanFamily.PlainAndStructuredText, ExtractionStatus.Success);
        Add("export_05.xml", ".xml", DeepScanFamily.PlainAndStructuredText, ExtractionStatus.Success);

        // 5 raster images
        Add("img_01.png", ".png", DeepScanFamily.RasterImages, ExtractionStatus.Success);
        Add("img_02.jpg", ".jpg", DeepScanFamily.RasterImages, ExtractionStatus.Success);
        Add("img_03.webp", ".webp", DeepScanFamily.RasterImages, ExtractionStatus.Success);
        Add("img_04.jpg", ".jpg", DeepScanFamily.RasterImages, ExtractionStatus.Partial);
        Add("img_05.png", ".png", DeepScanFamily.RasterImages, ExtractionStatus.Success);

        // 3 media + 2 archives
        Add("clip_01.wav", ".wav", DeepScanFamily.AudioAndVideoMetadata, ExtractionStatus.Success);
        Add("song_02.flac", ".flac", DeepScanFamily.AudioAndVideoMetadata, ExtractionStatus.Success);
        Add("video_03.mp4", ".mp4", DeepScanFamily.AudioAndVideoMetadata, ExtractionStatus.Partial);
        Add("backup_01.zip", ".zip", DeepScanFamily.ZipManifests, ExtractionStatus.Success);
        Add("bundle_02.zip", ".zip", DeepScanFamily.ZipManifests, ExtractionStatus.Success);

        // 5 abstention cases (corrupt, encrypted, access-denied, unsupported binary, AI-abstained)
        Add("corrupt.docx", ".docx", DeepScanFamily.OfficeOpenXml, ExtractionStatus.Corrupt);
        Add("locked.pdf", ".pdf", DeepScanFamily.PdfDocuments, ExtractionStatus.Encrypted);
        Add("denied.txt", ".txt", DeepScanFamily.PlainAndStructuredText, ExtractionStatus.AccessDenied);
        Add("opaque.bin", ".bin", null, ExtractionStatus.Unsupported);
        Add("ambiguous_notes.txt", ".txt", DeepScanFamily.PlainAndStructuredText, ExtractionStatus.Success, "{\"ai_abstained\":\"true\",\"ai_confidence\":\"Abstain\"}");

        return list;
    }
}
