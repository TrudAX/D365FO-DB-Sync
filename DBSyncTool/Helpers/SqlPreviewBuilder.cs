using System.Text;
using DBSyncTool.Models;
using DBSyncTool.Services;

namespace DBSyncTool.Helpers
{
    /// <summary>
    /// Builds the "Get SQL" preview: the operations a table will go through, without running
    /// them. Mirrors CopyOrchestrator.ProcessSingleTableAsync / ProcessTableOptimizedAsync /
    /// ProcessTableStandardModeAsync / ProcessTableDeltaFirstAsync / ProcessTableStreamModeAsync and AxDbDataService.InsertDataAsync /
    /// StreamInsertAsync - keep in sync.
    /// </summary>
    public static class SqlPreviewBuilder
    {
        /// <summary>
        /// Route a table takes in CopyOrchestrator.ProcessSingleTableAsync.
        /// </summary>
        public enum PreviewRoute { System, Stream, Standard, Optimized }

        /// <summary>
        /// The load into a table that was just emptied: optional index disable, the bulk copy
        /// itself, then the rebuild. Mirrors AxDbDataService.DisableIndexesForLoadAsync /
        /// BulkInsertAsync / RebuildIndexesAsync - keep in sync with those.
        /// </summary>
        private static void AppendEmptyTableLoad(StringBuilder sql, TableInfo table, AppConfiguration config)
        {
            int threshold = config.DisableIndexesThreshold;
            bool disables = threshold > 0 && table.RecordsToCopy >= threshold;

            if (disables)
            {
                sql.AppendLine($"-- {table.RecordsToCopy:N0} rows >= {threshold:N0} threshold → the nonclustered indexes are disabled for the load:");
                sql.AppendLine($"SELECT i.name FROM sys.indexes i");
                sql.AppendLine($"WHERE i.object_id = OBJECT_ID('dbo.[{table.TableName}]')");
                sql.AppendLine($"  AND i.type_desc = 'NONCLUSTERED' AND i.is_disabled = 0 AND i.is_hypothetical = 0 AND i.name IS NOT NULL");
                sql.AppendLine($"  AND NOT EXISTS (SELECT 1 FROM sys.foreign_keys fk                 -- disabling one of these would");
                sql.AppendLine($"                  WHERE fk.referenced_object_id = i.object_id      -- silently disable the FK too,");
                sql.AppendLine($"                    AND fk.key_index_id = i.index_id)              -- and a REBUILD never restores it");
                sql.AppendLine(StreamIndexSql.Disable(table.TableName, "<each index above>"));
            }
            else if (threshold > 0)
            {
                sql.AppendLine($"-- {table.RecordsToCopy:N0} rows < {threshold:N0} threshold → indexes stay enabled for the load");
            }
            else
            {
                sql.AppendLine("-- 'Disable indexes over' is 0 → indexes stay enabled for the load");
            }

            sql.AppendLine("-- SqlBulkCopy: all fetched rows, TABLOCK, one batch");
            sql.AppendLine("--   the table is empty and AxDB is SIMPLE/BULK_LOGGED → minimally logged");

            if (disables)
            {
                sql.AppendLine(StreamIndexSql.Rebuild(table.TableName, "<each index above>") + "       -- also on error/cancellation");
                sql.AppendLine("--   index with ROW / PAGE compression: REBUILD WITH (DATA_COMPRESSION = <the same>), a DISABLE loses it");
                sql.AppendLine($"--   (kept meanwhile in the extended property {Services.IndexCompressionKeeper.PropertyName} of the index)");
                sql.AppendLine("--   a rebuild that fails (duplicate key on a unique index) leaves that index disabled");
                sql.AppendLine("--   and blocks the next run until Rebuild Indexes has put it back");
            }
        }

        private static bool HasCopyableField(TableInfo table, string field)
        {
            return table.CopyableFields.Any(f => f.Equals(field, StringComparison.OrdinalIgnoreCase));
        }

