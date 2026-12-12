using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using DBSyncTool.Models;
using DBSyncTool.Helpers;

namespace DBSyncTool.Services
{
    public class CopyOrchestrator
    {
        private readonly AppConfiguration _config;
        private Tier2DataService _tier2Service;
        private AxDbDataService _axDbService;
        private readonly Action<string> _logger;
        private readonly TimestampManager _timestampManager;
        private readonly MaxRecIdManager _maxRecIdManager;

        private readonly List<TableInfo> _tables = new List<TableInfo>();
        private readonly object _tablesLock = new object();
        private CancellationTokenSource? _cancellationTokenSource;

        public event EventHandler<List<TableInfo>>? TablesUpdated;
        public event EventHandler<string>? StatusUpdated;
        public event EventHandler? TimestampsUpdated;
        public event EventHandler? MaxRecIdsUpdated;

        /// <summary>
        /// How many tables may fail before Process Tables / Retry Failed stops itself.
        /// 1 (default): stop on the first failure, so a general problem (AxDB log full, connection
        /// lost) does not churn through every remaining table. An unattended run can raise it to
        /// get past individual bad tables; the failed ones are still reported.
        /// </summary>
        public int MaxFailedTables { get; set; } = 1;

        // Tier2 "committed up to" rowversion (Tier2DataService.GetCommittedRowVersionAsync),
        // shared by the workers and re-read at most every CommitBoundMaxAgeSeconds
        private const int CommitBoundMaxAgeSeconds = 5;
        private const long OpenTransactionWarningRowVersions = 1_000_000;
        private readonly SemaphoreSlim _commitBoundLock = new(1, 1);
        private byte[]? _commitBound;
        private long _commitBoundReadAt;        // Stopwatch timestamp of the last read; 0 = not read yet
        private bool _commitBoundUnavailable;   // Tier2 cannot report it: timestamps are saved as before

        /// <summary>
        /// The Tier2 committed-rowversion bound for a table that is about to be read. A value
        /// read a few seconds ago is reused: an older bound is only lower, which is the safe
        /// direction. Returns null when Tier2 cannot report it (then nothing is capped).
        /// </summary>
        private async Task<byte[]?> GetTier2CommitBoundAsync(CancellationToken cancellationToken)
        {
            await _commitBoundLock.WaitAsync(cancellationToken);
            try
            {
                if (_commitBoundUnavailable)
                    return null;

                if (_commitBoundReadAt != 0 &&
                    Stopwatch.GetElapsedTime(_commitBoundReadAt).TotalSeconds < CommitBoundMaxAgeSeconds)
                    return _commitBound;

                try
                {
                    long readAt = Stopwatch.GetTimestamp();   // before the query: the value is at least this old
                    var (bound, behind) = await _tier2Service.GetCommittedRowVersionAsync(cancellationToken);
                    if (_commitBoundReadAt == 0)
                    {
                        _logger($"Tier2 committed rowversion: {TimestampHelper.ToHexString(bound)} (saved Tier2 timestamps never exceed the value read before a table is copied)");
                        if (behind > OpenTransactionWarningRowVersions)
                        {
                            _logger($"WARNING: a Tier2 transaction has been open for {behind:N0} rowversions. Until it ends, everything changed in Tier2 since it started " +
                                    "is copied again by the next run (correct, but more work) - check Tier2 for a long-running or abandoned transaction");
                        }
                    }
                    _commitBound = bound;
                    _commitBoundReadAt = readAt;
                    return bound;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (_commitBoundReadAt != 0)
                        return _commitBound;   // keep the last value: it is older, so still safe

                    _commitBoundUnavailable = true;
                    _logger($"Warning: Tier2 did not return MIN_ACTIVE_ROWVERSION ({ex.Message}) - saved Tier2 timestamps are not capped in this run");
                    return null;
                }
            }
            finally
            {
                _commitBoundLock.Release();
            }
        }

        /// <summary>Forget the cached bound: a new operation starts (possibly on a new Tier2 connection).</summary>
        private void ResetTier2CommitBound()
        {
            _commitBound = null;
            _commitBoundReadAt = 0;
            _commitBoundUnavailable = false;
        }

        /// <summary>
        /// The Tier2 timestamp to save for a table: the highest rowversion that was read, but
        /// never above the committed bound taken before the table was read
        /// (<see cref="TableInfo.Tier2CommitBound"/>). Without the cap a later incremental run
        /// skips, for good, a row that
        ///  - was changed in Tier2 after it was read while later rows of the same table were
        ///    still being read (chunked STREAM route, or the second query of the incremental route), or
        ///  - was written by a Tier2 transaction that was still open when the table was read.
        /// Such rows have a rowversion above the bound, so the next run sees them as changed.
        /// </summary>
        private byte[] CapTier2Timestamp(TableInfo table, byte[] maxRead)
        {
            byte[]? bound = table.Tier2CommitBound;
            if (bound == null || TimestampHelper.CompareTimestamp(maxRead, bound) <= 0)
                return maxRead;

            _logger($"[{table.TableName}] Tier2 timestamp to save lowered from {TimestampHelper.ToHexString(maxRead)} to {TimestampHelper.ToHexString(bound)}: " +
                    "rows changed in Tier2 while the table was copied (or a Tier2 transaction was still open) - the next run picks them up");
            return bound;
        }

        /// <summary>
        /// Optional: true when the connection credentials should be replaced before the next
        /// table starts (JIT credentials about to expire). Must be cheap and thread-safe.
        /// </summary>
        public Func<bool>? CredentialRenewalDue { get; set; }

        /// <summary>
        /// Optional: replaces the credentials in the configuration. Called by Process Tables /
        /// Retry Failed between two tables while no table is in flight - a new JIT credential
        /// revokes the previous login at once, open sessions included, so a table still running
        /// would fail; afterwards both data services are rebuilt from the configuration. Must not
        /// throw for a failed renewal.
        /// </summary>
        public Func<CancellationToken, Task>? RenewCredentialsAsync { get; set; }

        private WorkerPauseGate _renewalGate = new();

        /// <summary>
        /// Next table for a worker, or null when the queue is empty. Before a table is handed
        /// out, due credentials are renewed: new tables wait, all tables in flight finish (no time limit), the
        /// credentials are replaced and the data services reconnect with them.
        /// The caller must call _renewalGate.Exit() when the table is finished.
        /// </summary>
        private async Task<TableInfo?> NextTableAsync(ConcurrentQueue<TableInfo> queue, CancellationToken cancellationToken)
        {
            if (queue.IsEmpty)
                return null;

            await _renewalGate.EnterAsync(
                () => RenewCredentialsAsync != null && CredentialRenewalDue?.Invoke() == true,
                async ct =>
                {
                    await RenewCredentialsAsync!(ct);
                    _tier2Service = new Tier2DataService(_config.Tier2Connection, _logger);
                    _axDbService = new AxDbDataService(_config.AxDbConnection, _logger);
                    _logger("Credential renewal finished - continuing with the next tables");
                },
                inFlight => _logger(inFlight > 0
                    ? $"Credentials are due for renewal: no new table starts, waiting for {inFlight} running table(s) to finish " +
                      "(a new JIT credential revokes the current one at once, so no table may be running)"
                    : "Credentials are due for renewal: no table is running, renewing now"),
                cancellationToken);

            if (queue.TryDequeue(out var table))
                return table;

            _renewalGate.Exit();
            return null;
        }

        public CopyOrchestrator(AppConfiguration config, Action<string> logger)
        {
            _config = config;
            _tier2Service = new Tier2DataService(config.Tier2Connection, logger);
            _axDbService = new AxDbDataService(config.AxDbConnection, logger);
            _logger = logger;
            _timestampManager = new TimestampManager();
            _timestampManager.LoadFromConfig(config);
            _maxRecIdManager = new MaxRecIdManager();
            _maxRecIdManager.LoadFromConfig(config);
        }

        public List<TableInfo> GetTables()
        {
            lock (_tablesLock) return _tables.ToList();
        }

        /// <summary>
        /// Names from the three System tables lists, taking only the lists whose copy toggle
        /// is on. Uppercased and deduplicated, matching how Tier2 stores table names.
        /// </summary>
        private HashSet<string> GetEnabledSystemTableNames()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddSystemGroup(bool enabled, string list)
            {
                if (!enabled) return;
                foreach (var n in GetPatterns(list))
                    names.Add(n.ToUpper());
            }

            AddSystemGroup(_config.CopySystemTables, _config.SystemTables);
            AddSystemGroup(_config.CopySystemTables2, _config.SystemTables2);
            AddSystemGroup(_config.CopySystemTables3, _config.SystemTables3);

            return names;
        }

        /// <summary>
        /// Drops the data a table is holding (fetched rows and control data).
        /// </summary>
        private static void ReleaseTableMemory(TableInfo table)
        {
            table.CachedData?.Dispose();
            table.CachedData = null;
            table.ControlData?.Dispose();
            table.ControlData = null;
        }

