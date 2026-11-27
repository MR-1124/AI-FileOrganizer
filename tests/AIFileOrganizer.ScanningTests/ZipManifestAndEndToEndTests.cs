using System.IO.Compression;
using System.Text;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using AIFileOrganizer.Persistence;
using AIFileOrganizer.Scanning;
using AIFileOrganizer.Scanning.Parsing;
using Microsoft.Data.Sqlite;

namespace AIFileOrganizer.ScanningTests;

public sealed class ZipManifestAndEndToEndTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _scanRoot;

    public ZipManifestAndEndToEndTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-zip-e2e-{Guid.NewGuid():N}");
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
    public async Task ZipManifest_ReadsCentralDirectoryOnly_WithoutExtractingToDisk()
    {
        var zipPath = Path.Combine(_scanRoot, "bundle.zip");
        using (var fs = File.Create(zipPath))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("docs/summary.txt");
            await using var w = new StreamWriter(entry.Open());
            await w.WriteAsync("Should never be extracted to disk");
        }

        var filesBefore = Directory.GetFiles(_scanRoot, "*", SearchOption.AllDirectories);
        var result = await RunZipAsync(zipPath);
        var filesAfter = Directory.GetFiles(_scanRoot, "*", SearchOption.AllDirectories);

        Assert.Equal(filesBefore, filesAfter);
        Assert.Equal(ExtractionStatus.Success, result.Status);
        Assert.Equal("1", result.SafeMetadata["entryCount"]);
        Assert.Contains("docs/summary.txt", result.EphemeralText);
    }

    [Fact]
    public async Task ZipWithMoreThan200EntriesAndTraversal_CapsManifestAndFlagsTraversal()
    {
        var zipPath = Path.Combine(_scanRoot, "many.zip");
        using (var fs = File.Create(zipPath))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            zip.CreateEntry("../evil_escape.txt");
            for (int i = 0; i < 210; i++)
            {
                zip.CreateEntry($"folder/item_{i:000}.txt");
            }
        }

        var result = await RunZipAsync(zipPath);

        Assert.Equal(ExtractionStatus.Partial, result.Status);
        Assert.Equal("211", result.SafeMetadata["entryCount"]);
        Assert.Equal("200", result.SafeMetadata["listedEntries"]);
        Assert.Equal("true", result.SafeMetadata["hasPathTraversal"]);
        Assert.Equal("true", result.SafeMetadata["truncated"]);
    }

    [Fact]
    public async Task ZipBombLikeHighRatioEntry_ManifestReadsCentralDirectorySafelyWithoutDecompressing()
    {
        var zipPath = Path.Combine(_scanRoot, "huge_declared.zip");
        using (var fs = File.Create(zipPath))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            // 10 MB of zeros compresses to ~10 KB; manifest reader must NOT decompress it.
            var entry = zip.CreateEntry("zeros.bin", CompressionLevel.SmallestSize);
            await using var s = entry.Open();
            var chunk = new byte[1024 * 1024];
            for (int i = 0; i < 10; i++)
            {
                await s.WriteAsync(chunk);
            }
        }

        var result = await RunZipAsync(zipPath);

        Assert.Equal(ExtractionStatus.Success, result.Status);
        Assert.Equal((10L * 1024 * 1024).ToString(), result.SafeMetadata["totalUncompressedBytes"]);
    }

    [Fact]
    public async Task CorruptZipArchive_ReportsCorruptStatus()
    {
        var zipPath = Path.Combine(_scanRoot, "broken.zip");
        await File.WriteAllBytesAsync(zipPath, [0x50, 0x4B, 0x03, 0x04, 0xFF, 0x00, 0x11, 0x22]);

        var result = await RunZipAsync(zipPath);

        Assert.Equal(ExtractionStatus.Corrupt, result.Status);
    }

    [Fact]
    public async Task EndToEndDeepScan_ProcessesMixedFamiliesAndUnsupportedBinary_PersistsMetadataOnly()
    {
        await File.WriteAllTextAsync(Path.Combine(_scanRoot, "notes.txt"), "Secret Tax Note 2026");
        await File.WriteAllBytesAsync(Path.Combine(_scanRoot, "app.exe"), [0x4D, 0x5A, 0x90, 0x00]);
        using (var fs = File.Create(Path.Combine(_scanRoot, "archive.zip")))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            zip.CreateEntry("inside.txt");
        }

        var dbPath = Path.Combine(_tempRoot, "e2e.db");
        var store = new SqliteScanSessionStore(dbPath);
        var registry = DefaultParserRegistryFactory.CreateDefaultRegistry();
        var scanner = new BoundedFileScanner(store, registry);

        var config = new ScanConfiguration(
            _scanRoot,
            ScanMode.Deep,
            Enum.GetValues<DeepScanFamily>().ToList(),
            EnableVisionAnalysis: false,
            ActiveExclusions: DefaultConfigurationCatalog.CreateDefaultExclusions());

        var run = await scanner.RunScanAsync(config);

        Assert.Equal(ScanSessionStatus.Completed, run.Session.Status);
        Assert.Equal(3, run.Session.ProcessedCount);

        var rows = await store.GetSessionItemsPageAsync(run.Session.SessionId, 0, 20);
        Assert.Equal(3, rows.Count);

        var txtRow = Assert.Single(rows, r => r.FileName == "notes.txt");
        Assert.Equal(ExtractionStatus.Success, txtRow.ExtractionStatus);
        Assert.Equal(DeepScanFamily.PlainAndStructuredText, txtRow.DetectedFamily);
        Assert.DoesNotContain("Secret Tax Note 2026", txtRow.SafeMetadataJson ?? string.Empty);

        var zipRow = Assert.Single(rows, r => r.FileName == "archive.zip");
        Assert.Equal(ExtractionStatus.Success, zipRow.ExtractionStatus);
        Assert.Equal(DeepScanFamily.ZipManifests, zipRow.DetectedFamily);

        var exeRow = Assert.Single(rows, r => r.FileName == "app.exe");
        Assert.Equal(ExtractionStatus.Unsupported, exeRow.ExtractionStatus);
        Assert.Null(exeRow.DetectedFamily);
    }

    private async Task<ParserExtractionResult> RunZipAsync(string path)
    {
        var info = new FileInfo(path);
        var candidate = new EnumeratedFileCandidate(
            path, Path.GetRelativePath(_scanRoot, path), info.Name, info.Extension, info.Length,
            info.CreationTimeUtc, info.LastWriteTimeUtc, info.Attributes);

        var registry = new ParserRegistry([new ZipManifestParser()]);
        var config = new ScanConfiguration(_scanRoot, ScanMode.Deep, [DeepScanFamily.ZipManifests], false, []);
        return await registry.ExtractForTestingAsync(candidate, config);
    }
}
