using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using AIFileOrganizer.Persistence;
using AIFileOrganizer.Scanning;
using AIFileOrganizer.Scanning.Parsing;
using Microsoft.Data.Sqlite;

namespace AIFileOrganizer.ScanningTests;

public sealed class ParserRegistryTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _scanRoot;

    public ParserRegistryTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-reg-test-{Guid.NewGuid():N}");
        _scanRoot = Path.Combine(_tempRoot, "scan");
        Directory.CreateDirectory(_scanRoot);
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
    public void TextSanitizer_StripsControlAndBidiChars_AndTruncates()
    {
        var dirty = "Hello\0World\u0007\u202Eevil\nLine2\tTabbed";
        var cleaned = TextSanitizer.SanitizeAndTruncate(dirty, 20);

        Assert.DoesNotContain('\0', cleaned);
        Assert.DoesNotContain('\u0007', cleaned);
        Assert.DoesNotContain('\u202E', cleaned);
        Assert.Contains('\n', cleaned);
        Assert.True(cleaned.Length <= 20);
    }

    [Fact]
    public async Task Registry_DetectsExtensionMismatch_WithoutRunningMismatchedParser()
    {
        var fakePdf = Path.Combine(_scanRoot, "fake.pdf");
        await File.WriteAllBytesAsync(fakePdf, [0x4D, 0x5A, 0x90, 0x00]); // PE header disguised as .pdf

        var spyParser = new FakeParser(
            "pdf-spy",
            DeepScanFamily.PdfDocuments,
            priority: 100,
            hintExtensions: [".pdf"],
            canParse: (header, _) => header.StartsWith("%PDF-"u8),
            extract: (_, _, _) => Task.FromResult(new ParserExtractionResult(
                DeepScanFamily.PdfDocuments, ExtractionStatus.Success, "should not run",
                new Dictionary<string, string>(), null)));

        var registry = new ParserRegistry([spyParser]);
        var candidate = CreateCandidate(fakePdf, ".pdf", 4);
        var config = new ScanConfiguration(_scanRoot, ScanMode.Deep, [DeepScanFamily.PdfDocuments], false, []);

        var result = await registry.ExtractForTestingAsync(candidate, config);

        Assert.Equal(0, spyParser.ExtractCallCount);
        Assert.Equal(ExtractionStatus.Unsupported, result.Status);
        Assert.Contains("mismatch", result.StatusReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Registry_RespectsDisabledFamily_AndDiscardsEphemeralTextFromPersistence()
    {
        var sample = Path.Combine(_scanRoot, "note.txt");
        await File.WriteAllTextAsync(sample, "Ephemeral secret document text");

        var textParser = new FakeParser(
            "txt-fake",
            DeepScanFamily.PlainAndStructuredText,
            priority: 50,
            hintExtensions: [".txt"],
            canParse: (_, ext) => ext == ".txt",
            extract: (_, _, _) => Task.FromResult(new ParserExtractionResult(
                DeepScanFamily.PlainAndStructuredText,
                ExtractionStatus.Success,
                "Ephemeral secret document text",
                new Dictionary<string, string> { ["lineCount"] = "1" },
                "OK")));

        var registry = new ParserRegistry([textParser]);

        // Disabled family -> NotRequested
        var disabledConfig = new ScanConfiguration(_scanRoot, ScanMode.Deep, [], false, []);
        var disabledResult = await registry.ExtractForTestingAsync(CreateCandidate(sample, ".txt", 30), disabledConfig);
        Assert.Equal(ExtractionStatus.NotRequested, disabledResult.Status);
        Assert.Equal(0, textParser.ExtractCallCount);

        // Enabled family through full scanner + SQLite -> ephemeral text NOT stored in SQLite
        var dbPath = Path.Combine(_tempRoot, "meta.db");
        var store = new SqliteScanSessionStore(dbPath);
        var scanner = new BoundedFileScanner(store, registry);
        var enabledConfig = new ScanConfiguration(_scanRoot, ScanMode.Deep, [DeepScanFamily.PlainAndStructuredText], false, []);

        var scanResult = await scanner.RunScanAsync(enabledConfig);
        Assert.Equal(1, scanResult.Session.ProcessedCount);
        Assert.Equal(1, textParser.ExtractCallCount);

        var rows = await store.GetSessionItemsPageAsync(scanResult.Session.SessionId, 0, 10);
        var row = Assert.Single(rows);
        Assert.Equal(ExtractionStatus.Success, row.ExtractionStatus);
        Assert.NotNull(row.SafeMetadataJson);
        Assert.DoesNotContain("Ephemeral secret document text", row.SafeMetadataJson);
    }

    [Fact]
    public async Task Registry_WhenParserTimesOutOrThrows_MapsStatusAndDoesNotCrashScan()
    {
        var slowFile = Path.Combine(_scanRoot, "slow.txt");
        var badFile = Path.Combine(_scanRoot, "bad.bin");
        await File.WriteAllTextAsync(slowFile, "slow");
        await File.WriteAllTextAsync(badFile, "bad");

        var slowParser = new FakeParser(
            "slow",
            DeepScanFamily.PlainAndStructuredText,
            priority: 50,
            hintExtensions: [".txt"],
            canParse: (_, ext) => ext == ".txt",
            extract: async (_, _, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return new ParserExtractionResult(DeepScanFamily.PlainAndStructuredText, ExtractionStatus.Success, "late", new Dictionary<string, string>(), null);
            },
            timeout: TimeSpan.FromMilliseconds(80));

        var throwingParser = new FakeParser(
            "throw",
            DeepScanFamily.ZipManifests,
            priority: 50,
            hintExtensions: [".bin"],
            canParse: (_, ext) => ext == ".bin",
            extract: (_, _, _) => throw new InvalidDataException("Corrupted stream header"));

        var registry = new ParserRegistry([slowParser, throwingParser]);
        var dbPath = Path.Combine(_tempRoot, "err.db");
        var store = new SqliteScanSessionStore(dbPath);
        var scanner = new BoundedFileScanner(store, registry);
        var config = new ScanConfiguration(
            _scanRoot,
            ScanMode.Deep,
            [DeepScanFamily.PlainAndStructuredText, DeepScanFamily.ZipManifests],
            false,
            []);

        var scanResult = await scanner.RunScanAsync(config);

        Assert.Equal(ScanSessionStatus.Completed, scanResult.Session.Status);
        Assert.Equal(2, scanResult.Session.ProcessedCount);

        var items = await store.GetSessionItemsPageAsync(scanResult.Session.SessionId, 0, 10);
        Assert.Contains(items, i => i.FileName == "slow.txt" && i.ExtractionStatus == ExtractionStatus.Timeout);
        Assert.Contains(items, i => i.FileName == "bad.bin" && i.ExtractionStatus == ExtractionStatus.Corrupt);
    }

    private EnumeratedFileCandidate CreateCandidate(string path, string ext, long size)
    {
        var now = DateTimeOffset.UtcNow;
        return new EnumeratedFileCandidate(
            CanonicalPath: path,
            RelativePath: Path.GetRelativePath(_scanRoot, path),
            FileName: Path.GetFileName(path),
            Extension: ext,
            SizeBytes: size,
            CreatedUtc: now,
            ModifiedUtc: now,
            Attributes: FileAttributes.Normal);
    }

    private sealed class FakeParser(
        string parserId,
        DeepScanFamily family,
        int priority,
        IEnumerable<string> hintExtensions,
        Func<ReadOnlySpan<byte>, string, bool> canParse,
        Func<ParserInput, ExtractionLimits, CancellationToken, Task<ParserExtractionResult>> extract,
        TimeSpan? timeout = null) : IFileContentParser
    {
        public int ExtractCallCount { get; private set; }
        public string ParserId => parserId;
        public DeepScanFamily Family => family;
        public int Priority => priority;
        public IReadOnlySet<string> HintExtensions { get; } = new HashSet<string>(hintExtensions, StringComparer.OrdinalIgnoreCase);
        public TimeSpan Timeout => timeout ?? TimeSpan.FromSeconds(2);

        public bool CanParse(ReadOnlySpan<byte> headerBytes, string extension) => canParse(headerBytes, extension);

        public Task<ParserExtractionResult> ExtractAsync(ParserInput input, ExtractionLimits limits, CancellationToken cancellationToken)
        {
            ExtractCallCount++;
            return extract(input, limits, cancellationToken);
        }
    }
}
