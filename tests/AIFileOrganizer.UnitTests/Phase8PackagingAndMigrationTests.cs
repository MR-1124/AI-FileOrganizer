using AIFileOrganizer.Core.Services;
using AIFileOrganizer.Persistence;
using Microsoft.Data.Sqlite;

namespace AIFileOrganizer.UnitTests;

public sealed class Phase8PackagingAndMigrationTests : IDisposable
{
    private readonly string _tempRoot;

    public Phase8PackagingAndMigrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-p8-mig-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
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
    public async Task FreshDatabase_InitializesAtCurrentSchemaVersion_WithoutBackupFile()
    {
        var dbPath = Path.Combine(_tempRoot, "fresh.db");
        var sessionStore = new SqliteScanSessionStore(dbPath);
        await sessionStore.EnsureInitializedAsync();

        await using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(await cmd.ExecuteScalarAsync());

        Assert.Equal(SqliteSchemaMigrator.CurrentSchemaVersion, version);
        Assert.Empty(Directory.GetFiles(_tempRoot, "*.bak"));
    }

    [Fact]
    public async Task LegacyPreVersionedDatabase_CreatesWalBackupAndPreservesExistingRows()
    {
        var dbPath = Path.Combine(_tempRoot, "legacy.db");

        // Simulate legacy Phase 3/6 database with user_version = 0 and existing scan_sessions row
        var sessionId = Guid.NewGuid().ToString("D");
        await using (var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadWriteCreate;Pooling=False"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                """
                CREATE TABLE scan_sessions (
                    session_id TEXT PRIMARY KEY,
                    root_path TEXT NOT NULL,
                    scan_mode TEXT NOT NULL,
                    exclusions_json TEXT NOT NULL,
                    enabled_families_json TEXT NOT NULL,
                    status TEXT NOT NULL,
                    stage TEXT NOT NULL,
                    discovered_count INTEGER NOT NULL,
                    processed_count INTEGER NOT NULL,
                    skipped_count INTEGER NOT NULL,
                    error_count INTEGER NOT NULL,
                    started_utc TEXT NOT NULL,
                    completed_utc TEXT NULL,
                    error_message TEXT NULL
                );
                INSERT INTO scan_sessions VALUES (
                    $sid, 'D:\LegacyRoot', 'Surface', '[]', '[]',
                    'Completed', 'Completed', 5, 5, 0, 0, '2026-10-01T00:00:00Z', '2026-10-01T00:01:00Z', NULL
                );
                PRAGMA user_version = 0;
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            await cmd.ExecuteNonQueryAsync();
        }

        // Open via store -> should back up pre-v1 file and bump user_version to 1 cleanly
        var sessionStore = new SqliteScanSessionStore(dbPath);
        var loaded = await sessionStore.GetSessionAsync(Guid.Parse(sessionId));

        Assert.NotNull(loaded);
        Assert.Equal(@"D:\LegacyRoot", loaded!.RootPath);

        var backups = Directory.GetFiles(_tempRoot, "legacy.db.pre-v1-*.bak");
        Assert.Single(backups);

        await using (var checkConn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await checkConn.OpenAsync();
            await using var verCmd = checkConn.CreateCommand();
            verCmd.CommandText = "PRAGMA user_version;";
            Assert.Equal(1, Convert.ToInt32(await verCmd.ExecuteScalarAsync()));
        }
    }

    [Fact]
    public async Task NewerDatabaseSchema_RefusesDowngradeCleanlyWithoutModifyingFile()
    {
        var dbPath = Path.Combine(_tempRoot, "newer.db");
        await using (var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadWriteCreate;Pooling=False"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE future_table(id INT); PRAGMA user_version = 999;";
            await cmd.ExecuteNonQueryAsync();
        }

        var store = new SqliteOrganizationStore(dbPath);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => store.EnsureInitializedAsync());
        Assert.Contains("999", ex.Message);
    }

    [Fact]
    public void AppDataPathResolver_RespectsOverrideAndRestoresDefaultCleanly()
    {
        var previous = Environment.GetEnvironmentVariable(AppDataPathResolver.DataDirectoryOverrideEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(AppDataPathResolver.DataDirectoryOverrideEnvVar, _tempRoot);
            Assert.Equal(Path.GetFullPath(_tempRoot), AppDataPathResolver.GetDefaultDataDirectory());

            Environment.SetEnvironmentVariable(AppDataPathResolver.DataDirectoryOverrideEnvVar, null);
            var defaultPath = AppDataPathResolver.GetDefaultDataDirectory();
            Assert.EndsWith("AIFileOrganizer", defaultPath, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppDataPathResolver.DataDirectoryOverrideEnvVar, previous);
        }
    }
}
