using System.Data;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using DBSyncTool.Helpers;
using DBSyncTool.Models;

namespace DBSyncTool.Services
{
    public class AxDbDataService
    {
        private const int DELETE_BATCH_SIZE = 5000;
        public const int SEQUENCE_GAP = 10000;

        // Enable/disable-trigger DDL acquires a schema lock. On a live AxDB another session can
        // hold a lock on the table, which would block the ALTER. Cap it so a worker can never
        // hang forever on trigger toggling (the insert itself still uses the configured timeout).
        private const int TriggerCommandTimeoutSeconds = 120;

        private readonly ConnectionSettings _connectionSettings;
        private readonly string _connectionString;
        private readonly Action<string> _logger;

        public AxDbDataService(ConnectionSettings connectionSettings, Action<string> logger)
        {
            _connectionSettings = connectionSettings;
            _connectionString = connectionSettings.BuildConnectionString(isAzure: false);
            _logger = logger;
        }

        /// <summary>
        /// Gets the connection string for AxDB
        /// </summary>
        public string GetConnectionString() => _connectionString;

        /// <summary>
        /// Tests the connection to AxDB database
        /// </summary>
        public async Task<bool> TestConnectionAsync()
        {
            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync();
            return connection.State == ConnectionState.Open;
        }

        /// <summary>
        /// Gets the TableID for a table from SQLDICTIONARY
        /// </summary>
        public async Task<int?> GetTableIdAsync(string tableName)
        {
            const string query = @"
                SELECT TableID
                FROM SQLDICTIONARY
                WHERE UPPER(name) = UPPER(@TableName)
                  AND FIELDID = 0";

            _logger($"[AxDB SQL] Getting TableID for {tableName}");

            using var connection = new SqlConnection(_connectionString);
            using var command = new SqlCommand(query, connection);
            command.Parameters.AddWithValue("@TableName", tableName);
            command.CommandTimeout = _connectionSettings.CommandTimeout;

            await connection.OpenAsync();
            var result = await command.ExecuteScalarAsync();

            return result != null ? Convert.ToInt32(result) : null;
        }

        /// <summary>
        /// Gets the field names for a table from SQLDICTIONARY
        /// </summary>
        public async Task<List<string>> GetTableFieldsAsync(int tableId)
        {
            const string query = @"
                SELECT SQLName
                FROM SQLDICTIONARY
                WHERE TableID = @TableId
                  AND FIELDID <> 0";

            _logger($"[AxDB SQL] Getting fields for TableID {tableId}");

            var fields = new List<string>();

            using var connection = new SqlConnection(_connectionString);
            using var command = new SqlCommand(query, connection);
            command.Parameters.AddWithValue("@TableId", tableId);
            command.CommandTimeout = _connectionSettings.CommandTimeout;

            await connection.OpenAsync();
            using var reader = await command.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                fields.Add(reader.GetString(0));
            }

            return fields;
        }

        /// <summary>
        /// Gets the physical column names for many tables in one query from
        /// INFORMATION_SCHEMA.COLUMNS. Used for System tables that are not present in
        /// SQLDICTIONARY. Returned dictionary is keyed by UPPER table name; tables that do
        /// not exist in AxDB are simply absent from the result.
        /// </summary>
        public async Task<Dictionary<string, List<string>>> GetTablesColumnsAsync(IEnumerable<string> tableNames)
        {
            return await Tier2DataService.GetTablesColumnsAsync(_connectionString, _connectionSettings.CommandTimeout, tableNames);
        }


        /// <summary>
        /// Nonclustered indexes of a table that may be disabled for a bulk load.
        ///
        /// The clustered index is never included: disabling it makes the whole table
        /// unreadable until it is rebuilt. Unique indexes and the RecId primary key ARE
        /// included - that is where most of the saving is - except where the index backs a
        /// key referenced by a foreign key, which SQL Server refuses to disable.
        /// Only plain NONCLUSTERED indexes are considered, so columnstore/XML/spatial are
        /// left alone.
        /// </summary>
        public async Task<List<string>> GetDisableableIndexesAsync(
            string tableName, SqlConnection connection, CancellationToken cancellationToken)
        {
            const string query = @"
                SELECT i.name
                FROM sys.indexes i
                WHERE i.object_id = OBJECT_ID(@TableName)
                  AND i.type_desc = 'NONCLUSTERED'
                  AND i.is_disabled = 0
                  AND i.is_hypothetical = 0
                  AND i.name IS NOT NULL
                  AND NOT EXISTS (
                      SELECT 1 FROM sys.foreign_keys fk
                      WHERE fk.referenced_object_id = i.object_id
                        AND fk.key_index_id = i.index_id)
                  -- the PK index of a change-tracked table cannot be disabled
                  AND NOT (i.is_primary_key = 1 AND EXISTS (
                      SELECT 1 FROM sys.change_tracking_tables ct WHERE ct.object_id = i.object_id))
                ORDER BY i.name";

            var names = new List<string>();
            using var cmd = new SqlCommand(query, connection);
            cmd.Parameters.AddWithValue("@TableName", $"dbo.[{tableName}]");
            cmd.CommandTimeout = TriggerCommandTimeoutSeconds;
            using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                names.Add(reader.GetString(0));
            return names;
        }

        /// <summary>
        /// Every disabled index in the database, whoever disabled it. D365FO itself leaves
        /// plenty of indexes disabled, so this is NOT a list of things to fix - use
        /// <see cref="GetOwnDisabledIndexesAsync"/> for that. This one is only for telling the
        /// user what is there.
        /// </summary>
        public async Task<List<(string TableName, string IndexName)>> GetAllDisabledIndexesAsync(
            CancellationToken cancellationToken)
        {
            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            return await GetAllDisabledIndexesAsync(connection, cancellationToken);
        }

        /// <inheritdoc cref="GetAllDisabledIndexesAsync(CancellationToken)"/>
        public async Task<List<(string TableName, string IndexName)>> GetAllDisabledIndexesAsync(
            SqlConnection connection, CancellationToken cancellationToken)
        {
            const string query = @"
                SELECT OBJECT_NAME(i.object_id) AS TableName, i.name AS IndexName
                FROM sys.indexes i
                JOIN sys.tables t ON t.object_id = i.object_id
                WHERE i.is_disabled = 1
                  AND i.name IS NOT NULL
                ORDER BY TableName, IndexName";

            var result = new List<(string, string)>();
            using var cmd = new SqlCommand(query, connection);
            cmd.CommandTimeout = TriggerCommandTimeoutSeconds;
            using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                result.Add((reader.GetString(0), reader.GetString(1)));
            return result;
        }

        /// <summary>
        /// The indexes THIS TOOL disabled that are still disabled in AxDB.
        ///
        /// Ownership comes from the breadcrumb files, never from sys.indexes: a D365FO database
        /// normally has disabled indexes that have nothing to do with this tool, and touching
        /// them would be wrong. An index we recorded but that is enabled again (rebuilt by hand,
        /// or we were killed before the ALTER ran) drops out here, and a breadcrumb with nothing
        /// left disabled is deleted as we go.
        ///
        /// Also included: indexes still disabled that carry the <see cref="StreamIndexSql.MarkerName"/>
        /// extended property - the STREAM route and the columnstore guard record ownership in
        /// AxDB itself instead of a breadcrumb file (see <see cref="GetMarkedDisabledIndexesAsync"/>).
        /// </summary>
        public async Task<List<(string TableName, string IndexName)>> GetOwnDisabledIndexesAsync(
            CancellationToken cancellationToken)
        {
            // Always connects: marker-owned indexes are only known to AxDB
            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            return await GetOwnDisabledIndexesAsync(connection, cancellationToken);
        }

        /// <inheritdoc cref="GetOwnDisabledIndexesAsync(CancellationToken)"/>
        public async Task<List<(string TableName, string IndexName)>> GetOwnDisabledIndexesAsync(
            SqlConnection connection, CancellationToken cancellationToken)
        {
            var own = new List<(string, string)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var marked in await GetMarkedDisabledIndexesAsync(connection, cancellationToken))
            {
                if (seen.Add($"{marked.TableName}|{marked.IndexName}"))
                    own.Add(marked);
            }

            var recorded = DisabledIndexStore.ListAll();
            if (recorded.Count == 0)
                return own;

            var disabledNow = await GetAllDisabledIndexesAsync(connection, cancellationToken);
            var disabledSet = new HashSet<string>(
                disabledNow.Select(d => $"{d.TableName}|{d.IndexName}"), StringComparer.OrdinalIgnoreCase);

            foreach (var entry in recorded)
            {
                var stillDisabled = entry.Indexes
                    .Where(ix => disabledSet.Contains($"{entry.TableName}|{ix}"))
                    .ToList();

                if (stillDisabled.Count == 0)
                {
                    DisabledIndexStore.Remove(entry.TableName);
                    continue;
                }

                foreach (string ix in stillDisabled)
                {
                    if (seen.Add($"{entry.TableName}|{ix}"))
                        own.Add((entry.TableName, ix));
                }
            }

