using System.Text.RegularExpressions;
using DBSyncTool.Models;

namespace DBSyncTool.Helpers
{
    /// <summary>
    /// Fetching a known set of rows from Tier2 by RecId (WHERE RecId IN (...), in batches) -
    /// for the cases where the rows to fetch are known exactly and no SysRowVersion range
    /// describes them (Tier2DataService.FetchRowsByRecIdAsync runs the queries).
    /// </summary>
    public static class RecIdFetch
    {
        /// <summary>RecIds per query.</summary>
        public const int BatchSize = 2_000;

        /// <summary>One batch: the full rows (all copyable fields) of the given RecIds.</summary>
        public static string BuildSql(TableInfo table, IEnumerable<long> recIds)
        {
            string list = string.Join(", ", table.CopyableFields.Select(f => $"[{f}]"));
            return $"SELECT {list} FROM [{table.TableName}] WHERE RecId IN ({string.Join(",", recIds)})";
        }

        /// <summary>
        /// True when the rows the table's strategy delivers are the table's own rows, so that
        /// reading them by RecId from the table gives exactly what the strategy itself would
        /// have returned for them: a RecId strategy, or a SQL strategy of the form
        /// "SELECT [TOP (n)] * FROM &lt;this table&gt; ...". Anything else (own column list,
        /// joins, alias.*) is not fetched by RecId.
        /// </summary>
        public static bool RowsAreTableRows(TableInfo table)
        {
            return table.StrategyType switch
            {
                CopyStrategyType.RecId => true,
                CopyStrategyType.Sql => IsPlainSelectStar(table.SqlTemplate, table.TableName),
                _ => false
            };
        }

        /// <summary>
        /// True for "SELECT [TOP (n | @recordCount)] * FROM [table] ..." with a single asterisk
        /// in the whole text (so no COUNT(*), no multiplication, no second star).
        /// </summary>
        public static bool IsPlainSelectStar(string? sqlTemplate, string tableName)
        {
            if (string.IsNullOrWhiteSpace(sqlTemplate) || sqlTemplate.Count(c => c == '*') != 1)
                return false;

            string pattern = @"^\s*SELECT\s+(TOP\s*\(\s*(@recordCount|\d+)\s*\)\s+)?\*\s+FROM\s+(\[?dbo\]?\.)?\[?" +
                             Regex.Escape(tableName) + @"\]?(\s|$)";
            return Regex.IsMatch(sqlTemplate, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
    }
}
