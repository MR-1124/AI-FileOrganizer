using Microsoft.Data.Sqlite;

namespace AIFileOrganizer.Persistence;

/// <summary>
/// Versioned SQLite schema initializer and pre-migration WAL backup guard using <c>PRAGMA user_version</c>.
/// Refuses to downgrade newer database files and captures a rollback-safe SQLite backup copy before upgrading legacy databases.
/// </summary>
public static class SqliteSchemaMigrator
{
    public const int CurrentSchemaVersion = 1;

    private const string SchemaDdl =
        """
        CREATE TABLE IF NOT EXISTS scan_sessions (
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

        CREATE TABLE IF NOT EXISTS scanned_items (
            item_id TEXT PRIMARY KEY,
            session_id TEXT NOT NULL,
            relative_path TEXT NOT NULL,
            canonical_path TEXT NOT NULL,
            file_name TEXT NOT NULL,
            extension TEXT NOT NULL,
            size_bytes INTEGER NOT NULL,
            created_utc TEXT NOT NULL,
            modified_utc TEXT NOT NULL,
            attributes INTEGER NOT NULL,
            is_reparse_point INTEGER NOT NULL,
            detected_family TEXT NULL,
            extraction_status TEXT NOT NULL,
            metadata_json TEXT NULL,
            status_reason TEXT NULL,
            FOREIGN KEY (session_id) REFERENCES scan_sessions(session_id) ON DELETE CASCADE,
            UNIQUE (session_id, relative_path)
        );

        CREATE INDEX IF NOT EXISTS IX_scanned_items_session_id
            ON scanned_items(session_id);

        CREATE TABLE IF NOT EXISTS organization_plans (
            plan_id TEXT PRIMARY KEY,
            session_id TEXT NOT NULL,
            source_root_path TEXT NOT NULL,
            destination_root_path TEXT NOT NULL,
            instruction TEXT NOT NULL,
            inventory_fingerprint TEXT NOT NULL,
            is_stale INTEGER NOT NULL,
            created_utc TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS IX_organization_plans_session_id
            ON organization_plans(session_id);

        CREATE TABLE IF NOT EXISTS organization_proposals (
            proposal_id TEXT PRIMARY KEY,
            plan_id TEXT NOT NULL,
            session_id TEXT NOT NULL,
            source_item_id TEXT NOT NULL,
            source_canonical_path TEXT NOT NULL,
            source_relative_path TEXT NOT NULL,
            source_file_name TEXT NOT NULL,
            file_family TEXT NULL,
            destination_root_path TEXT NOT NULL,
            proposed_destination_path TEXT NULL,
            action TEXT NOT NULL,
            reason_summary TEXT NOT NULL,
            evidence_summary TEXT NOT NULL,
            confidence TEXT NOT NULL,
            is_abstained INTEGER NOT NULL,
            abstention_reason TEXT NULL,
            validation_status TEXT NOT NULL,
            validation_message TEXT NULL,
            conflict_kind TEXT NOT NULL,
            conflict_message TEXT NULL,
            conflict_resolution TEXT NOT NULL,
            effective_destination_path TEXT NULL,
            is_selected INTEGER NOT NULL,
            is_user_edited INTEGER NOT NULL,
            is_stale INTEGER NOT NULL,
            is_cross_volume INTEGER NOT NULL,
            source_snapshot_json TEXT NOT NULL,
            FOREIGN KEY (plan_id) REFERENCES organization_plans(plan_id) ON DELETE CASCADE
        );

        CREATE INDEX IF NOT EXISTS IX_organization_proposals_plan_id
            ON organization_proposals(plan_id);

        CREATE TABLE IF NOT EXISTS operation_journal (
            journal_id TEXT PRIMARY KEY,
            approval_id TEXT NOT NULL,
            plan_id TEXT NOT NULL,
            proposal_id TEXT NOT NULL,
            source_canonical_path TEXT NOT NULL,
            intended_destination_path TEXT NOT NULL,
            actual_destination_path TEXT NULL,
            action TEXT NOT NULL,
            conflict_resolution TEXT NOT NULL,
            state TEXT NOT NULL,
            outcome_message TEXT NULL,
            expected_source_snapshot_json TEXT NOT NULL,
            destination_snapshot_json TEXT NULL,
            content_sha256 TEXT NULL,
            is_cross_volume INTEGER NOT NULL,
            created_utc TEXT NOT NULL,
            completed_utc TEXT NULL,
            undone_utc TEXT NULL
        );

        CREATE INDEX IF NOT EXISTS IX_operation_journal_approval_id
            ON operation_journal(approval_id);
        """;

    public static async Task<int> EnsureMigratedAsync(
        SqliteConnection connection,
        string databasePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        await using (var pragmaCmd = connection.CreateCommand())
        {
            pragmaCmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON;";
            await pragmaCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        int existingVersion;
        await using (var verCmd = connection.CreateCommand())
        {
            verCmd.CommandText = "PRAGMA user_version;";
            existingVersion = Convert.ToInt32(await verCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        }

        if (existingVersion > CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Database schema version ({existingVersion}) is newer than supported version ({CurrentSchemaVersion}). " +
                "Please upgrade AI File Organizer or restore an earlier backup.");
        }

        if (existingVersion == CurrentSchemaVersion)
        {
            return existingVersion;
        }

        var hasExistingTables = await HasUserTablesAsync(connection, cancellationToken).ConfigureAwait(false);
        if (hasExistingTables && File.Exists(databasePath))
        {
            var backupPath = $"{databasePath}.pre-v{CurrentSchemaVersion}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.bak";
            await BackupDatabaseAsync(connection, backupPath, cancellationToken).ConfigureAwait(false);
        }

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var ddlCmd = connection.CreateCommand();
            ddlCmd.Transaction = transaction;
            ddlCmd.CommandText = $"{SchemaDdl}\nPRAGMA user_version = {CurrentSchemaVersion};";
            await ddlCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return CurrentSchemaVersion;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public static async Task BackupDatabaseAsync(
        SqliteConnection sourceConnection,
        string destinationBackupPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceConnection);
        if (string.IsNullOrWhiteSpace(destinationBackupPath))
        {
            throw new ArgumentException("Backup path cannot be empty.", nameof(destinationBackupPath));
        }

        var fullDest = Path.GetFullPath(destinationBackupPath);
        var dir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = fullDest,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };

        await using var destConnection = new SqliteConnection(builder.ToString());
        await destConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        sourceConnection.BackupDatabase(destConnection);
    }

    private static async Task<bool> HasUserTablesAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';";
        var count = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        return count > 0;
    }
}
