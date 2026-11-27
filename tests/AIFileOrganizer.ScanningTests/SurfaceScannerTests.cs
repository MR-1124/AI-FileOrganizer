using System.Diagnostics;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using AIFileOrganizer.Persistence;
using AIFileOrganizer.Scanning;
using Microsoft.Data.Sqlite;

namespace AIFileOrganizer.ScanningTests;

public sealed class SurfaceScannerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _scanRoot;
    private readonly string _dbPath;

    public SurfaceScannerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-scan-test-{Guid.NewGuid():N}");
        _scanRoot = Path.Combine(_tempRoot, "root");
        _dbPath = Path.Combine(_tempRoot, "scan.db");
        Directory.CreateDirectory(_scanRoot);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        var junctionPath = Path.Combine(_scanRoot, "linked-dir");
        if (Directory.Exists(junctionPath))
        {
            Directory.Delete(junctionPath, recursive: false);
        }

        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task SurfaceScan_EmptyRoot_CompletesWithZeroItems()
    {
        var store = new SqliteScanSessionStore(_dbPath);
        var scanner = new BoundedFileScanner(store);
        var config = new ScanConfiguration(_scanRoot, ScanMode.Surface, [], false, []);

        var result = await scanner.RunScanAsync(config);

        Assert.False(result.WasCancelled);
        Assert.Equal(ScanSessionStatus.Completed, result.Session.Status);
        Assert.Equal(0, result.Session.DiscoveredCount);
        Assert.Equal(0, result.Session.ProcessedCount);
        Assert.Equal(0, await store.CountSessionItemsAsync(result.Session.SessionId));
    }

    [Fact]
    public async Task SurfaceScan_DoesNotOpenFileContentStreams_EvenWithExclusiveLock()
    {
        var lockedFile = Path.Combine(_scanRoot, "locked.txt");
        await File.WriteAllTextAsync(lockedFile, "secret text that must never be opened");
        using var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var spyDeepInspector = new SpyDeepInspectionAdapter();
        var store = new SqliteScanSessionStore(_dbPath);
        var scanner = new BoundedFileScanner(store, spyDeepInspector);
        var config = new ScanConfiguration(_scanRoot, ScanMode.Surface, [], false, []);

        var result = await scanner.RunScanAsync(config);

        Assert.Equal(0, spyDeepInspector.CallCount);
        Assert.Equal(ScanSessionStatus.Completed, result.Session.Status);
        Assert.Equal(1, result.Session.ProcessedCount);
        var items = await store.GetSessionItemsPageAsync(result.Session.SessionId, 0, 10);
        Assert.Single(items);
        Assert.Equal(ExtractionStatus.NotRequested, items[0].ExtractionStatus);
    }

    [Fact]
    public async Task SurfaceScan_NestedUnicodeAndLongPaths_PersistsAllMetadata()
    {
        var unicodeDir = Path.Combine(_scanRoot, "日本語_résumé");
        Directory.CreateDirectory(unicodeDir);
        await File.WriteAllTextAsync(Path.Combine(unicodeDir, "report_📄.txt"), "hello");

        // Construct a nested path exceeding 260 characters
        var deepSegment = new string('a', 60);
        var deepDir = Path.Combine(_scanRoot, deepSegment, deepSegment, deepSegment, deepSegment);
        Directory.CreateDirectory(deepDir);
        var deepFile = Path.Combine(deepDir, "long_path_file.md");
        Assert.True(deepFile.Length > 260);
        await File.WriteAllTextAsync(deepFile, "# deep");

        var store = new SqliteScanSessionStore(_dbPath);
        var scanner = new BoundedFileScanner(store);
        var config = new ScanConfiguration(_scanRoot, ScanMode.Surface, [], false, []);

        var result = await scanner.RunScanAsync(config);

        Assert.Equal(ScanSessionStatus.Completed, result.Session.Status);
        Assert.Equal(2, result.Session.ProcessedCount);

        var items = await store.GetSessionItemsPageAsync(result.Session.SessionId, 0, 20);
        Assert.Equal(2, items.Count);
        Assert.Contains(items, i => i.FileName == "report_📄.txt");
        Assert.Contains(items, i => i.CanonicalPath.Length > 260 && i.FileName == "long_path_file.md");
    }

    [Fact]
    public async Task SurfaceScan_HonorsExclusionsAndHiddenAttributes_ExcludedItemsNeverEnterInventory()
    {
        var keepFile = Path.Combine(_scanRoot, "keep.txt");
        var tempFile = Path.Combine(_scanRoot, "scratch.tmp");
        var hiddenFile = Path.Combine(_scanRoot, "hidden.txt");
        var gitDir = Path.Combine(_scanRoot, ".git");
        var cacheDir = Path.Combine(_scanRoot, "work", "cache");

        Directory.CreateDirectory(gitDir);
        Directory.CreateDirectory(cacheDir);
        await File.WriteAllTextAsync(keepFile, "ok");
        await File.WriteAllTextAsync(tempFile, "tmp");
        await File.WriteAllTextAsync(hiddenFile, "hidden");
        File.SetAttributes(hiddenFile, FileAttributes.Hidden);
        await File.WriteAllTextAsync(Path.Combine(gitDir, "HEAD"), "ref");
        await File.WriteAllTextAsync(Path.Combine(cacheDir, "blob.bin"), "cache");

        var exclusions = DefaultConfigurationCatalog.CreateDefaultExclusions().ToList();
        exclusions.Add(new ExclusionRule(Guid.NewGuid(), "*.tmp", ExclusionKind.CustomPathOrGlob, "Temp files", false, true));
        exclusions.Add(new ExclusionRule(Guid.NewGuid(), "**/cache/**", ExclusionKind.CustomPathOrGlob, "Cache subdirs", false, true));

        var store = new SqliteScanSessionStore(_dbPath);
        var scanner = new BoundedFileScanner(store);
        var config = new ScanConfiguration(_scanRoot, ScanMode.Surface, [], false, exclusions);

        var result = await scanner.RunScanAsync(config);

        Assert.Equal(1, result.Session.ProcessedCount);
        Assert.True(result.Session.SkippedCount >= 4);

        var items = await store.GetSessionItemsPageAsync(result.Session.SessionId, 0, 50);
        var single = Assert.Single(items);
        Assert.Equal("keep.txt", single.FileName);
    }

    [Fact]
    public async Task SurfaceScan_SkipsDirectoryJunctions_AndNeverRecursesIntoTarget()
    {
        var externalTarget = Path.Combine(_tempRoot, "external-target");
        Directory.CreateDirectory(externalTarget);
        await File.WriteAllTextAsync(Path.Combine(externalTarget, "must_not_be_scanned.txt"), "secret");
        await File.WriteAllTextAsync(Path.Combine(_scanRoot, "normal.txt"), "normal");

        var junctionPath = Path.Combine(_scanRoot, "linked-dir");
        var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{externalTarget}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        Assert.NotNull(mklink);
        await mklink.WaitForExitAsync();
        Assert.Equal(0, mklink.ExitCode);

        var store = new SqliteScanSessionStore(_dbPath);
        var scanner = new BoundedFileScanner(store);
        var config = new ScanConfiguration(_scanRoot, ScanMode.Surface, [], false, []);

        var result = await scanner.RunScanAsync(config);

        Assert.Equal(1, result.Session.ProcessedCount);
        Assert.Equal(1, result.Session.SkippedCount);

        var items = await store.GetSessionItemsPageAsync(result.Session.SessionId, 0, 10);
        var single = Assert.Single(items);
        Assert.Equal("normal.txt", single.FileName);
    }

    [Fact]
    public async Task SurfaceScan_ReportsIndeterminateDuringEnumerationAndDeterminateOnCompletion()
    {
        for (int i = 0; i < 30; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(_scanRoot, $"file_{i:00}.txt"), "data");
        }

        var snapshots = new List<ScanProgressSnapshot>();
        var progress = new SyncProgress<ScanProgressSnapshot>(s => snapshots.Add(s));

        var store = new SqliteScanSessionStore(_dbPath);
        var scanner = new BoundedFileScanner(store);
        var config = new ScanConfiguration(_scanRoot, ScanMode.Surface, [], false, []);

        var result = await scanner.RunScanAsync(config, progress);

        Assert.Equal(30, result.Session.ProcessedCount);
        Assert.Contains(snapshots, s => s.Stage == ScanStage.Enumerating && !s.IsTotalKnown);
        var last = snapshots[^1];
        Assert.Equal(ScanStage.Completed, last.Stage);
        Assert.True(last.IsTotalKnown);
        Assert.Equal(30, last.ProcessedCount);
        Assert.Equal(30, last.DiscoveredCount);
    }

    [Fact]
    public async Task SurfaceScan_Cancellation_PersistsCancelledStateCleanly()
    {
        for (int i = 0; i < 250; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(_scanRoot, $"item_{i:000}.txt"), "x");
        }

        using var cts = new CancellationTokenSource();
        var store = new SqliteScanSessionStore(_dbPath);
        var scanner = new BoundedFileScanner(store);
        var config = new ScanConfiguration(_scanRoot, ScanMode.Surface, [], false, []);

        var progress = new SyncProgress<ScanProgressSnapshot>(s =>
        {
            if (s.DiscoveredCount >= 10)
            {
                cts.Cancel();
            }
        });

        var result = await scanner.RunScanAsync(config, progress, maxConcurrency: 1, cancellationToken: cts.Token);

        Assert.True(result.WasCancelled);
        Assert.Equal(ScanSessionStatus.Cancelled, result.Session.Status);
        Assert.Equal(ScanStage.Cancelled, result.Session.Stage);

        var reloaded = await store.GetSessionAsync(result.Session.SessionId);
        Assert.NotNull(reloaded);
        Assert.Equal(ScanSessionStatus.Cancelled, reloaded.Status);
    }

    [Fact]
    public async Task SurfaceScan_PauseAndResume_DoesNotDuplicateOrLoseItems()
    {
        for (int i = 0; i < 40; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(_scanRoot, $"p_{i:00}.txt"), "x");
        }

        var pauseController = new ScanPauseController();
        pauseController.Pause();

        var store = new SqliteScanSessionStore(_dbPath);
        var scanner = new BoundedFileScanner(store);
        var config = new ScanConfiguration(_scanRoot, ScanMode.Surface, [], false, []);

        var scanTask = scanner.RunScanAsync(config, pauseController: pauseController, maxConcurrency: 2);
        await Task.Delay(150);
        Assert.False(scanTask.IsCompleted);

        pauseController.Resume();
        var result = await scanTask;

        Assert.Equal(ScanSessionStatus.Completed, result.Session.Status);
        Assert.Equal(40, result.Session.ProcessedCount);
        Assert.Equal(40, await store.CountSessionItemsAsync(result.Session.SessionId));
    }

    private sealed class SpyDeepInspectionAdapter : IDeepInspectionAdapter
    {
        public int CallCount { get; private set; }

        public Task<DeepInspectionOutcome> InspectAsync(
            EnumeratedFileCandidate candidate,
            ScanConfiguration configuration,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new DeepInspectionOutcome(null, ExtractionStatus.Success, null, null));
        }
    }

    private sealed class SyncProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}