            return own;
        }

        /// <summary>
        /// Indexes still disabled with the <see cref="StreamIndexSql.MarkerName"/> marker: left
        /// behind by an interrupted STREAM load or columnstore guard. The next STREAM run of the
        /// table rebuilds them itself, but another route would load into the table with them
        /// disabled - so they count as "own" for the pre-run check and Rebuild Indexes.
        /// </summary>
        public async Task<List<(string TableName, string IndexName)>> GetMarkedDisabledIndexesAsync(
            SqlConnection connection, CancellationToken cancellationToken)
        {
            var result = new List<(string, string)>();
            using var cmd = new SqlCommand(StreamIndexSql.ListMarkedDisabledSql, connection);
            cmd.CommandTimeout = TriggerCommandTimeoutSeconds;
            using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                result.Add((reader.GetString(0), reader.GetString(1)));
            return result;
        }

        /// <summary>
        /// Disables the given indexes and records them on disk first, so a breadcrumb survives
        /// even if the program is killed between the write and the ALTER.
        /// </summary>
        private async Task DisableIndexesAsync(
            string tableName, List<string> indexes, SqlConnection connection, CancellationToken cancellationToken)
        {
            if (indexes.Count == 0)
                return;

            var csb = new SqlConnectionStringBuilder(_connectionString);
            DisabledIndexStore.Save(tableName, indexes, csb.DataSource, csb.InitialCatalog);

            var disabled = new List<string>();
            try
            {
                foreach (string index in indexes)
                {
                    _logger($"[AxDB SQL] {StreamIndexSql.Disable(tableName, index)}");
                    await DisableIndexAsync(tableName, index, connection, cancellationToken);
                    disabled.Add(index);
                }
            }
            catch
            {
                // A DISABLE failed halfway (lock timeout, an index SQL Server refuses to disable,
                // Stop). The caller never gets the list, so nothing would rebuild the indexes
                // already turned off: put them back here. Otherwise the table keeps disabled
                // indexes and the breadcrumb blocks every later run until Rebuild Indexes is used.
                if (disabled.Count == 0)
                    DisabledIndexStore.Remove(tableName);
                else
                    await TryRebuildAfterFailureAsync(tableName, disabled, connection);
                throw;
            }
        }

        /// <summary>
        /// Disables one nonclustered rowstore index; its compression is stored first, because the DISABLE loses it.
        /// Used by the in-memory TRUNCATE and the STREAM route. The caller has already recorded the index as
        /// disabled by this tool (breadcrumb file or marker).
        /// </summary>
        private async Task DisableIndexAsync(
            string tableName, string indexName, SqlConnection connection, CancellationToken cancellationToken)
        {
            await IndexCompressionKeeper.RememberAsync(tableName, indexName, connection, TriggerCommandTimeoutSeconds, cancellationToken);
            await ExecuteNonQueryAsync(StreamIndexSql.Disable(tableName, indexName), connection, null, cancellationToken, TriggerCommandTimeoutSeconds);
        }

        /// <summary>
        /// Rebuilds one index with the compression <see cref="DisableIndexAsync"/> stored, then removes the stored value.
        /// Used by the in-memory TRUNCATE and the STREAM route and by Rebuild Indexes, also for columnstore indexes
        /// (nothing is stored for those). An error of the REBUILD propagates; the breadcrumb file or marker is left
        /// to the caller.
        /// </summary>
        /// <param name="logDuration">true: log the statement after it ran, with its duration; false: log it before it runs.</param>
        private async Task RebuildIndexAsync(string tableName, string indexName, SqlConnection connection,
            int timeoutSeconds, bool logDuration, CancellationToken cancellationToken)
        {
            var stopwatch = Stopwatch.StartNew();
            string sql = await IndexCompressionKeeper.GetRebuildSqlAsync(
                StreamIndexSql.Rebuild(tableName, indexName), tableName, indexName, connection, timeoutSeconds);
            if (!logDuration)
                _logger($"[AxDB SQL] {sql}");
            await ExecuteNonQueryAsync(sql, connection, null, cancellationToken, timeoutSeconds);
            if (logDuration)
                _logger($"[AxDB SQL] {sql}   ({stopwatch.Elapsed.TotalSeconds:F2}s)");
            await IndexCompressionKeeper.ForgetAsync(tableName, indexName, connection, TriggerCommandTimeoutSeconds, _logger);
        }

        /// <summary>
        /// Rebuilds the given indexes. Every index is attempted even when one fails, so a single
        /// duplicate-key failure on a unique index does not leave the other four disabled too.
        /// The breadcrumb file is removed only when every index is back; otherwise it is rewritten
        /// with whatever is still disabled. Throws if anything failed.
        /// </summary>
        private async Task RebuildIndexesAsync(
            string tableName, List<string> indexes, SqlConnection connection, CancellationToken cancellationToken)
        {
            if (indexes.Count == 0)
                return;

            var failures = new List<string>();
            var stillDisabled = new List<string>();
            var stopwatch = Stopwatch.StartNew();

            foreach (string index in indexes)
            {
                try
                {
                    // The rebuild is the price paid for the faster insert; it gets the full
                    // configured command timeout rather than the short DDL one.
                    await RebuildIndexAsync(tableName, index, connection, _connectionSettings.CommandTimeout,
                        logDuration: false, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    failures.Add($"{index}: {ex.Message}");
                    stillDisabled.Add(index);
                    _logger($"[AxDB] {tableName}: REBUILD of {index} FAILED - {ex.Message}");
                }
            }

            stopwatch.Stop();

            if (stillDisabled.Count == 0)
            {
                DisabledIndexStore.Remove(tableName);
                _logger($"[AxDB] {tableName}: {indexes.Count} index(es) rebuilt in {stopwatch.Elapsed.TotalSeconds:F2}s");
            }
            else
            {
                var csb = new SqlConnectionStringBuilder(_connectionString);
                DisabledIndexStore.Save(tableName, stillDisabled, csb.DataSource, csb.InitialCatalog);
                throw new Exception(
                    $"{stillDisabled.Count} index(es) on {tableName} could not be rebuilt and are STILL DISABLED - " +
                    string.Join("; ", failures));
            }
        }

        /// <summary>
        /// Rebuilds the indexes this tool left disabled, and nothing else. Used by the Rebuild
        /// Indexes button after the program was killed mid-load. Returns the ones it fixed.
        /// </summary>
        public async Task<List<string>> RebuildOwnDisabledIndexesAsync(CancellationToken cancellationToken)
        {
            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            return await RebuildOwnDisabledIndexesAsync(connection, cancellationToken);
        }

        /// <inheritdoc cref="RebuildOwnDisabledIndexesAsync(CancellationToken)"/>
        public async Task<List<string>> RebuildOwnDisabledIndexesAsync(
            SqlConnection connection, CancellationToken cancellationToken)
        {
            var disabled = await GetOwnDisabledIndexesAsync(connection, cancellationToken);
            var marked = new HashSet<string>(
                (await GetMarkedDisabledIndexesAsync(connection, cancellationToken)).Select(m => $"{m.TableName}|{m.IndexName}"),
                StringComparer.OrdinalIgnoreCase);
            var rebuilt = new List<string>();
            var failures = new List<string>();

            foreach (var (table, index) in disabled)
            {
                try
                {
                    await RebuildIndexAsync(table, index, connection, _connectionSettings.CommandTimeout,
                        logDuration: false, cancellationToken);
                    rebuilt.Add($"{table}.{index}");

                    // Marker-owned (STREAM / columnstore guard): drop the marker once the index is back
                    if (marked.Contains($"{table}|{index}"))
                    {
                        try
                        {
                            await ExecuteNonQueryAsync(StreamIndexSql.DropMarker(table, index), connection, null,
                                CancellationToken.None, TriggerCommandTimeoutSeconds);
                        }
                        catch (Exception dropEx)
                        {
                            // Harmless: a marker on an enabled index is dropped by the next STREAM run
                            _logger($"[AxDB] {table}.{index}: rebuilt, but the marker could not be dropped - {dropEx.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    failures.Add($"{table}.{index}: {ex.Message}");
                    _logger($"[AxDB] REBUILD of {table}.{index} FAILED - {ex.Message}");
                }
            }

            // Re-evaluating prunes the breadcrumbs of every table that is clean again
            await GetOwnDisabledIndexesAsync(connection, CancellationToken.None);

            if (failures.Count > 0)
                throw new Exception($"{failures.Count} index(es) could not be rebuilt - " + string.Join("; ", failures));

            return rebuilt;
        }

        /// <summary>
        /// Bulk inserts into a table that was just emptied.
        ///
        /// TABLOCK plus a single batch is what makes the load minimally logged: with the default
        /// BatchSize only the first batch sees an empty table, so everything after it is fully
        /// logged. On a 2.5M row table this is the difference between 1.4 GB and 7 MB of log.
        /// BatchSize does not change client memory - SqlBulkCopy streams rows out of the
        /// DataTable and never accumulates a batch of its own.
        /// </summary>
        private async Task BulkInsertAsync(
            DataTable data, string tableName, bool tableIsEmpty, SqlConnection connection, CancellationToken cancellationToken)
        {
            var options = tableIsEmpty ? SqlBulkCopyOptions.TableLock : SqlBulkCopyOptions.Default;
            using var bulkCopy = new SqlBulkCopy(connection, options, null);
            bulkCopy.DestinationTableName = tableName;
            bulkCopy.BatchSize = tableIsEmpty ? 0 : 10000;
            bulkCopy.BulkCopyTimeout = _connectionSettings.CommandTimeout;

            foreach (DataColumn column in data.Columns)
                bulkCopy.ColumnMappings.Add(column.ColumnName, column.ColumnName);

            await bulkCopy.WriteToServerAsync(data, cancellationToken);
        }

        /// <summary>
        /// Disables the table's nonclustered indexes when this load is big enough to be worth
        /// it. Returns the indexes that were turned off, which the caller must rebuild.
        /// Only ever called for a table that was just emptied.
        /// </summary>
        private async Task<List<string>> DisableIndexesForLoadAsync(
            TableInfo tableInfo, int rowCount, SqlConnection connection, CancellationToken cancellationToken)
        {
            int threshold = tableInfo.DisableIndexesThreshold;
            if (threshold <= 0 || rowCount < threshold)
                return new List<string>();

            var indexes = await GetDisableableIndexesAsync(tableInfo.TableName, connection, cancellationToken);
            if (indexes.Count == 0)
            {
                _logger($"[AxDB] {tableInfo.TableName}: no nonclustered index can be disabled, loading as-is");
                return indexes;
            }

            _logger($"[AxDB] {tableInfo.TableName}: {rowCount:N0} rows >= {threshold:N0} threshold - " +
                    $"disabling {indexes.Count} nonclustered index(es) for the load: {string.Join(", ", indexes)}");
            await DisableIndexesAsync(tableInfo.TableName, indexes, connection, cancellationToken);
            return indexes;
        }

        /// <summary>
        /// Best-effort rebuild on the way out of a failed load. Never throws: the original
        /// failure is what the user needs to see. If this cannot put the indexes back, the
        /// breadcrumb file stays on disk and the next run is blocked by the pre-run scan.
        /// </summary>
        private async Task TryRebuildAfterFailureAsync(string tableName, List<string> indexes, SqlConnection connection)
        {
            if (indexes.Count == 0)
                return;

            try
            {
                await RebuildIndexesAsync(tableName, indexes, connection, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger($"[AxDB] {tableName}: indexes left DISABLED after a failed load - {ex.Message}");
            }
        }

        /// <summary>
        /// Inserts data for a System table: TRUNCATE (with DELETE fallback) then bulk insert
        /// all rows. No delta comparison, no RecId/sequence handling, no timestamps.
        /// Triggers are disabled around the operation and always re-enabled.
        /// </summary>
        public async Task<int> InsertSystemTableDataAsync(TableInfo tableInfo, CancellationToken cancellationToken)
        {
            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);

            var disabledIndexes = new List<string>();

            // Step 1: Disable triggers (harmless if the table has none)
            string disableTriggersSql = $"ALTER TABLE [{tableInfo.TableName}] DISABLE TRIGGER ALL";
            _logger($"[AxDB SQL] {disableTriggersSql}");
            await ExecuteNonQueryAsync(disableTriggersSql, connection, null, cancellationToken, TriggerCommandTimeoutSeconds);

            var columnstoreToRebuild = new List<StreamIndex>();  // disabled for the bulk insert (SQL Server bug), rebuilt in every outcome
            bool succeeded = false;
            try
            {
                // Step 2: Truncate (falls back to DELETE if referenced by FK/view)
                var deleteStopwatch = Stopwatch.StartNew();
                await TruncateWithFallbackAsync(tableInfo.TableName, connection, null, cancellationToken);
                deleteStopwatch.Stop();
                tableInfo.DeleteTimeSeconds = (decimal)deleteStopwatch.Elapsed.TotalSeconds;

                // Step 3: Bulk insert all fetched rows. The table was just emptied, so the
                // nonclustered indexes can be disabled for the load and rebuilt afterwards.
                int rowCount = 0;
                var insertStopwatch = Stopwatch.StartNew();
                if (tableInfo.CachedData != null && tableInfo.CachedData.Rows.Count > 0)
                {
                    disabledIndexes = await DisableIndexesForLoadAsync(
                        tableInfo, tableInfo.CachedData.Rows.Count, connection, cancellationToken);

                    _logger($"[AxDB] Bulk inserting {tableInfo.CachedData.Rows.Count} rows into {tableInfo.TableName}");
                    await DisableColumnstoreForBulkLoadAsync(tableInfo.TableName, connection, columnstoreToRebuild, cancellationToken);
                    await BulkInsertAsync(tableInfo.CachedData, tableInfo.TableName, true, connection, cancellationToken);
                    rowCount = tableInfo.CachedData.Rows.Count;

                    if (columnstoreToRebuild.Count > 0)
                    {
                        var rebuildFailures = await RebuildIndexesAsync(tableInfo.TableName, columnstoreToRebuild, connection, new StreamInsertResult());
                        columnstoreToRebuild.Clear();
                        if (rebuildFailures.Count > 0)
                            throw new IndexRebuildException(string.Join(" | ", rebuildFailures), null);
                    }
                }
                insertStopwatch.Stop();
                tableInfo.InsertTimeSeconds = (decimal)insertStopwatch.Elapsed.TotalSeconds;

                await RebuildIndexesAsync(tableInfo.TableName, disabledIndexes, connection, cancellationToken);
                disabledIndexes = new List<string>();

                succeeded = true;
                return rowCount;
            }
            finally
            {
                // Put the indexes back even on error/cancellation - leaving them disabled would
                // silently drop uniqueness enforcement on the table
                await TryRebuildAfterFailureAsync(tableInfo.TableName, disabledIndexes, connection);

                if (!succeeded)
                    await RebuildColumnstoreAfterFailureAsync(tableInfo.TableName, columnstoreToRebuild);

                // Always re-enable triggers, even on error/cancellation (fresh connection when a
                // fatal error closed the session)
                try
                {
                    await EnableTriggersAfterFailureAsync(tableInfo.TableName, connection);
                }
                catch
                {
                    // Ignore errors when re-enabling triggers
                }
            }
        }

        /// <summary>Outcome of <see cref="StreamInsertAsync"/> (index handling, for the log / timings).</summary>
        public sealed class StreamInsertResult
        {
            public int IndexesDisabled { get; set; }          // disabled by this run
            public int IndexesPreDisabled { get; set; }       // disabled + DBSyncTool marker (interrupted run) - rebuilt too
            public int IndexesLeftDisabled { get; set; }      // disabled without marker = D365's own, never touched
            public int IndexesKeptForForeignKeys { get; set; }
            public int IndexesRebuilt { get; set; }
            public double DisableSeconds { get; set; }
            public double RebuildSeconds { get; set; }
            public int Resumes { get; set; }                  // bulk insert continued after the last committed RecId
        }

        /// <summary>
        /// MAX(RECID) and row count of the rows a failed STREAM bulk insert left committed
        /// (null RecId: nothing committed). Reads the table (the RECID index is disabled during the load).
        /// </summary>
        private async Task<(long? LastRecId, long Rows)> GetCommittedRecIdRangeAsync(
            string tableName, SqlConnection connection, CancellationToken cancellationToken)
        {
            string sql = $"SELECT MAX([RECID]), COUNT_BIG(*) FROM [{tableName}]";
            _logger($"[AxDB SQL] {sql}");
            using var command = new SqlCommand(sql, connection) { CommandTimeout = _connectionSettings.CommandTimeout };
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            return (reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.GetInt64(1));
        }

        /// <summary>
        /// Thrown when a nonclustered index disabled for a STREAM load cannot be rebuilt (e.g. a
        /// unique index finds duplicates). The message names the index and how to repair it.
        /// </summary>
        public sealed class IndexRebuildException : Exception
        {
            public IndexRebuildException(string message, Exception? inner) : base(message, inner) { }
        }

        private sealed record StreamIndex(string Name, bool IsUnique, string KeyColumns);

        /// <summary>
        /// STREAM route: disable triggers → TRUNCATE (DELETE fallback) → disable the enabled
        /// nonclustered indexes (not those referenced by a foreign key) → SqlBulkCopy straight
        /// from <paramref name="source"/> (a streaming Tier2 reader, never materialized) →
        /// REBUILD exactly the disabled indexes (incl. ones left disabled by an earlier crash) →
        /// enable triggers → optional sequence update.
        /// The index rebuild and the trigger re-enable run in EVERY outcome (success, AxDB or
        /// Tier2 error, Stop) without the cancellation token, on a fresh connection when the bulk
        /// copy left the original one unusable. A failed rebuild ends the table with an
        /// <see cref="IndexRebuildException"/> (other indexes are still rebuilt).
        /// No transaction: like the in-memory bulk insert, every 10,000-row batch commits on its
        /// own, so a failure leaves a partial table - a retry starts with the TRUNCATE again.
        /// TableLock (bulk update lock on the freshly truncated table, allows minimal logging)
        /// and BulkCopyTimeout 0 (the duration is set by the Tier2 read speed, not by AxDB).
        /// Sets DeleteTimeSeconds (TRUNCATE) and InsertTimeSeconds (index disable + bulk copy
        /// incl. the time spent waiting for Tier2 - the caller splits that off - + rebuild + sequence).
        /// </summary>
        public async Task<StreamInsertResult> StreamInsertAsync(
            TableInfo tableInfo,
            IDataReader source,
            bool updateSequence,
            Action<long>? progress,
            CancellationToken cancellationToken)
        {
            string t = tableInfo.TableName;
            var result = new StreamInsertResult();
            var toRebuild = new List<StreamIndex>();
            var connection = new SqlConnection(_connectionString);

            try
            {
                await connection.OpenAsync(cancellationToken);

                string disableTriggersSql = $"ALTER TABLE [{t}] DISABLE TRIGGER ALL";
                _logger($"[AxDB SQL] {disableTriggersSql}");
                await ExecuteNonQueryAsync(disableTriggersSql, connection, null, cancellationToken, TriggerCommandTimeoutSeconds);

                Exception? failure = null;
                var insertStopwatch = new Stopwatch();
                try
                {
                    var deleteStopwatch = Stopwatch.StartNew();
                    await TruncateWithFallbackAsync(t, connection, null, cancellationToken);
                    deleteStopwatch.Stop();
                    tableInfo.DeleteTimeSeconds = (decimal)deleteStopwatch.Elapsed.TotalSeconds;

                    insertStopwatch.Start();
                    // Same setting as the in-memory TRUNCATE-mode loads ("Disable indexes over N
                    // records", 0 = off). The row count is not known before the stream ends, so
                    // the expected rows decide (StreamModeRules.ExpectedRows).
                    long expectedRows = StreamModeRules.ExpectedRows(tableInfo);
                    int threshold = tableInfo.DisableIndexesThreshold;
                    bool disableForLoad = threshold > 0 && expectedRows >= threshold;
                    if (!disableForLoad)
                    {
                        _logger($"[AxDB] {t}: nonclustered indexes stay enabled for the load " +
                                (threshold <= 0
                                    ? "(Disable indexes over N records = 0)"
                                    : $"({expectedRows:N0} expected rows < {threshold:N0} threshold)"));
                    }
                    await DisableNonclusteredIndexesAsync(t, connection, toRebuild, result, disableForLoad, cancellationToken);
                    // Normally a no-op here (the SYSROWVERSION indexes were just disabled), but it also
                    // rebuilds columnstore indexes left disabled by an interrupted in-memory load
                    await DisableColumnstoreForBulkLoadAsync(t, connection, toRebuild, cancellationToken);

                    _logger($"[AxDB] Streaming bulk insert into {t} (TableLock, batch size 10,000, no transaction)");
                    var rewindable = source as StreamingDataReader;
                    long committedBefore = 0;   // rows already in AxDB when this attempt started (after a resume)
                    for (int resume = 0; ; resume++)
                    {
                        try
                        {
                            using var bulkCopy = new SqlBulkCopy(connection, SqlBulkCopyOptions.TableLock, null);
                            bulkCopy.DestinationTableName = t;
                            bulkCopy.BatchSize = 10000;
                            bulkCopy.BulkCopyTimeout = 0;
                            bulkCopy.EnableStreaming = true;

                            for (int i = 0; i < source.FieldCount; i++)
                            {
                                string name = source.GetName(i);
                                bulkCopy.ColumnMappings.Add(name, name);
                            }

                            if (progress != null)
                            {
                                long offset = committedBefore;
                                bulkCopy.NotifyAfter = StreamModeRules.ProgressEveryRows;
                                bulkCopy.SqlRowsCopied += (_, e) => progress(offset + e.RowsCopied);
                            }

                            await bulkCopy.WriteToServerAsync(source, cancellationToken);
                            break;
                        }
                        catch (Exception ex) when (resume < BulkInsertSchemaChangeRetry.MaxResumes &&
                                                   !cancellationToken.IsCancellationRequested &&
                                                   rewindable is { CanRewind: true, SourceException: null } &&
                                                   BulkInsertSchemaChangeRetry.IsSchemaChangeError(ex.Message))
                        {
                            // The batches before the aborted one are committed, in ascending RecId order:
                            // continue after the last committed row - indexes stay disabled, no TRUNCATE.
                            // The aborted bulk copy can leave the connection unusable: use a fresh one.
                            try { SqlConnection.ClearPool(connection); } catch { }
                            connection.Dispose();
                            connection = new SqlConnection(_connectionString);
                            await connection.OpenAsync(cancellationToken);

                            var (lastRecId, committedRows) = await GetCommittedRecIdRangeAsync(t, connection, cancellationToken);
                            int delay = BulkInsertSchemaChangeRetry.DelayFor(resume + 1);
                            result.Resumes++;
                            _logger($"[AxDB] {t}: bulk insert broken by a concurrent change of the table ({ex.Message}) with {committedRows:N0} rows committed - " +
                                    $"resume {resume + 1}/{BulkInsertSchemaChangeRetry.MaxResumes} in {delay}s, continuing after " +
                                    (lastRecId.HasValue ? $"RecId {lastRecId}" : "the start") + " (no TRUNCATE, indexes stay disabled)");
                            await Task.Delay(TimeSpan.FromSeconds(delay), cancellationToken);
                            rewindable.RewindAfter(lastRecId, committedRows);
                            committedBefore = committedRows;
                        }
                    }
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                // ---- Every outcome from here on: rebuild the disabled indexes, re-enable triggers ----
                var rebuildFailures = new List<string>();
                try
                {
                    if (failure != null || connection.State != ConnectionState.Open)
                    {
                        // An aborted bulk copy can leave the connection unusable: close it for good
                        // (ClearPool ends the server session) and continue on a fresh one
                        try { SqlConnection.ClearPool(connection); } catch { }
                        connection.Dispose();
                        connection = new SqlConnection(_connectionString);
                        await connection.OpenAsync(CancellationToken.None);
                    }

                    if (toRebuild.Count > 0)
                    {
                        if (failure != null)
                            _logger($"[AxDB] {t}: rebuilding {toRebuild.Count} disabled indexes after cancel/failure");
                        rebuildFailures = await RebuildIndexesAsync(t, toRebuild, connection, result);
                    }

                    string enableTriggersSql = $"ALTER TABLE [{t}] ENABLE TRIGGER ALL";
                    _logger($"[AxDB SQL] {enableTriggersSql}");
                    await ExecuteNonQueryAsync(enableTriggersSql, connection, null, CancellationToken.None, TriggerCommandTimeoutSeconds);
                }
                catch (Exception cleanupEx) when (failure != null)
                {
                    // Keep the original error; say exactly what is left to do by hand
                    string left = toRebuild.Count > result.IndexesRebuilt
                        ? $" Indexes disabled for the load, some may still be disabled: {string.Join(", ", toRebuild.Select(i => i.Name))} - use Rebuild Indexes (command line: rebuild-indexes), then run:"
                        : "";
                    string message = $"Cleanup after the failed load of {t} failed ({cleanupEx.Message}).{left} ALTER TABLE [{t}] ENABLE TRIGGER ALL";
                    _logger($"[AxDB] ERROR: {message}");
                    rebuildFailures.Add(message);
                }

                if (failure != null)
                {
                    if (rebuildFailures.Count > 0 && failure is not OperationCanceledException && !cancellationToken.IsCancellationRequested)
                        throw new IndexRebuildException(failure.Message + " | " + string.Join(" | ", rebuildFailures), failure);
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                }

                if (updateSequence)
                    await UpdateSequenceAsync(tableInfo, connection, null, cancellationToken);

                insertStopwatch.Stop();
                tableInfo.InsertTimeSeconds = (decimal)insertStopwatch.Elapsed.TotalSeconds;

                if (rebuildFailures.Count > 0)
                    throw new IndexRebuildException(string.Join(" | ", rebuildFailures), null);

                return result;
            }
            finally
            {
                connection.Dispose();
            }
        }

        /// <summary>
        /// Disables every enabled nonclustered rowstore index of the (empty) table except those a
        /// foreign key references. Each one first gets the DBSyncTool marker (extended property
        /// StreamIndexSql.MarkerName), then ALTER INDEX ... DISABLE. Disabled indexes WITH the
        /// marker are leftovers of an interrupted run and are rebuilt too; disabled indexes
        /// WITHOUT it are disabled by D365 on purpose (configuration keys, index tuning) and are
        /// never touched. A stale marker on an enabled index (interrupted between marker and
        /// DISABLE, or between REBUILD and marker drop) is removed first.
        /// <paramref name="toRebuild"/> is filled as it goes, so a failure halfway still rebuilds
        /// what was disabled. With <paramref name="disableForLoad"/> false (below the Disable
        /// indexes threshold, or switched off) no index is disabled, but leftovers are still
        /// rebuilt and stale markers removed.
        /// </summary>
        private async Task DisableNonclusteredIndexesAsync(string tableName, SqlConnection connection,
            List<StreamIndex> toRebuild, StreamInsertResult result, bool disableForLoad, CancellationToken cancellationToken)
        {
            var sw = Stopwatch.StartNew();
            var candidates = new List<StreamIndex>();
            var keptForFk = new List<string>();
            var keptForChangeTracking = new List<string>();
            var leftovers = new List<string>();
            var d365Disabled = new List<string>();
            var staleMarkers = new List<string>();

            using (var command = new SqlCommand(StreamIndexSql.ListIndexesSql, connection))
            {
                command.Parameters.AddWithValue("@Table", StreamIndexSql.QualifiedTable(tableName));
                command.CommandTimeout = TriggerCommandTimeoutSeconds;
                using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var index = new StreamIndex(reader.GetString(0), reader.GetBoolean(2), reader.IsDBNull(4) ? "" : reader.GetString(4));
                    bool disabled = reader.GetBoolean(1);
                    bool fkReferenced = reader.GetInt32(3) == 1;
                    bool marked = reader.GetInt32(5) == 1;
                    // SQL Server refuses to disable the primary key index of a change-tracked
                    // table (change tracking needs the PK constraint) - keep it enabled
                    bool changeTrackingPk = reader.GetInt32(6) == 1;

                    if (disabled && marked)
                    {
                        toRebuild.Add(index);
                        leftovers.Add(index.Name);
                    }
                    else if (disabled)
                    {
                        d365Disabled.Add(index.Name);
                    }
                    else
                    {
                        if (marked)
                            staleMarkers.Add(index.Name);
                        if (fkReferenced)
                            keptForFk.Add(index.Name);
                        else if (changeTrackingPk)
                            keptForChangeTracking.Add(index.Name);
                        else
                            candidates.Add(index);
                    }
                }
            }

            if (leftovers.Count > 0)
                _logger($"[AxDB] {tableName}: {leftovers.Count} nonclustered index(es) still disabled by an interrupted DBSyncTool run (marker {StreamIndexSql.MarkerName}) - rebuilt after the load too: {string.Join(", ", leftovers)}");
            if (d365Disabled.Count > 0)
                _logger($"[AxDB] {tableName}: left disabled (not disabled by DBSyncTool): {string.Join(", ", d365Disabled)}");
            if (keptForFk.Count > 0)
                _logger($"[AxDB] {tableName}: kept enabled (referenced by a foreign key): {string.Join(", ", keptForFk)}");
            if (keptForChangeTracking.Count > 0)
                _logger($"[AxDB] {tableName}: kept enabled (primary key of a change-tracked table): {string.Join(", ", keptForChangeTracking)}");

            foreach (var name in staleMarkers)
            {
                _logger($"[AxDB] {tableName}: removing stale marker from enabled index {name}");
                await ExecuteNonQueryAsync(StreamIndexSql.DropMarker(tableName, name), connection, null, cancellationToken, TriggerCommandTimeoutSeconds);
            }

            if (!disableForLoad)
                candidates.Clear();

            string stamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            foreach (var index in candidates)
            {
                // Marker first: from here on the index is ours, even if the process dies
                await ExecuteNonQueryAsync(StreamIndexSql.AddMarker(tableName, index.Name, stamp), connection, null, cancellationToken, TriggerCommandTimeoutSeconds);
                // Added before the DISABLE: an error or Stop can arrive after it took effect, and
                // rebuilding an index that is still enabled does no harm (the table is empty)
                toRebuild.Add(index);
                await DisableIndexAsync(tableName, index.Name, connection, cancellationToken);
                result.IndexesDisabled++;
            }

            sw.Stop();
            result.IndexesPreDisabled = leftovers.Count;
            result.IndexesLeftDisabled = d365Disabled.Count;
            result.IndexesKeptForForeignKeys = keptForFk.Count;
            result.DisableSeconds = sw.Elapsed.TotalSeconds;
            _logger($"[AxDB] {tableName}: disabled {result.IndexesDisabled} nonclustered index(es) for the load in {sw.Elapsed.TotalSeconds:F2}s " +
                    $"(marker {StreamIndexSql.MarkerName} + ALTER INDEX ... DISABLE; rebuilt after the load)");
        }

        private bool? _columnstoreGuardNeeded;

        /// <summary>
        /// Whether this server can have SQL Server bug 3624 (see <see cref="DisableColumnstoreForBulkLoadAsync"/>).
        /// It was seen on SQL Server 2019 (15.0.4500.2). SQL Server 2022 does not have it: on
        /// 16.0.4255 TRUNCATE-mode and INCREMENTAL bulk inserts into such a table succeed with both
        /// indexes enabled. So the workaround is skipped on SQL Server 2022 and later. It stays on
        /// for older versions, for Azure SQL (its version number is not comparable and the bug was
        /// not ruled out there) and when the server cannot be identified.
        /// Asked once per service instance, only when a table has the index combination.
        /// </summary>
        private async Task<bool> IsColumnstoreGuardNeededAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken)
        {
            if (_columnstoreGuardNeeded is bool known)
                return known;

            bool needed = true;
            try
            {
                const string sql = "SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS int), CAST(SERVERPROPERTY('EngineEdition') AS int)";
                using var command = new SqlCommand(sql, connection, transaction);
                command.CommandTimeout = TriggerCommandTimeoutSeconds;
                using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0) && !reader.IsDBNull(1))
                {
                    int majorVersion = reader.GetInt32(0);
                    int engineEdition = reader.GetInt32(1);
                    bool azure = engineEdition is 5 or 6 or 8;   // Azure SQL Database, Synapse, Managed Instance
                    needed = azure || majorVersion < 16;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Unknown server: keep the workaround
            }

            _columnstoreGuardNeeded = needed;
            if (!needed)
                _logger("[AxDB] SQL Server 2022 or later: columnstore indexes stay enabled during bulk inserts (the SQL Server 2019 bug 3624 workaround is not needed here)");
            return needed;
        }

        /// <summary>
        /// Workaround for a SQL Server 2019 bug: SqlBulkCopy into a table that has an enabled
        /// nonclustered columnstore index AND an enabled nonclustered rowstore index containing a
        /// rowversion column (D365's SYSROWVERSION indexes) fails with assertion 3624 and kills
        /// the session. Called right before every bulk copy into an AxDB table; for such a table
        /// each enabled columnstore index first gets the DBSyncTool marker, then ALTER INDEX ...
        /// DISABLE (cheap: rebuilding a columnstore index of 500,000 rows takes seconds). Like the
        /// STREAM route's rowstore indexes: disabled WITH the marker = leftover of an interrupted
        /// run → rebuilt too; disabled WITHOUT it = D365's own → never touched; a stale marker on
        /// an enabled index is dropped. <paramref name="toRebuild"/> is filled as it goes; the
        /// caller rebuilds it in every outcome (<see cref="RebuildIndexesAsync"/>).
        /// Only on servers that can have the bug (<see cref="IsColumnstoreGuardNeededAsync"/>):
        /// elsewhere the columnstore index stays enabled, because disabling it means a full
        /// rebuild of that index around every insert, however small. Leftovers and stale
        /// markers are handled on every server.
        /// </summary>
        private async Task DisableColumnstoreForBulkLoadAsync(string tableName, SqlConnection connection,
            List<StreamIndex> toRebuild, CancellationToken cancellationToken, SqlTransaction? transaction = null)
        {
            var toDisable = new List<string>();
            var staleMarkers = new List<string>();
            var leftovers = new List<string>();

            using (var command = new SqlCommand(StreamIndexSql.ListColumnstoreSql, connection, transaction))
            {
                command.Parameters.AddWithValue("@Table", StreamIndexSql.QualifiedTable(tableName));
                command.CommandTimeout = TriggerCommandTimeoutSeconds;
                using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    string name = reader.GetString(0);
                    bool disabled = reader.GetBoolean(1);
                    bool marked = reader.GetInt32(2) == 1;
                    bool rowversionIndexEnabled = reader.GetInt32(3) == 1;

                    if (disabled && marked)
                        leftovers.Add(name);
                    else if (!disabled)
                    {
                        if (marked)
                            staleMarkers.Add(name);
                        if (rowversionIndexEnabled)
                            toDisable.Add(name);
                    }
                    // disabled without the marker: disabled by D365 - never touched
                }
            }

            // The reader is closed: the server check can use the same connection / transaction
            if (toDisable.Count > 0 && !await IsColumnstoreGuardNeededAsync(connection, transaction, cancellationToken))
                toDisable.Clear();

            if (leftovers.Count == 0 && toDisable.Count == 0 && staleMarkers.Count == 0)
                return;

            foreach (var name in leftovers)
                toRebuild.Add(new StreamIndex(name, false, ""));
            if (leftovers.Count > 0)
                _logger($"[AxDB] {tableName}: columnstore index(es) still disabled by an interrupted DBSyncTool run (marker {StreamIndexSql.MarkerName}) - rebuilt after the load: {string.Join(", ", leftovers)}");

            foreach (var name in staleMarkers)
            {
                _logger($"[AxDB] {tableName}: removing stale marker from enabled columnstore index {name}");
                await ExecuteNonQueryAsync(StreamIndexSql.DropMarker(tableName, name), connection, transaction, cancellationToken, TriggerCommandTimeoutSeconds);
            }

            string stamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            foreach (var name in toDisable)
            {
                // Marker first: from here on the index is ours, even if the process dies
                await ExecuteNonQueryAsync(StreamIndexSql.AddMarker(tableName, name, stamp), connection, transaction, cancellationToken, TriggerCommandTimeoutSeconds);
                toRebuild.Add(new StreamIndex(name, false, ""));
                await ExecuteNonQueryAsync(StreamIndexSql.Disable(tableName, name), connection, transaction, cancellationToken, TriggerCommandTimeoutSeconds);
            }
            if (toDisable.Count > 0)
                _logger($"[AxDB] {tableName}: columnstore index(es) disabled for the bulk insert, rebuilt afterwards: {string.Join(", ", toDisable)} " +
                        "(SQL Server bug: bulk insert into a table with a nonclustered columnstore index and a SYSROWVERSION index fails with error 3624)");
        }

        /// <summary>
        /// <see cref="DisableColumnstoreForBulkLoadAsync"/> for the INCREMENTAL route, whose deletes
        /// and bulk insert run in ONE transaction: marker and DISABLE are part of that transaction,
        /// so a rollback (also the one SQL Server does when the bug kills the session) re-enables
        /// the index by itself. Returns the indexes to pass to
        /// <see cref="RebuildColumnstoreInTransactionAsync"/> after the bulk insert.
        /// </summary>
        public async Task<List<string>> DisableColumnstoreInTransactionAsync(string tableName, SqlConnection connection,
            SqlTransaction transaction, CancellationToken cancellationToken)
        {
            var toRebuild = new List<StreamIndex>();
            await DisableColumnstoreForBulkLoadAsync(tableName, connection, toRebuild, cancellationToken, transaction);
            return toRebuild.Select(i => i.Name).ToList();
        }

        /// <summary>
        /// Rebuilds the columnstore indexes of <see cref="DisableColumnstoreInTransactionAsync"/>
        /// inside the same transaction and drops their markers. An error propagates - the caller
        /// rolls back, which also undoes the DISABLE.
        /// </summary>
        public async Task RebuildColumnstoreInTransactionAsync(string tableName, IReadOnlyCollection<string> indexNames,
            SqlConnection connection, SqlTransaction transaction)
        {
            if (indexNames.Count == 0)
                return;

            var sw = Stopwatch.StartNew();
            foreach (var name in indexNames)
            {
                var indexSw = Stopwatch.StartNew();
                string sql = StreamIndexSql.Rebuild(tableName, name);
                await ExecuteNonQueryAsync(sql, connection, transaction, CancellationToken.None, StreamIndexSql.RebuildCommandTimeoutSeconds);
                _logger($"[AxDB SQL] {sql}   ({indexSw.Elapsed.TotalSeconds:F2}s)");
                await ExecuteNonQueryAsync(StreamIndexSql.DropMarker(tableName, name), connection, transaction, CancellationToken.None, TriggerCommandTimeoutSeconds);
            }
            _logger($"[AxDB] {tableName}: rebuilt {indexNames.Count} columnstore index(es) in {sw.Elapsed.TotalSeconds:F2}s");
        }

        /// <summary>
        /// Rebuilds the columnstore indexes <see cref="DisableColumnstoreForBulkLoadAsync"/>
        /// disabled, after a FAILED or cancelled in-memory bulk insert: on a fresh connection (the
        /// bug kills the session; a cancelled bulk copy can leave the connection unusable), without
        /// the cancellation token. Never throws - the original error stays what the table reports;
        /// an index that still fails keeps its marker and is rebuilt by the next load of the table.
        /// </summary>
        private async Task RebuildColumnstoreAfterFailureAsync(string tableName, List<StreamIndex> toRebuild)
        {
            if (toRebuild.Count == 0)
                return;

            _logger($"[AxDB] {tableName}: rebuilding {toRebuild.Count} disabled columnstore index(es) after cancel/failure");
            try
            {
                using var fresh = new SqlConnection(_connectionString);
                await fresh.OpenAsync(CancellationToken.None);
                await RebuildIndexesAsync(tableName, toRebuild, fresh, new StreamInsertResult());
            }
            catch (Exception ex)
            {
                _logger($"[AxDB] ERROR: {tableName}: columnstore index rebuild after the failure failed ({ex.Message}) - use Rebuild Indexes " +
                        $"(command line: rebuild-indexes): {string.Join(", ", toRebuild.Select(i => i.Name))}");
            }
            toRebuild.Clear();
        }

        /// <summary>
        /// ALTER TABLE ... ENABLE TRIGGER ALL without the cancellation token, on
        /// <paramref name="connection"/> or - when a fatal error closed that session - on a fresh one.
        /// </summary>
        private async Task EnableTriggersAfterFailureAsync(string tableName, SqlConnection connection)
        {
            string sql = $"ALTER TABLE [{tableName}] ENABLE TRIGGER ALL";
            if (connection.State == ConnectionState.Open)
            {
                await ExecuteNonQueryAsync(sql, connection, null, CancellationToken.None, TriggerCommandTimeoutSeconds);
                return;
            }

            using var fresh = new SqlConnection(_connectionString);
            await fresh.OpenAsync(CancellationToken.None);
            await ExecuteNonQueryAsync(sql, fresh, null, CancellationToken.None, TriggerCommandTimeoutSeconds);
        }

        /// <summary>
        /// ALTER INDEX ... REBUILD for each index, one after the other, without the cancellation
        /// token (generous timeout), then its DBSyncTool marker is dropped (kept when the rebuild
        /// fails, so the next STREAM run rebuilds it). A connection lost on the way is replaced and the index
        /// retried once; any other error is collected (message names the index and how to repair it)
        /// and the remaining indexes are still rebuilt.
        /// </summary>
        private async Task<List<string>> RebuildIndexesAsync(string tableName, List<StreamIndex> indexes,
            SqlConnection connection, StreamInsertResult result)
        {
            var failures = new List<string>();
            var sw = Stopwatch.StartNew();
            var current = connection;
            SqlConnection? replacement = null;

            try
            {
                foreach (var index in indexes)
                {
                    for (int attempt = 1; ; attempt++)
                    {
                        try
                        {
                            await RebuildIndexAsync(tableName, index.Name, current, StreamIndexSql.RebuildCommandTimeoutSeconds,
                                logDuration: true, CancellationToken.None);
                            result.IndexesRebuilt++;
                            try
                            {
                                await ExecuteNonQueryAsync(StreamIndexSql.DropMarker(tableName, index.Name), current, null, CancellationToken.None, TriggerCommandTimeoutSeconds);
                            }
                            catch (Exception markerEx)
                            {
                                // Harmless: the index is enabled; the next STREAM run removes the stale marker
                                _logger($"[AxDB] WARNING: {tableName}: index {index.Name} rebuilt, but its marker could not be removed: {markerEx.Message}");
                            }
                            break;
                        }
                        catch (Exception ex) when (attempt == 1 && current.State != ConnectionState.Open)
                        {
                            _logger($"[AxDB] {tableName}: connection lost during index rebuild ({ex.Message}) - retrying on a new connection");
                            replacement?.Dispose();
                            replacement = new SqlConnection(_connectionString);
                            await replacement.OpenAsync(CancellationToken.None);
                            current = replacement;
                        }
                        catch (Exception ex)
                        {
                            string fix = index.IsUnique && !string.IsNullOrEmpty(index.KeyColumns)
                                ? $"find the duplicates with: {StreamIndexSql.DuplicateCheck(tableName, index.KeyColumns)} ; remove them, then use Rebuild Indexes (command line: rebuild-indexes)"
                                : "fix the cause, then use Rebuild Indexes (command line: rebuild-indexes)";
                            string message = $"Index {StreamIndexSql.Quote(index.Name)} on {tableName} could not be rebuilt after the load and stays DISABLED " +
                                             $"({(ex is SqlException se ? $"SqlException {se.Number}: " : "")}{ex.Message.Trim()}) - {fix}";
                            failures.Add(message);
                            _logger($"[AxDB] ERROR: {message}");
                            break;
                        }
                    }
                }
            }
            finally
            {
                replacement?.Dispose();
            }

            sw.Stop();
            result.RebuildSeconds = sw.Elapsed.TotalSeconds;
            _logger($"[AxDB] {tableName}: rebuilt {result.IndexesRebuilt} of {indexes.Count} nonclustered index(es) in {sw.Elapsed.TotalSeconds:F2}s" +
                    (failures.Count > 0 ? $" - {failures.Count} FAILED" : ""));
            return failures;
        }

        /// <summary>
        /// Inserts data into a table using SqlBulkCopy
        /// Handles deletes, trigger disabling, bulk insert, trigger enabling, and sequence update
        /// </summary>
        public async Task<int> InsertDataAsync(TableInfo tableInfo, CancellationToken cancellationToken)
        {
            // When UseTruncate is set and Tier2 has 0 rows, just truncate the AxDB table
            if ((tableInfo.CachedData == null || tableInfo.CachedData.Rows.Count == 0) && tableInfo.UseTruncate)
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync(cancellationToken);
                _logger($"[AxDB] {tableInfo.TableName}: Tier2 empty, truncating AxDB table");
                await TruncateWithFallbackAsync(tableInfo.TableName, conn, null, cancellationToken);
                return 0;
            }

            if (tableInfo.CachedData == null || tableInfo.CachedData.Rows.Count == 0)
                return 0;

            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);

            DataTable? filteredDataToDispose = null;  // Track filtered DataTable for disposal - declared outside try for catch block access
            var disabledIndexes = new List<string>();  // Indexes this load turned off - must be rebuilt in every exit path
            bool tableEmptied = false;                 // True once the table has been truncated/emptied
            var columnstoreToRebuild = new List<StreamIndex>();  // disabled for the bulk insert (SQL Server bug), rebuilt in every outcome

            try
            {
                _logger($"[AxDB] Starting insert for table {tableInfo.TableName} ({tableInfo.CachedData.Rows.Count} rows)");

                // Determine if we should use delta comparison
                bool shouldCompare = ShouldUseComparison(tableInfo);

                ComparisonResult? comparison = null;
                DataTable dataToInsert = tableInfo.CachedData;
                HashSet<long> recIdsToDelete = new HashSet<long>();

                if (shouldCompare)
                {
                    var compareStopwatch = Stopwatch.StartNew();

                    // Get comparison context (intersection of Tier2 and AxDB columns)
                    var axDbColumns = await GetAxDbComparisonColumnsAsync(
                        tableInfo.TableName, connection, null, cancellationToken);
                    var context = BuildComparisonContext(tableInfo.CachedData, axDbColumns);

                    if (!context.CanCompare)
                    {
                        _logger($"[AxDB] {tableInfo.TableName}: RECVERSION not in both databases, using full sync");
                        shouldCompare = false;
                    }
                    else
                    {
                        // Log comparison mode
                        string mode = context.IsFallbackMode
                            ? "RECVERSION only (RECVERSION=1 excluded)"
                            : $"RECVERSION + {(context.HasCreatedDateTime ? "CREATEDDATETIME " : "")}{(context.HasModifiedDateTime ? "MODIFIEDDATETIME" : "")}".Trim();
                        _logger($"[AxDB] {tableInfo.TableName}: Comparison mode: {mode}");

                        // Fetch version map from AxDB
                        long minRecId = GetMinRecId(tableInfo.CachedData);
                        var axDbVersions = await GetAxDbVersionMapAsync(
                            tableInfo.TableName, minRecId, context, connection, null, cancellationToken);

                        // Compare records
                        comparison = CompareRecords(tableInfo.CachedData, axDbVersions, context, tableInfo.StoredMaxRecId);

                        compareStopwatch.Stop();
                        tableInfo.CompareTimeSeconds = (decimal)compareStopwatch.Elapsed.TotalSeconds;
                        tableInfo.ComparisonUsed = true;
                        tableInfo.UnchangedCount = comparison.UnchangedRecIds.Count;
                        tableInfo.ModifiedCount = comparison.ModifiedRecIds.Count;
                        tableInfo.NewInTier2Count = comparison.NewRecIds.Count;
                        tableInfo.DeletedFromAxDbCount = comparison.DeletedRecIds.Count;

                        _logger($"[AxDB] Compared {tableInfo.TableName}: {comparison.UnchangedRecIds.Count:N0} unchanged, " +
                               $"{comparison.ModifiedRecIds.Count:N0} modified, {comparison.NewRecIds.Count:N0} new, " +
                               $"{comparison.DeletedRecIds.Count:N0} deleted in {tableInfo.CompareTimeSeconds:F2}s");

                        // Check if anything needs to be done
                        if (comparison.ModifiedRecIds.Count == 0 &&
                            comparison.NewRecIds.Count == 0 &&
                            comparison.DeletedRecIds.Count == 0)
                        {
                            _logger($"[AxDB] {tableInfo.TableName}: All records unchanged, skipping delete/insert");
                            tableInfo.DeleteTimeSeconds = 0;
                            tableInfo.InsertTimeSeconds = 0;

                            // Still update sequence with gap
                            await UpdateSequenceAsync(tableInfo, connection, null, cancellationToken);

                            return 0;
                        }

                        // Prepare for delete and insert
                        recIdsToDelete = new HashSet<long>(comparison.ModifiedRecIds);
                        recIdsToDelete.UnionWith(comparison.DeletedRecIds);

                        var recIdsToInsert = new HashSet<long>(comparison.ModifiedRecIds);
                        recIdsToInsert.UnionWith(comparison.NewRecIds);

                        filteredDataToDispose = FilterDataTableByRecIds(tableInfo.CachedData, recIdsToInsert);
                        dataToInsert = filteredDataToDispose;

                        _logger($"[AxDB] {tableInfo.TableName}: Will delete {recIdsToDelete.Count:N0}, insert {dataToInsert.Rows.Count:N0}");

                        // OPTIMIZATION: If too many changes, use TRUNCATE instead of delta DELETE
                        // Calculate change percentage based on total fetched records
                        long totalChanged = comparison.ModifiedRecIds.Count + comparison.NewRecIds.Count + comparison.DeletedRecIds.Count;
                        double changePercent = tableInfo.CachedData.Rows.Count > 0
                            ? (double)totalChanged / tableInfo.CachedData.Rows.Count * 100
                            : 0;

                        // Get truncate threshold from table (set by orchestrator from config)
                        double truncateThreshold = tableInfo.TruncateThresholdPercent > 0
                            ? tableInfo.TruncateThresholdPercent
                            : 40.0; // Default fallback

                        if (changePercent >= truncateThreshold)
                        {
                            _logger($"[AxDB] {tableInfo.TableName}: Change percentage {changePercent:F1}% >= threshold {truncateThreshold}%, switching to TRUNCATE mode");

                            // Switch to full table mode - clear comparison flag and use all data
                            shouldCompare = false;
                            comparison = null;
                            recIdsToDelete.Clear();
                            dataToInsert = tableInfo.CachedData;  // Use full dataset
                            filteredDataToDispose?.Dispose();  // Dispose filtered copy since we're not using it
                            filteredDataToDispose = null;
                        }
                    }
                }

                // Additional check: If copying entire table, delete records below MinRecId
                // This handles the case where AxDB has old records with RecIds below Tier2 range
                bool shouldDeleteBelowMinRecId = false;
                if (shouldCompare && comparison != null &&
                    tableInfo.Tier2RowCount > 0 &&
                    tableInfo.RecordsToCopy > 0 &&
                    tableInfo.Tier2RowCount <= tableInfo.RecordsToCopy)
                {
                    shouldDeleteBelowMinRecId = true;
                }

                // Step 1: Disable triggers (BEFORE any DELETE or INSERT operations)
                string disableTriggersSql = $"ALTER TABLE [{tableInfo.TableName}] DISABLE TRIGGER ALL";
                _logger($"[AxDB SQL] {disableTriggersSql}");
                await ExecuteNonQueryAsync(disableTriggersSql, connection, null, cancellationToken, TriggerCommandTimeoutSeconds);

                // Step 2: Delete existing records
                var deleteStopwatch = Stopwatch.StartNew();

                if (shouldCompare && comparison != null)
                {
                    // If copying entire table, first delete records below MinRecId
                    if (shouldDeleteBelowMinRecId)
                    {
                        long minRecId = GetMinRecId(tableInfo.CachedData);
                        await DeleteBelowMinRecIdAsync(tableInfo.TableName, minRecId, connection, null, cancellationToken);
                    }

                    // Delta delete: only modified + deleted RecIds
                    await DeleteByRecIdListAsync(tableInfo.TableName, recIdsToDelete, connection, null, cancellationToken);
                }
                else
                {
                    // Full delete: current behavior based on strategy. A TRUNCATE (or its DELETE
                    // fallback) leaves the table empty, which is what unlocks the fast load below.
                    tableEmptied = await DeleteExistingRecordsAsync(tableInfo, connection, null, cancellationToken);
                }

                deleteStopwatch.Stop();
                tableInfo.DeleteTimeSeconds = (decimal)deleteStopwatch.Elapsed.TotalSeconds;

                // Step 3: Bulk insert data
                _logger($"[AxDB] Bulk inserting {dataToInsert.Rows.Count} rows into {tableInfo.TableName}");
                var insertStopwatch = Stopwatch.StartNew();

                if (dataToInsert.Rows.Count > 0)
                {
                    if (tableEmptied)
                    {
                        disabledIndexes = await DisableIndexesForLoadAsync(
                            tableInfo, dataToInsert.Rows.Count, connection, cancellationToken);
                    }

                    // After DisableIndexesForLoadAsync: when that already disabled the rowversion
                    // index, the columnstore guard has nothing left to do
                    await DisableColumnstoreForBulkLoadAsync(tableInfo.TableName, connection, columnstoreToRebuild, cancellationToken);

                    await BulkInsertAsync(dataToInsert, tableInfo.TableName, tableEmptied, connection, cancellationToken);

                    if (columnstoreToRebuild.Count > 0)
                    {
                        var rebuildFailures = await RebuildIndexesAsync(tableInfo.TableName, columnstoreToRebuild, connection, new StreamInsertResult());
                        columnstoreToRebuild.Clear();
                        if (rebuildFailures.Count > 0)
                            throw new IndexRebuildException(string.Join(" | ", rebuildFailures), null);
                    }
                }

                insertStopwatch.Stop();
                tableInfo.InsertTimeSeconds = (decimal)insertStopwatch.Elapsed.TotalSeconds;

                // Rebuild before the sequence update: UpdateSequenceAsync reads MAX(RecId), which
                // needs the RecId index back to be quick
                await RebuildIndexesAsync(tableInfo.TableName, disabledIndexes, connection, cancellationToken);
                disabledIndexes = new List<string>();

                // Step 4: Enable triggers (always, even if errors occur)
                string enableTriggersSql = $"ALTER TABLE [{tableInfo.TableName}] ENABLE TRIGGER ALL";
                _logger($"[AxDB SQL] {enableTriggersSql}");
                await ExecuteNonQueryAsync(enableTriggersSql, connection, null, cancellationToken, TriggerCommandTimeoutSeconds);

                // Step 5: Update sequence
                await UpdateSequenceAsync(tableInfo, connection, null, cancellationToken);

                int rowCount = dataToInsert.Rows.Count;

                // Dispose filtered DataTable if we created one
                filteredDataToDispose?.Dispose();

                return rowCount;
            }
            catch
            {
                // Put the indexes back first - a half-loaded table with disabled unique indexes
                // is far worse than a half-loaded table
                await TryRebuildAfterFailureAsync(tableInfo.TableName, disabledIndexes, connection);
                await RebuildColumnstoreAfterFailureAsync(tableInfo.TableName, columnstoreToRebuild);

                // Always try to re-enable triggers on error. Use CancellationToken.None so this
                // still runs when the operation was cancelled, but keep a finite timeout so it
                // cannot hang the worker. A fatal error (e.g. the columnstore bug) closes the
                // session - then a fresh connection is used.
                try
                {
                    await EnableTriggersAfterFailureAsync(tableInfo.TableName, connection);
                }
                catch
                {
                    // Ignore errors when re-enabling triggers
                }

                // Dispose filtered DataTable even on error
                filteredDataToDispose?.Dispose();

                throw;
            }
        }

        /// <summary>What <see cref="CompareControlDataAsync"/> found.</summary>
        public sealed class DeltaPlan
        {
            public required ComparisonResult Comparison { get; init; }
            /// <summary>Lowest RecId of the Tier2 row set (the comparison covers AxDB rows from here up).</summary>
            public long MinRecId { get; init; }
        }

        /// <summary>
        /// Comparison-first route: the delta comparison of <see cref="InsertDataAsync"/>, run on
        /// the comparison columns alone (<paramref name="controlData"/>: RECID, RECVERSION and,
        /// where present, CREATEDDATETIME / MODIFIEDDATETIME) instead of on the fully fetched
        /// rows. Same helpers, same rules, so the same rows come out as unchanged / modified /
        /// new / deleted. Returns null when RECVERSION is not in both databases (no comparison
        /// possible - the caller falls back to the full fetch).
        /// Sets the comparison counters and CompareTimeSeconds of <paramref name="tableInfo"/>.
        /// </summary>
        public async Task<DeltaPlan?> CompareControlDataAsync(TableInfo tableInfo, DataTable controlData, CancellationToken cancellationToken)
        {
            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);

            var compareStopwatch = Stopwatch.StartNew();

            var axDbColumns = await GetAxDbComparisonColumnsAsync(tableInfo.TableName, connection, null, cancellationToken);
            var context = BuildComparisonContext(controlData, axDbColumns);
            if (!context.CanCompare)
            {
                _logger($"[AxDB] {tableInfo.TableName}: RECVERSION not in both databases, using full sync");
                return null;
            }

            string mode = context.IsFallbackMode
                ? "RECVERSION only (RECVERSION=1 excluded)"
                : $"RECVERSION + {(context.HasCreatedDateTime ? "CREATEDDATETIME " : "")}{(context.HasModifiedDateTime ? "MODIFIEDDATETIME" : "")}".Trim();
            _logger($"[AxDB] {tableInfo.TableName}: Comparison mode: {mode}");

            long minRecId = GetMinRecId(controlData);
            var axDbVersions = await GetAxDbVersionMapAsync(tableInfo.TableName, minRecId, context, connection, null, cancellationToken);
            var comparison = CompareRecords(controlData, axDbVersions, context, tableInfo.StoredMaxRecId);

            compareStopwatch.Stop();
            tableInfo.CompareTimeSeconds += (decimal)compareStopwatch.Elapsed.TotalSeconds;
            tableInfo.ComparisonUsed = true;
            tableInfo.UnchangedCount = comparison.UnchangedRecIds.Count;
            tableInfo.ModifiedCount = comparison.ModifiedRecIds.Count;
            tableInfo.NewInTier2Count = comparison.NewRecIds.Count;
            tableInfo.DeletedFromAxDbCount = comparison.DeletedRecIds.Count;

            _logger($"[AxDB] Compared {tableInfo.TableName}: {comparison.UnchangedRecIds.Count:N0} unchanged, " +
                    $"{comparison.ModifiedRecIds.Count:N0} modified, {comparison.NewRecIds.Count:N0} new, " +
                    $"{comparison.DeletedRecIds.Count:N0} deleted in {compareStopwatch.Elapsed.TotalSeconds:F2}s");

            return new DeltaPlan { Comparison = comparison, MinRecId = minRecId };
        }

        /// <summary>
        /// Comparison-first route, nothing changed: only the sequence is moved, exactly as
        /// <see cref="InsertDataAsync"/> does when its comparison finds every record unchanged.
        /// </summary>
        public async Task UpdateSequenceOnlyAsync(TableInfo tableInfo, CancellationToken cancellationToken)
        {
            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            await UpdateSequenceAsync(tableInfo, connection, null, cancellationToken);
        }

        /// <summary>
        /// Comparison-first route: writes the delta to AxDB - the delete and insert steps of
        /// <see cref="InsertDataAsync"/>'s comparison branch, in the same order: disable triggers →
        /// (whole-table copy) delete below the lowest Tier2 RecId → delete the modified and
        /// deleted RecIds → bulk insert the modified and new rows → enable triggers → sequence.
        /// The table is not emptied, so no index is disabled and the insert uses the normal
        /// batches. Sets DeleteTimeSeconds and InsertTimeSeconds; returns the rows inserted.
        /// </summary>
        public async Task<int> ApplyDeltaAsync(
            TableInfo tableInfo,
            long minRecId,
            bool deleteBelowMinRecId,
            IReadOnlyCollection<long> recIdsToDelete,
            DataTable? rowsToInsert,
            CancellationToken cancellationToken)
        {
            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);

            var columnstoreToRebuild = new List<StreamIndex>();  // disabled for the bulk insert (SQL Server bug), rebuilt in every outcome
            int rowCount = rowsToInsert?.Rows.Count ?? 0;

            try
            {
                _logger($"[AxDB] {tableInfo.TableName}: Will delete {recIdsToDelete.Count:N0}, insert {rowCount:N0}");

                string disableTriggersSql = $"ALTER TABLE [{tableInfo.TableName}] DISABLE TRIGGER ALL";
                _logger($"[AxDB SQL] {disableTriggersSql}");
                await ExecuteNonQueryAsync(disableTriggersSql, connection, null, cancellationToken, TriggerCommandTimeoutSeconds);

                var deleteStopwatch = Stopwatch.StartNew();
                if (deleteBelowMinRecId)
                    await DeleteBelowMinRecIdAsync(tableInfo.TableName, minRecId, connection, null, cancellationToken);
                await DeleteByRecIdListAsync(tableInfo.TableName, recIdsToDelete, connection, null, cancellationToken);
                deleteStopwatch.Stop();
                tableInfo.DeleteTimeSeconds = (decimal)deleteStopwatch.Elapsed.TotalSeconds;

                _logger($"[AxDB] Bulk inserting {rowCount} rows into {tableInfo.TableName}");
                var insertStopwatch = Stopwatch.StartNew();
                if (rowCount > 0)
                {
                    await DisableColumnstoreForBulkLoadAsync(tableInfo.TableName, connection, columnstoreToRebuild, cancellationToken);
                    await BulkInsertAsync(rowsToInsert!, tableInfo.TableName, false, connection, cancellationToken);

                    if (columnstoreToRebuild.Count > 0)
                    {
                        var rebuildFailures = await RebuildIndexesAsync(tableInfo.TableName, columnstoreToRebuild, connection, new StreamInsertResult());
                        columnstoreToRebuild.Clear();
                        if (rebuildFailures.Count > 0)
                            throw new IndexRebuildException(string.Join(" | ", rebuildFailures), null);
                    }
                }
                insertStopwatch.Stop();
                tableInfo.InsertTimeSeconds = (decimal)insertStopwatch.Elapsed.TotalSeconds;

                string enableTriggersSql = $"ALTER TABLE [{tableInfo.TableName}] ENABLE TRIGGER ALL";
                _logger($"[AxDB SQL] {enableTriggersSql}");
                await ExecuteNonQueryAsync(enableTriggersSql, connection, null, cancellationToken, TriggerCommandTimeoutSeconds);

                await UpdateSequenceAsync(tableInfo, connection, null, cancellationToken);
                return rowCount;
            }
            catch
            {
                await RebuildColumnstoreAfterFailureAsync(tableInfo.TableName, columnstoreToRebuild);
                try
                {
                    await EnableTriggersAfterFailureAsync(tableInfo.TableName, connection);
                }
                catch
                {
                    // Ignore errors when re-enabling triggers
                }
                throw;
            }
        }

        /// <summary>
        /// Clears the rows this copy is about to replace. Returns true when the table was left
        /// completely empty (TRUNCATE, or its DELETE fallback), which lets the caller load it
        /// with TABLOCK in a single minimally logged batch.
        /// </summary>
        private async Task<bool> DeleteExistingRecordsAsync(TableInfo tableInfo, SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken)
        {
            if (tableInfo.CachedData == null || tableInfo.CachedData.Rows.Count == 0)
                return false;

            // Optimization: If Tier2 has fewer rows than we're configured to copy, use TRUNCATE
            // This means we're copying the entire source table, so TRUNCATE is much faster than DELETE
            if (tableInfo.Tier2RowCount > 0 &&
                tableInfo.RecordsToCopy > 0 &&
                tableInfo.Tier2RowCount <= tableInfo.RecordsToCopy &&
                !tableInfo.UseTruncate)
            {
                _logger($"[AxDB] Optimization: Tier2 has {tableInfo.Tier2RowCount} rows, copying {tableInfo.RecordsToCopy} - using TRUNCATE instead of DELETE");
                await TruncateWithFallbackAsync(tableInfo.TableName, connection, transaction, cancellationToken);
                return true;
            }

            // If UseTruncate flag is set, always truncate
            if (tableInfo.UseTruncate)
            {
                await TruncateWithFallbackAsync(tableInfo.TableName, connection, transaction, cancellationToken);
                return true;
            }

            // Apply cleanup rules based on strategy type
            switch (tableInfo.StrategyType)
            {
                case CopyStrategyType.RecId:
                case CopyStrategyType.Sql:
                    // RecId/Sql: DELETE WHERE RecId >= @MinRecId - rows below MinRecId survive,
                    // so the table is not empty afterwards
                    await DeleteByRecIdAsync(tableInfo, connection, transaction, cancellationToken);
                    return false;

                default:
                    throw new Exception($"Unsupported strategy type: {tableInfo.StrategyType}");
            }
        }

        /// <summary>
        /// Attempts TRUNCATE TABLE, falls back to DELETE FROM if the table is referenced by views or foreign keys
        /// </summary>
        private async Task TruncateWithFallbackAsync(string tableName, SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken)
        {
            string truncateQuery = $"TRUNCATE TABLE [{tableName}]";
            _logger($"[AxDB SQL] {truncateQuery}");

            try
            {
                using var command = new SqlCommand(truncateQuery, connection, transaction);
                command.CommandTimeout = _connectionSettings.CommandTimeout;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (SqlException ex) when (ex.Number == 4712 || ex.Number == 3732 || ex.Message.Contains("Cannot TRUNCATE TABLE"))
            {
                _logger($"[AxDB] TRUNCATE failed for {tableName} (referenced by another object), falling back to DELETE");
                string deleteQuery = $"DELETE FROM [{tableName}]";
                _logger($"[AxDB SQL] {deleteQuery}");

                using var deleteCommand = new SqlCommand(deleteQuery, connection, transaction);
                deleteCommand.CommandTimeout = _connectionSettings.CommandTimeout;
                await deleteCommand.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        private async Task DeleteByRecIdAsync(TableInfo tableInfo, SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken)
        {
            long minRecId = GetMinRecId(tableInfo.CachedData!);
            string deleteQuery = $"DELETE FROM [{tableInfo.TableName}] WHERE RecId >= @MinRecId";
            _logger($"[AxDB SQL] Deleting by RecId: {deleteQuery} (MinRecId={minRecId})");

            using var command = new SqlCommand(deleteQuery, connection, transaction);
            command.Parameters.AddWithValue("@MinRecId", minRecId);
            command.CommandTimeout = _connectionSettings.CommandTimeout;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }


        /// <summary>
        /// Updates the sequence for a table if needed
        /// </summary>
        private async Task UpdateSequenceAsync(TableInfo tableInfo, SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken)
        {
            // Get max RecId from the table
            string maxRecIdQuery = $"SELECT MAX(RecId) FROM [{tableInfo.TableName}]";
            using var command1 = new SqlCommand(maxRecIdQuery, connection, transaction);
            command1.CommandTimeout = _connectionSettings.CommandTimeout;
            var maxRecIdResult = await command1.ExecuteScalarAsync(cancellationToken);

            if (maxRecIdResult == null || maxRecIdResult == DBNull.Value)
            {
                _logger($"[AxDB] {tableInfo.TableName}: No records found, skipping sequence update");
                return;
            }

            long maxRecId = Convert.ToInt64(maxRecIdResult);

            // Get current sequence value (use AxDB TableId for local sequences)
            string sequenceName = $"SEQ_{tableInfo.AxDbTableId}";
            string currentSeqQuery = "SELECT CAST(current_value AS BIGINT) FROM sys.sequences WHERE name = @SequenceName";

            using var command2 = new SqlCommand(currentSeqQuery, connection, transaction);
            command2.Parameters.AddWithValue("@SequenceName", sequenceName);
            command2.CommandTimeout = _connectionSettings.CommandTimeout;
            var currentSeqResult = await command2.ExecuteScalarAsync(cancellationToken);

            if (currentSeqResult == null || currentSeqResult == DBNull.Value)
            {
                _logger($"[AxDB] {tableInfo.TableName}: Sequence {sequenceName} not found in sys.sequences (AxDbTableId={tableInfo.AxDbTableId}), skipping sequence update");
                return;
            }

            long currentSeq = Convert.ToInt64(currentSeqResult);

            // Calculate new sequence value with gap
            long newSeq = Math.Max(maxRecId, currentSeq) + SEQUENCE_GAP;

            string updateSeqQuery = $"ALTER SEQUENCE [{sequenceName}] RESTART WITH {newSeq}";
            _logger($"[AxDB SQL] {updateSeqQuery}");

            using var command3 = new SqlCommand(updateSeqQuery, connection, transaction);
            command3.CommandTimeout = _connectionSettings.CommandTimeout;
            await command3.ExecuteNonQueryAsync(cancellationToken);
        }

        /// <summary>
        /// Executes a non-query command
        /// </summary>
        private async Task ExecuteNonQueryAsync(string query, SqlConnection connection, SqlTransaction? transaction,
            CancellationToken cancellationToken, int? commandTimeoutOverride = null)
        {
            using var command = new SqlCommand(query, connection, transaction);
            command.CommandTimeout = commandTimeoutOverride ?? _connectionSettings.CommandTimeout;

            // Register the token to physically abort the in-flight command (e.g. a DDL ALTER
            // blocked on a schema lock) so Stop can interrupt it and the worker can exit.
            using (cancellationToken.Register(() => { try { command.Cancel(); } catch { /* best-effort */ } }))
            {
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        /// <summary>
        /// Loads entire SQLDICTIONARY into memory cache for fast lookups
        /// This dramatically reduces query count from ~4000 to 1 during PrepareTableList
        /// </summary>
        public async Task<SqlDictionaryCache> LoadSqlDictionaryCacheAsync(string? specificTableName = null)
        {
            // Build query with optional table name filter
            // NOTE: We must filter by TableID, not by name, because the name column contains
            // table names when FIELDID=0 and field names when FIELDID<>0
            string tableFilter = !string.IsNullOrWhiteSpace(specificTableName)
                ? "WHERE TableID = (SELECT TableID FROM SQLDICTIONARY WHERE UPPER(name) = @TableName AND FIELDID = 0)"
                : "";

            string query = $@"
                SELECT name, TableID, FIELDID, SQLName
                FROM SQLDICTIONARY
                {tableFilter}
                ORDER BY TableID, FIELDID";

            _logger("[AxDB] Loading SQLDICTIONARY cache...");
            _logger($"[AxDB SQL] {query}");

            var cache = new SqlDictionaryCache();

            using var connection = new SqlConnection(_connectionString);
            using var command = new SqlCommand(query, connection);
            command.CommandTimeout = _connectionSettings.CommandTimeout;

            // Add parameter if filtering by specific table
            if (!string.IsNullOrWhiteSpace(specificTableName))
            {
                command.Parameters.AddWithValue("@TableName", specificTableName);
            }

            await connection.OpenAsync();
            using var reader = await command.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                string name = reader.GetString(0);
                int tableId = reader.GetInt32(1);
                int fieldId = reader.GetInt32(2);
                string sqlName = reader.GetString(3);

                if (fieldId == 0)
                {
                    // This is a table entry
                    cache.TableNameToId[name.ToUpper()] = tableId;
                }
                else
                {
                    // This is a field entry
                    if (!cache.TableIdToFields.ContainsKey(tableId))
                    {
                        cache.TableIdToFields[tableId] = new List<string>();
                    }
                    cache.TableIdToFields[tableId].Add(sqlName);
                }
            }

            _logger($"[AxDB] Loaded SQLDICTIONARY cache: {cache.GetStats()}");

            return cache;
        }

        /// <summary>
        /// Check if DataTable has a column (case-insensitive)
        /// </summary>
        private bool HasColumn(DataTable table, string columnName)
        {
            foreach (DataColumn col in table.Columns)
            {
                if (col.ColumnName.Equals(columnName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Get column name with correct case from DataTable
        /// </summary>
        private string? GetColumnName(DataTable table, string columnName)
        {
            foreach (DataColumn col in table.Columns)
            {
                if (col.ColumnName.Equals(columnName, StringComparison.OrdinalIgnoreCase))
                    return col.ColumnName;
            }
            return null;
        }

        /// <summary>
        /// Query AxDB to determine which comparison columns exist
        /// </summary>
        private async Task<HashSet<string>> GetAxDbComparisonColumnsAsync(
            string tableName,
            SqlConnection connection,
            SqlTransaction? transaction,
            CancellationToken cancellationToken)
        {
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string query = @"
                SELECT COLUMN_NAME
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_NAME = @TableName
                  AND UPPER(COLUMN_NAME) IN ('RECVERSION', 'CREATEDDATETIME', 'MODIFIEDDATETIME')";

            using var command = new SqlCommand(query, connection, transaction);
            command.Parameters.AddWithValue("@TableName", tableName);
            command.CommandTimeout = _connectionSettings.CommandTimeout;

            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                columns.Add(reader.GetString(0));
            }

            return columns;
        }

        /// <summary>
        /// Build comparison context from Tier2 data and AxDB columns
        /// </summary>
        private ComparisonContext BuildComparisonContext(DataTable tier2Data, HashSet<string> axDbColumns)
        {
            var context = new ComparisonContext();

            // Check intersection for each comparison field
            context.HasRecVersion = HasColumn(tier2Data, "RECVERSION") &&
                                    axDbColumns.Contains("RECVERSION");

            context.HasCreatedDateTime = HasColumn(tier2Data, "CREATEDDATETIME") &&
                                          axDbColumns.Contains("CREATEDDATETIME");

            context.HasModifiedDateTime = HasColumn(tier2Data, "MODIFIEDDATETIME") &&
                                           axDbColumns.Contains("MODIFIEDDATETIME");

            return context;
        }

        /// <summary>
        /// Determines if delta comparison should be used for this table
        /// </summary>
        private bool ShouldUseComparison(TableInfo tableInfo)
        {
            // Skip if truncating (no point comparing)
            if (tableInfo.UseTruncate)
                return false;

            // Skip if no data
            if (tableInfo.CachedData == null || tableInfo.CachedData.Rows.Count == 0)
                return false;

            // Skip if RECVERSION column not present
            if (!HasColumn(tableInfo.CachedData, "RECVERSION"))
            {
                _logger($"[AxDB] {tableInfo.TableName}: RECVERSION not found, using full sync");
                return false;
            }

            return true;
        }

        /// <summary>
        /// Fetch RecId and comparison fields from AxDB
        /// </summary>
        private async Task<Dictionary<long, AxDbRecordVersion>> GetAxDbVersionMapAsync(
            string tableName,
            long minRecId,
            ComparisonContext context,
            SqlConnection connection,
            SqlTransaction? transaction,
            CancellationToken cancellationToken)
        {
            var result = new Dictionary<long, AxDbRecordVersion>();

            // Build column list based on context
            var columns = new List<string> { "RecId", "RECVERSION" };
            if (context.HasCreatedDateTime)
                columns.Add("CREATEDDATETIME");
            if (context.HasModifiedDateTime)
                columns.Add("MODIFIEDDATETIME");

            string columnList = string.Join(", ", columns);
            string query = $"SELECT {columnList} FROM [{tableName}] WHERE RecId >= @MinRecId";

            _logger($"[AxDB SQL] Fetching version map: {query} (MinRecId={minRecId})");

            using var command = new SqlCommand(query, connection, transaction);
            command.Parameters.AddWithValue("@MinRecId", minRecId);
            command.CommandTimeout = _connectionSettings.CommandTimeout;

            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                long recId = reader.GetInt64(0);
                var versionInfo = new AxDbRecordVersion
                {
                    RecVersion = reader.GetInt32(1),
                    CreatedDateTime = context.HasCreatedDateTime ? reader.GetValue(2) : null,
                    ModifiedDateTime = context.HasModifiedDateTime
                        ? reader.GetValue(context.HasCreatedDateTime ? 3 : 2)
                        : null
                };
                result[recId] = versionInfo;
            }

            _logger($"[AxDB] Fetched {result.Count:N0} records for comparison");
            return result;
        }

        /// <summary>
        /// Compare Tier2 data with AxDB version map
        /// </summary>
        private ComparisonResult CompareRecords(
            DataTable tier2Data,
            Dictionary<long, AxDbRecordVersion> axDbVersions,
            ComparisonContext context,
            long? maxTransferredRecId = null)
        {
            var result = new ComparisonResult();
            var tier2RecIds = new HashSet<long>();

            // Get column names with correct case
            string recIdCol = GetColumnName(tier2Data, "RECID") ?? "RECID";
            string recVersionCol = GetColumnName(tier2Data, "RECVERSION") ?? "RECVERSION";
            string? createdDateTimeCol = context.HasCreatedDateTime
                ? GetColumnName(tier2Data, "CREATEDDATETIME") : null;
            string? modifiedDateTimeCol = context.HasModifiedDateTime
                ? GetColumnName(tier2Data, "MODIFIEDDATETIME") : null;

            foreach (DataRow row in tier2Data.Rows)
            {
                if (row[recIdCol] == DBNull.Value)
                    continue;

                long recId = Convert.ToInt64(row[recIdCol]);
                tier2RecIds.Add(recId);

                // Check if RecId exists in AxDB
                if (!axDbVersions.TryGetValue(recId, out var axDbVersion))
                {
                    result.NewRecIds.Add(recId);
                    continue;
                }

                // Get Tier2 values
                int tier2RecVersion = Convert.ToInt32(row[recVersionCol]);

                // Fallback mode: RecVersion=1 optimization using MaxRecId
                if (context.IsFallbackMode && tier2RecVersion == 1)
                {
                    // MaxRecId optimization: if both have RecVersion=1 AND RecId <= stored max
                    if (axDbVersion.RecVersion == 1 &&
                        maxTransferredRecId.HasValue &&
                        recId <= maxTransferredRecId.Value)
                    {
                        result.UnchangedRecIds.Add(recId);
                        continue;
                    }
                    // Otherwise treat as modified (existing behavior)
                    result.ModifiedRecIds.Add(recId);
                    continue;
                }

                // Compare all available fields
                bool allMatch = true;

                // Compare RECVERSION
                if (tier2RecVersion != axDbVersion.RecVersion)
                {
                    allMatch = false;
                }

                // Compare CREATEDDATETIME if available
                if (allMatch && context.HasCreatedDateTime && createdDateTimeCol != null)
                {
                    object tier2Value = row[createdDateTimeCol];
                    object? axDbValue = axDbVersion.CreatedDateTime;
                    if (!ValuesEqual(tier2Value, axDbValue))
                    {
                        allMatch = false;
                    }
                }

                // Compare MODIFIEDDATETIME if available
                if (allMatch && context.HasModifiedDateTime && modifiedDateTimeCol != null)
                {
                    object tier2Value = row[modifiedDateTimeCol];
                    object? axDbValue = axDbVersion.ModifiedDateTime;
                    if (!ValuesEqual(tier2Value, axDbValue))
                    {
                        allMatch = false;
                    }
                }

                if (allMatch)
                {
                    result.UnchangedRecIds.Add(recId);
                }
                else
                {
                    result.ModifiedRecIds.Add(recId);
                }
            }

            // Find deleted records (in AxDB but not in Tier2 set)
            foreach (var axDbRecId in axDbVersions.Keys)
            {
                if (!tier2RecIds.Contains(axDbRecId))
                {
                    result.DeletedRecIds.Add(axDbRecId);
                }
            }

            return result;
        }

        /// <summary>
        /// Compare two values for equality (handles DBNull and null)
        /// </summary>
        private bool ValuesEqual(object? value1, object? value2)
        {
            // Both null or DBNull
            if ((value1 == null || value1 == DBNull.Value) &&
                (value2 == null || value2 == DBNull.Value))
                return true;

            // One is null/DBNull, other is not
            if (value1 == null || value1 == DBNull.Value ||
                value2 == null || value2 == DBNull.Value)
                return false;

            // Both have values - exact comparison
            return value1.Equals(value2);
        }

        /// <summary>
        /// Deletes records below MinRecId (for full table copy optimization)
        /// </summary>
        private async Task DeleteBelowMinRecIdAsync(
            string tableName,
            long minRecId,
            SqlConnection connection,
            SqlTransaction? transaction,
            CancellationToken cancellationToken)
        {
            string deleteQuery = $"DELETE FROM [{tableName}] WHERE RecId < @MinRecId";

            using var command = new SqlCommand(deleteQuery, connection, transaction);
            command.Parameters.AddWithValue("@MinRecId", minRecId);
            command.CommandTimeout = _connectionSettings.CommandTimeout;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        /// <summary>
        /// Deletes records by RecId list in batches
        /// </summary>
        private async Task DeleteByRecIdListAsync(
            string tableName,
            IEnumerable<long> recIds,
            SqlConnection connection,
            SqlTransaction? transaction,
            CancellationToken cancellationToken)
        {
            var recIdList = recIds.ToList();
            if (recIdList.Count == 0)
                return;

            _logger($"[AxDB] Deleting {recIdList.Count:N0} records by RecId list");

            for (int i = 0; i < recIdList.Count; i += DELETE_BATCH_SIZE)
            {
                var batch = recIdList.Skip(i).Take(DELETE_BATCH_SIZE);
                string inClause = string.Join(",", batch);
                string deleteQuery = $"DELETE FROM [{tableName}] WHERE RecId IN ({inClause})";

                using var command = new SqlCommand(deleteQuery, connection, transaction);
                command.CommandTimeout = _connectionSettings.CommandTimeout;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        /// <summary>
        /// Filter DataTable to only include specified RecIds
        /// </summary>
        private DataTable FilterDataTableByRecIds(DataTable source, HashSet<long> recIdsToKeep)
        {
            var filtered = source.Clone();
            string recIdCol = GetColumnName(source, "RECID") ?? "RECID";

            foreach (DataRow row in source.Rows)
            {
                if (row[recIdCol] != DBNull.Value)
                {
                    long recId = Convert.ToInt64(row[recIdCol]);
                    if (recIdsToKeep.Contains(recId))
                    {
                        filtered.ImportRow(row);
                    }
                }
            }

            return filtered;
        }

        /// <summary>
        /// Gets the minimum RecId from a DataTable
        /// </summary>
        private long GetMinRecId(DataTable data)
        {
            if (!data.Columns.Contains("RecId"))
                return 0;

            long minRecId = long.MaxValue;
            foreach (DataRow row in data.Rows)
            {
                if (row["RecId"] != DBNull.Value)
                {
                    long recId = Convert.ToInt64(row["RecId"]);
                    if (recId < minRecId)
                        minRecId = recId;
                }
            }

            return minRecId == long.MaxValue ? 0 : minRecId;
        }


        /// <summary>
        /// Gets the list of RecIds from a DataTable
        /// </summary>
        private List<long> GetRecIdList(DataTable data)
        {
            var recIds = new List<long>();

            if (!data.Columns.Contains("RecId"))
                return recIds;

            foreach (DataRow row in data.Rows)
            {
                if (row["RecId"] != DBNull.Value)
                {
                    recIds.Add(Convert.ToInt64(row["RecId"]));
                }
            }

            return recIds;
        }

        /// <summary>
        /// Gets count of changed records in AxDB (for SysRowVersion optimization)
        /// </summary>
        public async Task<long> GetChangedCountAsync(
            string tableName,
            byte[] timestampThreshold,
            CancellationToken cancellationToken)
        {
            string sql = $"SELECT COUNT(*) FROM [{tableName}] WHERE SysRowVersion > @Threshold";

            using var connection = new SqlConnection(_connectionString);
            using var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@Threshold", System.Data.SqlDbType.Binary, 8).Value = timestampThreshold;
            command.CommandTimeout = _connectionSettings.CommandTimeout;

            await connection.OpenAsync(cancellationToken);
            return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
        }

        /// <summary>
        /// Row count of every user table in AxDB (one query on sys.dm_db_partition_stats), keyed
        /// by table name (case-insensitive). Used as the size proxy for SQL-filter estimates.
        /// </summary>
        public async Task<Dictionary<string, long>> GetTableRowCountsAsync(CancellationToken cancellationToken)
        {
            const string sql = @"
                SELECT o.name, SUM(s.row_count)
                FROM sys.dm_db_partition_stats s
                INNER JOIN sys.objects o ON o.object_id = s.object_id
                WHERE o.type = 'U' AND s.index_id IN (0, 1)
                GROUP BY o.name";

            var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            using var connection = new SqlConnection(_connectionString);
            using var command = new SqlCommand(sql, connection);
            command.CommandTimeout = _connectionSettings.CommandTimeout;

            await connection.OpenAsync(cancellationToken);
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                result[reader.GetString(0)] = Convert.ToInt64(reader.GetValue(1));

            return result;
        }

        /// <summary>
        /// Gets set of table names that have at least 1 row in AxDB (fast DMV-based query)
        /// </summary>
        public async Task<HashSet<string>> GetNonEmptyTableNamesAsync(CancellationToken cancellationToken)
        {
            string sql = @"
                SELECT o.name
                FROM sys.dm_db_partition_stats s
                INNER JOIN sys.objects o ON o.object_id = s.object_id
                WHERE o.type = 'U'
                GROUP BY o.name
                HAVING MAX(s.row_count) > 0";

            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using var connection = new SqlConnection(_connectionString);
            using var command = new SqlCommand(sql, connection);
            command.CommandTimeout = _connectionSettings.CommandTimeout;

            await connection.OpenAsync(cancellationToken);
            using var reader = await command.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken))
            {
                result.Add(reader.GetString(0));
            }

            return result;
        }

        /// <summary>
        /// Gets total row count in AxDB table (for SysRowVersion optimization)
        /// </summary>
        public async Task<long> GetRowCountAsync(string tableName, CancellationToken cancellationToken)
        {
            string sql = $"SELECT COUNT(*) FROM [{tableName}]";

            using var connection = new SqlConnection(_connectionString);
            using var command = new SqlCommand(sql, connection);
            command.CommandTimeout = _connectionSettings.CommandTimeout;

            await connection.OpenAsync(cancellationToken);
            return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
        }

        /// <summary>
        /// Gets all RecIds from AxDB table (for SysRowVersion optimization)
        /// </summary>
        public async Task<HashSet<long>> GetRecIdSetAsync(
            string tableName,
            SqlConnection connection,
            SqlTransaction? transaction,
            CancellationToken cancellationToken)
        {
            string sql = $"SELECT RecId FROM [{tableName}]";

            using var command = new SqlCommand(sql, connection, transaction);
            command.CommandTimeout = _connectionSettings.CommandTimeout;

            var result = new HashSet<long>();
            using var reader = await command.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken))
            {
                result.Add(reader.GetInt64(0));
            }

            return result;
        }

        /// <summary>
        /// Gets max SysRowVersion from AxDB table (for SysRowVersion optimization)
        /// </summary>
        public async Task<byte[]?> GetMaxTimestampAsync(
            string tableName,
            SqlConnection connection,
            SqlTransaction? transaction,
            CancellationToken cancellationToken)
        {
            string sql = $"SELECT MAX(SysRowVersion) FROM [{tableName}]";

            using var command = new SqlCommand(sql, connection, transaction);
            command.CommandTimeout = _connectionSettings.CommandTimeout;

            using (cancellationToken.Register(() => { try { command.Cancel(); } catch { /* best-effort */ } }))
            {
                var result = await command.ExecuteScalarAsync(cancellationToken);
                return result as byte[];
            }
        }

        /// <summary>
        /// Executes optimized incremental delete operations (for SysRowVersion optimization)
        /// </summary>
        public async Task ExecuteIncrementalDeletesAsync(
            TableInfo table,
            DataTable tier2Control,
            byte[] tier2Timestamp,
            byte[] axdbTimestamp,
            SqlConnection connection,
            SqlTransaction? transaction,
            CancellationToken cancellationToken)
        {
            var deleteStopwatch = System.Diagnostics.Stopwatch.StartNew();

            // Create temp table with Tier2 RecIds
            _logger($"[AxDB] Creating temp table for {table.TableName}");
            await CreateTier2ControlTempTableAsync(tier2Control, connection, transaction, cancellationToken);

            // 1.1: Delete records modified in Tier2
            string delete1 = $@"
                DELETE FROM [{table.TableName}]
                WHERE RecId IN (
                    SELECT RecId FROM #Tier2Control
                    WHERE SysRowVersion > @Tier2Timestamp
                )";
            _logger($"[AxDB SQL] Delete Tier2-modified: {delete1}");
            _logger($"[AxDB] @Tier2Timestamp = {TimestampHelper.ToHexString(tier2Timestamp)}");

            using (var cmd = new SqlCommand(delete1, connection, transaction))
            {
                cmd.Parameters.Add("@Tier2Timestamp", System.Data.SqlDbType.Binary, 8).Value = tier2Timestamp;
                cmd.CommandTimeout = _connectionSettings.CommandTimeout;
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            // 1.2: Delete records modified in AxDB
            string delete2 = $@"
                DELETE FROM [{table.TableName}]
                WHERE SysRowVersion > @AxDBTimestamp";
            _logger($"[AxDB SQL] Delete AxDB-modified: {delete2}");
            _logger($"[AxDB] @AxDBTimestamp = {TimestampHelper.ToHexString(axdbTimestamp)}");

            using (var cmd = new SqlCommand(delete2, connection, transaction))
            {
                cmd.Parameters.Add("@AxDBTimestamp", System.Data.SqlDbType.Binary, 8).Value = axdbTimestamp;
                cmd.CommandTimeout = _connectionSettings.CommandTimeout;
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            // 1.3: Delete records not in Tier2 target set
            string delete3 = $@"
                DELETE FROM [{table.TableName}]
                WHERE NOT EXISTS (
                    SELECT 1 FROM #Tier2Control t
                    WHERE t.RecId = [{table.TableName}].RecId
                )";
            _logger($"[AxDB SQL] Delete not-in-Tier2: {delete3}");

            using (var cmd = new SqlCommand(delete3, connection, transaction))
            {
                cmd.CommandTimeout = _connectionSettings.CommandTimeout;
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            // Drop temp table
            using (var cmd = new SqlCommand("DROP TABLE #Tier2Control", connection, transaction))
            {
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            deleteStopwatch.Stop();
            table.DeleteTimeSeconds = (decimal)deleteStopwatch.Elapsed.TotalSeconds;
        }

        private async Task CreateTier2ControlTempTableAsync(
            DataTable tier2Control,
            SqlConnection connection,
            SqlTransaction? transaction,
            CancellationToken cancellationToken)
        {
            // Create temp table
            string createSql = @"
                CREATE TABLE #Tier2Control (
                    RecId BIGINT PRIMARY KEY,
                    SysRowVersion BINARY(8)
                )";

            using (var cmd = new SqlCommand(createSql, connection, transaction))
            {
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            // Bulk insert Tier2 control data
            using var bulkCopy = new SqlBulkCopy(connection, SqlBulkCopyOptions.Default, transaction);
            bulkCopy.DestinationTableName = "#Tier2Control";
            bulkCopy.ColumnMappings.Add("RecId", "RecId");
            bulkCopy.ColumnMappings.Add("SysRowVersion", "SysRowVersion");
            bulkCopy.BatchSize = 10000;
            bulkCopy.BulkCopyTimeout = _connectionSettings.CommandTimeout;

            await bulkCopy.WriteToServerAsync(tier2Control, cancellationToken);
        }
    }

    /// <summary>
    /// Context for comparison - which fields are available in BOTH databases
    /// </summary>
    public class ComparisonContext
    {
        public bool HasRecVersion { get; set; }
        public bool HasCreatedDateTime { get; set; }
        public bool HasModifiedDateTime { get; set; }

        public bool IsFallbackMode => !HasCreatedDateTime && !HasModifiedDateTime;
        public bool CanCompare => HasRecVersion;
    }

    /// <summary>
    /// Version info for a single AxDB record
    /// </summary>
    public class AxDbRecordVersion
    {
        public int RecVersion { get; set; }
        public object? CreatedDateTime { get; set; }   // DateTime, DBNull, or null
        public object? ModifiedDateTime { get; set; }  // DateTime, DBNull, or null
    }

    /// <summary>
    /// Result of comparing Tier2 data with AxDB data
    /// </summary>
    public class ComparisonResult
    {
        public HashSet<long> UnchangedRecIds { get; set; } = new HashSet<long>();
        public HashSet<long> ModifiedRecIds { get; set; } = new HashSet<long>();
        public HashSet<long> NewRecIds { get; set; } = new HashSet<long>();
        public HashSet<long> DeletedRecIds { get; set; } = new HashSet<long>();
    }
}