        private static bool HasRowVersionPlaceholder(TableInfo table)
        {
            return !string.IsNullOrWhiteSpace(table.SqlTemplate) &&
                   table.SqlTemplate.Contains("@sysRowVersionFilter", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Mirrors the routing in CopyOrchestrator.ProcessSingleTableAsync (System [large → STREAM]
        /// → STREAM → UseTruncate → UseOptimizedMode → standard) plus the
        /// SQL-without-placeholder fallback inside ProcessTableOptimizedAsync. The STREAM decision
        /// is StreamModeRules.ShouldStream, the same call the runtime makes. Keep in sync with
        /// those methods.
        /// </summary>
        public static PreviewRoute GetPreviewRoute(TableInfo table, out string reason)
        {
            bool stream = StreamModeRules.ShouldStream(table, out string streamReason);

            if (table.StrategyType == CopyStrategyType.System)
            {
                reason = stream ? streamReason : "table is listed on the System tab";
                return stream ? PreviewRoute.Stream : PreviewRoute.System;
            }

            if (stream)
            {
                reason = streamReason;
                return PreviewRoute.Stream;
            }

            if (table.UseTruncate)
            {
                reason = "-truncate flag or 'Force truncate mode' is set - SysRowVersion optimization is skipped";
                return PreviewRoute.Standard;
            }

            // -notruncate only cancels the global 'Force truncate mode'; the routing below is
            // the normal one, including the automatic TRUNCATE once the threshold is exceeded.
            string noTruncateNote = table.NoTruncate
                ? "; -notruncate: 'Force truncate mode' does not apply to this table"
                : "";

            if (table.UseOptimizedMode)
            {
                if (table.StrategyType == CopyStrategyType.Sql && !HasRowVersionPlaceholder(table))
                {
                    reason = "SQL strategy has no @sysRowVersionFilter placeholder - optimized mode falls back to standard at runtime" + noTruncateNote;
                    return PreviewRoute.Standard;
                }
                reason = "table has SysRowVersion and both timestamps are stored" + noTruncateNote;
                return PreviewRoute.Optimized;
            }

            reason = (HasCopyableField(table, "SYSROWVERSION")
                ? "no saved values yet - timestamps are stored after this run, enabling optimized mode next time"
                : "table has no SysRowVersion column") + noTruncateNote;
            return PreviewRoute.Standard;
        }

        public static string GenerateSqlForTable(TableInfo table, AppConfiguration config)
        {
            var route = GetPreviewRoute(table, out string reason);
            string preview = route switch
            {
                PreviewRoute.System => GenerateSqlForSystemTable(table, reason, config),
                PreviewRoute.Stream => GenerateSqlForStreamTable(table, reason, config),
                PreviewRoute.Optimized => GenerateSqlForTableOptimized(table, reason, config),
                _ => GenerateSqlForTableStandard(table, reason, config)
            };

            // Every route bulk-copies into the table
            return preview + ColumnstoreGuardNote(table.TableName);
        }

        /// <summary>
        /// Mirrors AxDbDataService.DisableColumnstoreForBulkLoadAsync / RebuildIndexesAsync, run
        /// right before every SqlBulkCopy into the AxDB table.
        /// </summary>
        private static string ColumnstoreGuardNote(string t)
        {
            var sql = new System.Text.StringBuilder();
            sql.AppendLine();
            sql.AppendLine("-- === COLUMNSTORE GUARD (right before every SqlBulkCopy into the table above) ===");
            sql.AppendLine("-- Applied on SQL Server 2019 and older and on Azure SQL only; SQL Server 2022 and later does not have the bug,");
            sql.AppendLine("-- there the columnstore index stays enabled (leftovers of an interrupted run are still rebuilt).");
            sql.AppendLine("-- SQL Server bug: a bulk insert into a table with a nonclustered columnstore index AND an enabled");
            sql.AppendLine("-- nonclustered index containing SYSROWVERSION fails with error 3624 and kills the session.");
            sql.AppendLine(StreamIndexSql.ListColumnstoreSql.Replace("@Table", $"N'{StreamIndexSql.QualifiedTable(t)}'"));
            sql.AppendLine("-- enabled + rowversion_index_enabled = 1 → marked, disabled for the bulk insert, rebuilt afterwards:");
            sql.AppendLine(StreamIndexSql.AddMarker(t, "<columnstore index>", "<UTC time>"));
            sql.AppendLine(StreamIndexSql.Disable(t, "<columnstore index>"));
            sql.AppendLine("-- SqlBulkCopy ...  then in EVERY outcome (on a fresh connection after a failure):");
            sql.AppendLine(StreamIndexSql.Rebuild(t, "<columnstore index>"));
            sql.AppendLine(StreamIndexSql.DropMarker(t, "<columnstore index>") + "   -- only after a successful rebuild");
            sql.AppendLine($"-- disabled WITH the marker {StreamIndexSql.MarkerName} (interrupted earlier run) → rebuilt as well;");
            sql.AppendLine("-- disabled WITHOUT it (D365's own) → never touched; no such table → nothing is done");
            return sql.ToString();
        }

        private static void AppendPreviewHeader(System.Text.StringBuilder sql, TableInfo table, string mode, string reason, AppConfiguration config, bool savedTimestampsUsed)
        {
            bool isSystem = table.StrategyType == CopyStrategyType.System;
            int recordCount = table.RecIdCount ?? config.DefaultRecordCount;

            sql.AppendLine("-- ==========================================================================");
            sql.AppendLine($"-- Table:    {table.TableName}");
            sql.AppendLine($"-- Strategy: {DescribeStrategy(table, recordCount, config)}");
            sql.AppendLine($"-- Mode:     {mode}");
            sql.AppendLine($"--           {reason}");
            sql.AppendLine("--");
            sql.AppendLine(table.EstimatedSizeUnknown
                ? $"-- Tier2 rows: {table.Tier2RowCount:N0} (whole table)   Est size: unknown - SQL filter, known after the fetch"
                : $"-- Tier2 rows: {table.Tier2RowCount:N0}   Est size: {table.EstimatedSizeMB:N1} MB");

            if (!isSystem)
            {
                sql.AppendLine($"-- TRUNCATE threshold: {config.TruncateThresholdPercent}%   " +
                               $"SysRowVersion: {(HasCopyableField(table, "SYSROWVERSION") ? "yes" : "no")}   " +
                               $"RECVERSION: {(HasCopyableField(table, "RECVERSION") ? "yes" : "no")}");
                // Saved timestamps are only used to route into optimized mode. In standard mode
                // they are ignored for this run but still overwritten at the end of it.
                string savedNote = savedTimestampsUsed ? "" : "   <- present but NOT used in this mode";
                sql.AppendLine($"-- Saved Tier2 timestamp: {(table.StoredTier2Timestamp != null ? TimestampHelper.ToHexString(table.StoredTier2Timestamp) + savedNote : "(none)")}");
                sql.AppendLine($"-- Saved AxDB timestamp:  {(table.StoredAxDBTimestamp != null ? TimestampHelper.ToHexString(table.StoredAxDBTimestamp) + savedNote : "(none)")}");
                sql.AppendLine($"-- Saved MaxRecId:        {(table.StoredMaxRecId.HasValue ? table.StoredMaxRecId.Value.ToString("N0") : "(none)")}");
                sql.AppendLine($"-- AxDB TableId: {table.AxDbTableId}   Sequence: SEQ_{table.AxDbTableId}");
            }

            sql.AppendLine("-- ==========================================================================");
            sql.AppendLine();
        }

        /// <summary>
        /// Human-readable strategy line: what will actually be fetched.
        /// </summary>
        private static string DescribeStrategy(TableInfo table, int recordCount, AppConfiguration config)
        {
            string truncateFlag = table.UseTruncate
                ? "  -truncate (forced TRUNCATE)"
                : table.NoTruncate ? "  -notruncate (exempt from 'Force truncate mode')" : "";

            switch (table.StrategyType)
            {
                case CopyStrategyType.System:
                    return "System - whole table" + (table.UseTruncate ? "  (always TRUNCATE + insert)" : "");

                case CopyStrategyType.Sql:
                    string counted = table.RecIdCount.HasValue
                        ? $", @recordCount = {recordCount:N0}"
                        : $", @recordCount = {recordCount:N0} (default)";
                    string placeholder = HasRowVersionPlaceholder(table)
                        ? ", has @sysRowVersionFilter"
                        : ", no @sysRowVersionFilter (optimized mode not possible)";
                    return $"SQL - custom query{counted}{placeholder}{truncateFlag}";

                default:
                    string source = table.RecIdCount.HasValue ? "" : " (default 'Records to copy')";
                    return $"RecId - top {recordCount:N0} rows by RecId DESC{source}{truncateFlag}";
            }
        }

        /// <summary>
        /// Sequence update as performed by UpdateSequenceAsync (both services).
        /// </summary>
        private static void AppendSequenceUpdate(System.Text.StringBuilder sql, TableInfo table, string stepTitle)
        {
            sql.AppendLine(stepTitle);
            sql.AppendLine($"SELECT MAX(RecId) FROM [{table.TableName}]   -- @MaxRecId; NULL (empty table) → nothing below runs");
            sql.AppendLine($"SELECT CAST(current_value AS BIGINT) FROM sys.sequences WHERE name = 'SEQ_{table.AxDbTableId}'");
            sql.AppendLine("-- @CurrentSeq; sequence not found → nothing below runs");
            sql.AppendLine($"ALTER SEQUENCE [SEQ_{table.AxDbTableId}] RESTART WITH <MAX(@MaxRecId, @CurrentSeq) + {AxDbDataService.SEQUENCE_GAP}>");
            sql.AppendLine("-- Always restarted (not only when MaxRecId is higher); the gap avoids RecId conflicts");
        }

        private static string GenerateSqlForSystemTable(TableInfo table, string reason, AppConfiguration config)
        {
            var sql = new System.Text.StringBuilder();

            AppendPreviewHeader(sql, table, "SYSTEM - full TRUNCATE + insert, copy strategy and saved values ignored", reason, config, false);

            sql.AppendLine("-- === STEP 1: FETCH FULL TABLE (Tier2) ===");
            sql.AppendLine(string.IsNullOrEmpty(table.FetchSql)
                ? $"SELECT * FROM [{table.TableName}]"
                : table.FetchSql);
            sql.AppendLine();

            sql.AppendLine("-- === STEP 2: TRUNCATE + INSERT (AxDB, no transaction) ===");
            sql.AppendLine($"ALTER TABLE [{table.TableName}] DISABLE TRIGGER ALL");
            sql.AppendLine($"TRUNCATE TABLE [{table.TableName}]                             -- falls back to DELETE FROM [{table.TableName}] if referenced by FK/view");
            AppendEmptyTableLoad(sql, table, config);
            sql.AppendLine($"ALTER TABLE [{table.TableName}] ENABLE TRIGGER ALL             -- always re-enabled, also on error");
            sql.AppendLine();

            sql.AppendLine("-- === NOT DONE FOR SYSTEM TABLES ===");
            sql.AppendLine("-- No delta comparison, no RecId/sequence update, no saved values written");

            return sql.ToString();
        }

        /// <summary>
        /// STREAM route - mirrors CopyOrchestrator.ProcessTableStreamModeAsync,
        /// Tier2DataService.OpenChunkedStreamReaderAsync / Tier2ChunkedReader (chunk SQL from
        /// StreamChunkSql, shared), OpenStreamReaderAsync (not chunkable) and
        /// AxDbDataService.StreamInsertAsync.
        /// </summary>
        private static string GenerateSqlForStreamTable(TableInfo table, string reason, AppConfiguration config)
        {
            var sql = new System.Text.StringBuilder();
            string t = table.TableName;
            bool isSystem = table.StrategyType == CopyStrategyType.System;
            bool hasSysRowVersion = HasCopyableField(table, "SYSROWVERSION");

            AppendPreviewHeader(sql, table, "STREAM - TRUNCATE, then the Tier2 rows are piped into SqlBulkCopy (not loaded into memory)", reason, config, false);

            var plan = StreamChunkSql.Build(table);
            if (plan.Chunked)
            {
                sql.AppendLine($"-- === STEP 1: READ TIER2 IN RecId CHUNKS OF {StreamChunkSql.ChunkSize:N0} ROWS (CommandBehavior.SequentialAccess) ===");
                sql.AppendLine($"-- Source: {plan.Description}");
                if (table.StrategyType == CopyStrategyType.Sql && HasRowVersionPlaceholder(table))
                {
                    sql.AppendLine("-- @sysRowVersionFilter is replaced with (1 = 1) here: the full strategy is fetched");
                }
                if (plan.BoundarySql != null)
                {
                    sql.AppendLine("-- Once, before the first chunk (result = @MinRecId):");
                    sql.AppendLine(plan.BoundarySql);
                }
                sql.AppendLine("-- Per chunk, @LastRecId = RecId of the last row read (first chunk: -9223372036854775808):");
                sql.AppendLine(plan.ChunkSql);
                sql.AppendLine($"-- Repeated while a chunk returns {StreamChunkSql.ChunkSize:N0} rows; a shorter chunk ends the stream.");
                sql.AppendLine("-- The first chunk is opened before AxDB is touched: a failing query leaves the AxDB table as it is.");
                sql.AppendLine($"-- Lost Tier2 connection / killed session / Azure transient error: new connection after {StreamChunkSql.RetryDelayText()},");
                sql.AppendLine($"-- the next chunk starts after the last RecId already handed to SqlBulkCopy (max {StreamChunkSql.MaxResumeRetries} resumes per table);");
                sql.AppendLine("-- the AxDB bulk insert keeps running meanwhile, nothing is copied twice or skipped.");
            }
            else
            {
                sql.AppendLine("-- === STEP 1: OPEN ONE TIER2 READER (CommandBehavior.SequentialAccess) ===");
                sql.AppendLine($"-- Not chunked: {plan.FallbackReason}; a lost Tier2 connection fails the table");
                sql.AppendLine("-- Opened before AxDB is touched: a failing query leaves the AxDB table as it is");
                if (table.StrategyType == CopyStrategyType.Sql && HasRowVersionPlaceholder(table))
                {
                    sql.AppendLine("-- @sysRowVersionFilter is replaced with (1 = 1) here: the full strategy is fetched");
                }
                sql.AppendLine(string.IsNullOrEmpty(table.FetchSql) ? $"SELECT * FROM [{t}]" : table.FetchSql);
            }
            sql.AppendLine();

            sql.AppendLine("-- === STEP 2: TRUNCATE + STREAMED INSERT (AxDB, no transaction - every 10,000-row batch commits) ===");
            sql.AppendLine($"ALTER TABLE [{t}] DISABLE TRIGGER ALL");
            sql.AppendLine($"TRUNCATE TABLE [{t}]                             -- falls back to DELETE FROM [{t}] if referenced by FK/view");
            sql.AppendLine();
            sql.AppendLine("-- Nonclustered indexes of the now empty table (names are only known at runtime):");
            sql.AppendLine(StreamIndexSql.ListIndexesSql.Replace("@Table", $"N'{StreamIndexSql.QualifiedTable(t)}'"));
            int threshold = config.DisableIndexesThreshold;
            long expectedRows = StreamModeRules.ExpectedRows(table);
            if (threshold > 0 && expectedRows >= threshold)
            {
                sql.AppendLine($"-- {expectedRows:N0} expected rows >= {threshold:N0} threshold ('Disable indexes over N records'):");
                sql.AppendLine("-- enabled and not referenced by a foreign key → marked, then disabled for the load (FK-referenced ones stay enabled):");
                sql.AppendLine(StreamIndexSql.AddMarker(t, "<index>", "<UTC time>"));
                sql.AppendLine(StreamIndexSql.Disable(t, "<index>"));
            }
            else
            {
                sql.AppendLine(threshold > 0
                    ? $"-- {expectedRows:N0} expected rows < {threshold:N0} threshold → enabled indexes stay enabled for the load"
                    : "-- 'Disable indexes over' is 0 → enabled indexes stay enabled for the load");
            }
            sql.AppendLine($"-- disabled WITH the marker {StreamIndexSql.MarkerName} (interrupted earlier run) → rebuilt below as well");
            sql.AppendLine("-- disabled WITHOUT the marker (disabled by D365: configuration keys, index tuning) → never touched");
            sql.AppendLine("-- enabled WITH a stale marker → the marker is dropped first");
            sql.AppendLine();
            sql.AppendLine("-- SqlBulkCopy (TableLock, batch size 10,000, timeout 0) reads the Tier2 rows one at a time;");
            sql.AppendLine($"-- progress is logged every {StreamModeRules.ProgressEveryRows:N0} rows. Row count, MIN/MAX(RecId) and MAX(SysRowVersion)");
            sql.AppendLine("-- are tracked while the rows pass. Tier2 returns 0 rows → the AxDB table stays empty");
            sql.AppendLine();
            sql.AppendLine("-- In EVERY outcome (success, AxDB/Tier2 error, Stop - without the cancellation token, on a fresh");
            sql.AppendLine("-- connection if the bulk copy broke the old one), one index after the other:");
            sql.AppendLine(StreamIndexSql.Rebuild(t, "<index>") + "   -- each index disabled above (or found disabled with the marker)");
            sql.AppendLine("-- index with ROW / PAGE compression: REBUILD WITH (DATA_COMPRESSION = <the same>), a DISABLE loses it");
            sql.AppendLine($"-- (kept meanwhile in the extended property {Services.IndexCompressionKeeper.PropertyName} of the index)");
            sql.AppendLine(StreamIndexSql.DropMarker(t, "<index>") + "   -- only after a successful rebuild");
            sql.AppendLine("-- A failed rebuild (e.g. duplicates for a unique index) → InsertError naming the index, the duplicate");
            sql.AppendLine("-- check; its marker stays: the next run is blocked until Rebuild Indexes has repaired the index;");
            sql.AppendLine("-- the other indexes are still rebuilt");
            sql.AppendLine($"ALTER TABLE [{t}] ENABLE TRIGGER ALL             -- always re-enabled, also on error");
            sql.AppendLine("-- On error the table may be partially filled (FetchError / InsertError); the retry starts with the TRUNCATE again");
            sql.AppendLine();

            if (isSystem)
            {
                sql.AppendLine("-- === NOT DONE FOR SYSTEM TABLES ===");
                sql.AppendLine("-- No delta comparison, no RecId/sequence update, no saved values written");
                return sql.ToString();
            }

            AppendSequenceUpdate(sql, table, "-- === STEP 3: SEQUENCE UPDATE (AxDB) ===");
            sql.AppendLine();

            sql.AppendLine("-- === STEP 4: SAVED VALUES ===");
            if (hasSysRowVersion)
            {
                sql.AppendLine("-- Tier2 timestamp = MAX(SysRowVersion) of the streamed rows");
                sql.AppendLine("--   never above Tier2's committed rowversion read before the table: SELECT MIN_ACTIVE_ROWVERSION() - 1");
                sql.AppendLine($"SELECT MAX(SysRowVersion) FROM [{t}]             -- AxDB timestamp");
                sql.AppendLine("-- Both are saved to the config, so the next run uses OPTIMIZED mode (and no longer streams");
                sql.AppendLine("-- unless -truncate / Force truncate mode is set)");
            }
            else
            {
                sql.AppendLine("-- No SysRowVersion: MAX(RecId) of the streamed rows is saved as MaxRecId");
            }
            sql.AppendLine();

            sql.AppendLine("-- === NOT DONE FOR STREAM ===");
            sql.AppendLine("-- No smart TRUNCATE detection and no delta comparison: the AxDB table ends equal to the fetched");
            sql.AppendLine("-- set, which is what the in-memory route would produce for this table as well");

            return sql.ToString();
        }

        private static string GenerateSqlForTableStandard(TableInfo table, string reason, AppConfiguration config)
        {
            var sql = new System.Text.StringBuilder();
            bool hasSysRowVersion = HasCopyableField(table, "SYSROWVERSION");
            bool hasRecVersion = HasCopyableField(table, "RECVERSION");
            bool truncateGiven = table.UseTruncate;

            AppendPreviewHeader(sql, table, "STANDARD - fetch, then compare or truncate", reason, config, false);

            // Comparison first (CopyOrchestrator.ProcessTableDeltaFirstAsync) - keep in sync
            if (DeltaFirstRules.IsEligible(table, out string deltaFirstReason))
            {
                int recordCount = table.RecIdCount ?? config.DefaultRecordCount;
                sql.AppendLine("-- === COMPARISON FIRST ===");
                sql.AppendLine($"-- {deltaFirstReason}");
                sql.AppendLine("-- Only the comparison columns are read from Tier2:");
                sql.AppendLine(DeltaFirstRules.BuildControlSql(table, recordCount));
                sql.AppendLine("-- They are compared with AxDB exactly as in branch B below. Then:");
                if (hasSysRowVersion)
                    sql.AppendLine($"--   AxDB holds more than {config.TruncateThresholdPercent}% extra rows  → the full fetch below (steps 1-3)");
                sql.AppendLine("--   RECVERSION is not in both databases    → the full fetch below (steps 1-3)");
                sql.AppendLine($"--   changed% >= {config.TruncateThresholdPercent}%                        → the full fetch below (steps 1-3), the table is reloaded");
                sql.AppendLine("--   nothing modified/new/deleted           → no fetch, no DELETE, no INSERT (sequence update still runs)");
                sql.AppendLine($"--   otherwise only the modified and new rows are fetched in full, in batches of {RecIdFetch.BatchSize:N0}:");
                sql.AppendLine(RecIdFetch.BuildSql(table, Array.Empty<long>()).Replace("IN ()", "IN (<modified + new RecIds>)"));
                sql.AppendLine("--   and written with the delta statements of branch B3 below (steps 4 and 5 as below).");
                sql.AppendLine("-- Steps 1-3 describe the full fetch, which is only used in the cases marked above.");
                sql.AppendLine();
            }

            // Step 1: fetch
            sql.AppendLine("-- === STEP 1: FETCH FROM TIER2 ===");
            if (table.StrategyType == CopyStrategyType.Sql && HasRowVersionPlaceholder(table))
            {
                sql.AppendLine("-- @sysRowVersionFilter is replaced with (1 = 1) here: the full strategy is fetched");
            }
            sql.AppendLine(table.FetchSql);
            sql.AppendLine("-- MinRecId = MIN(RecId) of the fetched rows; RecordsToCopy becomes the fetched row count");
            sql.AppendLine();

            // Step 2: smart truncate detection
            sql.AppendLine("-- === STEP 2: SMART TRUNCATE DETECTION (AxDB) ===");
            if (truncateGiven)
            {
                sql.AppendLine("-- Skipped: TRUNCATE mode is already forced for this table");
            }
            else if (!hasSysRowVersion)
            {
                sql.AppendLine("-- Skipped: table has no SysRowVersion column");
            }
            else
            {
                sql.AppendLine($"SELECT COUNT(*) FROM [{table.TableName}]                       -- AxDB total rows");
                sql.AppendLine("-- excess% = (AxDB_total - fetched) / fetched * 100");
                sql.AppendLine($"-- excess% > {config.TruncateThresholdPercent}% → TRUNCATE mode is switched on for this run (branch A below)");
            }
            sql.AppendLine();

            // Step 3: cleanup + insert
            sql.AppendLine("-- === STEP 3: CLEANUP + INSERT (AxDB, no transaction) ===");
            sql.AppendLine($"ALTER TABLE [{table.TableName}] DISABLE TRIGGER ALL");
            sql.AppendLine();

            bool truncateOptimization = table.Tier2RowCount > 0 &&
                                        table.RecordsToCopy > 0 &&
                                        table.Tier2RowCount <= table.RecordsToCopy;

            if (truncateGiven)
            {
                sql.AppendLine("-- Branch A: TRUNCATE (forced) - no delta comparison");
                sql.AppendLine($"TRUNCATE TABLE [{table.TableName}]                             -- falls back to DELETE FROM if referenced by FK/view");
                AppendEmptyTableLoad(sql, table, config);
                sql.AppendLine("-- If Tier2 returned 0 rows the AxDB table is truncated and nothing is inserted");
            }
            else if (!hasRecVersion)
            {
                sql.AppendLine("-- Branch C: no RECVERSION column → no delta comparison, full cleanup by strategy");
                if (truncateOptimization)
                {
                    sql.AppendLine($"-- Tier2 rows ({table.Tier2RowCount:N0}) <= records to copy ({table.RecordsToCopy:N0}): whole table is copied");
                    sql.AppendLine($"TRUNCATE TABLE [{table.TableName}]                             -- falls back to DELETE FROM if referenced by FK/view");
                    AppendEmptyTableLoad(sql, table, config);
                }
                else
                {
                    // Rows below MinRecId survive, so the table is not empty: no index disabling,
                    // no TABLOCK, normal 10,000-row batches
                    sql.AppendLine($"DELETE FROM [{table.TableName}] WHERE RecId >= @MinRecId");
                    sql.AppendLine("-- SqlBulkCopy: all fetched rows, batch size 10,000");
                }
            }
            else
            {
                sql.AppendLine("-- Branch B: DELTA COMPARISON (RECVERSION present in Tier2 and AxDB)");
                sql.AppendLine($"SELECT RecId, RECVERSION{(HasCopyableField(table, "CREATEDDATETIME") ? ", CREATEDDATETIME" : "")}{(HasCopyableField(table, "MODIFIEDDATETIME") ? ", MODIFIEDDATETIME" : "")} FROM [{table.TableName}] WHERE RecId >= @MinRecId");
                sql.AppendLine("-- Each fetched row is classified as unchanged / modified / new; AxDB rows missing from");
                if (HasCopyableField(table, "CREATEDDATETIME") || HasCopyableField(table, "MODIFIEDDATETIME"))
                {
                    sql.AppendLine("-- the fetched set are 'deleted'. RECVERSION is the primary field, the datetime columns");
                    sql.AppendLine("-- above are tie-breakers.");
                }
                else
                {
                    sql.AppendLine("-- the fetched set are 'deleted'. Fallback mode: RECVERSION is the only comparison field,");
                    sql.AppendLine("-- so a RECVERSION=1 row counts as unchanged only when RecId <= saved MaxRecId");
                    sql.AppendLine($"-- ({(table.StoredMaxRecId.HasValue ? table.StoredMaxRecId.Value.ToString("N0") : "none saved yet - every RECVERSION=1 row is treated as modified")})");
                }
                sql.AppendLine();
                sql.AppendLine("--   B1: nothing modified/new/deleted → no DELETE, no INSERT (sequence update still runs)");
                sql.AppendLine($"--   B2: changed% >= {config.TruncateThresholdPercent}% → falls back to branch A cleanup + insert of all fetched rows");
                sql.AppendLine("--   B3: otherwise the delta below");
                sql.AppendLine();
                if (truncateOptimization)
                {
                    sql.AppendLine($"DELETE FROM [{table.TableName}] WHERE RecId < @MinRecId          -- whole table copied: drop rows below the fetched range");
                }
                sql.AppendLine($"DELETE FROM [{table.TableName}] WHERE RecId IN (...)             -- modified + deleted RecIds, batches of 5,000");
                sql.AppendLine("-- SqlBulkCopy: modified + new rows only");
            }

            sql.AppendLine();
            sql.AppendLine($"ALTER TABLE [{table.TableName}] ENABLE TRIGGER ALL             -- always re-enabled, also on error");
            sql.AppendLine();

            AppendSequenceUpdate(sql, table, "-- === STEP 4: SEQUENCE UPDATE (AxDB) ===");
            sql.AppendLine();

            sql.AppendLine("-- === STEP 5: SAVED VALUES ===");
            if (hasSysRowVersion)
            {
                sql.AppendLine($"SELECT MAX(SysRowVersion) FROM [{table.TableName}]             -- AxDB timestamp");
                sql.AppendLine("-- Tier2 timestamp = MAX(SysRowVersion) of the fetched rows");
                sql.AppendLine("--   never above Tier2's committed rowversion read before the table: SELECT MIN_ACTIVE_ROWVERSION() - 1");
                sql.AppendLine("-- Both are saved to the config, so the next run uses OPTIMIZED mode");
            }
            else
            {
                sql.AppendLine("-- No SysRowVersion: MAX(RecId) of the fetched rows is saved as MaxRecId");
                sql.AppendLine("-- (used by the delta comparison fallback above, not to limit the fetch)");
            }

            return sql.ToString();
        }

        private static string GenerateSqlForTableOptimized(TableInfo table, string reason, AppConfiguration config)
        {
            var sql = new System.Text.StringBuilder();
            int recordCount = table.RecIdCount ?? config.DefaultRecordCount;
            string fieldList = string.Join(", ", table.CopyableFields.Select(f => $"[{f}]"));
            string tier2TsHex = table.StoredTier2Timestamp != null
                ? TimestampHelper.ToHexString(table.StoredTier2Timestamp) : "N/A";
            string axdbTsHex = table.StoredAxDBTimestamp != null
                ? TimestampHelper.ToHexString(table.StoredAxDBTimestamp) : "N/A";
            bool sqlWithPlaceholder = table.StrategyType == CopyStrategyType.Sql && HasRowVersionPlaceholder(table);

            AppendPreviewHeader(sql, table, "OPTIMIZED - control query first, then TRUNCATE or INCREMENTAL", reason, config, true);

            // Step 1: control query
            sql.AppendLine("-- === STEP 1: CONTROL QUERY (Tier2) ===");
            sql.AppendLine("-- RecId + SysRowVersion only (~1 KB per 1000 rows instead of the full rows)");
            if (sqlWithPlaceholder)
            {
                sql.AppendLine(table.SqlTemplate
                    .Replace("*", "RecId, SysRowVersion", StringComparison.OrdinalIgnoreCase)
                    .Replace("@recordCount", recordCount.ToString())
                    .Replace("@sysRowVersionFilter", "(1 = 1)", StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                sql.AppendLine($"SELECT TOP ({recordCount}) RecId, SysRowVersion FROM [{table.TableName}] ORDER BY RecId DESC");
            }
            sql.AppendLine("-- 0 rows returned → table is skipped and marked Inserted");
            sql.AppendLine();

            // Step 2: decision
            sql.AppendLine("-- === STEP 2: CHANGE EVALUATION ===");
            sql.AppendLine($"-- Tier2Changed = control rows with SysRowVersion > {tier2TsHex}   (in memory)");
            sql.AppendLine($"SELECT COUNT(*) FROM [{table.TableName}] WHERE SysRowVersion > {axdbTsHex}   -- AxDBChanged");
            sql.AppendLine($"SELECT COUNT(*) FROM [{table.TableName}]                                       -- AxDBTotal");
            sql.AppendLine("--");
            sql.AppendLine("-- change% = (Tier2Changed + AxDBChanged) / controlRows * 100");
            sql.AppendLine("-- excess% = (AxDBTotal - controlRows) / controlRows * 100");
            sql.AppendLine($"-- change% >= {config.TruncateThresholdPercent}% OR excess% >= {config.TruncateThresholdPercent}%  → BRANCH A (TRUNCATE)");
            sql.AppendLine("-- otherwise                                → BRANCH B (INCREMENTAL)");
            sql.AppendLine();

            // Branch A
            sql.AppendLine("-- === BRANCH A: TRUNCATE MODE ===");
            sql.AppendLine("-- Full fetch with the copy strategy (@sysRowVersionFilter → (1 = 1)):");
            sql.AppendLine(table.FetchSql);
            sql.AppendLine($"ALTER TABLE [{table.TableName}] DISABLE TRIGGER ALL");
            sql.AppendLine($"TRUNCATE TABLE [{table.TableName}]                             -- falls back to DELETE FROM if referenced by FK/view");
            AppendEmptyTableLoad(sql, table, config);
            sql.AppendLine($"ALTER TABLE [{table.TableName}] ENABLE TRIGGER ALL");
            sql.AppendLine("-- Then: sequence update + saved values (see bottom)");
            sql.AppendLine();

            // Branch B
            sql.AppendLine("-- === BRANCH B: INCREMENTAL MODE (single transaction) ===");
            sql.AppendLine("-- B0 fast path - Tier2Changed = 0 AND AxDBChanged = 0 AND excess% = 0:");
            sql.AppendLine($"SELECT RecId FROM [{table.TableName}]                          -- RecIds already in AxDB");
            sql.AppendLine("--     no missing RecIds  → nothing at all is executed, only saved values are refreshed");
            sql.AppendLine("--     missing RecIds     → skip B1-B3, insert those rows only (B4 onwards)");
            sql.AppendLine();
            sql.AppendLine($"ALTER TABLE [{table.TableName}] DISABLE TRIGGER ALL");
            sql.AppendLine();
            sql.AppendLine("-- B1: load the control rows into a temp table");
            sql.AppendLine("CREATE TABLE #Tier2Control (RecId BIGINT PRIMARY KEY, SysRowVersion BINARY(8))");
            sql.AppendLine("-- SqlBulkCopy: the control rows from step 1");
            sql.AppendLine();
            sql.AppendLine("-- B2: three deletes");
            sql.AppendLine($"DELETE FROM [{table.TableName}]                                -- changed in Tier2");
            sql.AppendLine(" WHERE RecId IN (SELECT RecId FROM #Tier2Control WHERE SysRowVersion > @Tier2Timestamp)");
            sql.AppendLine($"DELETE FROM [{table.TableName}]                                -- changed locally in AxDB");
            sql.AppendLine(" WHERE SysRowVersion > @AxDBTimestamp");
            sql.AppendLine($"DELETE FROM [{table.TableName}]                                -- no longer in the Tier2 target set");
            sql.AppendLine($" WHERE NOT EXISTS (SELECT 1 FROM #Tier2Control t WHERE t.RecId = [{table.TableName}].RecId)");
            sql.AppendLine("DROP TABLE #Tier2Control");
            sql.AppendLine($"-- @Tier2Timestamp = {tier2TsHex}");
            sql.AppendLine($"-- @AxDBTimestamp  = {axdbTsHex}");
            sql.AppendLine();
            sql.AppendLine("-- B3: which RecIds are missing now");
            sql.AppendLine($"SELECT RecId FROM [{table.TableName}]");
            sql.AppendLine("-- missing = control RecIds not present in AxDB; none → nothing is inserted");
            sql.AppendLine();
            sql.AppendLine("-- B4: fetch the missing rows from Tier2");
            if (sqlWithPlaceholder)
            {
                sql.AppendLine(table.SqlTemplate
                    .Replace("*", fieldList, StringComparison.OrdinalIgnoreCase)
                    .Replace("@recordCount", recordCount.ToString())
                    .Replace("@sysRowVersionFilter", "SysRowVersion >= @Threshold AND RecId >= @MinRecId", StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                sql.AppendLine($"SELECT TOP ({recordCount}) {fieldList} FROM [{table.TableName}]");
                sql.AppendLine(" WHERE SysRowVersion >= @Threshold AND RecId >= @MinRecId");
                sql.AppendLine(" ORDER BY RecId DESC");
            }
            sql.AppendLine($"-- @Threshold = MIN(smallest SysRowVersion of the missing RecIds, {tier2TsHex})");
            sql.AppendLine("-- @MinRecId  = MIN(RecId) over ALL control rows");
            sql.AppendLine("-- Rows whose RecId still exists in AxDB are dropped client-side");
            sql.AppendLine("-- Not executed when no missing row has a SysRowVersion value (it could only return rows AxDB has)");
            sql.AppendLine();
            sql.AppendLine("-- B4b: missing rows the query above did not return - rows without a SysRowVersion value");
            sql.AppendLine("--      (nullable rowversion: not written since the column was added) never match its filter");
            if (RecIdFetch.RowsAreTableRows(table))
            {
                sql.AppendLine($"--      Read by RecId, {RecIdFetch.BatchSize:N0} per query:");
                sql.AppendLine(RecIdFetch.BuildSql(table, Array.Empty<long>()).Replace("IN ()", "IN (<still missing RecIds>)"));
            }
            else
            {
                sql.AppendLine("--      Not possible for this SQL strategy (not a plain SELECT * FROM the table): they stay");
                sql.AppendLine("--      missing and the log says so. -truncate reloads the table.");
            }
            sql.AppendLine();
            sql.AppendLine("-- B5: SqlBulkCopy the remaining rows, then");
            sql.AppendLine($"ALTER TABLE [{table.TableName}] ENABLE TRIGGER ALL");
            sql.AppendLine("-- sequence update (below), COMMIT");
            sql.AppendLine();

            AppendSequenceUpdate(sql, table, "-- === SEQUENCE UPDATE (both branches) ===");
            sql.AppendLine();

            sql.AppendLine("-- === SAVED VALUES (both branches) ===");
            sql.AppendLine($"SELECT MAX(SysRowVersion) FROM [{table.TableName}]             -- new AxDB timestamp");
            sql.AppendLine("-- New Tier2 timestamp = MAX(SysRowVersion) of the control rows");
            sql.AppendLine("--   never above Tier2's committed rowversion read before the table: SELECT MIN_ACTIVE_ROWVERSION() - 1");

            return sql.ToString();
        }    }
}
