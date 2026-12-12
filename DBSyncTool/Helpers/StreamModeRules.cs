using DBSyncTool.Models;

namespace DBSyncTool.Helpers
{
    /// <summary>
    /// Decides whether a table takes the STREAM route: TRUNCATE the AxDB table, then pipe the
    /// Tier2 rows from a SqlDataReader straight into SqlBulkCopy, without loading the table into
    /// a DataTable. Only used where the final AxDB content is exactly the fetched set anyway, so
    /// the result is identical to the in-memory route - only the memory use differs.
    /// Pure function of <see cref="TableInfo"/>: used by CopyOrchestrator.ProcessSingleTableAsync
    /// (runtime), SqlPreviewBuilder (Get SQL) and the grid's Strategy column, which therefore
    /// always agree.
    /// </summary>
    public static class StreamModeRules
    {
        /// <summary>
        /// Stream when at least this many rows are expected ... The route was introduced for
        /// memory (1,000,000 rows / 500 MB). The threshold was lowered while STREAM was the only
        /// route that disabled the nonclustered indexes for the load: with all indexes enabled a
        /// 500,000-row table took 15-60 min on a busy disk, streamed 3-8 min incl. the rebuild.
        /// The in-memory TRUNCATE-mode load now disables them too (DisableIndexesThreshold, same
        /// default of 50,000 rows), so above this size the difference is mainly memory: a
        /// streamed table needs a few MB, an in-memory one about 2.4x its Tier2 size.
        /// </summary>
        public const long MinRowsToStream = 50_000;

        /// <summary>... or at least this many MB (BytesPerRow x expected rows).</summary>
        public const decimal MinSizeMBToStream = 100m;

        /// <summary>Progress line in the log every N streamed rows (SqlBulkCopy.NotifyAfter).</summary>
        public const int ProgressEveryRows = 1_000_000;

        /// <summary>
        /// Rows the table is expected to deliver: the whole table for System and SQL strategies
        /// (a custom query can return everything, so Tier2RowCount is the safe upper bound),
        /// MIN(records to copy, Tier2 rows) for a RecId strategy.
        /// </summary>
        public static long ExpectedRows(TableInfo table)
        {
            return table.StrategyType == CopyStrategyType.RecId
                ? Math.Min(Math.Max(table.RecordsToCopy, 0), table.Tier2RowCount)
                : table.Tier2RowCount;
        }

        /// <summary>
        /// Expected size in MB = BytesPerRow x expected rows (BytesPerRow = reserved pages incl.
        /// indexes / rows from sys.dm_db_partition_stats, the same measure as Est Size(MB)).
        /// </summary>
        public static decimal ExpectedSizeMB(TableInfo table)
        {
            long rows = ExpectedRows(table);
            return table.BytesPerRow > 0 && rows > 0
                ? (decimal)table.BytesPerRow * rows / 1_000_000m
                : 0m;
        }

        /// <summary>True when the expected data reaches one of the thresholds.</summary>
        public static bool IsLarge(TableInfo table)
        {
            return ExpectedRows(table) >= MinRowsToStream || ExpectedSizeMB(table) >= MinSizeMBToStream;
        }

        /// <summary>
        /// Eligibility (checked in this order, mirroring the routing System → UseTruncate
        /// → optimized → standard):
        ///  - System table: yes (always TRUNCATE + full copy)
        ///  - UseTruncate (-truncate / Force truncate mode): yes, any strategy (TRUNCATE + full fetch)
        ///  - optimized mode (both saved timestamps present): never - incremental only loads
        ///    RecId + SysRowVersion control data
        ///  - RecId strategy copying the whole table (records to copy >= Tier2 rows) for the
        ///    FIRST time (no saved timestamps and no saved MaxRecId): yes - the table is filled
        ///    from scratch anyway.
        ///  - the same table once it has a saved MaxRecId (a table without SysRowVersion that was
        ///    copied before): never. The standard route fetches it, compares it with AxDB and
        ///    writes only the changed rows; streaming would TRUNCATE and reload the whole table
        ///    and rebuild its indexes on every run (measured on 56 such tables in one daily run:
        ///    13 minutes of table time became 61, with the same end state).
        ///  - everything else (newest-N RecId copies, SQL strategies without -truncate): never
        /// and in every "yes" case only when <see cref="IsLarge"/>.
        /// </summary>
        public static bool ShouldStream(TableInfo table, out string reason)
        {
            reason = string.Empty;

            string why;
            if (table.StrategyType == CopyStrategyType.System)
            {
                why = "System table (TRUNCATE + whole table)";
            }
            else if (table.UseTruncate)
            {
                why = "-truncate / Force truncate mode (TRUNCATE + full fetch)";
            }
            else if (table.UseOptimizedMode)
            {
                return false;
            }
            else if (table.StrategyType == CopyStrategyType.RecId &&
                     table.Tier2RowCount > 0 &&
                     table.RecordsToCopy >= table.Tier2RowCount &&
                     table.StoredMaxRecId == null)
            {
                why = $"first copy of the whole table ({table.RecordsToCopy:N0} >= {table.Tier2RowCount:N0} Tier2 rows, " +
                      "no saved values) - AxDB ends equal to the fetched set";
            }
            else
            {
                return false;
            }

            if (!IsLarge(table))
                return false;

            reason = $"{why}; expected {ExpectedRows(table):N0} rows / {ExpectedSizeMB(table):N0} MB " +
                     $"(threshold {MinRowsToStream:N0} rows or {MinSizeMBToStream:N0} MB)";
            return true;
        }

        public static bool ShouldStream(TableInfo table) => ShouldStream(table, out _);
    }
}
