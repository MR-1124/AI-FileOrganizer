using System.Text.Json;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using Microsoft.Data.Sqlite;

namespace AIFileOrganizer.Persistence;

/// <summary>
/// SQLite-backed store for scan sessions and scanned file inventory metadata.
/// Stores strictly metadata and safe structural tags — never extracted file contents or raw bytes.
/// </summary>
public sealed class SqliteScanSessionStore : IScanSessionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    public SqliteScanSessionStore(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("Database path cannot be empty.", nameof(databasePath));
        }

        _databasePath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        };
        _connectionString = builder.ToString();
    }

    public async Task EnsureInitializedAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await SqliteSchemaMigrator.EnsureMigratedAsync(connection, _databasePath, cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task CreateSessionAsync(ScanSessionRecord session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO scan_sessions (
                session_id, root_path, scan_mode, exclusions_json, enabled_families_json,
                status, stage, discovered_count, processed_count, skipped_count, error_count,
                started_utc, completed_utc, error_message
            ) VALUES (
                $session_id, $root_path, $scan_mode, $exclusions_json, $enabled_families_json,
                $status, $stage, $discovered_count, $processed_count, $skipped_count, $error_count,
                $started_utc, $completed_utc, $error_message
            );
            """;

        command.Parameters.AddWithValue("$session_id", session.SessionId.ToString("D"));
        command.Parameters.AddWithValue("$root_path", session.RootPath);
        command.Parameters.AddWithValue("$scan_mode", session.Mode.ToString());
        command.Parameters.AddWithValue("$exclusions_json", JsonSerializer.Serialize(session.Exclusions, JsonOptions));
        command.Parameters.AddWithValue("$enabled_families_json", JsonSerializer.Serialize(session.EnabledFamilies, JsonOptions));
        command.Parameters.AddWithValue("$status", session.Status.ToString());
        command.Parameters.AddWithValue("$stage", session.Stage.ToString());
        command.Parameters.AddWithValue("$discovered_count", session.DiscoveredCount);
        command.Parameters.AddWithValue("$processed_count", session.ProcessedCount);
        command.Parameters.AddWithValue("$skipped_count", session.SkippedCount);
        command.Parameters.AddWithValue("$error_count", session.ErrorCount);
        command.Parameters.AddWithValue("$started_utc", session.StartedUtc.ToString("O"));
        command.Parameters.AddWithValue("$completed_utc", session.CompletedUtc?.ToString("O") ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$error_message", session.ErrorMessage ?? (object)DBNull.Value);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertItemsBatchAsync(
        Guid sessionId,
        IReadOnlyList<ScannedFileRecord> items,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
        {
            return;
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO scanned_items (
                item_id, session_id, relative_path, canonical_path, file_name, extension,
                size_bytes, created_utc, modified_utc, attributes, is_reparse_point,
                detected_family, extraction_status, metadata_json, status_reason
            ) VALUES (
                $item_id, $session_id, $relative_path, $canonical_path, $file_name, $extension,
                $size_bytes, $created_utc, $modified_utc, $attributes, $is_reparse_point,
                $detected_family, $extraction_status, $metadata_json, $status_reason
            )
            ON CONFLICT(session_id, relative_path) DO UPDATE SET
                canonical_path = excluded.canonical_path,
                file_name = excluded.file_name,
                extension = excluded.extension,
                size_bytes = excluded.size_bytes,
                created_utc = excluded.created_utc,
                modified_utc = excluded.modified_utc,
                attributes = excluded.attributes,
                is_reparse_point = excluded.is_reparse_point,
                detected_family = excluded.detected_family,
                extraction_status = excluded.extraction_status,
                metadata_json = excluded.metadata_json,
                status_reason = excluded.status_reason;
            """;

        var pItemId = command.Parameters.Add("$item_id", SqliteType.Text);
        var pSessionId = command.Parameters.Add("$session_id", SqliteType.Text);
        var pRelPath = command.Parameters.Add("$relative_path", SqliteType.Text);
        var pCanonPath = command.Parameters.Add("$canonical_path", SqliteType.Text);
        var pFileName = command.Parameters.Add("$file_name", SqliteType.Text);
        var pExt = command.Parameters.Add("$extension", SqliteType.Text);
        var pSize = command.Parameters.Add("$size_bytes", SqliteType.Integer);
        var pCreated = command.Parameters.Add("$created_utc", SqliteType.Text);
        var pModified = command.Parameters.Add("$modified_utc", SqliteType.Text);
        var pAttr = command.Parameters.Add("$attributes", SqliteType.Integer);
        var pReparse = command.Parameters.Add("$is_reparse_point", SqliteType.Integer);
        var pFamily = command.Parameters.Add("$detected_family", SqliteType.Text);
        var pStatus = command.Parameters.Add("$extraction_status", SqliteType.Text);
        var pMeta = command.Parameters.Add("$metadata_json", SqliteType.Text);
        var pReason = command.Parameters.Add("$status_reason", SqliteType.Text);

        var sessionIdStr = sessionId.ToString("D");

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            pItemId.Value = item.ItemId.ToString("D");
            pSessionId.Value = sessionIdStr;
            pRelPath.Value = item.RelativePath;
            pCanonPath.Value = item.CanonicalPath;
            pFileName.Value = item.FileName;
            pExt.Value = item.Extension;
            pSize.Value = item.SizeBytes;
            pCreated.Value = item.CreatedUtc.ToString("O");
            pModified.Value = item.ModifiedUtc.ToString("O");
            pAttr.Value = (int)item.Attributes;
            pReparse.Value = item.IsReparsePoint ? 1 : 0;
            pFamily.Value = item.DetectedFamily?.ToString() ?? (object)DBNull.Value;
            pStatus.Value = item.ExtractionStatus.ToString();
            pMeta.Value = item.SafeMetadataJson ?? (object)DBNull.Value;
            pReason.Value = item.StatusReason ?? (object)DBNull.Value;

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateSessionProgressAsync(
        Guid sessionId,
        ScanSessionStatus status,
        ScanStage stage,
        long discoveredCount,
        long processedCount,
        long skippedCount,
        long errorCount,
        DateTimeOffset? completedUtc = null,
        string? errorMessage = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE scan_sessions
            SET status = $status,
                stage = $stage,
                discovered_count = $discovered_count,
                processed_count = $processed_count,
                skipped_count = $skipped_count,
                error_count = $error_count,
                completed_utc = COALESCE($completed_utc, completed_utc),
                error_message = COALESCE($error_message, error_message)
            WHERE session_id = $session_id;
            """;

        command.Parameters.AddWithValue("$session_id", sessionId.ToString("D"));
        command.Parameters.AddWithValue("$status", status.ToString());
        command.Parameters.AddWithValue("$stage", stage.ToString());
        command.Parameters.AddWithValue("$discovered_count", discoveredCount);
        command.Parameters.AddWithValue("$processed_count", processedCount);
        command.Parameters.AddWithValue("$skipped_count", skippedCount);
        command.Parameters.AddWithValue("$error_count", errorCount);
        command.Parameters.AddWithValue("$completed_utc", completedUtc?.ToString("O") ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$error_message", errorMessage ?? (object)DBNull.Value);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ScanSessionRecord?> GetSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT session_id, root_path, scan_mode, exclusions_json, enabled_families_json,
                   status, stage, discovered_count, processed_count, skipped_count, error_count,
                   started_utc, completed_utc, error_message
            FROM scan_sessions
            WHERE session_id = $session_id;
            """;
        command.Parameters.AddWithValue("$session_id", sessionId.ToString("D"));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return ReadSession(reader);
    }

    public async Task<IReadOnlyList<ScanSessionRecord>> ListSessionsAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT session_id, root_path, scan_mode, exclusions_json, enabled_families_json,
                   status, stage, discovered_count, processed_count, skipped_count, error_count,
                   started_utc, completed_utc, error_message
            FROM scan_sessions
            ORDER BY started_utc DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", Math.Max(1, limit));

        var results = new List<ScanSessionRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadSession(reader));
        }

        return results;
    }

    public async Task<IReadOnlyList<ScannedFileRecord>> GetSessionItemsPageAsync(
        Guid sessionId,
        int offset,
        int limit,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT item_id, session_id, relative_path, canonical_path, file_name, extension,
                   size_bytes, created_utc, modified_utc, attributes, is_reparse_point,
                   detected_family, extraction_status, metadata_json, status_reason
            FROM scanned_items
            WHERE session_id = $session_id
            ORDER BY relative_path ASC
            LIMIT $limit OFFSET $offset;
            """;
        command.Parameters.AddWithValue("$session_id", sessionId.ToString("D"));
        command.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        command.Parameters.AddWithValue("$offset", Math.Max(0, offset));

        var items = new List<ScannedFileRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(ReadItem(reader));
        }

        return items;
    }

    public async Task<long> CountSessionItemsAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM scanned_items WHERE session_id = $session_id;";
        command.Parameters.AddWithValue("$session_id", sessionId.ToString("D"));

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(result);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static ScanSessionRecord ReadSession(SqliteDataReader reader)
    {
        var exclusions = JsonSerializer.Deserialize<List<ExclusionRule>>(reader.GetString(3), JsonOptions) ?? [];
        var families = JsonSerializer.Deserialize<List<DeepScanFamily>>(reader.GetString(4), JsonOptions) ?? [];

        return new ScanSessionRecord(
            SessionId: Guid.Parse(reader.GetString(0)),
            RootPath: reader.GetString(1),
            Mode: Enum.Parse<ScanMode>(reader.GetString(2)),
            Exclusions: exclusions,
            EnabledFamilies: families,
            Status: Enum.Parse<ScanSessionStatus>(reader.GetString(5)),
            Stage: Enum.Parse<ScanStage>(reader.GetString(6)),
            DiscoveredCount: reader.GetInt64(7),
            ProcessedCount: reader.GetInt64(8),
            SkippedCount: reader.GetInt64(9),
            ErrorCount: reader.GetInt64(10),
            StartedUtc: DateTimeOffset.Parse(reader.GetString(11)),
            CompletedUtc: reader.IsDBNull(12) ? null : DateTimeOffset.Parse(reader.GetString(12)),
            ErrorMessage: reader.IsDBNull(13) ? null : reader.GetString(13));
    }

    private static ScannedFileRecord ReadItem(SqliteDataReader reader)
    {
        return new ScannedFileRecord(
            ItemId: Guid.Parse(reader.GetString(0)),
            SessionId: Guid.Parse(reader.GetString(1)),
            RelativePath: reader.GetString(2),
            CanonicalPath: reader.GetString(3),
            FileName: reader.GetString(4),
            Extension: reader.GetString(5),
            SizeBytes: reader.GetInt64(6),
            CreatedUtc: DateTimeOffset.Parse(reader.GetString(7)),
            ModifiedUtc: DateTimeOffset.Parse(reader.GetString(8)),
            Attributes: (FileAttributes)reader.GetInt32(9),
            IsReparsePoint: reader.GetInt32(10) != 0,
            DetectedFamily: reader.IsDBNull(11) ? null : Enum.Parse<DeepScanFamily>(reader.GetString(11)),
            ExtractionStatus: Enum.Parse<ExtractionStatus>(reader.GetString(12)),
            SafeMetadataJson: reader.IsDBNull(13) ? null : reader.GetString(13),
            StatusReason: reader.IsDBNull(14) ? null : reader.GetString(14));
    }
}
