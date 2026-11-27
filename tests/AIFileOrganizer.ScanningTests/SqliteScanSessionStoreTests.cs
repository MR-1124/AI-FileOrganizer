using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using AIFileOrganizer.Persistence;
using Microsoft.Data.Sqlite;

namespace AIFileOrganizer.ScanningTests;

public sealed class SqliteScanSessionStoreTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _dbPath;

    public SqliteScanSessionStoreTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-db-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _dbPath = Path.Combine(_tempRoot, "organizer.db");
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
    public async Task CreateSessionAndUpsertItems_SurvivesStoreRestart_AndUpsertsWithoutDuplicates()
    {
        var sessionId = Guid.NewGuid();
        var started = DateTimeOffset.UtcNow;

        var store1 = new SqliteScanSessionStore(_dbPath);
        await store1.EnsureInitializedAsync();

        var session = new ScanSessionRecord(
            SessionId: sessionId,
            RootPath: @"D:\SampleRoot",
            Mode: ScanMode.Surface,
            Exclusions: DefaultConfigurationCatalog.CreateDefaultExclusions(),
            EnabledFamilies: [],
            Status: ScanSessionStatus.Running,
            Stage: ScanStage.Enumerating,
            DiscoveredCount: 2,
            ProcessedCount: 0,
            SkippedCount: 1,
            ErrorCount: 0,
            StartedUtc: started,
            CompletedUtc: null,
            ErrorMessage: null);

        await store1.CreateSessionAsync(session);

        var item1 = new ScannedFileRecord(
            ItemId: Guid.NewGuid(),
            SessionId: sessionId,
            RelativePath: @"docs\a.txt",
            CanonicalPath: @"D:\SampleRoot\docs\a.txt",
            FileName: "a.txt",
            Extension: ".txt",
            SizeBytes: 128,
            CreatedUtc: started.AddDays(-1),
            ModifiedUtc: started,
            Attributes: FileAttributes.Normal,
            IsReparsePoint: false,
            DetectedFamily: null,
            ExtractionStatus: ExtractionStatus.NotRequested,
            SafeMetadataJson: null,
            StatusReason: null);

        await store1.UpsertItemsBatchAsync(sessionId, [item1]);
        // Re-upserting same relative path must update, not duplicate
        await store1.UpsertItemsBatchAsync(sessionId, [item1 with { SizeBytes = 256 }]);
        await store1.UpdateSessionProgressAsync(
            sessionId, ScanSessionStatus.Completed, ScanStage.Completed, 1, 1, 1, 0, DateTimeOffset.UtcNow);

        // Simulate restart with a fresh store instance
        var store2 = new SqliteScanSessionStore(_dbPath);
        var loadedSession = await store2.GetSessionAsync(sessionId);
        var count = await store2.CountSessionItemsAsync(sessionId);
        var page = await store2.GetSessionItemsPageAsync(sessionId, offset: 0, limit: 10);

        Assert.NotNull(loadedSession);
        Assert.Equal(ScanSessionStatus.Completed, loadedSession.Status);
        Assert.Equal(1, loadedSession.ProcessedCount);
        Assert.Equal(1, count);
        Assert.Single(page);
        Assert.Equal(256, page[0].SizeBytes);
    }

    [Fact]
    public async Task Schema_ContainsMetadataColumnsOnly_NoExtractedContentColumn()
    {
        var store = new SqliteScanSessionStore(_dbPath);
        await store.EnsureInitializedAsync();

        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA table_info(scanned_items);";

        var columnNames = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columnNames.Add(reader.GetString(1));
        }

        Assert.DoesNotContain("extracted_text", columnNames);
        Assert.DoesNotContain("file_bytes", columnNames);
        Assert.DoesNotContain("content", columnNames);
    }
}