        /// <summary>
        /// Stage 1: Discover Tables
        /// </summary>
        public async Task PrepareTableListAsync()
        {
            _cancellationTokenSource = new CancellationTokenSource();
            var cancellationToken = _cancellationTokenSource.Token;

            try
            {
                _logger("Starting Discover Tables...");
                lock (_tablesLock) _tables.Clear();

                // Parse and validate strategy overrides
                var strategyOverrides = ParseStrategyOverrides(_config.StrategyOverrides);

                // Get inclusion patterns early to check for single table optimization
                var inclusionPatterns = GetPatterns(_config.TablesToInclude);

                // The three System tables lists (exact names) — only the enabled ones.
                // These are copied with a full TRUNCATE + insert even if absent from
                // SQLDICTIONARY. Names are deduplicated across the lists.
                var systemTableNames = GetEnabledSystemTableNames();

                // Optimization: If only one specific table (no wildcard), pass it to discovery queries
                string? specificTableName = null;
                if (inclusionPatterns.Count == 1 && !inclusionPatterns[0].Contains("*"))
                {
                    // Convert to uppercase for SQLDICTIONARY queries (D365 stores table names in uppercase)
                    specificTableName = inclusionPatterns[0].ToUpper();
                    _logger($"Single table optimization: filtering discovery to '{specificTableName}'");
                }

                // ========== LOAD SQLDICTIONARY CACHES ONCE ==========
                _logger("─────────────────────────────────────────────");
                var tier2Cache = await _tier2Service.LoadSqlDictionaryCacheAsync(specificTableName);
                var axDbCache = await _axDbService.LoadSqlDictionaryCacheAsync(specificTableName);
                _logger("─────────────────────────────────────────────");
                // ====================================================

                // Discover tables from Tier2 (include empty tables when force truncate is enabled)
                _logger("Discovering tables from Tier2...");
                var discoveredTables = await _tier2Service.DiscoverTablesAsync(specificTableName, includeEmpty: _config.TruncateAllTables);
                _logger($"Discovered {discoveredTables.Count} tables");

                // Pre-load non-empty AxDB table names for fast lookup (used when truncate mode includes empty Tier2 tables)
                HashSet<string>? axdbNonEmptyTables = null;
                if (_config.TruncateAllTables && discoveredTables.Any(t => t.RowCount == 0))
                {
                    _logger("Loading AxDB non-empty table list for truncate mode...");
                    axdbNonEmptyTables = await _axDbService.GetNonEmptyTableNamesAsync(cancellationToken);
                    _logger($"Found {axdbNonEmptyTables.Count} non-empty tables in AxDB");
                }

                // Combine TablesToExclude and SystemExcludedTables
                var combinedExclusions = CombineExclusionPatterns(_config.TablesToExclude, _config.SystemExcludedTables);
                var exclusionPatterns = GetPatterns(combinedExclusions);

                // AxDB row counts: size proxy for SQL-filter estimates of tables already in sync
                // (see SizeEstimate). One cheap query, only when SQL strategies exist.
                Dictionary<string, long>? axDbRowCounts = null;
                if (strategyOverrides.Values.Any(s => s.StrategyType == CopyStrategyType.Sql))
                    axDbRowCounts = await _axDbService.GetTableRowCountsAsync(cancellationToken);

                var excludedFields = GetExcludedFieldsMap(_config.FieldsToExclude);

                int skipped = 0;
                int processed = 0;

                foreach (var (tableName, rowCount, sizeGB, bytesPerRow) in discoveredTables)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // Skip tables handled separately as System tables (full TRUNCATE + insert)
                    if (systemTableNames.Contains(tableName))
                        continue;

                    // Apply inclusion patterns
                    if (!MatchesAnyPattern(tableName, inclusionPatterns))
                        continue;

                    // Apply exclusion patterns
                    if (MatchesAnyPattern(tableName, exclusionPatterns))
                    {
                        // If ShowExcludedTables is enabled and table has at least 1 record, add it with Excluded status
                        if (_config.ShowExcludedTables && rowCount > 0)
                        {
                            lock (_tablesLock)
                            {
                                _tables.Add(new TableInfo
                                {
                                    TableName = tableName,
                                    Tier2RowCount = rowCount,
                                    Tier2SizeGB = sizeGB,
                                    Status = TableStatus.Excluded
                                });
                            }
                        }
                        skipped++;
                        continue;
                    }

                    // Determine copy strategy
                    var strategy = GetStrategy(tableName, strategyOverrides);

                    // Skip empty Tier2 tables unless AxDB has rows (truncate mode only).
                    // -notruncate tables are never truncated, so there is nothing to do for them.
                    if (rowCount == 0)
                    {
                        if (axdbNonEmptyTables == null || !axdbNonEmptyTables.Contains(tableName))
                        {
                            skipped++;
                            continue;
                        }
                        if (strategy.NoTruncate)
                        {
                            _logger($"[Truncate] {tableName}: 0 rows in Tier2 but -notruncate — skipped");
                            skipped++;
                            continue;
                        }
                        _logger($"[Truncate] {tableName}: 0 rows in Tier2, has rows in AxDB — will truncate");
                    }

                    // ========== USE CACHE INSTEAD OF DATABASE QUERIES ==========
                    // Get TableID from Tier2 cache (no database query!)
                    var tier2TableId = tier2Cache.GetTableId(tableName);
                    if (tier2TableId == null)
                    {
                        _logger($"Table {tableName} not found in Tier2 SQLDICTIONARY, skipping");
                        skipped++;
                        continue;
                    }

                    // Get TableID from AxDB cache (no database query!)
                    var axDbTableId = axDbCache.GetTableId(tableName);
                    if (axDbTableId == null)
                    {
                        _logger($"Table {tableName} not found in AxDB SQLDICTIONARY, skipping");
                        skipped++;
                        continue;
                    }

                    // Get fields from caches (no database queries!)
                    var tier2Fields = tier2Cache.GetFields(tier2TableId.Value) ?? new List<string>();
                    var axDbFields = axDbCache.GetFields(axDbTableId.Value) ?? new List<string>();
                    // ===========================================================

                    // Calculate copyable fields (intersection minus excluded)
                    var copyableFields = tier2Fields.Intersect(axDbFields, StringComparer.OrdinalIgnoreCase).ToList();
                    var tableExcludedFields = excludedFields.ContainsKey(tableName.ToUpper())
                        ? excludedFields[tableName.ToUpper()]
                        : new List<string>();
                    var globalExcludedFields = excludedFields.ContainsKey("")
                        ? excludedFields[""]
                        : new List<string>();

                    copyableFields = copyableFields
                        .Where(f => !tableExcludedFields.Contains(f.ToUpper()))
                        .Where(f => !globalExcludedFields.Contains(f.ToUpper()))
                        .ToList();

                    if (copyableFields.Count == 0)
                    {
                        _logger($"Table {tableName} has no copyable fields, skipping");
                        skipped++;
                        continue;
                    }

                    // Generate fetch SQL
                    string fetchSql = GenerateFetchSql(tableName, copyableFields, strategy);

                    // Calculate records to copy based on strategy
                    long recordsToCopy = strategy.StrategyType switch
                    {
                        CopyStrategyType.RecId => strategy.RecIdCount ?? _config.DefaultRecordCount,
                        CopyStrategyType.Sql => strategy.RecIdCount ?? _config.DefaultRecordCount,
                        _ => _config.DefaultRecordCount  // Fallback
                    };

                    // Check if optimized mode can be used (SysRowVersion optimization)
                    bool hasSysRowVersion = copyableFields
                        .Any(f => f.Equals("SYSROWVERSION", StringComparison.OrdinalIgnoreCase));

                    byte[]? tier2Ts = _timestampManager.GetTier2Timestamp(tableName);
                    byte[]? axdbTs = _timestampManager.GetAxDBTimestamp(tableName);

                    bool useOptimizedMode = hasSysRowVersion && tier2Ts != null && axdbTs != null;

                    // SQL filters: unknown size (or AxDB count when in sync) instead of the whole Tier2 table
                    long? axDbRows = axDbRowCounts != null && axDbRowCounts.TryGetValue(tableName, out var axCount) ? axCount : null;
                    decimal? sizeEstimate = SizeEstimate.EstimateMB(strategy.StrategyType, strategy.SqlTemplate,
                        recordsToCopy, rowCount, bytesPerRow, axDbRows, useOptimizedMode);

                    // Create TableInfo
                    var tableInfo = new TableInfo
                    {
                        TableName = tableName,
                        TableId = tier2TableId.Value,
                        AxDbTableId = axDbTableId.Value,
                        StrategyType = strategy.StrategyType,
                        RecIdCount = strategy.RecIdCount,
                        SqlTemplate = strategy.SqlTemplate,
                        UseTruncate = strategy.UseTruncate || (_config.TruncateAllTables && !strategy.NoTruncate),
                        NoTruncate = strategy.NoTruncate,
                        Tier2RowCount = rowCount,
                        Tier2SizeGB = sizeGB,
                        BytesPerRow = bytesPerRow,
                        RecordsToCopy = recordsToCopy,
                        EstimatedSizeMB = sizeEstimate ?? 0,
                        EstimatedSizeUnknown = sizeEstimate == null,   // after EstimatedSizeMB (its setter clears the flag)
                        AxDbRowCount = axDbRows,
                        FetchSql = fetchSql,
                        CopyableFields = copyableFields,
                        Status = TableStatus.Pending,
                        UseOptimizedMode = useOptimizedMode,
                        StoredTier2Timestamp = tier2Ts,
                        StoredAxDBTimestamp = axdbTs,
                        StoredMaxRecId = _maxRecIdManager.GetMaxRecId(tableName)
                    };

                    lock (_tablesLock) _tables.Add(tableInfo);
                    processed++;
                }

                // ========== SYSTEM TABLES (full TRUNCATE + insert, may be absent from SQLDICTIONARY) ==========
                if (systemTableNames.Count > 0)
                {
                    _logger("─────────────────────────────────────────────");
                    _logger($"Processing {systemTableNames.Count} system table(s)...");

                    // Apply Include/Exclude filters first (just like normal tables)
                    var systemCandidates = new List<string>();
                    foreach (var tableName in systemTableNames)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (!MatchesAnyPattern(tableName, inclusionPatterns))
                        {
                            _logger($"[System] {tableName}: skipped (does not match Tables to Include)");
                            skipped++;
                            continue;
                        }
                        if (MatchesAnyPattern(tableName, exclusionPatterns))
                        {
                            _logger($"[System] {tableName}: skipped (matched exclusion pattern)");
                            skipped++;
                            continue;
                        }
                        systemCandidates.Add(tableName);
                    }

                    if (systemCandidates.Count > 0)
                    {
                        // Batch-fetch all metadata in a few queries instead of per-table round-trips
                        // (Tier2 is Azure SQL — per-table queries were ~2s each).
                        var sysInfoMap = await _tier2Service.GetSystemTablesInfoAsync(systemCandidates);
                        var tier2ColsMap = await _tier2Service.GetTablesColumnsAsync(systemCandidates);
                        var axDbColsMap = await _axDbService.GetTablesColumnsAsync(systemCandidates);

                        foreach (var tableName in systemCandidates)
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            var systemInfo = BuildSystemTableInfo(tableName, sysInfoMap, tier2ColsMap, axDbColsMap);
                            if (systemInfo == null)
                            {
                                skipped++;
                                continue;
                            }

                            lock (_tablesLock) _tables.Add(systemInfo);

                            if (systemInfo.Status == TableStatus.Pending)
                                processed++;
                        }
                    }
                }

                // Calculate total estimated size (tables with an unknown size - SQL filters - are not in it)
                decimal totalEstimatedMB;
                int unknownSize;
                lock (_tablesLock)
                {
                    totalEstimatedMB = _tables.Where(t => t.Status != TableStatus.Excluded).Sum(t => t.EstimatedSizeMB);
                    unknownSize = _tables.Count(t => t.Status != TableStatus.Excluded && t.EstimatedSizeUnknown);
                }
                string unknownNote = unknownSize > 0 ? $" (+{unknownSize} SQL-filtered table(s) of unknown size)" : "";

                _logger($"Prepared {processed} tables, {skipped} skipped, {totalEstimatedMB:F2} MB to copy{unknownNote}");
                OnStatusUpdated($"Prepared {processed} tables, {skipped} skipped, {totalEstimatedMB:F2} MB to copy{unknownNote}");
                OnTablesUpdated();
            }
            catch (OperationCanceledException)
            {
                _logger("Discover Tables cancelled");
                OnStatusUpdated("Cancelled");
            }
            catch (Exception ex)
            {
                _logger($"ERROR: {ex.Message}");
                OnStatusUpdated($"Error: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// Builds a TableInfo for a System table (full TRUNCATE + insert) from pre-fetched
        /// metadata maps. Validates that the table exists in Tier2 and AxDB and that their
        /// column sets are identical. On any failure the returned TableInfo carries an error
        /// status so it is visible in the grid.
        /// </summary>
        private TableInfo? BuildSystemTableInfo(
            string tableName,
            Dictionary<string, (long RowCount, decimal SizeGB, long BytesPerRow)> sysInfoMap,
            Dictionary<string, List<string>> tier2ColsMap,
            Dictionary<string, List<string>> axDbColsMap)
        {
            // 1. Verify the table exists in Tier2. If not (e.g. typo or non-dbo table), there is
            // nothing to copy — skip it entirely rather than cluttering the grid with an error.
            if (!sysInfoMap.TryGetValue(tableName, out var tier2Info))
            {
                _logger($"[System] {tableName}: not found in Tier2 (skipped)");
                return null;
            }

            var info = new TableInfo
            {
                TableName = tableName,
                StrategyType = CopyStrategyType.System,
                UseTruncate = true,
                Status = TableStatus.Pending
            };

            info.Tier2RowCount = tier2Info.RowCount;
            info.Tier2SizeGB = tier2Info.SizeGB;
            info.BytesPerRow = tier2Info.BytesPerRow;
            info.RecordsToCopy = tier2Info.RowCount;            // whole table is copied
            info.EstimatedSizeMB = tier2Info.SizeGB * 1024m;    // full table size

            // 2. Get columns from both databases (INFORMATION_SCHEMA, not SQLDICTIONARY)
            var tier2Columns = tier2ColsMap.TryGetValue(tableName, out var t2c) ? t2c : new List<string>();
            var axDbColumns = axDbColsMap.TryGetValue(tableName, out var axc) ? axc : new List<string>();

            if (axDbColumns.Count == 0)
            {
                info.Status = TableStatus.FetchError;
                info.Error = "Table not found in AxDB";
                _logger($"[System] {tableName}: not found in AxDB (skipped)");
                return info;
            }

            // 3. Require identical schema between Tier2 and AxDB
            var tier2Set = new HashSet<string>(tier2Columns, StringComparer.OrdinalIgnoreCase);
            var axDbSet = new HashSet<string>(axDbColumns, StringComparer.OrdinalIgnoreCase);
            var onlyTier2 = tier2Set.Except(axDbSet, StringComparer.OrdinalIgnoreCase).ToList();
            var onlyAxDb = axDbSet.Except(tier2Set, StringComparer.OrdinalIgnoreCase).ToList();

            if (onlyTier2.Count > 0 || onlyAxDb.Count > 0)
            {
                var parts = new List<string>();
                if (onlyTier2.Count > 0) parts.Add($"Tier2-only: {string.Join(",", onlyTier2)}");
                if (onlyAxDb.Count > 0) parts.Add($"AxDB-only: {string.Join(",", onlyAxDb)}");
                info.Status = TableStatus.FetchError;
                info.Error = "Schema mismatch — " + string.Join("; ", parts);
                _logger($"[System] {tableName}: {info.Error}");
                return info;
            }

            // Identical schema: copy all columns (Tier2 ordering)
            info.CopyableFields = tier2Columns;
            string fieldList = string.Join(", ", tier2Columns.Select(f => $"[{f}]"));
            info.FetchSql = $"SELECT {fieldList} FROM [{tableName}]";
            _logger($"[System] {tableName}: {tier2Columns.Count} columns, {info.Tier2RowCount:N0} rows, {info.EstimatedSizeMB:F2} MB — full copy");

            return info;
        }

        /// <summary>
        /// Stage 2: Process Tables (Fetch + Insert merged)
        /// Each worker fetches one table, inserts it, clears memory, then moves to next table
        /// </summary>
        public async Task ProcessTablesAsync()
        {
            _cancellationTokenSource = new CancellationTokenSource();
            var cancellationToken = _cancellationTokenSource.Token;
            var cts = _cancellationTokenSource;  // capture for auto-stop on failure

            try
            {
                _logger("─────────────────────────────────────────────");
                _logger("Starting Process Tables...");

                // Pick up configuration edits made since the list was discovered (connection,
                // Tables to Exclude, Copy strategy), so a table that failed can be fixed and
                // this button pressed again. Already inserted tables are never re-processed.
                _tier2Service = new Tier2DataService(_config.Tier2Connection, _logger);
                // AxDB too: its credentials may have been replaced (e.g. new JIT credentials)
                _axDbService = new AxDbDataService(_config.AxDbConnection, _logger);
                _renewalGate = new WorkerPauseGate();
                ResetTier2CommitBound();
                await ReapplyFiltersAndStrategiesAsync();

                var pendingTables = _tables.Where(t => t.Status == TableStatus.Pending).ToList();
                if (pendingTables.Count == 0)
                {
                    _logger("No pending tables to process");
                    return;
                }

                var stopwatch = Stopwatch.StartNew();
                int completed = 0;
                int failed = 0;

                // Pre-calculate total MB for progress estimation (avoid O(n²) LINQ inside loop)
                // Each table's estimate is captured now: processing replaces EstimatedSizeMB with
                // the size actually fetched (e.g. a SQL strategy estimated from the default record
                // count), so summing the live value on completion could exceed totalMB and turn
                // the remaining time negative.
                // (TableInfo has no Equals override, so the key compares by reference)
                var estimateAtStartMB = pendingTables.ToDictionary(t => t, t => t.EstimatedSizeMB);
                decimal totalMB = estimateAtStartMB.Values.Sum();
                long completedMB = 0;  // Use Interlocked for thread-safe updates

                // Use explicit worker pattern with ConcurrentQueue for true N-way parallelism
                // Each worker runs independently, pulling tables from the queue
                var tableQueue = new ConcurrentQueue<TableInfo>(pendingTables);
                int totalCount = pendingTables.Count;

                // Create exactly N worker tasks
                var workerTasks = Enumerable.Range(0, _config.ParallelWorkers).Select(async workerId =>
                {
                    while (await NextTableAsync(tableQueue, cancellationToken) is { } table)
                    {
                        try
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            await ProcessSingleTableAsync(table, cancellationToken);
                        }
                        finally
                        {
                            _renewalGate.Exit();
                        }

                        if (table.Status == TableStatus.Inserted)
                        {
                            Interlocked.Increment(ref completed);
                            Interlocked.Add(ref completedMB, (long)(estimateAtStartMB[table] * 100));
                        }
                        else
                        {
                            int failedNow = Interlocked.Increment(ref failed);

                            // Auto-stop: cancel the entire run on the first table failure (or the
                            // MaxFailedTables-th) so workers stop pulling new tables instead of
                            // churning through the remaining queue (e.g. when the AxDB transaction
                            // log is full). Remaining queued tables stay Pending; failed ones can be retried.
                            if (!cancellationToken.IsCancellationRequested)
                            {
                                if (failedNow >= MaxFailedTables)
                                {
                                    _logger($"Auto-stopping run: {table.TableName} failed ({table.Status}: {table.Error}). Cancelling remaining tables.");
                                    cts.Cancel();
                                }
                                else
                                {
                                    _logger($"{table.TableName} failed ({table.Status}: {table.Error}) - continuing with the other tables ({failedNow} of {MaxFailedTables} allowed failures)");
                                }
                            }
                        }

                        // Calculate progress using pre-computed values (O(1) instead of O(n))
                        var elapsed = stopwatch.Elapsed;
                        var processedCount = completed + failed;
                        decimal mbProcessed = completedMB / 100m;
                        decimal mbRemaining = Math.Max(0m, totalMB - mbProcessed);

                        // Calculate estimated time left based on transfer rate
                        string estimatedTimeStr = "";
                        if (mbProcessed > 0 && elapsed.TotalSeconds > 0)
                        {
                            decimal mbPerSecond = mbProcessed / (decimal)elapsed.TotalSeconds;
                            if (mbPerSecond > 0)
                            {
                                decimal estimatedSecondsLeft = mbRemaining / mbPerSecond;
                                estimatedTimeStr = $" | Est: {FormatTime((int)estimatedSecondsLeft)}";
                            }
                        }

                        OnStatusUpdated($"Process Tables - {processedCount}/{totalCount} | Elapsed: {FormatTime((int)elapsed.TotalSeconds)}{estimatedTimeStr}");
                        OnTablesUpdated();
                    }
                }).ToArray();

                await Task.WhenAll(workerTasks);

                stopwatch.Stop();
                var totalTime = FormatTime((int)stopwatch.Elapsed.TotalSeconds);
                var totalRecordsToCopy = pendingTables.Sum(t => t.RecordsToCopy);
                var workers = _config.ParallelWorkers;
                var alias = _config.Alias;

                _logger($"Processed {completed} tables successfully, {failed} failed | Records: {totalRecordsToCopy:N0} | Workers: {workers} | Alias: {alias} | Total time: {totalTime}");
                OnStatusUpdated($"Processed {completed} tables, {failed} failed | Time: {totalTime}");
            }
            catch (OperationCanceledException)
            {
                _logger("Process Tables cancelled");
                OnStatusUpdated("Cancelled");
            }
            catch (Exception ex)
            {
                _logger($"ERROR: {ex.Message}");
                OnStatusUpdated($"Error: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// Stage 3: Retry Failed Tables
        /// Retries tables with FetchError or InsertError status
        /// </summary>
        public async Task RetryFailedAsync()
        {
            _cancellationTokenSource = new CancellationTokenSource();
            var cancellationToken = _cancellationTokenSource.Token;
            var cts = _cancellationTokenSource;  // capture for auto-stop on failure

            try
            {
                _logger("─────────────────────────────────────────────");
                _logger("Starting Retry Failed...");

                // Refresh Tier2 connection using the latest configuration before retrying
                _logger("Refreshing Tier2 connection before retry");
                _tier2Service = new Tier2DataService(_config.Tier2Connection, _logger);
                // AxDB too: its credentials may have been replaced (e.g. new JIT credentials)
                _axDbService = new AxDbDataService(_config.AxDbConnection, _logger);
                _renewalGate = new WorkerPauseGate();
                ResetTier2CommitBound();

                var failedTables = _tables
                    .Where(t => t.Status == TableStatus.FetchError ||
                               t.Status == TableStatus.InsertError)
                    .ToList();

                if (failedTables.Count == 0)
                {
                    _logger("No failed tables to retry");
                    return;
                }

                _logger($"Retrying {failedTables.Count} failed tables");

                // Reset failed tables to Pending for retry
                foreach (var table in failedTables)
                {
                    table.Status = TableStatus.Pending;
                    table.Error = string.Empty;
                    // Dispose and clear cached data to force re-fetch with fresh data
                    table.CachedData?.Dispose();
                    table.CachedData = null;
                    table.ControlData?.Dispose();
                    table.ControlData = null;
                }

                OnTablesUpdated();

                int completed = 0;
                int failed = 0;

                // Use explicit worker pattern with ConcurrentQueue
                var tableQueue = new ConcurrentQueue<TableInfo>(failedTables);
                int totalCount = failedTables.Count;

                var workerTasks = Enumerable.Range(0, _config.ParallelWorkers).Select(async workerId =>
                {
                    while (await NextTableAsync(tableQueue, cancellationToken) is { } table)
                    {
                        try
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            await ProcessSingleTableAsync(table, cancellationToken);
                        }
                        finally
                        {
                            _renewalGate.Exit();
                        }

                        if (table.Status == TableStatus.Inserted)
                        {
                            Interlocked.Increment(ref completed);
                        }
                        else
                        {
                            int failedNow = Interlocked.Increment(ref failed);

                            // Auto-stop the retry run on the first failure (e.g. log still full),
                            // or on the MaxFailedTables-th
                            if (!cancellationToken.IsCancellationRequested)
                            {
                                if (failedNow >= MaxFailedTables)
                                {
                                    _logger($"Auto-stopping retry: {table.TableName} failed ({table.Status}: {table.Error}). Cancelling remaining tables.");
                                    cts.Cancel();
                                }
                                else
                                {
                                    _logger($"{table.TableName} failed ({table.Status}: {table.Error}) - continuing with the other tables ({failedNow} of {MaxFailedTables} allowed failures)");
                                }
                            }
                        }

                        OnStatusUpdated($"Retry Failed - {completed + failed}/{totalCount} tables");
                        OnTablesUpdated();
                    }
                }).ToArray();

                await Task.WhenAll(workerTasks);

                _logger($"Retry completed: {completed} succeeded, {failed} failed");
                OnStatusUpdated($"Retry: {completed} succeeded, {failed} failed");
            }
            catch (OperationCanceledException)
            {
                _logger("Retry Failed cancelled");
                OnStatusUpdated("Cancelled");
            }
            catch (Exception ex)
            {
                _logger($"ERROR: {ex.Message}");
                OnStatusUpdated($"Error: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// Re-apply copy strategy for a single table from current configuration
        /// </summary>
        private async Task ReapplyStrategyForTable(TableInfo table)
        {
            // System tables: re-validate existence/schema and regenerate full-copy SQL,
            // keeping the System strategy (never fall through to RecId/SQL parsing).
            if (table.StrategyType == CopyStrategyType.System)
            {
                var names = new[] { table.TableName };
                var sysInfoMap = await _tier2Service.GetSystemTablesInfoAsync(names);
                var tier2ColsMap = await _tier2Service.GetTablesColumnsAsync(names);
                var axDbColsMap = await _axDbService.GetTablesColumnsAsync(names);

                var refreshed = BuildSystemTableInfo(table.TableName, sysInfoMap, tier2ColsMap, axDbColsMap);
                if (refreshed == null)
                {
                    table.Status = TableStatus.FetchError;
                    table.Error = "Table not found in Tier2";
                    _logger($"Re-applied System strategy for {table.TableName} (not found in Tier2)");
                    return;
                }

                table.StrategyType = CopyStrategyType.System;
                table.UseTruncate = true;
                table.CopyableFields = refreshed.CopyableFields;
                table.FetchSql = refreshed.FetchSql;
                table.Tier2RowCount = refreshed.Tier2RowCount;
                table.Tier2SizeGB = refreshed.Tier2SizeGB;
                table.BytesPerRow = refreshed.BytesPerRow;
                table.RecordsToCopy = refreshed.RecordsToCopy;
                table.EstimatedSizeMB = refreshed.EstimatedSizeMB;

                if (refreshed.Status == TableStatus.FetchError)
                {
                    table.Status = TableStatus.FetchError;
                    table.Error = refreshed.Error;
                }

                _logger($"Re-applied System strategy for {table.TableName}");
                return;
            }

            // Reload timestamps and MaxRecIds from config (they may have been updated)
            _logger($"[{table.TableName}] Reloading timestamps and MaxRecIds from config...");
            _timestampManager.LoadFromConfig(_config);
            _maxRecIdManager.LoadFromConfig(_config);

            // Parse strategy overrides from current config
            var strategyOverrides = ParseStrategyOverrides(_config.StrategyOverrides);

            // Get the strategy for this table
            var strategy = GetStrategy(table.TableName, strategyOverrides);

            // Debug logging
            bool hasSysRowVersion = table.CopyableFields
                .Any(f => f.Equals("SYSROWVERSION", StringComparison.OrdinalIgnoreCase));
            _logger($"[{table.TableName}] Has SysRowVersion: {hasSysRowVersion}, " +
                    $"Tier2 TS: {(_timestampManager.GetTier2Timestamp(table.TableName) != null ? "found" : "null")}, " +
                    $"AxDB TS: {(_timestampManager.GetAxDBTimestamp(table.TableName) != null ? "found" : "null")}");

            ApplyStrategyToTable(table, strategy);

            _logger($"Re-applied strategy for {table.TableName}: {table.StrategyDisplay}");
            if (table.UseOptimizedMode)
            {
                _logger($"[{table.TableName}] Optimization enabled (timestamps found)");
            }
        }

        /// <summary>
        /// Applies a parsed strategy and the saved values currently held by the timestamp /
        /// MaxRecId managers to an already discovered table: fetch SQL, record count,
        /// estimated size, TRUNCATE and optimized-mode flags. No database access - the table
        /// keeps the metadata found during Discover Tables.
        /// Returns true when something that changes the next run was actually updated.
        /// </summary>
        private bool ApplyStrategyToTable(TableInfo table, StrategyOverride strategy)
        {
            // Regenerate fetch SQL with new strategy
            string fetchSql = GenerateFetchSql(table.TableName, table.CopyableFields, strategy);

            // Calculate records to copy based on strategy
            long recordsToCopy = strategy.StrategyType switch
            {
                CopyStrategyType.RecId => strategy.RecIdCount ?? _config.DefaultRecordCount,
                CopyStrategyType.Sql => strategy.RecIdCount ?? _config.DefaultRecordCount,
                _ => _config.DefaultRecordCount  // Fallback
            };

            // Check if optimized mode can be used (from the saved values just loaded)
            bool hasSysRowVersion = table.CopyableFields
                .Any(f => f.Equals("SYSROWVERSION", StringComparison.OrdinalIgnoreCase));

            byte[]? tier2Ts = _timestampManager.GetTier2Timestamp(table.TableName);
            byte[]? axdbTs = _timestampManager.GetAxDBTimestamp(table.TableName);

            bool useOptimizedMode = hasSysRowVersion && tier2Ts != null && axdbTs != null;

            // -notruncate exempts the table from the global "Force truncate mode"; an explicit
            // -truncate on the strategy line still forces TRUNCATE.
            bool useTruncate = strategy.UseTruncate || (_config.TruncateAllTables && !strategy.NoTruncate);

            // Same estimate rule as Discover Tables (SQL filters: unknown or AxDB count when in sync);
            // uses the AxDB row count captured during discovery - no database round-trip
            decimal? sizeEstimate = SizeEstimate.EstimateMB(strategy.StrategyType, strategy.SqlTemplate,
                recordsToCopy, table.Tier2RowCount, table.BytesPerRow, table.AxDbRowCount, useOptimizedMode);

            bool changed = table.StrategyType != strategy.StrategyType ||
                           table.RecIdCount != strategy.RecIdCount ||
                           !string.Equals(table.SqlTemplate, strategy.SqlTemplate, StringComparison.Ordinal) ||
                           table.UseTruncate != useTruncate ||
                           table.NoTruncate != strategy.NoTruncate ||
                           table.UseOptimizedMode != useOptimizedMode ||
                           table.RecordsToCopy != recordsToCopy ||
                           !string.Equals(table.FetchSql, fetchSql, StringComparison.Ordinal);

            // Update table with new strategy
            table.StrategyType = strategy.StrategyType;
            table.RecIdCount = strategy.RecIdCount;
            table.SqlTemplate = strategy.SqlTemplate;
            table.UseTruncate = useTruncate;
            table.NoTruncate = strategy.NoTruncate;
            table.RecordsToCopy = recordsToCopy;
            table.EstimatedSizeMB = sizeEstimate ?? 0;
            table.EstimatedSizeUnknown = sizeEstimate == null;   // after EstimatedSizeMB (its setter clears the flag)
            table.FetchSql = fetchSql;
            table.UseOptimizedMode = useOptimizedMode;
            table.StoredTier2Timestamp = tier2Ts;
            table.StoredAxDBTimestamp = axdbTs;
            table.StoredMaxRecId = _maxRecIdManager.GetMaxRecId(table.TableName);

            return changed;
        }

        /// <summary>
        /// Re-applies the current configuration to the already discovered table list, right
        /// before a Process Tables run:
        ///  - successfully inserted tables are left alone (never copied twice)
        ///  - tables now matched by Tables to Exclude, or no longer matched by Tables to Copy,
        ///    are set to Excluded and skipped
        ///  - failed tables are re-queued as Pending so a fixed strategy can be retried
        ///  - every remaining table gets the current copy strategy and saved values
        /// A table that is no longer excluded is NOT brought back: it has no discovered
        /// metadata (TableId, field list), which only Discover Tables can provide.
        /// </summary>
        private async Task ReapplyFiltersAndStrategiesAsync()
        {
            // Parse first - an invalid strategy line must fail the run before anything changes
            var strategyOverrides = ParseStrategyOverrides(_config.StrategyOverrides);

            var inclusionPatterns = GetPatterns(_config.TablesToInclude);
            var exclusionPatterns = GetPatterns(
                CombineExclusionPatterns(_config.TablesToExclude, _config.SystemExcludedTables));
            var systemTableNames = GetEnabledSystemTableNames();

            // Saved values may have been cleared or updated since the list was discovered
            _timestampManager.LoadFromConfig(_config);
            _maxRecIdManager.LoadFromConfig(_config);

            List<TableInfo> candidates;
            int alreadyInserted;
            lock (_tablesLock)
            {
                candidates = _tables
                    .Where(t => t.Status != TableStatus.Inserted && t.Status != TableStatus.Excluded)
                    .ToList();
                alreadyInserted = _tables.Count(t => t.Status == TableStatus.Inserted);
            }

            int newlyExcluded = 0;
            int requeued = 0;
            int strategyChanged = 0;

            foreach (var table in candidates)
            {
                bool isSystem = table.StrategyType == CopyStrategyType.System;

                // Same filters Discover Tables applies, plus the System list toggles
                bool excluded = !MatchesAnyPattern(table.TableName, inclusionPatterns) ||
                                MatchesAnyPattern(table.TableName, exclusionPatterns) ||
                                (isSystem && !systemTableNames.Contains(table.TableName));

                if (excluded)
                {
                    ReleaseTableMemory(table);
                    table.Status = TableStatus.Excluded;
                    table.Error = string.Empty;
                    _logger($"[{table.TableName}] Now excluded by the current settings - will not be processed");
                    newlyExcluded++;
                    continue;
                }

                bool failed = table.Status == TableStatus.FetchError ||
                              table.Status == TableStatus.InsertError;

                if (isSystem)
                {
                    // System tables ignore the copy strategies; a failed one is re-validated
                    // against Tier2/AxDB, which may set FetchError again (missing table or
                    // differing schema) - it then stays failed instead of being re-queued.
                    if (failed)
                    {
                        ReleaseTableMemory(table);
                        table.Status = TableStatus.Pending;
                        table.Error = string.Empty;
                        await ReapplyStrategyForTable(table);
                        if (table.Status == TableStatus.Pending)
                            requeued++;
                    }
                    continue;
                }

                if (failed)
                {
                    ReleaseTableMemory(table);
                    table.Status = TableStatus.Pending;
                    table.Error = string.Empty;
                    requeued++;
                }

                var strategy = GetStrategy(table.TableName, strategyOverrides);
                if (ApplyStrategyToTable(table, strategy))
                {
                    _logger($"[{table.TableName}] Strategy re-applied: {table.StrategyDisplay} ({table.RecordsToCopy:N0} records)");
                    strategyChanged++;
                }
            }

            _logger($"Current settings re-applied: {alreadyInserted} already inserted (skipped), " +
                    $"{requeued} failed table(s) re-queued, {newlyExcluded} newly excluded, " +
                    $"{strategyChanged} strategy change(s)");

            if (newlyExcluded > 0 || requeued > 0 || strategyChanged > 0)
                OnTablesUpdated();
        }


        /// <summary>
        /// Process a single table by name (runs independently without semaphore)
        /// </summary>
        public async Task ProcessSingleTableByNameAsync(string tableName)
        {
            var table = _tables.FirstOrDefault(t =>
                t.TableName.Equals(tableName, StringComparison.OrdinalIgnoreCase));

            if (table == null)
            {
                _logger($"Table {tableName} not found");
                return;
            }

            // Skip if table is currently being processed
            if (table.Status == TableStatus.Fetching || table.Status == TableStatus.Inserting)
            {
                _logger($"Table {tableName} is currently being processed");
                return;
            }

            // Reset table state for re-processing
            table.Status = TableStatus.Pending;
            table.Error = string.Empty;
            table.CachedData?.Dispose();
            table.CachedData = null;
            table.ControlData?.Dispose();
            table.ControlData = null;
            table.RecordsFetched = 0;
            table.FetchTimeSeconds = 0;
            table.DeleteTimeSeconds = 0;
            table.InsertTimeSeconds = 0;
            table.MinRecId = 0;

            // Re-apply strategy from current configuration
            await ReapplyStrategyForTable(table);

            // Check if strategy re-application resulted in an error
            if (table.Status == TableStatus.FetchError)
            {
                OnTablesUpdated();
                return;
            }

            OnTablesUpdated();

            _cancellationTokenSource = new CancellationTokenSource();
            var cancellationToken = _cancellationTokenSource.Token;

            try
            {
                _logger($"─────────────────────────────────────────────");
                _logger($"Processing single table: {tableName}");
                ResetTier2CommitBound();

                await ProcessSingleTableAsync(table, cancellationToken);

                if (table.Status == TableStatus.Inserted)
                {
                    _logger($"Table {tableName} processed successfully");
                    OnStatusUpdated($"Completed: {tableName}");
                }
                else
                {
                    _logger($"Table {tableName} processing failed");
                    OnStatusUpdated($"Failed: {tableName}");
                }
            }
            catch (OperationCanceledException)
            {
                _logger($"Processing of {tableName} cancelled");
                OnStatusUpdated("Cancelled");
            }
            catch (Exception ex)
            {
                _logger($"ERROR processing {tableName}: {ex.Message}");
                OnStatusUpdated($"Error: {ex.Message}");
                throw;
            }
            finally
            {
                OnTablesUpdated();
            }
        }

        /// <summary>
        /// Process table using SysRowVersion optimization (two-query approach)
        /// </summary>
        private async Task ProcessTableOptimizedAsync(TableInfo table, CancellationToken cancellationToken)
        {
            try
            {
                int recordCount = table.RecIdCount ?? _config.DefaultRecordCount;

                // Check if SQL strategy can use optimized mode (must have @sysRowVersionFilter placeholder)
                if (table.StrategyType == CopyStrategyType.Sql)
                {
                    if (string.IsNullOrWhiteSpace(table.SqlTemplate) ||
                        !table.SqlTemplate.Contains("@sysRowVersionFilter", StringComparison.OrdinalIgnoreCase))
                    {
                        // SQL strategy without placeholder: fall back to standard mode
                        table.UseOptimizedMode = false;
                        await ProcessTableStandardOrDeltaFirstAsync(table, cancellationToken);
                        return;
                    }
                }

                // STEP 1: Fetch control data (RecId, SysRowVersion)
                _logger($"[{table.TableName}] Optimized mode: Fetching control data");
                table.Status = TableStatus.Fetching;
                OnTablesUpdated();

                // Pass SQL template for SQL strategy (will replace * with RecId, SysRowVersion)
                string? sqlTemplate = table.StrategyType == CopyStrategyType.Sql
                    ? table.SqlTemplate
                    : null;

                var controlStopwatch = Stopwatch.StartNew();
                DataTable controlData = await _tier2Service.FetchControlDataAsync(
                    table.TableName,
                    recordCount,
                    sqlTemplate,
                    cancellationToken);
                controlStopwatch.Stop();

                table.ControlData = controlData;
                table.FetchTimeSeconds = (decimal)controlStopwatch.Elapsed.TotalSeconds;  // Store control fetch time
                _logger($"[{table.TableName}] Control query: {controlData.Rows.Count} records in {controlStopwatch.Elapsed.TotalSeconds:F2}s");

                if (controlData.Rows.Count == 0)
                {
                    _logger($"[{table.TableName}] No data in Tier2, skipping");
                    controlData.Dispose();
                    table.ControlData = null;
                    table.Status = TableStatus.Inserted;
                    return;
                }

                // STEP 2: Evaluate change volume (timed as Compare)
                var compareStopwatch = Stopwatch.StartNew();

                // Calculate min RecId and max SysRowVersion from control data
                long minRecId = controlData.AsEnumerable().Min(r => r.Field<long>("RecId"));
                byte[] tier2MaxTimestamp = controlData.AsEnumerable()
                    .Select(r => r.Field<byte[]>("SysRowVersion"))
                    .Max(new TimestampComparer())!;
                tier2MaxTimestamp = CapTier2Timestamp(table, tier2MaxTimestamp);

                long tier2ChangedCount = controlData.AsEnumerable()
                    .Count(r => TimestampHelper.CompareTimestamp(r.Field<byte[]>("SysRowVersion"), table.StoredTier2Timestamp) > 0);

                long axdbChangedCount = await _axDbService.GetChangedCountAsync(
                    table.TableName,
                    table.StoredAxDBTimestamp!,
                    cancellationToken);

                long axdbTotalCount = await _axDbService.GetRowCountAsync(table.TableName, cancellationToken);

                compareStopwatch.Stop();
                table.CompareTimeSeconds = (decimal)compareStopwatch.Elapsed.TotalSeconds;

                long totalChanges = tier2ChangedCount + axdbChangedCount;
                double changePercent = controlData.Rows.Count > 0
                    ? (double)totalChanges / controlData.Rows.Count * 100
                    : 0;

                double excessPercent = controlData.Rows.Count > 0
                    ? (double)(axdbTotalCount - controlData.Rows.Count) / controlData.Rows.Count * 100
                    : 0;

                bool useTruncate = changePercent >= _config.TruncateThresholdPercent ||
                                   excessPercent >= _config.TruncateThresholdPercent;

                table.Tier2ChangedCount = tier2ChangedCount;
                table.AxDBChangedCount = axdbChangedCount;
                table.ChangePercent = changePercent;
                table.ExcessPercent = excessPercent;
                table.UsedTruncate = useTruncate;

                _logger($"[{table.TableName}] Tier2 changes: {tier2ChangedCount}, AxDB changes: {axdbChangedCount}, " +
                       $"Total: {changePercent:F1}%, Excess: {excessPercent:F1}% (Compare: {table.CompareTimeSeconds:F2}s)");

                if (useTruncate)
                {
                    _logger($"[{table.TableName}] Using TRUNCATE mode (threshold: {_config.TruncateThresholdPercent}%)");
                    await ProcessTableTruncateModeAsync(table, tier2MaxTimestamp, cancellationToken);
                }
                else
                {
                    _logger($"[{table.TableName}] Using INCREMENTAL mode");
                    await ProcessTableIncrementalModeAsync(table, tier2MaxTimestamp, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                // Dispose control data on cancellation - don't keep for retry in optimized mode
                table.ControlData?.Dispose();
                table.ControlData = null;
                table.CachedData?.Dispose();
                table.CachedData = null;
                table.Status = TableStatus.FetchError;
                table.Error = "Cancelled";
                _logger($"Cancelled {table.TableName}");
                throw;
            }
            catch (Exception ex)
            {
                // Dispose control data on error - don't keep for retry in optimized mode
                table.ControlData?.Dispose();
                table.ControlData = null;
                table.CachedData?.Dispose();
                table.CachedData = null;
                table.Status = table.Status == TableStatus.Fetching ? TableStatus.FetchError : TableStatus.InsertError;
                table.Error = ex.Message;
                _logger($"ERROR processing {table.TableName}: {ex.Message}");
            }
        }

        /// <summary>
        /// TRUNCATE mode: Full table refresh
        /// </summary>
        private async Task ProcessTableTruncateModeAsync(TableInfo table, byte[] tier2MaxTimestamp, CancellationToken cancellationToken)
        {
            // Fetch full data (add to existing control fetch time)
            var fetchStopwatch = Stopwatch.StartNew();
            DataTable data = await _tier2Service.FetchDataBySqlAsync(
                table.TableName,
                table.FetchSql,
                cancellationToken);
            fetchStopwatch.Stop();

            table.CachedData = data;
            table.RecordsFetched = data.Rows.Count;
            table.FetchTimeSeconds += (decimal)fetchStopwatch.Elapsed.TotalSeconds;  // Add to control fetch time

            _logger($"[{table.TableName}] Fetched {data.Rows.Count} records in {fetchStopwatch.Elapsed.TotalSeconds:F2}s (Total fetch: {table.FetchTimeSeconds:F2}s)");

            // Insert with truncate
            table.Status = TableStatus.Inserting;
            table.UseTruncate = true;  // Force TRUNCATE instead of delta comparison
            table.TruncateThresholdPercent = _config.TruncateThresholdPercent;  // Pass threshold for delta comparison optimization
            table.DisableIndexesThreshold = _config.DisableIndexesThreshold;
            OnTablesUpdated();

            await _axDbService.InsertDataAsync(table, cancellationToken);

            // Update timestamps on success
            using var connection = new SqlConnection(_axDbService.GetConnectionString());
            await connection.OpenAsync(cancellationToken);
            byte[]? axdbMaxTimestamp = await _axDbService.GetMaxTimestampAsync(table.TableName, connection, null, cancellationToken);

            if (axdbMaxTimestamp != null)
            {
                _timestampManager.SetTimestamps(table.TableName, tier2MaxTimestamp, axdbMaxTimestamp);
                _logger($"[{table.TableName}] Timestamps saved: Tier2={TimestampHelper.ToHexString(tier2MaxTimestamp)}, AxDB={TimestampHelper.ToHexString(axdbMaxTimestamp)}");
                _timestampManager.SaveToConfig(_config);
                OnTimestampsUpdated(); // Trigger auto-save to disk
            }

            table.CachedData?.Dispose();
            table.CachedData = null;
            table.ControlData?.Dispose();
            table.ControlData = null;  // Free memory after successful operation
            table.Status = TableStatus.Inserted;

            _logger($"[{table.TableName}] Completed (TRUNCATE mode)");
        }

        /// <summary>
        /// INCREMENTAL mode: Delete changed/deleted, insert changed/new
        /// </summary>
        private async Task ProcessTableIncrementalModeAsync(TableInfo table, byte[] tier2MaxTimestamp, CancellationToken cancellationToken)
        {
            table.Status = TableStatus.Inserting;
            OnTablesUpdated();

            // OPTIMIZATION: When no changes and no excess records, skip DELETE operations
            // Only check for missing records to insert
            bool hasChanges = table.Tier2ChangedCount > 0 || table.AxDBChangedCount > 0;
            bool hasExcess = table.ExcessPercent > 0;

            if (!hasChanges && !hasExcess)
            {
                _logger($"[{table.TableName}] No changes detected, checking for missing records only");

                // Quick check: Get existing RecIds from AxDB (no transaction needed for read)
                var compareStopwatch = Stopwatch.StartNew();
                using var readConnection = new SqlConnection(_axDbService.GetConnectionString());
                await readConnection.OpenAsync(cancellationToken);

                var existingRecIds = await _axDbService.GetRecIdSetAsync(
                    table.TableName,
                    readConnection,
                    null,  // No transaction for read-only
                    cancellationToken);

                var tier2RecIds = table.ControlData!.AsEnumerable()
                    .Select(r => r.Field<long>("RecId"))
                    .ToHashSet();

                var missingRecIds = tier2RecIds.Where(id => !existingRecIds.Contains(id)).ToHashSet();
                compareStopwatch.Stop();
                table.CompareTimeSeconds += (decimal)compareStopwatch.Elapsed.TotalSeconds;

                if (missingRecIds.Count == 0)
                {
                    // Perfect sync - nothing to do!
                    _logger($"[{table.TableName}] Already in perfect sync, skipping all operations");
                    table.InsertTimeSeconds = 0;
                    table.DeleteTimeSeconds = 0;
                    table.ControlData?.Dispose();
                    table.ControlData = null;  // Free memory
                    table.Status = TableStatus.Inserted;

                    // Still update timestamps to current max
                    byte[]? axdbMaxTimestamp = await _axDbService.GetMaxTimestampAsync(table.TableName, readConnection, null, cancellationToken);
                    byte[] effectiveAxdb = axdbMaxTimestamp ?? tier2MaxTimestamp;
                    _timestampManager.SetTimestamps(table.TableName, tier2MaxTimestamp, effectiveAxdb);
                    _logger($"[{table.TableName}] Timestamps saved: Tier2={TimestampHelper.ToHexString(tier2MaxTimestamp)}, AxDB={TimestampHelper.ToHexString(effectiveAxdb)}");
                    _timestampManager.SaveToConfig(_config);
                    OnTimestampsUpdated();

                    _logger($"[{table.TableName}] Completed (INCREMENTAL mode - no changes)");
                    return;
                }

                // Missing records exist - insert them without DELETE operations
                _logger($"[{table.TableName}] Inserting {missingRecIds.Count} missing records (skipping DELETE operations)");
                // Fall through to normal insert logic below (but skip DELETEs)
            }

            using var connection = new SqlConnection(_axDbService.GetConnectionString());
            await connection.OpenAsync(cancellationToken);
            using var transaction = connection.BeginTransaction();

            try
            {
                // Disable triggers
                string disableTriggers = $"ALTER TABLE [{table.TableName}] DISABLE TRIGGER ALL";
                _logger($"[AxDB SQL] {disableTriggers}");
                await ExecuteNonQueryAsync(disableTriggers, connection, transaction);

                // Execute incremental deletes (skip if no changes and no excess)
                if (hasChanges || hasExcess)
                {
                    await _axDbService.ExecuteIncrementalDeletesAsync(
                        table,
                        table.ControlData!,
                        table.StoredTier2Timestamp!,
                        table.StoredAxDBTimestamp!,
                        connection,
                        transaction,
                        cancellationToken);
                }
                else
                {
                    _logger($"[{table.TableName}] Skipping DELETE operations (no changes, no excess)");
                    table.DeleteTimeSeconds = 0;
                }

                // Get remaining RecIds in AxDB (timed as Compare)
                var recIdCompareStopwatch = Stopwatch.StartNew();
                var existingRecIds = await _axDbService.GetRecIdSetAsync(
                    table.TableName,
                    connection,
                    transaction,
                    cancellationToken);

                // Find RecIds to insert (in Tier2 but not in AxDB)
                var tier2RecIds = table.ControlData!.AsEnumerable()
                    .Select(r => r.Field<long>("RecId"))
                    .ToHashSet();

                var missingRecIds = tier2RecIds.Where(id => !existingRecIds.Contains(id)).ToHashSet();
                recIdCompareStopwatch.Stop();
                table.CompareTimeSeconds += (decimal)recIdCompareStopwatch.Elapsed.TotalSeconds;

                if (missingRecIds.Count == 0)
                {
                    _logger($"[{table.TableName}] No records to insert");
                    table.InsertTimeSeconds = 0;
                }
                else
                {
                    // Step 2.1: Calculate threshold for fetching (timed as Compare)
                    var thresholdStopwatch = Stopwatch.StartNew();
                    // Get timestamps for missing RecIds from control data
                    var missingTimestamps = table.ControlData!.AsEnumerable()
                        .Where(r => missingRecIds.Contains(r.Field<long>("RecId")))
                        .Select(r => r.Field<byte[]?>("SysRowVersion"))
                        .Where(t => t != null)  // Filter out null timestamps
                        .ToList();

                    // If no valid timestamps found, use minimum timestamp (all zeros)
                    byte[] minMissingTimestamp = missingTimestamps.Any()
                        ? missingTimestamps.Min(new TimestampComparer())!
                        : new byte[8];

                    byte[] fetchThreshold = TimestampHelper.MinTimestamp(minMissingTimestamp, table.StoredTier2Timestamp) ?? new byte[8];
                    long minRecId = table.ControlData!.AsEnumerable().Min(r => r.Field<long>("RecId"));
                    thresholdStopwatch.Stop();
                    table.CompareTimeSeconds += (decimal)thresholdStopwatch.Elapsed.TotalSeconds;

                    _logger($"[{table.TableName}] Fetching missing records (expected {missingRecIds.Count})");

                    // SysRowVersion is a nullable rowversion column: a row that was not written since
                    // the column was added to its table has no value. Such a row never matches
                    // "SysRowVersion >= @Threshold", so when it was missing in AxDB it was reported
                    // as missing on every run and never copied. What the timestamp query does not
                    // return is therefore read by RecId (step 2.3b) - where the strategy's rows are
                    // the table's own rows (RecIdFetch.RowsAreTableRows).
                    bool canFetchByRecId = RecIdFetch.RowsAreTableRows(table);

                    // Step 2.2: Fetch data from Tier2 using timestamp threshold (includes more records than needed).
                    // Not when no missing row has a SysRowVersion value: the query could then only
                    // return rows AxDB already has (with a zero threshold: the whole copied range).
                    using DataTable? tier2Data = missingTimestamps.Count > 0 || !canFetchByRecId
                        ? await FetchByTimestampAsync(table, fetchThreshold, minRecId, cancellationToken)
                        : null;

                    // Step 2.3: Filter out records that already exist in AxDB
                    var rowsToInsert = new List<DataRow>();
                    if (tier2Data != null)
                    {
                        rowsToInsert = tier2Data.AsEnumerable()
                            .Where(r => !existingRecIds.Contains(r.Field<long>("RecId")))
                            .ToList();
                        _logger($"[{table.TableName}] After filtering: {rowsToInsert.Count} records to insert");
                    }
                    else
                    {
                        _logger($"[{table.TableName}] None of the missing rows has a SysRowVersion value in Tier2 - no timestamp query");
                    }

                    // Step 2.3b: what is still missing - rows without a SysRowVersion value, and rows
                    // deleted in Tier2 since the control query (those simply return nothing)
                    var fetchedRecIds = rowsToInsert.Select(r => r.Field<long>("RecId")).ToHashSet();
                    var stillMissing = missingRecIds.Where(id => !fetchedRecIds.Contains(id)).ToList();

                    using DataTable? rowsByRecId = stillMissing.Count > 0 && canFetchByRecId
                        ? await FetchStillMissingByRecIdAsync(table, stillMissing, cancellationToken)
                        : null;

                    if (stillMissing.Count > 0 && !canFetchByRecId)
                    {
                        _logger($"[{table.TableName}] {stillMissing.Count:N0} missing rows were not returned by the timestamp query and stay missing " +
                                "(no SysRowVersion value in Tier2; this SQL strategy cannot be read by RecId - use -truncate to reload the table)");
                    }

                    DataTable? schemaSource = tier2Data ?? rowsByRecId;
                    int extraRows = rowsByRecId?.Rows.Count ?? 0;

                    if (schemaSource != null && (rowsToInsert.Count > 0 || extraRows > 0))
                    {
                        using (DataTable filteredData = schemaSource.Clone())
                        {
                            foreach (var row in rowsToInsert)
                            {
                                filteredData.ImportRow(row);
                            }
                            if (rowsByRecId != null)
                            {
                                foreach (DataRow row in rowsByRecId.Rows)
                                {
                                    filteredData.ImportRow(row);   // columns are matched by name
                                }
                            }

                            // Step 2.4: Bulk insert (columnstore indexes disabled around it where the
                            // SQL Server bug would hit - in this transaction, so a rollback re-enables them)
                            var insertStopwatch = Stopwatch.StartNew();
                            var columnstore = await _axDbService.DisableColumnstoreInTransactionAsync(
                                table.TableName, connection, transaction, cancellationToken);
                            using (var bulkCopy = new SqlBulkCopy(connection, SqlBulkCopyOptions.Default, transaction))
                            {
                                bulkCopy.DestinationTableName = table.TableName;
                                bulkCopy.BatchSize = 10000;
                                bulkCopy.BulkCopyTimeout = _config.AxDbConnection.CommandTimeout;

                                foreach (DataColumn col in filteredData.Columns)
                                {
                                    bulkCopy.ColumnMappings.Add(col.ColumnName, col.ColumnName);
                                }

                                await bulkCopy.WriteToServerAsync(filteredData, cancellationToken);
                            }
                            await _axDbService.RebuildColumnstoreInTransactionAsync(table.TableName, columnstore, connection, transaction);

                            table.InsertTimeSeconds = (decimal)insertStopwatch.Elapsed.TotalSeconds;
                            table.RecordsFetched = filteredData.Rows.Count;
                            _logger($"[{table.TableName}] Inserted {filteredData.Rows.Count} records");
                        }
                    }
                    else
                    {
                        table.InsertTimeSeconds = 0;
                    }
                }

                // Enable triggers
                string enableTriggers = $"ALTER TABLE [{table.TableName}] ENABLE TRIGGER ALL";
                _logger($"[AxDB SQL] {enableTriggers}");
                await ExecuteNonQueryAsync(enableTriggers, connection, transaction);

                // Update sequence (timed as part of Insert)
                var sequenceStopwatch = Stopwatch.StartNew();
                await UpdateSequenceAsync(table, connection, transaction, cancellationToken);
                sequenceStopwatch.Stop();
                table.InsertTimeSeconds += (decimal)sequenceStopwatch.Elapsed.TotalSeconds;

                // Commit transaction
                transaction.Commit();

                // Update timestamps
                byte[]? axdbMaxTimestamp = await _axDbService.GetMaxTimestampAsync(table.TableName, connection, null, cancellationToken);
                if (axdbMaxTimestamp != null)
                {
                    _timestampManager.SetTimestamps(table.TableName, tier2MaxTimestamp, axdbMaxTimestamp);
                    _logger($"[{table.TableName}] Timestamps saved: Tier2={TimestampHelper.ToHexString(tier2MaxTimestamp)}, AxDB={TimestampHelper.ToHexString(axdbMaxTimestamp)}");
                    _timestampManager.SaveToConfig(_config);
                    OnTimestampsUpdated(); // Trigger auto-save to disk
                }

                table.ControlData?.Dispose();
                table.ControlData = null;  // Free memory after successful operation
                table.Status = TableStatus.Inserted;
                _logger($"[{table.TableName}] Completed (INCREMENTAL mode)");
            }
            catch
            {
                // Dispose control data on error
                table.ControlData?.Dispose();
                table.ControlData = null;

                try
                {
                    transaction.Rollback();
                    await ExecuteNonQueryAsync($"ALTER TABLE [{table.TableName}] ENABLE TRIGGER ALL", connection, null);
                }
                catch { }
                throw;
            }
        }

        /// <summary>
        /// INCREMENTAL mode, step 2.2: the rows with SysRowVersion >= threshold in the copied RecId
        /// range (more than the missing ones - the caller drops what AxDB already has).
        /// </summary>
        private async Task<DataTable> FetchByTimestampAsync(TableInfo table, byte[] fetchThreshold, long minRecId, CancellationToken cancellationToken)
        {
            var fetchStopwatch = Stopwatch.StartNew();

            // Pass SQL template for SQL strategy (will use @sysRowVersionFilter placeholder if present)
            string? sqlTemplate = table.StrategyType == CopyStrategyType.Sql
                ? table.SqlTemplate
                : null;

            DataTable tier2Data = await _tier2Service.FetchDataByTimestampAsync(
                table.TableName,
                table.CopyableFields,
                table.RecIdCount ?? _config.DefaultRecordCount,
                fetchThreshold,
                minRecId,
                sqlTemplate,
                cancellationToken);

            table.FetchTimeSeconds += (decimal)fetchStopwatch.Elapsed.TotalSeconds;  // Add to control fetch time
            _logger($"[{table.TableName}] Fetched {tier2Data.Rows.Count} records from Tier2 (Total fetch: {table.FetchTimeSeconds:F2}s)");
            return tier2Data;
        }

        /// <summary>
        /// INCREMENTAL mode, step 2.3b: the missing rows the timestamp query did not return, read
        /// by RecId. A row without a SysRowVersion value (the column is a nullable rowversion:
        /// rows not written since it was added to the table carry none) never matches
        /// "SysRowVersion >= @Threshold"; before this step such a row was reported as missing on
        /// every run and never copied.
        /// </summary>
        private async Task<DataTable> FetchStillMissingByRecIdAsync(TableInfo table, List<long> stillMissing, CancellationToken cancellationToken)
        {
            var stopwatch = Stopwatch.StartNew();
            DataTable rows = await _tier2Service.FetchRowsByRecIdAsync(table, stillMissing, cancellationToken);
            table.FetchTimeSeconds += (decimal)stopwatch.Elapsed.TotalSeconds;
            _logger($"[{table.TableName}] {stillMissing.Count:N0} missing rows not returned by the timestamp query " +
                    $"(no SysRowVersion value in Tier2, or deleted there meanwhile): {rows.Rows.Count:N0} fetched by RecId");
            return rows;
        }

        private async Task ExecuteNonQueryAsync(string sql, SqlConnection connection, SqlTransaction? transaction)
        {
            using var command = new SqlCommand(sql, connection, transaction);
            command.CommandTimeout = 0;
            await command.ExecuteNonQueryAsync();
        }

        private async Task UpdateSequenceAsync(TableInfo table, SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken)
        {
            string maxRecIdSql = $"SELECT MAX(RecId) FROM [{table.TableName}]";
            using var cmd1 = new SqlCommand(maxRecIdSql, connection, transaction);
            var maxRecIdResult = await cmd1.ExecuteScalarAsync(cancellationToken);

            if (maxRecIdResult == null || maxRecIdResult == DBNull.Value)
            {
                _logger($"[AxDB] {table.TableName}: No records found, skipping sequence update");
                return;
            }

            long maxRecId = Convert.ToInt64(maxRecIdResult);
            string sequenceName = $"SEQ_{table.AxDbTableId}";

            string currentSeqSql = "SELECT CAST(current_value AS BIGINT) FROM sys.sequences WHERE name = @SequenceName";
            using var cmd2 = new SqlCommand(currentSeqSql, connection, transaction);
            cmd2.Parameters.AddWithValue("@SequenceName", sequenceName);
            var currentSeqResult = await cmd2.ExecuteScalarAsync(cancellationToken);

            if (currentSeqResult == null || currentSeqResult == DBNull.Value)
            {
                _logger($"[AxDB] {table.TableName}: Sequence {sequenceName} not found in sys.sequences (AxDbTableId={table.AxDbTableId}), skipping sequence update");
                return;
            }

            long currentSeq = Convert.ToInt64(currentSeqResult);
            long newSeq = Math.Max(maxRecId, currentSeq) + AxDbDataService.SEQUENCE_GAP;

            string updateSeqSql = $"ALTER SEQUENCE [{sequenceName}] RESTART WITH {newSeq}";
            _logger($"[AxDB SQL] {updateSeqSql}");

            using var cmd3 = new SqlCommand(updateSeqSql, connection, transaction);
            await cmd3.ExecuteNonQueryAsync(cancellationToken);
        }

        /// <summary>
        /// The standard route, comparison first where that pays off (DeltaFirstRules): a table
        /// that was copied before is compared on its comparison columns, and only when that is
        /// not possible or too much changed is it fetched in full as before.
        /// </summary>
        private async Task ProcessTableStandardOrDeltaFirstAsync(TableInfo table, CancellationToken cancellationToken)
        {
            if (DeltaFirstRules.IsEligible(table, out string reason) &&
                await ProcessTableDeltaFirstAsync(table, reason, cancellationToken))
                return;

            await ProcessTableStandardModeAsync(table, cancellationToken);
        }

        /// <summary>
        /// Comparison-first variant of the standard route (see DeltaFirstRules for the why and
        /// for eligibility). Instead of fetching every row and comparing afterwards:
        ///   1. read only the comparison columns of the table's row set from Tier2
        ///      (RECID, RECVERSION, CREATEDDATETIME / MODIFIEDDATETIME, SYSROWVERSION)
        ///   2. compare with AxDB - the same comparison as AxDbDataService.InsertDataAsync
        ///   3. fetch only the modified and new rows in full, then delete + insert them
        ///      (AxDbDataService.ApplyDeltaAsync, the same statements as the full route)
        /// Saved values are written exactly as the standard route writes them.
        ///
        /// Returns false - with nothing written to AxDB - when the table must take the full
        /// fetch after all: empty in Tier2, RECVERSION not in both databases, the change is at
        /// or above the truncate threshold (the full route then reloads the table), or AxDB
        /// holds too many extra rows (tables with SysRowVersion, same check as the full route).
        /// Returns true when the table is finished, successfully or with an error.
        /// </summary>
        private async Task<bool> ProcessTableDeltaFirstAsync(TableInfo table, string reason, CancellationToken cancellationToken)
        {
            try
            {
                // STAGE 1: comparison columns only
                ReleaseTableMemory(table);
                table.Status = TableStatus.Fetching;
                table.Error = string.Empty;
                table.ComparisonUsed = false;
                table.CompareTimeSeconds = 0;
                table.DeleteTimeSeconds = 0;
                table.InsertTimeSeconds = 0;
                OnTablesUpdated();

                _logger($"[{table.TableName}] Comparison first: {reason}");
                int recordCount = table.RecIdCount ?? _config.DefaultRecordCount;

                var fetchStopwatch = Stopwatch.StartNew();
                using DataTable control = await _tier2Service.FetchDataBySqlAsync(
                    table.TableName, DeltaFirstRules.BuildControlSql(table, recordCount), cancellationToken);
                table.FetchTimeSeconds = (decimal)fetchStopwatch.Elapsed.TotalSeconds;
                _logger($"[{table.TableName}] Comparison data: {control.Rows.Count:N0} rows in {table.FetchTimeSeconds:F2}s");

                if (control.Rows.Count == 0)
                    return false;

                cancellationToken.ThrowIfCancellationRequested();

                bool hasSysRowVersion = control.Columns.Contains("SYSROWVERSION");

                // Same check as the full route: AxDB holds far more rows than Tier2 delivers → full reload
                if (hasSysRowVersion)
                {
                    try
                    {
                        var countStopwatch = Stopwatch.StartNew();
                        long axdbTotalCount = await _axDbService.GetRowCountAsync(table.TableName, cancellationToken);
                        table.CompareTimeSeconds += (decimal)countStopwatch.Elapsed.TotalSeconds;

                        double excessPercent = (double)(axdbTotalCount - control.Rows.Count) / control.Rows.Count * 100;
                        if (excessPercent > _config.TruncateThresholdPercent)
                        {
                            _logger($"[{table.TableName}] Comparison first: AxDB has {axdbTotalCount:N0} rows vs {control.Rows.Count:N0} in Tier2 ({excessPercent:F1}% more) - full fetch instead");
                            return false;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger($"[{table.TableName}] Warning: Could not check AxDB row count: {ex.Message}");
                    }
                }

                // STAGE 2: compare with AxDB
                table.Status = TableStatus.Inserting;
                table.TruncateThresholdPercent = _config.TruncateThresholdPercent;
                OnTablesUpdated();

                var plan = await _axDbService.CompareControlDataAsync(table, control, cancellationToken);
                if (plan == null)
                    return false;

                var comparison = plan.Comparison;
                long totalChanged = comparison.ModifiedRecIds.Count + comparison.NewRecIds.Count + comparison.DeletedRecIds.Count;
                double changePercent = (double)totalChanged / control.Rows.Count * 100;
                double truncateThreshold = _config.TruncateThresholdPercent > 0 ? _config.TruncateThresholdPercent : 40.0;
                if (changePercent >= truncateThreshold)
                {
                    _logger($"[{table.TableName}] Comparison first: {changePercent:F1}% changed >= threshold {truncateThreshold}% - full fetch instead (the table is reloaded)");
                    return false;
                }

                // What the full route takes from the fetched rows
                table.MinRecId = plan.MinRecId;
                table.RecordsToCopy = control.Rows.Count;
                long maxRecId = control.AsEnumerable()
                    .Where(r => r["RecId"] != DBNull.Value)
                    .Max(r => Convert.ToInt64(r["RecId"]));
                byte[]? tier2MaxTs = hasSysRowVersion
                    ? control.AsEnumerable().Select(r => r.Field<byte[]>("SYSROWVERSION")).Where(ts => ts != null).Max(new TimestampComparer())
                    : null;

                if (totalChanged == 0)
                {
                    _logger($"[AxDB] {table.TableName}: All records unchanged, skipping delete/insert");
                    await _axDbService.UpdateSequenceOnlyAsync(table, cancellationToken);
                    table.RecordsFetched = 0;
                }
                else
                {
                    var toInsert = new HashSet<long>(comparison.ModifiedRecIds);
                    toInsert.UnionWith(comparison.NewRecIds);
                    var toDelete = new HashSet<long>(comparison.ModifiedRecIds);
                    toDelete.UnionWith(comparison.DeletedRecIds);

                    // STAGE 3: only the modified and new rows, in full
                    var rowsStopwatch = Stopwatch.StartNew();
                    using DataTable rows = await _tier2Service.FetchRowsByRecIdAsync(table, toInsert, cancellationToken);
                    table.FetchTimeSeconds += (decimal)rowsStopwatch.Elapsed.TotalSeconds;
                    table.RecordsFetched = rows.Rows.Count;
                    _logger($"[{table.TableName}] Fetched {rows.Rows.Count:N0} changed rows in {rowsStopwatch.Elapsed.TotalSeconds:F2}s (the full fetch would have read {control.Rows.Count:N0})");

                    // Whole-table copy: rows below the lowest Tier2 RecId go too (same rule as the full route)
                    bool wholeTable = table.Tier2RowCount > 0 && table.RecordsToCopy > 0 && table.Tier2RowCount <= table.RecordsToCopy;
                    await _axDbService.ApplyDeltaAsync(table, plan.MinRecId, wholeTable, toDelete, rows, cancellationToken);
                }

                _logger($"Deleted {table.TableName}: {table.DeleteTimeSeconds:F2}s, Inserted: {table.InsertTimeSeconds:F2}s");

                // Saved values, as the full route
                if (hasSysRowVersion)
                {
                    try
                    {
                        using var connection = new SqlConnection(_axDbService.GetConnectionString());
                        await connection.OpenAsync(cancellationToken);
                        byte[]? axdbMaxTs = await _axDbService.GetMaxTimestampAsync(table.TableName, connection, null, cancellationToken);

                        if (tier2MaxTs != null && axdbMaxTs != null)
                        {
                            tier2MaxTs = CapTier2Timestamp(table, tier2MaxTs);
                            _timestampManager.SetTimestamps(table.TableName, tier2MaxTs, axdbMaxTs);
                            _logger($"[{table.TableName}] Timestamps saved: Tier2={TimestampHelper.ToHexString(tier2MaxTs)}, AxDB={TimestampHelper.ToHexString(axdbMaxTs)}");
                            _timestampManager.SaveToConfig(_config);
                            OnTimestampsUpdated();
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger($"[{table.TableName}] Warning: Could not save timestamps: {ex.Message}");
                    }
                }
                else if (maxRecId > 0)
                {
                    _maxRecIdManager.SetMaxRecId(table.TableName, maxRecId);
                    _maxRecIdManager.SaveToConfig(_config);
                    OnMaxRecIdsUpdated();
                    _logger($"[{table.TableName}] MaxRecId saved for fallback mode optimization: {maxRecId}");
                }

                // The size actually transferred: the comparison data is a small fraction of the rows
                table.EstimatedSizeMB = table.BytesPerRow > 0 && table.RecordsFetched > 0
                    ? (decimal)table.BytesPerRow * table.RecordsFetched / 1_000_000m
                    : 0;

                table.Status = TableStatus.Inserted;
                table.Error = string.Empty;

                var totalTime = table.FetchTimeSeconds + table.CompareTimeSeconds + table.DeleteTimeSeconds + table.InsertTimeSeconds;
                _logger($"Completed {table.TableName} (comparison first): Total time {totalTime:F2}s (Fetch: {table.FetchTimeSeconds:F2}s, Compare: {table.CompareTimeSeconds:F2}s, Delete: {table.DeleteTimeSeconds:F2}s, Insert: {table.InsertTimeSeconds:F2}s)");
                return true;
            }
            catch (OperationCanceledException)
            {
                table.Status = TableStatus.FetchError;
                table.Error = "Cancelled";
                _logger($"Cancelled {table.TableName}");
                throw;
            }
            catch (Exception ex)
            {
                table.Status = table.Status == TableStatus.Fetching ? TableStatus.FetchError : TableStatus.InsertError;
                table.Error = ex.Message;
                _logger($"ERROR processing {table.TableName}: {ex.Message}");
                return true;
            }
        }

        /// <summary>
        /// Process table using standard mode (fetch → compare → delete → insert)
        /// </summary>
        private async Task ProcessTableStandardModeAsync(TableInfo table, CancellationToken cancellationToken)
        {
            try
            {
                // STAGE 1: FETCH
                table.Status = TableStatus.Fetching;
                table.Error = string.Empty;
                OnTablesUpdated();

                var fetchStopwatch = Stopwatch.StartNew();
                DataTable data = await _tier2Service.FetchDataBySqlAsync(
                    table.TableName,
                    table.FetchSql,
                    cancellationToken);

                table.CachedData = data;
                table.RecordsFetched = data.Rows.Count;
                table.MinRecId = GetMinRecIdFromData(data);
                table.FetchTimeSeconds = (decimal)fetchStopwatch.Elapsed.TotalSeconds;

                // Update records to copy and estimated size with actual fetched count
                table.RecordsToCopy = data.Rows.Count;
                long recordsForCalculation = Math.Min(data.Rows.Count, table.Tier2RowCount);
                table.EstimatedSizeMB = table.BytesPerRow > 0 && recordsForCalculation > 0
                    ? (decimal)table.BytesPerRow * recordsForCalculation / 1_000_000m
                    : 0;

                _logger($"Fetched {table.TableName}: {table.RecordsFetched} records in {table.FetchTimeSeconds:F2}s");

                // Check for cancellation before insert
                cancellationToken.ThrowIfCancellationRequested();

                // Smart TRUNCATE detection: If table has SysRowVersion and AxDB has excess records, use TRUNCATE
                if (!table.UseTruncate && table.CopyableFields.Any(f => f.Equals("SYSROWVERSION", StringComparison.OrdinalIgnoreCase)))
                {
                    try
                    {
                        var compareStopwatch = Stopwatch.StartNew();
                        long axdbTotalCount = await _axDbService.GetRowCountAsync(table.TableName, cancellationToken);
                        compareStopwatch.Stop();
                        table.CompareTimeSeconds += (decimal)compareStopwatch.Elapsed.TotalSeconds;

                        double excessPercent = table.RecordsFetched > 0
                            ? (double)(axdbTotalCount - table.RecordsFetched) / table.RecordsFetched * 100
                            : 0;

                        if (excessPercent > _config.TruncateThresholdPercent)
                        {
                            _logger($"[{table.TableName}] Detected excess records in AxDB: {axdbTotalCount:N0} total vs {table.RecordsFetched:N0} syncing ({excessPercent:F1}%)");
                            _logger($"[{table.TableName}] Auto-enabling TRUNCATE mode (threshold: {_config.TruncateThresholdPercent}%)");
                            table.UseTruncate = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger($"[{table.TableName}] Warning: Could not check AxDB row count: {ex.Message}");
                    }
                }

                // STAGE 2: INSERT (includes delete and insert operations)
                table.Status = TableStatus.Inserting;
                table.TruncateThresholdPercent = _config.TruncateThresholdPercent;  // Pass threshold for delta comparison optimization
                table.DisableIndexesThreshold = _config.DisableIndexesThreshold;
                OnTablesUpdated();

                await _axDbService.InsertDataAsync(table, cancellationToken);

                _logger($"Deleted {table.TableName}: {table.DeleteTimeSeconds:F2}s, Inserted: {table.InsertTimeSeconds:F2}s");

                // Update timestamps if table has SysRowVersion (for future optimization)
                bool hasSysRowVersion = table.CopyableFields.Any(f => f.Equals("SYSROWVERSION", StringComparison.OrdinalIgnoreCase));
                if (hasSysRowVersion)
                {
                    try
                    {
                        using var connection = new SqlConnection(_axDbService.GetConnectionString());
                        await connection.OpenAsync(cancellationToken);

                        byte[]? tier2MaxTs = table.CachedData?.AsEnumerable()
                            .Select(r => r.Field<byte[]>("SYSROWVERSION"))
                            .Where(ts => ts != null)
                            .Max(new TimestampComparer());

                        byte[]? axdbMaxTs = await _axDbService.GetMaxTimestampAsync(table.TableName, connection, null, cancellationToken);

                        if (tier2MaxTs != null && axdbMaxTs != null)
                        {
                            tier2MaxTs = CapTier2Timestamp(table, tier2MaxTs);
                            _timestampManager.SetTimestamps(table.TableName, tier2MaxTs, axdbMaxTs);
                            _logger($"[{table.TableName}] Timestamps saved: Tier2={TimestampHelper.ToHexString(tier2MaxTs)}, AxDB={TimestampHelper.ToHexString(axdbMaxTs)}");
                            _timestampManager.SaveToConfig(_config);
                            OnTimestampsUpdated(); // Trigger auto-save to disk
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger($"[{table.TableName}] Warning: Could not save timestamps: {ex.Message}");
                    }
                }
                else
                {
                    // Save MaxRecId for tables WITHOUT SysRowVersion (fallback mode optimization)
                    try
                    {
                        if (table.CachedData?.Rows.Count > 0)
                        {
                            long maxRecId = table.CachedData.AsEnumerable()
                                .Where(r => r["RecId"] != DBNull.Value)
                                .Max(r => Convert.ToInt64(r["RecId"]));

                            if (maxRecId > 0)
                            {
                                _maxRecIdManager.SetMaxRecId(table.TableName, maxRecId);
                                _maxRecIdManager.SaveToConfig(_config);
                                OnMaxRecIdsUpdated();
                                _logger($"[{table.TableName}] MaxRecId saved for fallback mode optimization: {maxRecId}");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger($"[{table.TableName}] Warning: Could not save MaxRecId: {ex.Message}");
                    }
                }

                // STAGE 3: CLEANUP MEMORY (on success only)
                table.CachedData?.Dispose();
                table.CachedData = null;  // Clear memory immediately
                table.Status = TableStatus.Inserted;
                table.Error = string.Empty;

                var totalTime = table.FetchTimeSeconds + table.CompareTimeSeconds + table.DeleteTimeSeconds + table.InsertTimeSeconds;

                if (table.ComparisonUsed)
                {
                    _logger($"Completed {table.TableName}: Total time {totalTime:F2}s (Fetch: {table.FetchTimeSeconds:F2}s, Compare: {table.CompareTimeSeconds:F2}s, Delete: {table.DeleteTimeSeconds:F2}s, Insert: {table.InsertTimeSeconds:F2}s)");
                }
                else
                {
                    _logger($"Completed {table.TableName}: Total time {totalTime:F2}s (Fetch: {table.FetchTimeSeconds:F2}s, Delete: {table.DeleteTimeSeconds:F2}s, Insert: {table.InsertTimeSeconds:F2}s)");
                }
            }
            catch (OperationCanceledException)
            {
                // Dispose CachedData - retry will re-fetch anyway
                table.CachedData?.Dispose();
                table.CachedData = null;
                table.Status = TableStatus.FetchError;
                table.Error = "Cancelled";
                _logger($"Cancelled {table.TableName}");
                throw;
            }
            catch (Exception ex)
            {
                // Dispose CachedData on error - retry will re-fetch anyway
                table.CachedData?.Dispose();
                table.CachedData = null;

                // Determine which stage failed based on current status
                if (table.Status == TableStatus.Fetching)
                {
                    table.Status = TableStatus.FetchError;
                }
                else if (table.Status == TableStatus.Inserting)
                {
                    table.Status = TableStatus.InsertError;
                }

                table.Error = ex.Message;
                _logger($"ERROR processing {table.TableName}: {ex.Message}");
            }
        }

        /// <summary>
        /// Process a System table: fetch full data → TRUNCATE + insert all rows.
        /// No delta comparison, RecId/sequence handling, or timestamp persistence.
        /// </summary>
        private async Task ProcessTableSystemModeAsync(TableInfo table, CancellationToken cancellationToken)
        {
            try
            {
                // STAGE 1: FETCH full table
                table.Status = TableStatus.Fetching;
                table.Error = string.Empty;
                OnTablesUpdated();

                var fetchStopwatch = Stopwatch.StartNew();
                DataTable data = await _tier2Service.FetchDataBySqlAsync(
                    table.TableName,
                    table.FetchSql,
                    cancellationToken);
                fetchStopwatch.Stop();

                table.CachedData = data;
                table.RecordsFetched = data.Rows.Count;
                table.RecordsToCopy = data.Rows.Count;
                table.FetchTimeSeconds = (decimal)fetchStopwatch.Elapsed.TotalSeconds;

                _logger($"[System] Fetched {table.TableName}: {table.RecordsFetched} records in {table.FetchTimeSeconds:F2}s");

                cancellationToken.ThrowIfCancellationRequested();

                // STAGE 2: TRUNCATE + INSERT
                table.Status = TableStatus.Inserting;
                table.DisableIndexesThreshold = _config.DisableIndexesThreshold;
                OnTablesUpdated();

                await _axDbService.InsertSystemTableDataAsync(table, cancellationToken);

                _logger($"[System] {table.TableName}: Truncate {table.DeleteTimeSeconds:F2}s, Insert {table.InsertTimeSeconds:F2}s");

                // STAGE 3: CLEANUP MEMORY (on success only)
                table.CachedData?.Dispose();
                table.CachedData = null;
                table.Status = TableStatus.Inserted;
                table.Error = string.Empty;

                var totalTime = table.FetchTimeSeconds + table.DeleteTimeSeconds + table.InsertTimeSeconds;
                _logger($"Completed {table.TableName}: Total time {totalTime:F2}s (Fetch: {table.FetchTimeSeconds:F2}s, Truncate: {table.DeleteTimeSeconds:F2}s, Insert: {table.InsertTimeSeconds:F2}s)");
            }
            catch (OperationCanceledException)
            {
                table.CachedData?.Dispose();
                table.CachedData = null;
                table.Status = TableStatus.FetchError;
                table.Error = "Cancelled";
                _logger($"Cancelled {table.TableName}");
                throw;
            }
            catch (Exception ex)
            {
                table.CachedData?.Dispose();
                table.CachedData = null;
                table.Status = table.Status == TableStatus.Fetching ? TableStatus.FetchError : TableStatus.InsertError;
                table.Error = ex.Message;
                _logger($"ERROR processing {table.TableName}: {ex.Message}");
            }
        }

        /// <summary>
        /// STREAM route (see StreamModeRules for eligibility): open the Tier2 source, then disable
        /// triggers → TRUNCATE → SqlBulkCopy straight from the source → enable triggers →
        /// sequence update (not for System tables). The enabled nonclustered indexes are disabled
        /// for the load and rebuilt afterwards in every outcome (AxDbDataService.StreamInsertAsync).
        /// The source is a Tier2ChunkedReader (RecId
        /// keyset chunks of StreamChunkSql.ChunkSize rows, resumes after transient Tier2
        /// connection errors without interrupting the AxDB bulk insert) whenever
        /// StreamChunkSql.Build can chunk the table; otherwise one long reader with the normal
        /// fetch SQL (no resume), with the reason logged. Rows are never
        /// collected in a DataTable (CachedData stays null), so memory stays flat whatever the
        /// table size. A StreamingDataReader in between tracks row count, MIN/MAX(RecId) and
        /// MAX(SysRowVersion), which replace the values the in-memory routes compute from
        /// CachedData: saved timestamps (Tier2 = MAX streamed SysRowVersion, AxDB = current
        /// MAX) or, without SysRowVersion, MaxRecId - exactly as the standard route saves them.
        /// No transaction (as the in-memory bulk insert): a failure leaves a partial table, and
        /// the retry starts with the TRUNCATE again.
        /// </summary>
        private async Task ProcessTableStreamModeAsync(TableInfo table, string reason, CancellationToken cancellationToken)
        {
            bool isSystem = table.StrategyType == CopyStrategyType.System;
            IDisposable? source = null;
            Tier2ChunkedReader? chunked = null;
            Tier2DataService.StreamSource? single = null;
            StreamingDataReader? tracker = null;

            try
            {
                // STAGE 1: OPEN THE TIER2 READER (nothing in AxDB is touched until it is open,
                // so a broken query never leaves a truncated table behind)
                ReleaseTableMemory(table);
                table.Status = TableStatus.Fetching;
                table.Error = string.Empty;
                table.ComparisonUsed = false;
                table.CompareTimeSeconds = 0;
                OnTablesUpdated();

                _logger($"[{table.TableName}] Route STREAM: {reason}");
                var plan = StreamChunkSql.Build(table);
                if (plan.Chunked)
                {
                    _logger($"[{table.TableName}] STREAM: TRUNCATE, then Tier2 RecId chunks of {StreamChunkSql.ChunkSize:N0} rows → SqlBulkCopy row by row " +
                            $"(not loaded into memory; a lost Tier2 connection resumes after the last copied RecId, max {StreamChunkSql.MaxResumeRetries} times)");
                }
                else
                {
                    _logger($"[{table.TableName}] STREAM: TRUNCATE, then ONE Tier2 reader → SqlBulkCopy row by row (not chunked: {plan.FallbackReason}; " +
                            "a lost Tier2 connection fails the table)");
                }

                var openStopwatch = Stopwatch.StartNew();
                IDataReader sourceReader;
                if (plan.Chunked)
                {
                    chunked = await _tier2Service.OpenChunkedStreamReaderAsync(table.TableName, plan, cancellationToken);
                    source = chunked;
                    sourceReader = chunked;
                }
                else
                {
                    single = await _tier2Service.OpenStreamReaderAsync(table.TableName, table.FetchSql, cancellationToken);
                    source = single;
                    sourceReader = single.Reader;
                }
                openStopwatch.Stop();
                tracker = new StreamingDataReader(sourceReader, cancellationToken);
                _logger($"[{table.TableName}] STREAM: Tier2 reader open in {openStopwatch.Elapsed.TotalSeconds:F2}s" +
                        (single != null ? $" ({single.Behavior})" : ""));

                // STAGE 2: TRUNCATE + STREAMED BULK INSERT (+ sequence)
                table.Status = TableStatus.Inserting;
                table.DisableIndexesThreshold = _config.DisableIndexesThreshold;
                OnTablesUpdated();

                var copyStopwatch = Stopwatch.StartNew();
                var progressTracker = tracker;
                var load = await _axDbService.StreamInsertAsync(
                    table,
                    tracker,
                    updateSequence: !isSystem,
                    rowsCopied =>
                    {
                        double seconds = copyStopwatch.Elapsed.TotalSeconds;
                        double mb = progressTracker.ApproxBytes / 1_000_000d;
                        table.RecordsFetched = (int)Math.Min(rowsCopied, int.MaxValue);
                        _logger($"[{table.TableName}] STREAM: {rowsCopied:N0} rows copied, ~{mb:N0} MB in {seconds:F0}s " +
                                $"({(seconds > 0 ? mb / seconds : 0):F1} MB/s)");
                    },
                    cancellationToken);
                copyStopwatch.Stop();
                if (single != null)
                    single.Completed = true;

                // Split the bulk copy time: time inside the Tier2 reader counts as Fetch
                decimal readSeconds = (decimal)tracker.ReadTime.TotalSeconds;
                table.FetchTimeSeconds = (decimal)openStopwatch.Elapsed.TotalSeconds + readSeconds;
                table.InsertTimeSeconds = Math.Max(0m, table.InsertTimeSeconds - readSeconds);

                long rows = tracker.RowCount;
                table.RecordsFetched = (int)Math.Min(rows, int.MaxValue);
                table.RecordsToCopy = rows;
                table.MinRecId = tracker.MinRecId ?? 0;
                if (!isSystem)
                {
                    long recordsForCalculation = Math.Min(rows, table.Tier2RowCount);
                    table.EstimatedSizeMB = table.BytesPerRow > 0 && recordsForCalculation > 0
                        ? (decimal)table.BytesPerRow * recordsForCalculation / 1_000_000m
                        : 0;
                }

                // MB/s over the load itself; TRUNCATE and index disable/rebuild reported separately
                double totalSeconds = Math.Max(0, copyStopwatch.Elapsed.TotalSeconds - (double)table.DeleteTimeSeconds - load.DisableSeconds - load.RebuildSeconds);
                double totalMb = tracker.ApproxBytes / 1_000_000d;
                _logger($"[{table.TableName}] STREAM: {rows:N0} rows, ~{totalMb:N0} MB loaded in {totalSeconds:F2}s " +
                        $"({(totalSeconds > 0 ? totalMb / totalSeconds : 0):F1} MB/s, {(totalSeconds > 0 ? rows / totalSeconds : 0):N0} rows/s)" +
                        (chunked != null ? $", {chunked.ChunksOpened:N0} Tier2 chunk queries, {chunked.Resumes} resume(s)" : ", single reader") +
                        (load.Resumes > 0 ? $", {load.Resumes} AxDB resume(s) after a concurrent table change" : "") +
                        $"; indexes: {load.IndexesDisabled + load.IndexesPreDisabled} disabled during the load, rebuilt in {load.RebuildSeconds:F2}s" +
                        (load.IndexesKeptForForeignKeys > 0 ? $", {load.IndexesKeptForForeignKeys} kept enabled (FK)" : "") +
                        (load.IndexesLeftDisabled > 0 ? $", {load.IndexesLeftDisabled} left disabled (D365)" : ""));

                // STAGE 3: SAVED VALUES (same as the standard route; System tables have none)
                if (!isSystem)
                {
                    bool hasSysRowVersion = table.CopyableFields.Any(f => f.Equals("SYSROWVERSION", StringComparison.OrdinalIgnoreCase));
                    if (hasSysRowVersion)
                    {
                        try
                        {
                            byte[]? tier2MaxTs = tracker.MaxRowVersion;

                            using var connection = new SqlConnection(_axDbService.GetConnectionString());
                            await connection.OpenAsync(cancellationToken);
                            byte[]? axdbMaxTs = await _axDbService.GetMaxTimestampAsync(table.TableName, connection, null, cancellationToken);

                            if (tier2MaxTs != null && axdbMaxTs != null)
                            {
                                tier2MaxTs = CapTier2Timestamp(table, tier2MaxTs);
                                _timestampManager.SetTimestamps(table.TableName, tier2MaxTs, axdbMaxTs);
                                _logger($"[{table.TableName}] Timestamps saved: Tier2={TimestampHelper.ToHexString(tier2MaxTs)}, AxDB={TimestampHelper.ToHexString(axdbMaxTs)}");
                                _timestampManager.SaveToConfig(_config);
                                OnTimestampsUpdated(); // Trigger auto-save to disk
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _logger($"[{table.TableName}] Warning: Could not save timestamps: {ex.Message}");
                        }
                    }
                    else if (tracker.MaxRecId is long maxRecId && maxRecId > 0)
                    {
                        _maxRecIdManager.SetMaxRecId(table.TableName, maxRecId);
                        _maxRecIdManager.SaveToConfig(_config);
                        OnMaxRecIdsUpdated();
                        _logger($"[{table.TableName}] MaxRecId saved for fallback mode optimization: {maxRecId}");
                    }
                }

                table.Status = TableStatus.Inserted;
                table.Error = string.Empty;

                var totalTime = table.FetchTimeSeconds + table.DeleteTimeSeconds + table.InsertTimeSeconds;
                _logger($"Completed {table.TableName} (STREAM): Total time {totalTime:F2}s (Fetch/Tier2 read: {table.FetchTimeSeconds:F2}s, " +
                        $"Truncate: {table.DeleteTimeSeconds:F2}s, Insert: {table.InsertTimeSeconds:F2}s)");
            }
            catch (Exception ex) when (ex is OperationCanceledException || cancellationToken.IsCancellationRequested)
            {
                // SqlBulkCopy / SqlClient can surface a cancel as SqlException or InvalidOperationException
                table.Status = TableStatus.FetchError;
                table.Error = "Cancelled";
                _logger($"Cancelled {table.TableName} (STREAM - the AxDB table may be partially filled; the retry truncates it first)");
                if (ex is OperationCanceledException)
                    throw;
                throw new OperationCanceledException("Cancelled", ex, cancellationToken);
            }
            catch (Exception ex)
            {
                var sourceError = tracker?.SourceException;
                if (ex is AxDbDataService.IndexRebuildException)
                {
                    // An index disabled for the load could not be rebuilt: the message names
                    // the index and the SQL to fix it
                    table.Status = TableStatus.InsertError;
                    table.Error = ex.Message;
                }
                else
                {
                    table.Status = table.Status == TableStatus.Fetching || sourceError != null
                        ? TableStatus.FetchError
                        : TableStatus.InsertError;
                    table.Error = (sourceError ?? ex).Message;
                }
                _logger($"ERROR processing {table.TableName} (STREAM, {table.Status}): {table.Error}" +
                        (table.Status == TableStatus.InsertError || sourceError != null
                            ? " - the AxDB table may be partially filled; the retry truncates it first"
                            : ""));
            }
            finally
            {
                source?.Dispose();
            }
        }

        /// <summary>
        /// Process a single table: fetch → insert → clear memory
        /// </summary>
        private async Task ProcessSingleTableAsync(TableInfo table, CancellationToken cancellationToken)
        {
            // Measure total wall-clock time for table processing
            var totalStopwatch = Stopwatch.StartNew();

            try
            {
                // A bulk insert broken by a concurrent schema/statistics change of the target
                // table is retried for this table only (BulkInsertSchemaChangeRetry), so the
                // auto-stop does not cancel every other running table.
                for (int retriesDone = 0; ; retriesDone++)
                {
                    await RouteSingleTableAsync(table, cancellationToken);

                    bool failed = table.Status is TableStatus.InsertError or TableStatus.FetchError;
                    if (!BulkInsertSchemaChangeRetry.ShouldRetry(failed, table.Error, retriesDone, cancellationToken.IsCancellationRequested))
                        break;

                    int retry = retriesDone + 1;
                    int delay = BulkInsertSchemaChangeRetry.DelayFor(retry);
                    _logger($"[{table.TableName}] Bulk insert broken by a concurrent change of the AxDB table ({table.Error}) - " +
                            $"retrying this table {retry}/{BulkInsertSchemaChangeRetry.MaxRetries} in {delay}s; other tables keep running");
                    await Task.Delay(TimeSpan.FromSeconds(delay), cancellationToken);

                    table.Status = TableStatus.Pending;
                    table.Error = string.Empty;
                    ReleaseTableMemory(table);
                }
            }
            finally
            {
                totalStopwatch.Stop();
                table.TotalTimeSeconds = (decimal)totalStopwatch.Elapsed.TotalSeconds;
            }
        }

        /// <summary>
        /// Picks the route for one table and runs it once (System → STREAM → UseTruncate →
        /// optimized → standard). Each route sets the table status and error itself.
        /// </summary>
        private async Task RouteSingleTableAsync(TableInfo table, CancellationToken cancellationToken)
        {
            // Before anything of this table is read from Tier2 (see CapTier2Timestamp). Only
            // tables with SysRowVersion save a Tier2 timestamp.
            table.Tier2CommitBound = table.CopyableFields.Any(f => f.Equals("SYSROWVERSION", StringComparison.OrdinalIgnoreCase))
                ? await GetTier2CommitBoundAsync(cancellationToken)
                : null;

            // STREAM: large tables whose AxDB content ends up exactly the fetched set anyway
            // (System, TRUNCATE, first copy of a whole table) are piped
            // from the Tier2 reader into SqlBulkCopy instead of being loaded into memory.
            // StreamModeRules never selects optimized-mode tables.
            bool stream = StreamModeRules.ShouldStream(table, out string streamReason);

            // System tables: always full TRUNCATE + insert, no SQLDICTIONARY/RecId/sequence logic
            if (table.StrategyType == CopyStrategyType.System)
            {
                if (stream)
                    await ProcessTableStreamModeAsync(table, streamReason, cancellationToken);
                else
                    await ProcessTableSystemModeAsync(table, cancellationToken);
                return;
            }

            if (stream)
            {
                await ProcessTableStreamModeAsync(table, streamReason, cancellationToken);
                return;
            }

            // Force truncate mode skips optimization - just truncate and insert
            if (table.UseTruncate)
            {
                await ProcessTableStandardModeAsync(table, cancellationToken);
                return;
            }

            // Route to optimized mode if available
            if (table.UseOptimizedMode)
            {
                await ProcessTableOptimizedAsync(table, cancellationToken);
                return;
            }

            // Standard mode (comparison first for a table that was copied before)
            await ProcessTableStandardOrDeltaFirstAsync(table, cancellationToken);
        }

        /// <summary>
        /// Run all stages sequentially
        /// </summary>
        public async Task RunAllStagesAsync()
        {
            try
            {
                await PrepareTableListAsync();
                await ProcessTablesAsync();
            }
            catch (Exception ex)
            {
                _logger($"ERROR in Run All: {ex.Message}");
                OnStatusUpdated($"Error: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// Stops the current operation
        /// </summary>
        public void Stop()
        {
            _cancellationTokenSource?.Cancel();
            _logger("Stop requested");
        }

        /// <summary>
        /// Clears memory used by ALL tables (CachedData, ControlData, etc.)
        /// Call this after processing is complete to free memory
        /// Retry will always re-fetch from scratch
        /// </summary>
        public void ClearCompletedTablesMemory()
        {
            int clearedCompleted = 0;
            int clearedFailed = 0;
            long totalRowsCleared = 0;

            foreach (var table in _tables)
            {
                // Track rows being cleared
                totalRowsCleared += table.CachedData?.Rows.Count ?? 0;
                totalRowsCleared += table.ControlData?.Rows.Count ?? 0;

                // Dispose data for ALL tables - retry will re-fetch anyway
                table.CachedData?.Dispose();
                table.CachedData = null;
                table.ControlData?.Dispose();
                table.ControlData = null;

                if (table.Status == TableStatus.Inserted || table.Status == TableStatus.Excluded)
                {
                    // Clear SQL strings for completed tables, but keep CopyableFields
                    // (needed for "Process Selected" retry - field list is small memory footprint)
                    table.FetchSql = string.Empty;
                    table.SqlTemplate = string.Empty;
                    clearedCompleted++;
                }
                else if (table.Status == TableStatus.FetchError || table.Status == TableStatus.InsertError)
                {
                    clearedFailed++;
                }
            }

            // Log memory before GC
            long memoryBefore = GC.GetTotalMemory(false) / 1024 / 1024;

            // Force garbage collection to release memory
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);

            // Log memory after GC
            long memoryAfter = GC.GetTotalMemory(true) / 1024 / 1024;

            if (clearedCompleted > 0 || clearedFailed > 0)
            {
                _logger($"Cleared memory: {clearedCompleted} completed, {clearedFailed} failed tables, {totalRowsCleared:N0} rows (Memory: {memoryBefore}MB → {memoryAfter}MB)");
            }
        }

        // ========== Helper Methods ==========

        private long GetMinRecIdFromData(DataTable data)
        {
            if (data.Rows.Count == 0 || !data.Columns.Contains("RecId"))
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

        private Dictionary<string, StrategyOverride> ParseStrategyOverrides(string overrides)
        {
            var result = new Dictionary<string, StrategyOverride>(StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(overrides))
                return result;

            var lines = overrides.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int lineNumber = 0;

            foreach (var line in lines)
            {
                lineNumber++;
                var trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed))
                    continue;

                try
                {
                    var parsed = ParseStrategyLine(trimmed);
                    result[parsed.TableName] = parsed;
                }
                catch (Exception ex)
                {
                    throw new Exception($"Line {lineNumber}: {ex.Message}\nLine text: {trimmed}");
                }
            }

            return result;
        }

        private StrategyOverride ParseStrategyLine(string line)
        {
            // Trailing flags: -truncate forces TRUNCATE, -notruncate exempts the table from
            // "Force truncate mode". Both may be written in any order; combining them is an error.
            bool useTruncate = false;
            bool noTruncate = false;
            string workingLine = line.Trim();

            while (true)
            {
                if (workingLine.EndsWith(" -truncate", StringComparison.OrdinalIgnoreCase))
                {
                    useTruncate = true;
                    workingLine = workingLine.Substring(0, workingLine.Length - " -truncate".Length).Trim();
                }
                else if (workingLine.EndsWith(" -notruncate", StringComparison.OrdinalIgnoreCase))
                {
                    noTruncate = true;
                    workingLine = workingLine.Substring(0, workingLine.Length - " -notruncate".Length).Trim();
                }
                else
                {
                    break;
                }
            }

            if (useTruncate && noTruncate)
                throw new Exception("Invalid format: -truncate and -notruncate cannot be combined");

            // Split by pipe
            var parts = workingLine.Split('|');

            if (parts.Length == 0 || string.IsNullOrWhiteSpace(parts[0]))
                throw new Exception("Invalid format: missing table name");

            string tableName = parts[0].Trim();

            // Case 1: TableName only (use default RecId strategy)
            if (parts.Length == 1)
            {
                return new StrategyOverride
                {
                    TableName = tableName,
                    StrategyType = CopyStrategyType.RecId,
                    RecIdCount = _config.DefaultRecordCount,
                    UseTruncate = useTruncate,
                    NoTruncate = noTruncate
                };
            }

            string part1 = parts[1].Trim();

            // Case 2: TableName|sql:... (SQL without explicit count)
            if (part1.StartsWith("sql:", StringComparison.OrdinalIgnoreCase))
            {
                return ParseSqlStrategy(tableName, part1, null, useTruncate, noTruncate);
            }

            // Case 3: TableName|Number (RecId strategy) - supports 'm'/'M' suffix for millions (e.g., 10m = 10,000,000)
            if (TryParseRecordCount(part1, out int count))
            {
                if (count <= 0)
                    throw new Exception("Invalid format: RecId count must be positive");

                // Check if there's a sql: part after the count
                if (parts.Length >= 3)
                {
                    string part2 = parts[2].Trim();
                    if (part2.StartsWith("sql:", StringComparison.OrdinalIgnoreCase))
                    {
                        // Case 4: TableName|Number|sql:... (SQL with explicit count)
                        return ParseSqlStrategy(tableName, part2, count, useTruncate, noTruncate);
                    }
                    else
                    {
                        throw new Exception($"Invalid format: unexpected '{part2}' after record count");
                    }
                }

                return new StrategyOverride
                {
                    TableName = tableName,
                    StrategyType = CopyStrategyType.RecId,
                    RecIdCount = count,
                    UseTruncate = useTruncate,
                    NoTruncate = noTruncate
                };
            }

            throw new Exception($"Invalid format: '{part1}' is not a valid strategy (expected number or 'sql:...')");
        }

        private static bool TryParseRecordCount(string input, out int count)
        {
            if (input.EndsWith("m", StringComparison.OrdinalIgnoreCase))
            {
                string numericPart = input.Substring(0, input.Length - 1);
                if (int.TryParse(numericPart, out int millions))
                {
                    count = millions * 1_000_000;
                    return true;
                }
                count = 0;
                return false;
            }
            return int.TryParse(input, out count);
        }

        private StrategyOverride ParseSqlStrategy(string tableName, string sqlPart, int? recordCount, bool useTruncate, bool noTruncate)
        {
            // Extract SQL after "sql:" prefix
            string sql = sqlPart.Substring(4).Trim();

            if (string.IsNullOrEmpty(sql))
                throw new Exception("Invalid format: empty SQL statement");

            // Validate: must contain *
            if (!sql.Contains("*"))
                throw new Exception("SQL strategy must contain '*' for field replacement");

            return new StrategyOverride
            {
                TableName = tableName,
                StrategyType = CopyStrategyType.Sql,
                RecIdCount = recordCount,
                SqlTemplate = sql,
                UseTruncate = useTruncate,
                NoTruncate = noTruncate
            };
        }

        private StrategyOverride GetStrategy(string tableName, Dictionary<string, StrategyOverride> overrides)
        {
            if (overrides.TryGetValue(tableName, out var strategy))
                return strategy;

            // Return default strategy
            return new StrategyOverride
            {
                TableName = tableName,
                StrategyType = CopyStrategyType.RecId,
                RecIdCount = _config.DefaultRecordCount,
                SqlTemplate = string.Empty,
                UseTruncate = false,
                NoTruncate = false
            };
        }

        private string CombineExclusionPatterns(string tablesToExclude, string systemExcludedTables)
        {
            // Combine both exclusion lists
            var combined = new List<string>();

            if (!string.IsNullOrWhiteSpace(tablesToExclude))
                combined.Add(tablesToExclude.Trim());

            if (!string.IsNullOrWhiteSpace(systemExcludedTables))
                combined.Add(systemExcludedTables.Trim());

            return string.Join("\r\n", combined);
        }

        private List<string> GetPatterns(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return new List<string>();

            return input.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .Where(p => !string.IsNullOrEmpty(p))
                .ToList();
        }

        private bool MatchesAnyPattern(string tableName, List<string> patterns)
        {
            if (patterns.Count == 0)
                return false;

            foreach (var pattern in patterns)
            {
                if (MatchesPattern(tableName, pattern))
                    return true;
            }

            return false;
        }

        private bool MatchesPattern(string tableName, string pattern)
        {
            // Convert wildcard pattern to regex
            string regexPattern = "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$";
            return Regex.IsMatch(tableName, regexPattern, RegexOptions.IgnoreCase);
        }

        private string FormatTime(int totalSeconds)
        {
            totalSeconds = Math.Max(0, totalSeconds);  // never show "-3:-14"
            int minutes = totalSeconds / 60;
            int seconds = totalSeconds % 60;
            return $"{minutes}:{seconds:D2}";
        }

        private Dictionary<string, List<string>> GetExcludedFieldsMap(string fieldsToExclude)
        {
            var result = new Dictionary<string, List<string>>();
            result[""] = new List<string>(); // Global exclusions

            if (string.IsNullOrWhiteSpace(fieldsToExclude))
                return result;

            var lines = fieldsToExclude.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

            foreach (var line in lines)
            {
                var trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed))
                    continue;

                if (trimmed.Contains('.'))
                {
                    // Per-table exclusion: TableName.FieldName
                    var parts = trimmed.Split('.');
                    if (parts.Length == 2)
                    {
                        string tableName = parts[0].Trim().ToUpper();
                        string fieldName = parts[1].Trim().ToUpper();

                        if (!result.ContainsKey(tableName))
                            result[tableName] = new List<string>();

                        result[tableName].Add(fieldName);
                    }
                }
                else
                {
                    // Global exclusion
                    result[""].Add(trimmed.ToUpper());
                }
            }

            return result;
        }

        private string GenerateFetchSql(string tableName, List<string> fields, StrategyOverride strategy)
        {
            string fieldList = string.Join(", ", fields.Select(f => $"[{f}]"));
            int recordCount = strategy.RecIdCount ?? _config.DefaultRecordCount;

            switch (strategy.StrategyType)
            {
                case CopyStrategyType.RecId:
                    return $"SELECT TOP ({recordCount}) {fieldList} FROM [{tableName}] ORDER BY RecId DESC";

                case CopyStrategyType.Sql:
                    // Replace parameters in SQL template
                    // Replace @sysRowVersionFilter with (1 = 1) for standard/TRUNCATE mode
                    string sql = strategy.SqlTemplate
                        .Replace("@recordCount", recordCount.ToString())
                        .Replace("*", fieldList)
                        .Replace("@sysRowVersionFilter", "(1 = 1)", StringComparison.OrdinalIgnoreCase);
                    return sql;

                default:
                    throw new Exception($"Unsupported strategy type: {strategy.StrategyType}");
            }
        }

        private void OnTablesUpdated()
        {
            TablesUpdated?.Invoke(this, _tables);
        }

        private void OnStatusUpdated(string status)
        {
            StatusUpdated?.Invoke(this, status);
        }

        private void OnTimestampsUpdated()
        {
            TimestampsUpdated?.Invoke(this, EventArgs.Empty);
        }

        private void OnMaxRecIdsUpdated()
        {
            MaxRecIdsUpdated?.Invoke(this, EventArgs.Empty);
        }
    }

    // Helper class for strategy parsing
    public class StrategyOverride
    {
        public string TableName { get; set; } = string.Empty;
        public CopyStrategyType StrategyType { get; set; }
        public int? RecIdCount { get; set; }      // For RecId strategy or SQL with explicit count
        public string SqlTemplate { get; set; } = string.Empty;  // For SQL strategy (raw template with * and @recordCount)
        public bool UseTruncate { get; set; }
        public bool NoTruncate { get; set; }     // -notruncate: "Force truncate mode" does not apply to this table
    }

    // Comparer for SQL Server timestamps
    public class TimestampComparer : IComparer<byte[]?>
    {
        public int Compare(byte[]? x, byte[]? y)
        {
            return TimestampHelper.CompareTimestamp(x, y);
        }
    }
}
