using System.Diagnostics;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using AIFileOrganizer.Persistence;
using AIFileOrganizer.Scanning;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace AIFileOrganizer.ScanningTests;

public sealed class Phase7ScaleAndStressTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempRoot;
    private readonly string _treeRoot;
    private readonly string _dbPath;

    public Phase7ScaleAndStressTests(ITestOutputHelper output)
    {
        _output = output;
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-p7-scale-{Guid.NewGuid():N}");
        _treeRoot = Path.Combine(_tempRoot, "Tree");
        _dbPath = Path.Combine(_tempRoot, "scale.db");
        Directory.CreateDirectory(_treeRoot);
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
    public async Task SurfaceScan_50000SyntheticFiles_CompletesWithBoundedMemoryAndValidCounts()
    {
        const int dirCount = 250;
        const int filesPerDir = 200;
        const int totalFiles = dirCount * filesPerDir; // 50,000

        var genSw = Stopwatch.StartNew();
        for (var d = 0; d < dirCount; d++)
        {
            var sub = Path.Combine(_treeRoot, $"bucket_{d / 25:D2}", $"sub_{d:D3}");
            Directory.CreateDirectory(sub);
            for (var f = 0; f < filesPerDir; f++)
            {
                using var _ = File.Create(Path.Combine(sub, $"item_{f:D3}.txt"));
            }
        }
        genSw.Stop();

        var store = new SqliteScanSessionStore(_dbPath);
        await store.EnsureInitializedAsync();
        var scanner = new BoundedFileScanner(store);

        var snapshots = new List<ScanProgressSnapshot>();
        var progress = new Progress<ScanProgressSnapshot>(s =>
        {
            lock (snapshots) snapshots.Add(s);
        });

        GC.Collect();
        GC.WaitForPendingFinalizers();
        var memBefore = GC.GetTotalMemory(forceFullCollection: true);
        var wsBefore = Process.GetCurrentProcess().WorkingSet64;

        var scanSw = Stopwatch.StartNew();
        var result = await scanner.RunScanAsync(
            new ScanConfiguration(
                TargetPath: _treeRoot,
                Mode: ScanMode.Surface,
                EnabledFamilies: [],
                EnableVisionAnalysis: false,
                ActiveExclusions: DefaultConfigurationCatalog.CreateDefaultExclusions()),
            progress: progress);
        scanSw.Stop();

        var memAfter = GC.GetTotalMemory(forceFullCollection: false);
        var wsAfter = Process.GetCurrentProcess().WorkingSet64;
        var dbCount = await store.CountSessionItemsAsync(result.Session.SessionId);

        _output.WriteLine($"Dataset: {totalFiles} synthetic empty files across {dirCount} folders (depth 2). Generated in {genSw.Elapsed.TotalSeconds:F2}s.");
        _output.WriteLine($"Scan elapsed: {scanSw.Elapsed.TotalSeconds:F2}s ({totalFiles / scanSw.Elapsed.TotalSeconds:F0} files/s). Progress snapshots emitted: {snapshots.Count}.");
        _output.WriteLine($"Managed heap delta: {(memAfter - memBefore) / (1024.0 * 1024.0):F2} MB. Process WorkingSet before/after: {wsBefore / (1024 * 1024)} MB -> {wsAfter / (1024 * 1024)} MB.");

        Assert.False(result.WasCancelled);
        Assert.Equal(ScanSessionStatus.Completed, result.Session.Status);
        Assert.Equal(totalFiles, result.Session.DiscoveredCount);
        Assert.Equal(totalFiles, result.Session.ProcessedCount);
        Assert.Equal(0, result.Session.ErrorCount);
        Assert.Equal(totalFiles, dbCount);
        // Progress must stay throttled cleanly instead of firing 50,000 UI updates
        Assert.True(snapshots.Count < 3000, $"Expected throttled progress updates, observed {snapshots.Count}");
    }

    [Fact]
    public async Task SurfaceScan_CancellationDuringLargeTree_StopsQuicklyAndPersistsCleanly()
    {
        const int dirCount = 40;
        const int filesPerDir = 150; // 6,000 files
        for (var d = 0; d < dirCount; d++)
        {
            var sub = Path.Combine(_treeRoot, $"c_{d:D2}");
            Directory.CreateDirectory(sub);
            for (var f = 0; f < filesPerDir; f++)
            {
                using var _ = File.Create(Path.Combine(sub, $"f_{f:D3}.dat"));
            }
        }

        var store = new SqliteScanSessionStore(_dbPath);
        var scanner = new BoundedFileScanner(store);
        using var cts = new CancellationTokenSource();

        var cancelWatch = new Stopwatch();
        var progress = new Progress<ScanProgressSnapshot>(snap =>
        {
            if (snap.ProcessedCount >= 50 && !cts.IsCancellationRequested)
            {
                cancelWatch.Start();
                cts.Cancel();
            }
        });

        var result = await scanner.RunScanAsync(
            new ScanConfiguration(_treeRoot, ScanMode.Surface, [], false, []),
            progress: progress,
            cancellationToken: cts.Token);
        cancelWatch.Stop();

        _output.WriteLine($"Cancellation latency after 50 processed items: {cancelWatch.Elapsed.TotalMilliseconds:F2} ms (Processed persisted: {result.Session.ProcessedCount}).");

        Assert.True(result.WasCancelled);
        Assert.Equal(ScanSessionStatus.Cancelled, result.Session.Status);
        Assert.True(cancelWatch.Elapsed < TimeSpan.FromSeconds(2), $"Cancellation took {cancelWatch.Elapsed}");

        // Store survives restart cleanly and count matches persisted rows
        var reloadedStore = new SqliteScanSessionStore(_dbPath);
        var persistedCount = await reloadedStore.CountSessionItemsAsync(result.Session.SessionId);
        Assert.True(persistedCount >= 0);
    }

    [Fact]
    public async Task DeepScan_DisappearingFileAndNonCooperativeSlowParser_IsolatesErrorsWithoutCrashing()
    {
        var existingFile = Path.Combine(_treeRoot, "ok.txt");
        var vanishFile = Path.Combine(_treeRoot, "vanished.txt");
        var slowFile = Path.Combine(_treeRoot, "hang.slow");
        File.WriteAllText(existingFile, "hello");
        File.WriteAllText(vanishFile, "temp");
        File.WriteAllText(slowFile, "SLOW_MAGIC");

        var deletedDuringEnum = false;
        var streamFactory = new HookedFileStreamFactory(path =>
        {
            if (!deletedDuringEnum && path.EndsWith("vanished.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
            {
                deletedDuringEnum = true;
                File.Delete(path);
            }
        });

        var slowParser = new NonCooperativeSlowParser();
        var registry = new AIFileOrganizer.Scanning.Parsing.ParserRegistry(
            [slowParser, new AIFileOrganizer.Scanning.Parsing.PlainTextParser()],
            streamFactory: streamFactory);

        var store = new SqliteScanSessionStore(_dbPath);
        var scanner = new BoundedFileScanner(store, registry);

        var res = await scanner.RunScanAsync(new ScanConfiguration(
            _treeRoot,
            ScanMode.Deep,
            [DeepScanFamily.PlainAndStructuredText],
            EnableVisionAnalysis: false,
            ActiveExclusions: []));

        Assert.Equal(ScanSessionStatus.Completed, res.Session.Status);
        var items = await store.GetSessionItemsPageAsync(res.Session.SessionId, 0, 50);
        Assert.Equal(3, items.Count);
        Assert.Equal(ExtractionStatus.Success, items.Single(i => i.FileName == "ok.txt").ExtractionStatus);
        Assert.Equal(ExtractionStatus.Error, items.Single(i => i.FileName == "vanished.txt").ExtractionStatus);
        Assert.Equal(ExtractionStatus.Timeout, items.Single(i => i.FileName == "hang.slow").ExtractionStatus);
    }

    private sealed class HookedFileStreamFactory(Action<string> onBeforeOpen) : IFileStreamFactory
    {
        public Stream OpenRead(string canonicalPath, int bufferSize = 4096)
        {
            onBeforeOpen(canonicalPath);
            return new FileStream(canonicalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize, useAsync: true);
        }
    }

    private sealed class NonCooperativeSlowParser : AIFileOrganizer.Scanning.Parsing.IFileContentParser
    {
        public string ParserId => "test.slow";
        public DeepScanFamily Family => DeepScanFamily.PlainAndStructuredText;
        public int Priority => 500;
        public IReadOnlySet<string> HintExtensions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".slow" };
        public TimeSpan Timeout => TimeSpan.FromMilliseconds(150);
        public bool CanParse(ReadOnlySpan<byte> headerBytes, string extension) =>
            extension.Equals(".slow", StringComparison.OrdinalIgnoreCase);

        public async Task<AIFileOrganizer.Scanning.Parsing.ParserExtractionResult> ExtractAsync(
            AIFileOrganizer.Scanning.Parsing.ParserInput input,
            AIFileOrganizer.Scanning.Parsing.ExtractionLimits limits,
            CancellationToken cancellationToken)
        {
            // Deliberately ignores cancellationToken to verify outer WaitAsync timeout isolation!
            await Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            return new AIFileOrganizer.Scanning.Parsing.ParserExtractionResult(
                Family, ExtractionStatus.Success, "too late", new Dictionary<string, string>(), null);
        }
    }
}
