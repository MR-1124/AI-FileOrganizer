using System.Text.Json;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using Microsoft.Data.Sqlite;

namespace AIFileOrganizer.Persistence;

/// <summary>
/// SQLite-backed persistence for staged organization plans, proposals, and the execution/undo journal.
/// Shares the application SQLite WAL database and stores metadata/audit records only (zero raw file contents).
/// </summary>
public sealed class SqliteOrganizationStore : IOrganizationStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    public SqliteOrganizationStore(string databasePath)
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

    public async Task SavePlanAsync(OrganizationPlanRecord plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var planCmd = connection.CreateCommand())
        {
            planCmd.Transaction = transaction;
            planCmd.CommandText =
                """
                INSERT INTO organization_plans (
                    plan_id, session_id, source_root_path, destination_root_path,
                    instruction, inventory_fingerprint, is_stale, created_utc
                ) VALUES (
                    $plan_id, $session_id, $source_root_path, $destination_root_path,
                    $instruction, $inventory_fingerprint, $is_stale, $created_utc
                )
                ON CONFLICT(plan_id) DO UPDATE SET
                    destination_root_path = excluded.destination_root_path,
                    instruction = excluded.instruction,
                    inventory_fingerprint = excluded.inventory_fingerprint,
                    is_stale = excluded.is_stale;
                """;
            planCmd.Parameters.AddWithValue("$plan_id", plan.PlanId.ToString("D"));
            planCmd.Parameters.AddWithValue("$session_id", plan.SessionId.ToString("D"));
            planCmd.Parameters.AddWithValue("$source_root_path", plan.SourceRootPath);
            planCmd.Parameters.AddWithValue("$destination_root_path", plan.DestinationRootPath);
            planCmd.Parameters.AddWithValue("$instruction", plan.Instruction);
            planCmd.Parameters.AddWithValue("$inventory_fingerprint", plan.InventoryFingerprint);
            planCmd.Parameters.AddWithValue("$is_stale", plan.IsStale ? 1 : 0);
            planCmd.Parameters.AddWithValue("$created_utc", plan.CreatedUtc.ToString("O"));
            await planCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await ReplaceProposalsInTransactionAsync(connection, transaction, plan.PlanId, plan.Proposals, cancellationToken)
            .ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<OrganizationPlanRecord?> GetLatestPlanForSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT plan_id FROM organization_plans
            WHERE session_id = $session_id
            ORDER BY created_utc DESC
            LIMIT 1;
            """;
            cmd.Parameters.AddWithValue("$session_id", sessionId.ToString("D"));

        var scalar = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (scalar is null || scalar is DBNull)
        {
            return null;
        }

        return await GetPlanAsync(Guid.Parse((string)scalar), cancellationToken).ConfigureAwait(false);
    }

    public async Task<OrganizationPlanRecord?> GetPlanAsync(Guid planId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        OrganizationPlanRecord? header = null;

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText =
                """
                SELECT plan_id, session_id, source_root_path, destination_root_path,
                       instruction, inventory_fingerprint, is_stale, created_utc
                FROM organization_plans
                WHERE plan_id = $plan_id;
                """;
            cmd.Parameters.AddWithValue("$plan_id", planId.ToString("D"));

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            header = new OrganizationPlanRecord(
                PlanId: Guid.Parse(reader.GetString(0)),
                SessionId: Guid.Parse(reader.GetString(1)),
                SourceRootPath: reader.GetString(2),
                DestinationRootPath: reader.GetString(3),
                Instruction: reader.GetString(4),
                InventoryFingerprint: reader.GetString(5),
                IsStale: reader.GetInt32(6) != 0,
                CreatedUtc: DateTimeOffset.Parse(reader.GetString(7)),
                Proposals: []);
        }

        var proposals = new List<OrganizationProposal>();
        await using (var propCmd = connection.CreateCommand())
        {
            propCmd.CommandText =
                """
                SELECT proposal_id, plan_id, session_id, source_item_id, source_canonical_path,
                       source_relative_path, source_file_name, file_family, destination_root_path,
                       proposed_destination_path, action, reason_summary, evidence_summary,
                       confidence, is_abstained, abstention_reason, validation_status,
                       validation_message, conflict_kind, conflict_message, conflict_resolution,
                       effective_destination_path, is_selected, is_user_edited, is_stale,
                       is_cross_volume, source_snapshot_json
                FROM organization_proposals
                WHERE plan_id = $plan_id
                ORDER BY source_relative_path ASC;
                """;
            propCmd.Parameters.AddWithValue("$plan_id", planId.ToString("D"));

            await using var reader = await propCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                proposals.Add(ReadProposal(reader));
            }
        }

        return header with { Proposals = proposals };
    }

    public async Task MarkPlansStaleForSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            UPDATE organization_plans SET is_stale = 1 WHERE session_id = $session_id;
            UPDATE organization_proposals SET is_stale = 1, validation_status = 'Stale' WHERE session_id = $session_id;
            """;
        cmd.Parameters.AddWithValue("$session_id", sessionId.ToString("D"));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateProposalsAsync(
        Guid planId,
        IReadOnlyList<OrganizationProposal> proposals,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposals);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await ReplaceProposalsInTransactionAsync(connection, transaction, planId, proposals, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task InsertJournalIntentAsync(OperationJournalEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO operation_journal (
                journal_id, approval_id, plan_id, proposal_id, source_canonical_path,
                intended_destination_path, actual_destination_path, action, conflict_resolution,
                state, outcome_message, expected_source_snapshot_json, destination_snapshot_json,
                content_sha256, is_cross_volume, created_utc, completed_utc, undone_utc
            ) VALUES (
                $journal_id, $approval_id, $plan_id, $proposal_id, $source_canonical_path,
                $intended_destination_path, $actual_destination_path, $action, $conflict_resolution,
                $state, $outcome_message, $expected_source_snapshot_json, $destination_snapshot_json,
                $content_sha256, $is_cross_volume, $created_utc, $completed_utc, $undone_utc
            );
            """;
        cmd.Parameters.AddWithValue("$journal_id", entry.JournalId.ToString("D"));
        cmd.Parameters.AddWithValue("$approval_id", entry.ApprovalId.ToString("D"));
        cmd.Parameters.AddWithValue("$plan_id", entry.PlanId.ToString("D"));
        cmd.Parameters.AddWithValue("$proposal_id", entry.ProposalId.ToString("D"));
        cmd.Parameters.AddWithValue("$source_canonical_path", entry.SourceCanonicalPath);
        cmd.Parameters.AddWithValue("$intended_destination_path", entry.IntendedDestinationPath);
        cmd.Parameters.AddWithValue("$actual_destination_path", entry.ActualDestinationPath ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$action", entry.Action.ToString());
        cmd.Parameters.AddWithValue("$conflict_resolution", entry.ConflictResolution.ToString());
        cmd.Parameters.AddWithValue("$state", entry.State.ToString());
        cmd.Parameters.AddWithValue("$outcome_message", entry.OutcomeMessage ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$expected_source_snapshot_json", JsonSerializer.Serialize(entry.ExpectedSourceSnapshot, JsonOptions));
        cmd.Parameters.AddWithValue("$destination_snapshot_json", entry.DestinationSnapshot is null
            ? DBNull.Value
            : JsonSerializer.Serialize(entry.DestinationSnapshot, JsonOptions));
        cmd.Parameters.AddWithValue("$content_sha256", entry.ContentSha256 ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$is_cross_volume", entry.IsCrossVolume ? 1 : 0);
        cmd.Parameters.AddWithValue("$created_utc", entry.CreatedUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$completed_utc", entry.CompletedUtc?.ToString("O") ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$undone_utc", entry.UndoneUtc?.ToString("O") ?? (object)DBNull.Value);

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateJournalOutcomeAsync(
        Guid journalId,
        OperationExecutionState state,
        string? actualDestinationPath,
        string? outcomeMessage,
        SourceDriftFingerprint? destinationSnapshot,
        string? contentSha256,
        DateTimeOffset completedUtc,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            UPDATE operation_journal
            SET state = $state,
                actual_destination_path = $actual_destination_path,
                outcome_message = $outcome_message,
                destination_snapshot_json = $destination_snapshot_json,
                content_sha256 = COALESCE($content_sha256, content_sha256),
                completed_utc = $completed_utc
            WHERE journal_id = $journal_id;
            """;
        cmd.Parameters.AddWithValue("$journal_id", journalId.ToString("D"));
        cmd.Parameters.AddWithValue("$state", state.ToString());
        cmd.Parameters.AddWithValue("$actual_destination_path", actualDestinationPath ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$outcome_message", outcomeMessage ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$destination_snapshot_json", destinationSnapshot is null
            ? DBNull.Value
            : JsonSerializer.Serialize(destinationSnapshot, JsonOptions));
        cmd.Parameters.AddWithValue("$content_sha256", contentSha256 ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$completed_utc", completedUtc.ToString("O"));

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateJournalUndoAsync(
        Guid journalId,
        OperationExecutionState state,
        string? outcomeMessage,
        DateTimeOffset undoneUtc,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            UPDATE operation_journal
            SET state = $state,
                outcome_message = $outcome_message,
                undone_utc = $undone_utc
            WHERE journal_id = $journal_id;
            """;
        cmd.Parameters.AddWithValue("$journal_id", journalId.ToString("D"));
        cmd.Parameters.AddWithValue("$state", state.ToString());
        cmd.Parameters.AddWithValue("$outcome_message", outcomeMessage ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$undone_utc", undoneUtc.ToString("O"));

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<OperationJournalEntry?> GetJournalEntryAsync(Guid journalId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT journal_id, approval_id, plan_id, proposal_id, source_canonical_path,
                   intended_destination_path, actual_destination_path, action, conflict_resolution,
                   state, outcome_message, expected_source_snapshot_json, destination_snapshot_json,
                   content_sha256, is_cross_volume, created_utc, completed_utc, undone_utc
            FROM operation_journal
            WHERE journal_id = $journal_id;
            """;
        cmd.Parameters.AddWithValue("$journal_id", journalId.ToString("D"));

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return ReadJournalEntry(reader);
    }

    public async Task<IReadOnlyList<OperationJournalEntry>> ListJournalEntriesAsync(
        Guid? approvalId = null,
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = approvalId.HasValue
            ? """
              SELECT journal_id, approval_id, plan_id, proposal_id, source_canonical_path,
                     intended_destination_path, actual_destination_path, action, conflict_resolution,
                     state, outcome_message, expected_source_snapshot_json, destination_snapshot_json,
                     content_sha256, is_cross_volume, created_utc, completed_utc, undone_utc
              FROM operation_journal
              WHERE approval_id = $approval_id
              ORDER BY created_utc DESC
              LIMIT $limit;
              """
            : """
              SELECT journal_id, approval_id, plan_id, proposal_id, source_canonical_path,
                     intended_destination_path, actual_destination_path, action, conflict_resolution,
                     state, outcome_message, expected_source_snapshot_json, destination_snapshot_json,
                     content_sha256, is_cross_volume, created_utc, completed_utc, undone_utc
              FROM operation_journal
              ORDER BY created_utc DESC
              LIMIT $limit;
              """;

        if (approvalId.HasValue)
        {
            cmd.Parameters.AddWithValue("$approval_id", approvalId.Value.ToString("D"));
        }

        cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));

        var list = new List<OperationJournalEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadJournalEntry(reader));
        }

        return list;
    }

    public async Task<IReadOnlyList<OperationJournalEntry>> ListIncompleteIntentEntriesAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT journal_id, approval_id, plan_id, proposal_id, source_canonical_path,
                   intended_destination_path, actual_destination_path, action, conflict_resolution,
                   state, outcome_message, expected_source_snapshot_json, destination_snapshot_json,
                   content_sha256, is_cross_volume, created_utc, completed_utc, undone_utc
            FROM operation_journal
            WHERE state = 'IntentPending'
            ORDER BY created_utc ASC;
            """;

        var list = new List<OperationJournalEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadJournalEntry(reader));
        }

        return list;
    }

    private static async Task ReplaceProposalsInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid planId,
        IReadOnlyList<OrganizationProposal> proposals,
        CancellationToken cancellationToken)
    {
        await using (var delCmd = connection.CreateCommand())
        {
            delCmd.Transaction = transaction;
            delCmd.CommandText = "DELETE FROM organization_proposals WHERE plan_id = $plan_id;";
            delCmd.Parameters.AddWithValue("$plan_id", planId.ToString("D"));
            await delCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (proposals.Count == 0)
        {
            return;
        }

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            """
            INSERT INTO organization_proposals (
                proposal_id, plan_id, session_id, source_item_id, source_canonical_path,
                source_relative_path, source_file_name, file_family, destination_root_path,
                proposed_destination_path, action, reason_summary, evidence_summary,
                confidence, is_abstained, abstention_reason, validation_status,
                validation_message, conflict_kind, conflict_message, conflict_resolution,
                effective_destination_path, is_selected, is_user_edited, is_stale,
                is_cross_volume, source_snapshot_json
            ) VALUES (
                $proposal_id, $plan_id, $session_id, $source_item_id, $source_canonical_path,
                $source_relative_path, $source_file_name, $file_family, $destination_root_path,
                $proposed_destination_path, $action, $reason_summary, $evidence_summary,
                $confidence, $is_abstained, $abstention_reason, $validation_status,
                $validation_message, $conflict_kind, $conflict_message, $conflict_resolution,
                $effective_destination_path, $is_selected, $is_user_edited, $is_stale,
                $is_cross_volume, $source_snapshot_json
            );
            """;

        var pId = cmd.Parameters.Add("$proposal_id", SqliteType.Text);
        var pPlanId = cmd.Parameters.Add("$plan_id", SqliteType.Text);
        var pSessionId = cmd.Parameters.Add("$session_id", SqliteType.Text);
        var pItemId = cmd.Parameters.Add("$source_item_id", SqliteType.Text);
        var pSrcCanon = cmd.Parameters.Add("$source_canonical_path", SqliteType.Text);
        var pSrcRel = cmd.Parameters.Add("$source_relative_path", SqliteType.Text);
        var pSrcName = cmd.Parameters.Add("$source_file_name", SqliteType.Text);
        var pFamily = cmd.Parameters.Add("$file_family", SqliteType.Text);
        var pDestRoot = cmd.Parameters.Add("$destination_root_path", SqliteType.Text);
        var pPropDest = cmd.Parameters.Add("$proposed_destination_path", SqliteType.Text);
        var pAction = cmd.Parameters.Add("$action", SqliteType.Text);
        var pReason = cmd.Parameters.Add("$reason_summary", SqliteType.Text);
        var pEvidence = cmd.Parameters.Add("$evidence_summary", SqliteType.Text);
        var pConfidence = cmd.Parameters.Add("$confidence", SqliteType.Text);
        var pAbstained = cmd.Parameters.Add("$is_abstained", SqliteType.Integer);
        var pAbstainReason = cmd.Parameters.Add("$abstention_reason", SqliteType.Text);
        var pValStatus = cmd.Parameters.Add("$validation_status", SqliteType.Text);
        var pValMsg = cmd.Parameters.Add("$validation_message", SqliteType.Text);
        var pConflictKind = cmd.Parameters.Add("$conflict_kind", SqliteType.Text);
        var pConflictMsg = cmd.Parameters.Add("$conflict_message", SqliteType.Text);
        var pConflictRes = cmd.Parameters.Add("$conflict_resolution", SqliteType.Text);
        var pEffDest = cmd.Parameters.Add("$effective_destination_path", SqliteType.Text);
        var pSelected = cmd.Parameters.Add("$is_selected", SqliteType.Integer);
        var pEdited = cmd.Parameters.Add("$is_user_edited", SqliteType.Integer);
        var pStale = cmd.Parameters.Add("$is_stale", SqliteType.Integer);
        var pCrossVol = cmd.Parameters.Add("$is_cross_volume", SqliteType.Integer);
        var pSnap = cmd.Parameters.Add("$source_snapshot_json", SqliteType.Text);

        foreach (var item in proposals)
        {
            pId.Value = item.ProposalId.ToString("D");
            pPlanId.Value = item.PlanId.ToString("D");
            pSessionId.Value = item.SessionId.ToString("D");
            pItemId.Value = item.SourceItemId.ToString("D");
            pSrcCanon.Value = item.SourceCanonicalPath;
            pSrcRel.Value = item.SourceRelativePath;
            pSrcName.Value = item.SourceFileName;
            pFamily.Value = item.FileFamily?.ToString() ?? (object)DBNull.Value;
            pDestRoot.Value = item.DestinationRootPath;
            pPropDest.Value = item.ProposedDestinationPath ?? (object)DBNull.Value;
            pAction.Value = item.Action.ToString();
            pReason.Value = item.ReasonSummary;
            pEvidence.Value = item.EvidenceSummary;
            pConfidence.Value = item.Confidence.ToString();
            pAbstained.Value = item.IsAbstained ? 1 : 0;
            pAbstainReason.Value = item.AbstentionReason ?? (object)DBNull.Value;
            pValStatus.Value = item.ValidationStatus.ToString();
            pValMsg.Value = item.ValidationMessage ?? (object)DBNull.Value;
            pConflictKind.Value = item.ConflictKind.ToString();
            pConflictMsg.Value = item.ConflictMessage ?? (object)DBNull.Value;
            pConflictRes.Value = item.ConflictResolution.ToString();
            pEffDest.Value = item.EffectiveDestinationPath ?? (object)DBNull.Value;
            pSelected.Value = item.IsSelected ? 1 : 0;
            pEdited.Value = item.IsUserEdited ? 1 : 0;
            pStale.Value = item.IsStale ? 1 : 0;
            pCrossVol.Value = item.IsCrossVolume ? 1 : 0;
            pSnap.Value = JsonSerializer.Serialize(item.SourceSnapshot, JsonOptions);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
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

    private static OrganizationProposal ReadProposal(SqliteDataReader r) =>
        new(
            ProposalId: Guid.Parse(r.GetString(0)),
            PlanId: Guid.Parse(r.GetString(1)),
            SessionId: Guid.Parse(r.GetString(2)),
            SourceItemId: Guid.Parse(r.GetString(3)),
            SourceCanonicalPath: r.GetString(4),
            SourceRelativePath: r.GetString(5),
            SourceFileName: r.GetString(6),
            FileFamily: r.IsDBNull(7) ? null : Enum.Parse<DeepScanFamily>(r.GetString(7)),
            DestinationRootPath: r.GetString(8),
            ProposedDestinationPath: r.IsDBNull(9) ? null : r.GetString(9),
            Action: Enum.Parse<ProposalAction>(r.GetString(10)),
            ReasonSummary: r.GetString(11),
            EvidenceSummary: r.GetString(12),
            Confidence: Enum.Parse<ProposalConfidence>(r.GetString(13)),
            IsAbstained: r.GetInt32(14) != 0,
            AbstentionReason: r.IsDBNull(15) ? null : r.GetString(15),
            ValidationStatus: Enum.Parse<ProposalValidationStatus>(r.GetString(16)),
            ValidationMessage: r.IsDBNull(17) ? null : r.GetString(17),
            ConflictKind: Enum.Parse<ConflictKind>(r.GetString(18)),
            ConflictMessage: r.IsDBNull(19) ? null : r.GetString(19),
            ConflictResolution: Enum.Parse<ConflictResolutionChoice>(r.GetString(20)),
            EffectiveDestinationPath: r.IsDBNull(21) ? null : r.GetString(21),
            IsSelected: r.GetInt32(22) != 0,
            IsUserEdited: r.GetInt32(23) != 0,
            IsStale: r.GetInt32(24) != 0,
            IsCrossVolume: r.GetInt32(25) != 0,
            SourceSnapshot: JsonSerializer.Deserialize<SourceDriftFingerprint>(r.GetString(26), JsonOptions)!);

    private static OperationJournalEntry ReadJournalEntry(SqliteDataReader r) =>
        new(
            JournalId: Guid.Parse(r.GetString(0)),
            ApprovalId: Guid.Parse(r.GetString(1)),
            PlanId: Guid.Parse(r.GetString(2)),
            ProposalId: Guid.Parse(r.GetString(3)),
            SourceCanonicalPath: r.GetString(4),
            IntendedDestinationPath: r.GetString(5),
            ActualDestinationPath: r.IsDBNull(6) ? null : r.GetString(6),
            Action: Enum.Parse<ProposalAction>(r.GetString(7)),
            ConflictResolution: Enum.Parse<ConflictResolutionChoice>(r.GetString(8)),
            State: Enum.Parse<OperationExecutionState>(r.GetString(9)),
            OutcomeMessage: r.IsDBNull(10) ? null : r.GetString(10),
            ExpectedSourceSnapshot: JsonSerializer.Deserialize<SourceDriftFingerprint>(r.GetString(11), JsonOptions)!,
            DestinationSnapshot: r.IsDBNull(12) ? null : JsonSerializer.Deserialize<SourceDriftFingerprint>(r.GetString(12), JsonOptions),
            ContentSha256: r.IsDBNull(13) ? null : r.GetString(13),
            IsCrossVolume: r.GetInt32(14) != 0,
            CreatedUtc: DateTimeOffset.Parse(r.GetString(15)),
            CompletedUtc: r.IsDBNull(16) ? null : DateTimeOffset.Parse(r.GetString(16)),
            UndoneUtc: r.IsDBNull(17) ? null : DateTimeOffset.Parse(r.GetString(17)));
}
