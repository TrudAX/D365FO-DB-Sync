using DBSyncTool.Helpers;
using Microsoft.Data.SqlClient;

namespace DBSyncTool.Services
{
    /// <summary>
    /// Keeps the ROW / PAGE compression of an index that is disabled for a load.
    ///
    /// SQL Server forgets the compression of a disabled nonclustered index: a plain
    /// ALTER INDEX ... REBUILD after a DISABLE brings it back uncompressed. So the compression is
    /// stored in an extended property of the index before the DISABLE and named in the REBUILD.
    /// Like the <see cref="StreamIndexSql.MarkerName"/> marker it lives in the database, so it is
    /// still there when the process was killed and Rebuild Indexes repairs the table later.
    /// Used by both routes that disable indexes (STREAM and in-memory TRUNCATE) and by Rebuild Indexes.
    /// </summary>
    public static class IndexCompressionKeeper
    {
        public const string PropertyName = "DBSyncTool_IndexCompression";

        /// <summary>
        /// Stores the compression of an enabled index; replaces a value left by an earlier run.
        /// Nothing is stored for an uncompressed index, a columnstore index, or an index whose
        /// partitions are compressed differently.
        /// NOLOCK: SQL Server scans the sys.partitions rows of all tables, and ALTER INDEX ... REBUILD keeps
        /// the rows of its index locked until it ends. Without the hint this query waits for the rebuilds of
        /// other tables and times out. The dirty read is acceptable: no other worker changes this index, and
        /// a missed value only means that it is rebuilt uncompressed.
        /// </summary>
        public static string RememberSql(string tableName, string indexName) =>
            $@"DECLARE @compression nvarchar(60) =
    (SELECT CASE WHEN MIN(p.data_compression) = MAX(p.data_compression) THEN MAX(p.data_compression_desc) END
       FROM sys.indexes i
       JOIN sys.partitions p WITH (NOLOCK) ON p.object_id = i.object_id AND p.index_id = i.index_id
      WHERE {IndexFilter(tableName, indexName)});
{ForgetSql(tableName, indexName)};
IF @compression IN (N'ROW', N'PAGE')
    EXEC sys.sp_addextendedproperty @name = N'{PropertyName}', @value = @compression, {StreamIndexSql.IndexTarget(tableName, indexName)}";

        /// <summary>Returns the stored compression, no row when there is none.</summary>
        public static string RecallSql(string tableName, string indexName) =>
            $"SELECT CONVERT(nvarchar(60), ep.value) {FromProperty(tableName, indexName)}";

        public static string ForgetSql(string tableName, string indexName) =>
            $"IF EXISTS (SELECT 1 {FromProperty(tableName, indexName)}) " +
            $"EXEC sys.sp_dropextendedproperty @name = N'{PropertyName}', {StreamIndexSql.IndexTarget(tableName, indexName)}";

        /// <summary>Adds the compression to an ALTER INDEX ... REBUILD statement.</summary>
        public static string WithCompression(string rebuildSql, string? compression) =>
            compression is "ROW" or "PAGE" ? $"{rebuildSql} WITH (DATA_COMPRESSION = {compression})" : rebuildSql;

        /// <summary>Run before the DISABLE.</summary>
        public static async Task RememberAsync(string tableName, string indexName, SqlConnection connection,
            int timeoutSeconds, CancellationToken cancellationToken)
        {
            using var command = new SqlCommand(RememberSql(tableName, indexName), connection) { CommandTimeout = timeoutSeconds };
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        /// <summary>
        /// Reads the stored compression and returns the REBUILD statement to run. The read can wait
        /// behind a schema lock on the table, like the REBUILD, so <paramref name="timeoutSeconds"/> must be the timeout
        /// of the REBUILD: a shorter one would leave the index disabled.
        /// </summary>
        public static async Task<string> GetRebuildSqlAsync(string rebuildSql, string tableName, string indexName,
            SqlConnection connection, int timeoutSeconds)
        {
            using var command = new SqlCommand(RecallSql(tableName, indexName), connection) { CommandTimeout = timeoutSeconds };
            return WithCompression(rebuildSql, await command.ExecuteScalarAsync(CancellationToken.None) as string);
        }

        /// <summary>
        /// Run after a successful REBUILD. Never throws: a value left on an enabled index is
        /// harmless, it is replaced before the next DISABLE.
        /// </summary>
        public static async Task ForgetAsync(string tableName, string indexName, SqlConnection connection,
            int timeoutSeconds, Action<string> logger)
        {
            try
            {
                using var command = new SqlCommand(ForgetSql(tableName, indexName), connection) { CommandTimeout = timeoutSeconds };
                await command.ExecuteNonQueryAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger($"[AxDB] WARNING: {tableName}: index {indexName} rebuilt, but its property {PropertyName} could not be removed: {ex.Message}");
            }
        }

        private static string IndexFilter(string tableName, string indexName) =>
            $"i.object_id = OBJECT_ID({StreamIndexSql.Literal(StreamIndexSql.QualifiedTable(tableName))}) AND i.name = {StreamIndexSql.Literal(indexName)}";

        private static string FromProperty(string tableName, string indexName) =>
            "FROM sys.extended_properties ep JOIN sys.indexes i ON ep.class = 7 AND ep.major_id = i.object_id AND ep.minor_id = i.index_id " +
            $"WHERE ep.name = N'{PropertyName}' AND {IndexFilter(tableName, indexName)}";
    }
}
