using DBSyncTool.Models;

namespace DBSyncTool.Helpers
{
    /// <summary>
    /// Decides whether a table of the standard route is compared BEFORE its rows are fetched.
    ///
    /// The standard route fetches the whole row set from Tier2 and then compares it with AxDB
    /// on RECVERSION (+ CREATEDDATETIME / MODIFIEDDATETIME) to find the few rows that changed.
    /// For a table that was copied before, nearly everything it fetched is thrown away again:
    /// on one configuration 874 tables / 43 million rows / 17.7 GB were read from Tier2 on
    /// every run that way. The comparison only needs those few columns, so for such a table
    /// the comparison columns are read first, compared, and only the changed and new rows are
    /// then fetched in full (CopyOrchestrator.ProcessTableDeltaFirstAsync). The rows written
    /// to AxDB are the same as with the full fetch.
    ///
    /// Pure function of <see cref="TableInfo"/>, shared by the runtime and Get SQL.
    /// </summary>
    public static class DeltaFirstRules
    {
        /// <summary>Below both limits a table is fetched in one go as before - nothing to gain.</summary>
        public const long MinRows = 10_000;
        public const decimal MinSizeMB = 10m;

        /// <summary>
        /// Eligible:
        ///  - RecId or SQL strategy (not System), no -truncate / Force truncate mode
        ///  - the table has RECID and RECVERSION (what the comparison is based on)
        ///  - it was copied before: a saved MaxRecId, or both saved timestamps (a SQL strategy
        ///    without @sysRowVersionFilter has timestamps but still takes the standard route).
        ///    A first copy has nothing to compare with and is fetched in full (or streamed).
        ///  - at least <see cref="MinRows"/> rows or <see cref="MinSizeMB"/> MB to fetch
        /// </summary>
        public static bool IsEligible(TableInfo table, out string reason)
        {
            reason = string.Empty;

            if (table.StrategyType == CopyStrategyType.System || table.UseTruncate)
                return false;

            if (!HasField(table, "RECID") || !HasField(table, "RECVERSION"))
                return false;

            // A SQL strategy only when it is "SELECT [TOP (n)] * FROM <this table> ...": then
            // its rows are the table's own rows, and fetching the changed ones by RecId gives
            // exactly what the strategy itself would have returned for them. Anything else
            // (own column list, joins, alias.*) keeps the full fetch.
            if (!RecIdFetch.RowsAreTableRows(table))
                return false;

            bool copiedBefore = table.StoredMaxRecId != null ||
                                (table.StoredTier2Timestamp != null && table.StoredAxDBTimestamp != null);
            if (!copiedBefore)
                return false;

            long rows = StreamModeRules.ExpectedRows(table);
            decimal sizeMB = StreamModeRules.ExpectedSizeMB(table);
            if (rows < MinRows && sizeMB < MinSizeMB)
                return false;

            reason = $"copied before, {rows:N0} rows / {sizeMB:N0} MB to fetch " +
                     $"(threshold {MinRows:N0} rows or {MinSizeMB:N0} MB): compare first, fetch only the changed rows";
            return true;
        }

        public static bool IsEligible(TableInfo table) => IsEligible(table, out _);

        /// <summary>
        /// The columns the comparison needs, in the table's own spelling: RECID, RECVERSION and,
        /// where the table has them, CREATEDDATETIME, MODIFIEDDATETIME (comparison) and
        /// SYSROWVERSION (the Tier2 timestamp saved after the run).
        /// </summary>
        public static List<string> ControlColumns(TableInfo table)
        {
            var columns = new List<string>();
            foreach (string name in new[] { "RECID", "RECVERSION", "CREATEDDATETIME", "MODIFIEDDATETIME", "SYSROWVERSION" })
            {
                string? field = table.CopyableFields.FirstOrDefault(f => f.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (field != null)
                    columns.Add(field);
            }
            return columns;
        }

        /// <summary>The comparison query: the table's own fetch query with only the comparison columns.</summary>
        public static string BuildControlSql(TableInfo table, int recordCount)
        {
            string list = string.Join(", ", ControlColumns(table).Select(c => $"[{c}]"));

            if (table.StrategyType == CopyStrategyType.Sql && !string.IsNullOrWhiteSpace(table.SqlTemplate))
            {
                // Same replacements, in the same order, as the full fetch (CopyOrchestrator.GenerateFetchSql)
                return table.SqlTemplate
                    .Replace("@recordCount", recordCount.ToString())
                    .Replace("*", list)
                    .Replace("@sysRowVersionFilter", "(1 = 1)", StringComparison.OrdinalIgnoreCase);
            }

            return $"SELECT TOP ({recordCount}) {list} FROM [{table.TableName}] ORDER BY RecId DESC";
        }

        private static bool HasField(TableInfo table, string name) =>
            table.CopyableFields.Any(f => f.Equals(name, StringComparison.OrdinalIgnoreCase));
    }
}
