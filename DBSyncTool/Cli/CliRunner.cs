using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using DBSyncTool.Helpers;
using DBSyncTool.Models;
using DBSyncTool.Services;

namespace DBSyncTool.Cli
{
    /// <summary>
    /// Entry point of the command-line mode (see <see cref="CliHelp.Text"/>): runs one command
    /// without a window and without prompts, writes run.log / result.json / progress.json and
    /// returns an exit code. Used by scripts, scheduled jobs and AI agents.
    /// </summary>
    public static class CliRunner
    {
        /// <param name="initializeUi">Program's WinForms initialization, needed only by ui-snapshot.</param>
        public static int Run(string[] args, Action initializeUi)
        {
            ConsoleAttach.TryAttach();

            CliOptions options;
            try
            {
                options = CliOptions.Parse(args);
            }
            catch (CliUsageException ex)
            {
                WriteError(ex.Message);
                WriteError("Run 'dotnet DBSyncTool.dll help' for the commands and options.");
                return ExitCodes.Usage;
            }

            try
            {
                switch (options.Command)
                {
                    case CliCommand.Help:
                        Console.Out.WriteLine(CliHelp.Text);
                        return ExitCodes.Success;

                    case CliCommand.Version:
                        Console.Out.WriteLine(GetVersion());
                        return ExitCodes.Success;

                    case CliCommand.ListConfigs:
                        foreach (string name in new ConfigManager().GetAvailableConfigurations())
                            Console.Out.WriteLine(name);
                        return ExitCodes.Success;

                    case CliCommand.UiSnapshot:
                        // Creates the window: must stay on this (STA) thread
                        return UiSnapshot.Run(options, initializeUi);
                }

                // No UI thread and no synchronization context here: run on the pool and wait
                return Task.Run(() => new CliSession(options).RunAsync()).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                WriteError($"ERROR: {ex.Message}");
                return ExitCodes.Error;
            }
        }

        public static string GetVersion() =>
            Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";

        private static void WriteError(string message)
        {
            try { Console.Error.WriteLine(message); } catch { /* no console attached */ }
        }
    }

    /// <summary>One command-line run. Does what MainForm does around an operation, minus the window.</summary>
    internal sealed class CliSession
    {
        private const int ProgressIntervalMs = 5000;
        private const int RetryDelaySeconds = 10;
        private const int FailedTableLogLines = 60;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private readonly CliOptions _options;
        private readonly ConfigManager _configManager = new();
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private readonly DateTime _startedUtc = DateTime.UtcNow;
        private readonly object _saveSync = new();
        private readonly List<string> _warnings = new();
        private readonly List<Dictionary<string, object?>> _retries = new();
        private readonly Dictionary<string, object?> _postActions = new();

        private CliLog _log = null!;
        private string _outputDir = string.Empty;
        private AppConfiguration _fileConfig = null!;   // as stored on disk: only saved values are written back
        private AppConfiguration _runConfig = null!;    // copy with the --tables / --workers overrides
        private CopyOrchestrator? _orchestrator;
        private System.Threading.Timer? _timer;
        private int _ticking;
        private volatile bool _stopRequested;
        private volatile string _phase = "starting";
        private volatile string _lastStatus = string.Empty;
        private string? _stopIssuedInPhase;
        private bool _savedValuesChanged;
        private bool _saveWarningLogged;
        private int _sqlFilesWritten;

        public CliSession(CliOptions options)
        {
            _options = options;
        }

        private string StopFile => Path.Combine(_outputDir, "stop");

        public async Task<int> RunAsync()
        {
            _outputDir = ResolveOutputDir();
            Directory.CreateDirectory(_outputDir);
            _log = new CliLog(Path.Combine(_outputDir, "run.log"), console: !_options.Quiet);

            int exitCode;
            string outcome;
            string message;

            ConsoleCancelEventHandler onCancel = (_, e) =>
            {
                // First Ctrl+C: clean stop. A second one ends the process the hard way.
                if (_stopRequested)
                    return;
                e.Cancel = true;
                RequestStop("Ctrl+C");
            };

            try
            {
                Console.CancelKeyPress += onCancel;
            }
            catch
            {
                // No console
            }

            try
            {
                _log.Write($"DBSyncTool {CliRunner.GetVersion()} command-line mode: {CliOptions.CommandText(_options.Command)} --config {_options.ConfigName}");
                _log.Write($"Output folder: {_outputDir}");

                LoadConfiguration();
                (exitCode, outcome, message) = await ExecuteCommandAsync();
            }
            catch (CliUsageException ex)
            {
                (exitCode, outcome, message) = (ExitCodes.Usage, "InvalidConfiguration", ex.Message);
                _log.Write($"ERROR: {ex.Message}");
            }
            catch (Exception ex)
            {
                (exitCode, outcome, message) = _stopRequested
                    ? (ExitCodes.Cancelled, "Cancelled", "Stopped")
                    : (ExitCodes.Error, "Error", ex.Message);
                _log.Write($"ERROR: {ex.Message}");
            }
            finally
            {
                try { Console.CancelKeyPress -= onCancel; } catch { }
                _timer?.Dispose();
                _timer = null;
            }

            _phase = "done";
            TryWriteProgress();
            TryWriteResult(exitCode, outcome, message);

            _log.Write($"Finished: {outcome} (exit code {exitCode}){(message.Length > 0 ? " - " + message : "")}");
            _log.Dispose();
            return exitCode;
        }

        private string ResolveOutputDir()
        {
            if (!string.IsNullOrWhiteSpace(_options.OutputDir))
                return Path.GetFullPath(_options.OutputDir);

            string safeName = string.Concat(_options.ConfigName.Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-'));
            if (safeName.Length == 0)
                safeName = "run";
            return Path.Combine(AppContext.BaseDirectory, "Logs", $"{safeName}_{DateTime.Now:yyyyMMdd_HHmmss}");
        }

        // ---- configuration ----

        private void LoadConfiguration()
        {
            var available = _configManager.GetAvailableConfigurations();
            string? name = available.FirstOrDefault(n => n.Equals(_options.ConfigName, StringComparison.OrdinalIgnoreCase));
            if (name == null)
            {
                throw new CliUsageException(
                    $"Configuration '{_options.ConfigName}' not found in {_configManager.ConfigFolder}. " +
                    $"Available: {(available.Count > 0 ? string.Join(", ", available) : "(none)")}");
            }

            try
            {
                _fileConfig = _configManager.LoadConfiguration(name);
            }
            catch (Exception ex)
            {
                throw new CliUsageException($"Configuration '{name}' could not be read: {ex.Message}");
            }

            // The file name is the identity (a copied file still carries the old name inside)
            _fileConfig.ConfigName = name;
            _runConfig = Clone(_fileConfig);

            // Breadcrumb files of disabled indexes are per configuration, as in the window
            DisabledIndexStore.ConfigName = name;

            var duplicates = GetStrategyDuplicates(_runConfig.StrategyOverrides);
            if (duplicates.Count > 0)
                throw new CliUsageException($"Duplicate tables in Per-Table Strategy: {string.Join(", ", duplicates)}. Fix the configuration first.");

            _log.Write($"Configuration '{name}' (alias {_runConfig.Alias}): Tier2 {_runConfig.Tier2Connection.ServerDatabase} -> AxDB {_runConfig.AxDbConnection.ServerDatabase}");
        }

        private static AppConfiguration Clone(AppConfiguration config) =>
            JsonSerializer.Deserialize<AppConfiguration>(JsonSerializer.Serialize(config))!;

        private static List<string> GetStrategyDuplicates(string? text)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var duplicates = new List<string>();
            if (string.IsNullOrWhiteSpace(text))
                return duplicates;

            foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string table = SavedValuesHelper.GetStrategyTableName(line);
                if (!string.IsNullOrEmpty(table) && !seen.Add(table))
                    duplicates.Add(table);
            }
            return duplicates;
        }

        /// <summary>--tables, --failed-from and --workers change the run, never the stored configuration.</summary>
        private bool ApplyRunOverrides()
        {
            if (_options.Workers is int workers)
            {
                _runConfig.ParallelWorkers = workers;
                _log.Write($"Parallel workers for this run: {workers}");
            }

            var tables = new List<string>(_options.Tables);
            if (_options.FailedFrom != null)
            {
                tables = ReadUnfinishedTables(_options.FailedFrom);
                if (tables.Count == 0)
                {
                    _log.Write($"{_options.FailedFrom}: no unfinished table - nothing to do");
                    return false;
                }
                _log.Write($"{_options.FailedFrom}: {tables.Count} unfinished table(s) to process");
            }

            if (tables.Count > 0)
            {
                _runConfig.TablesToInclude = string.Join("\r\n", tables);
                _log.Write($"Tables to Copy for this run: {string.Join(", ", tables)}");
            }
            return true;
        }

        private static List<string> ReadUnfinishedTables(string resultFile)
        {
            if (!File.Exists(resultFile))
                throw new CliUsageException($"--failed-from: file not found: {resultFile}");

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(resultFile));
                var names = new List<string>();
                if (doc.RootElement.TryGetProperty("tables", out var tables) && tables.ValueKind == JsonValueKind.Array)
                {
                    foreach (var table in tables.EnumerateArray())
                    {
                        string status = table.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "";
                        string name = table.TryGetProperty("table", out var n) ? n.GetString() ?? "" : "";
                        if (name.Length > 0 && status != nameof(TableStatus.Inserted) && status != nameof(TableStatus.Excluded))
                            names.Add(name);
                    }
                }
                return names;
            }
            catch (JsonException ex)
            {
                throw new CliUsageException($"--failed-from: {resultFile} is not a result.json of this tool ({ex.Message})");
            }
        }

        // ---- commands ----

        private async Task<(int ExitCode, string Outcome, string Message)> ExecuteCommandAsync()
        {
            switch (_options.Command)
            {
                case CliCommand.ClearSaved:
                    return ClearSavedValues();
                case CliCommand.RebuildIndexes:
                    return await RebuildIndexesAsync();
                default:
                    return await CopyAsync();
            }
        }

        private (int, string, string) ClearSavedValues()
        {
            string message;
            if (_options.All)
            {
                _fileConfig.Tier2Timestamps = string.Empty;
                _fileConfig.AxDBTimestamps = string.Empty;
                _fileConfig.MaxTransferredRecIds = string.Empty;
                message = "All saved values cleared";
            }
            else
            {
                var names = ExpandSavedValueNames(_options.Tables);
                var removals = SavedValuesHelper.RemoveSavedValues(_fileConfig, names);
                foreach (var removal in removals)
                    _log.Write($"Cleared saved values for {removal.TableName} ({removal.Describe()})");
                message = $"Saved values cleared for {removals.Count} table(s)";
            }

            _log.Write(message);
            if (_options.NoSave)
            {
                _log.Write("--no-save: the configuration file was not changed");
            }
            else
            {
                _configManager.SaveConfiguration(_fileConfig, updateLastUsed: false);
                _log.Write($"Configuration '{_fileConfig.ConfigName}' saved");
            }
            return (ExitCodes.Success, "Success", message);
        }

        /// <summary>Exact names as given; a name with * is matched against the tables that have saved values.</summary>
        private List<string> ExpandSavedValueNames(IEnumerable<string> patterns)
        {
            var stored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? text in new[] { _fileConfig.Tier2Timestamps, _fileConfig.AxDBTimestamps, _fileConfig.MaxTransferredRecIds })
            {
                if (string.IsNullOrWhiteSpace(text))
                    continue;
                foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string name = line.Split(',')[0].Trim();
                    if (name.Length > 0)
                        stored.Add(name);
                }
            }

            var result = new List<string>();
            foreach (string pattern in patterns)
            {
                if (!pattern.Contains('*'))
                {
                    result.Add(pattern);
                    continue;
                }
                var regex = new Regex("^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase);
                result.AddRange(stored.Where(name => regex.IsMatch(name)));
            }
            return result;
        }

        private async Task<(int, string, string)> RebuildIndexesAsync()
        {
            var axDbService = new AxDbDataService(_runConfig.AxDbConnection, _log.Write);

            // Only the indexes this tool disabled - a D365FO database has others that are not ours
            var disabled = await axDbService.GetOwnDisabledIndexesAsync(CancellationToken.None);
            if (disabled.Count == 0)
            {
                int foreign = (await axDbService.GetAllDisabledIndexesAsync(CancellationToken.None)).Count;
                string none = "No indexes are left disabled by this tool" +
                              (foreign > 0 ? $" (AxDB has {foreign} disabled index(es) this tool did not disable - left alone)" : "");
                _log.Write(none);
                return (ExitCodes.Success, "Success", none);
            }

            _log.Write($"Rebuilding {disabled.Count} disabled index(es)...");
            foreach (var (table, index) in disabled)
                _log.Write($"  disabled: {table}.{index}");

            var rebuilt = await axDbService.RebuildOwnDisabledIndexesAsync(CancellationToken.None);
            string message = $"Rebuilt {rebuilt.Count} index(es)";
            _log.Write(message);
            return (ExitCodes.Success, "Success", message);
        }

        /// <summary>discover / get-sql / run</summary>
        private async Task<(int, string, string)> CopyAsync()
        {
            if (!ApplyRunOverrides())
                return (ExitCodes.Success, "Success", "Nothing to do");

            if (_options.Command == CliCommand.Run)
            {
                // A killed load can leave indexes disabled; copying past a disabled unique index
                // can insert duplicates, so nothing runs until they are back (same as the window)
                var blocked = await GetOwnDisabledIndexesAsync();
                if (blocked.Count > 0)
                {
                    _log.Write($"BLOCKED: {blocked.Count} index(es) left disabled by this tool - run the rebuild-indexes command first");
                    foreach (var (table, index) in blocked)
                        _log.Write($"  disabled: {table}.{index}");
                    return (ExitCodes.Blocked, "Blocked",
                        $"{blocked.Count} index(es) are still disabled from a load that did not finish - run: rebuild-indexes --config {_runConfig.ConfigName}");
                }
            }

            try
            {
                _orchestrator = new CopyOrchestrator(_runConfig, _log.Write);
            }
            catch (InvalidOperationException ex)
            {
                throw new CliUsageException($"Connection settings are incomplete: {ex.Message}");
            }
            _orchestrator.MaxFailedTables = _options.MaxFailures;
            if (_options.MaxFailures > 1)
                _log.Write($"The run continues past failed tables and stops itself at {_options.MaxFailures} failures");
            _orchestrator.StatusUpdated += (_, status) => _lastStatus = status;
            _orchestrator.TimestampsUpdated += (_, _) => PersistSavedValues();
            _orchestrator.MaxRecIdsUpdated += (_, _) => PersistSavedValues();

            _timer = new System.Threading.Timer(_ => OnTimer(), null, ProgressIntervalMs, ProgressIntervalMs);

            // ---- Discover Tables ----
            _phase = "discover";
            await _orchestrator.PrepareTableListAsync();
            if (_stopRequested)
                return (ExitCodes.Cancelled, "Cancelled", "Stopped during Discover Tables");

            var discovered = _orchestrator.GetTables();
            WarnAboutMissingRequestedTables(discovered);

            if (_options.Command == CliCommand.Discover)
            {
                int toCopy = discovered.Count(t => t.Status == TableStatus.Pending);
                return FinishWithoutCopy($"{toCopy} table(s) to copy, {discovered.Count(t => t.Status == TableStatus.Excluded)} excluded");
            }

            if (_options.Command == CliCommand.GetSql)
            {
                WriteSqlPreviews(discovered);
                return FinishWithoutCopy($"{_sqlFilesWritten} SQL preview file(s) written to {Path.Combine(_outputDir, "sql")}");
            }

            // ---- Process Tables ----
            _phase = "process";
            if (discovered.Any(t => t.Status == TableStatus.Pending))
                await _orchestrator.ProcessTablesAsync();
            else
                _log.Write("No table to process");

            await RetryFailedTablesAsync();

            // Same as the window after an operation
            _orchestrator.ClearCompletedTablesMemory();

            var tables = _orchestrator.GetTables();
            int failed = tables.Count(IsFailed);
            int notProcessed = tables.Count(t => !IsFailed(t) && t.Status != TableStatus.Inserted && t.Status != TableStatus.Excluded);
            int inserted = tables.Count(t => t.Status == TableStatus.Inserted);
            bool allSucceeded = tables.Count > 0 && failed == 0 && notProcessed == 0;

            int exitCode = ExitCodes.Success;
            string outcome = "Success";
            string message = $"{inserted} table(s) copied";

            if (_stopRequested)
            {
                (exitCode, outcome, message) = (ExitCodes.Cancelled, "Cancelled",
                    $"Stopped: {inserted} copied, {failed} failed/cancelled, {notProcessed} not processed");
            }
            else if (!allSucceeded)
            {
                (exitCode, outcome) = (ExitCodes.TablesFailed, "TablesFailed");
                message = tables.Count == 0
                    ? "No table to copy: nothing matched Tables to Copy, or the matching tables are empty in Tier2"
                    : $"{inserted} copied, {failed} failed, {notProcessed} not processed";
            }
            else if (_warnings.Count > 0 && _options.Tables.Count > 0)
            {
                // A table asked for by name that was not copied is a failed request
                (exitCode, outcome) = (ExitCodes.TablesFailed, "TablesFailed");
                message = $"{inserted} table(s) copied, but {_warnings.Count} requested table(s) were not found";
            }

            // ---- Post-transfer actions ----
            _phase = "post-actions";
            if (!await RunPostActionsAsync(allSucceeded && exitCode == ExitCodes.Success))
            {
                (exitCode, outcome) = (ExitCodes.PostActionFailed, "PostActionFailed");
                message += "; a post-transfer action failed";
            }

            if (_savedValuesChanged)
            {
                PersistSavedValues();
                _log.Write(_options.NoSave
                    ? "--no-save: saved values (timestamps, MaxRecIds) were not written to the configuration file"
                    : "Configuration saved (saved values updated)");
            }

            return (exitCode, outcome, message);
        }

        private (int, string, string) FinishWithoutCopy(string message)
        {
            var tables = _orchestrator!.GetTables();
            int errors = tables.Count(IsFailed);
            if (errors > 0)
                return (ExitCodes.TablesFailed, "TablesFailed", $"{message}, {errors} with an error");
            if (_warnings.Count > 0 && _options.Tables.Count > 0)
                return (ExitCodes.TablesFailed, "TablesFailed", $"{message}, but {_warnings.Count} requested table(s) were not found");
            return (ExitCodes.Success, "Success", message);
        }

        private static bool IsFailed(TableInfo table) =>
            table.Status == TableStatus.FetchError || table.Status == TableStatus.InsertError;

        private async Task<List<(string TableName, string IndexName)>> GetOwnDisabledIndexesAsync()
        {
            try
            {
                var axDbService = new AxDbDataService(_runConfig.AxDbConnection, _log.Write);
                return await axDbService.GetOwnDisabledIndexesAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                // AxDB unreachable: let the operation run and fail with its own, clearer error
                _log.Write($"Warning: could not check for disabled indexes: {ex.Message}");
                return new List<(string, string)>();
            }
        }

        /// <summary>
        /// A table named exactly in --tables that Discover Tables did not return was not copied:
        /// wrong name, empty in Tier2, or excluded. Said clearly instead of silently skipping it.
        /// </summary>
        private void WarnAboutMissingRequestedTables(List<TableInfo> discovered)
        {
            if (_options.Tables.Count == 0)
                return;

            var found = new HashSet<string>(
                discovered.Where(t => t.Status != TableStatus.Excluded).Select(t => t.TableName),
                StringComparer.OrdinalIgnoreCase);
            foreach (string requested in _options.Tables.Where(t => !t.Contains('*')))
            {
                if (found.Contains(requested))
                    continue;

                bool excluded = discovered.Any(t => t.Status == TableStatus.Excluded &&
                                                    t.TableName.Equals(requested, StringComparison.OrdinalIgnoreCase));
                string warning = excluded
                    ? $"Table {requested} was requested with --tables but is excluded by the configuration (Tables to Exclude / System Excluded Tables)"
                    : $"Table {requested} was requested with --tables but was not discovered: not in Tier2, empty in Tier2, missing in AxDB, or excluded";
                _warnings.Add(warning);
                _log.Write($"WARNING: {warning}");
            }
        }

        private void WriteSqlPreviews(List<TableInfo> tables)
        {
            string folder = Path.Combine(_outputDir, "sql");
            Directory.CreateDirectory(folder);
            foreach (var table in tables.Where(t => t.Status != TableStatus.Excluded))
            {
                try
                {
                    File.WriteAllText(Path.Combine(folder, table.TableName + ".sql"),
                        SqlPreviewBuilder.GenerateSqlForTable(table, _runConfig));
                    _sqlFilesWritten++;
                }
                catch (Exception ex)
                {
                    _warnings.Add($"Get SQL failed for {table.TableName}: {ex.Message}");
                    _log.Write($"WARNING: Get SQL failed for {table.TableName}: {ex.Message}");
                }
            }
            _log.Write($"Get SQL: {_sqlFilesWritten} file(s) written to {folder}");
        }

        /// <summary>
        /// --retry-failed: runs Process Tables again while tables are failed. Process Tables
        /// re-queues the failed tables and continues with the ones the auto-stop on first
        /// failure never started; tables already copied are not copied again. Stops when
        /// nothing is failed any more, when an attempt makes no progress, or after n attempts.
        /// </summary>
        private async Task RetryFailedTablesAsync()
        {
            var orchestrator = _orchestrator!;
            for (int attempt = 1; attempt <= _options.RetryFailed; attempt++)
            {
                if (_stopRequested)
                    return;

                var failedBefore = FailedNames();
                if (failedBefore.Count == 0)
                    return;

                int insertedBefore = orchestrator.GetTables().Count(t => t.Status == TableStatus.Inserted);
                _phase = $"retry {attempt}/{_options.RetryFailed}";
                _log.Write($"Retry {attempt}/{_options.RetryFailed}: {failedBefore.Count} failed table(s) - {string.Join(", ", failedBefore.OrderBy(n => n))} - " +
                           $"running Process Tables again in {RetryDelaySeconds}s");
                await Task.Delay(TimeSpan.FromSeconds(RetryDelaySeconds));
                if (_stopRequested)
                    return;

                await orchestrator.ProcessTablesAsync();

                var failedAfter = FailedNames();
                int insertedAfter = orchestrator.GetTables().Count(t => t.Status == TableStatus.Inserted);
                bool progress = !failedAfter.SetEquals(failedBefore) || insertedAfter > insertedBefore;

                _retries.Add(new Dictionary<string, object?>
                {
                    ["attempt"] = attempt,
                    ["failedBefore"] = failedBefore.OrderBy(n => n).ToList(),
                    ["failedAfter"] = failedAfter.OrderBy(n => n).ToList(),
                    ["newlyCopied"] = insertedAfter - insertedBefore
                });

                if (failedAfter.Count == 0)
                {
                    _log.Write($"Retry {attempt}/{_options.RetryFailed}: no failed table left ({insertedAfter - insertedBefore} more table(s) copied)");
                    return;
                }
                if (!progress)
                {
                    _log.Write($"Retry {attempt}/{_options.RetryFailed}: no progress (same failed table(s), nothing new copied) - giving up");
                    return;
                }
            }
        }

        private HashSet<string> FailedNames() =>
            new(_orchestrator!.GetTables().Where(IsFailed).Select(t => t.TableName), StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The post-transfer chain of the window (SQL scripts → backup → PowerShell, each step
        /// only after the previous one succeeded), with the configuration's own switches - but
        /// only when --post-actions was given. Returns false when a step failed.
        /// </summary>
        private async Task<bool> RunPostActionsAsync(bool allSucceeded)
        {
            _postActions["requested"] = _options.PostActions;
            _postActions["sqlScripts"] = "not run";
            _postActions["backup"] = "not run";
            _postActions["powerShell"] = "not run";

            bool configured = _runConfig.ExecutePostTransferActions;
            if (!_options.PostActions)
            {
                if (configured)
                    _log.Write("Post-transfer actions are enabled in the configuration but were NOT executed (pass --post-actions to run them)");
                return true;
            }
            if (!allSucceeded)
            {
                _log.Write("Post-transfer actions skipped: the run did not finish without failed tables");
                return true;
            }
            if (!configured)
            {
                _log.Write("Post-transfer actions skipped: 'Execute post-transfer actions' is switched off in the configuration");
                return true;
            }

            // SQL scripts
            bool sqlOk = true;
            if (_runConfig.ExecutePostTransferAuto && !string.IsNullOrWhiteSpace(_runConfig.PostTransferSqlScripts))
            {
                _log.Write("Executing post-transfer SQL scripts...");
                var service = new PostTransferSqlService(_runConfig.AxDbConnection, _log.Write);
                var (success, error) = await service.ExecuteScriptsAsync(_runConfig.PostTransferSqlScripts, CancellationToken.None);
                sqlOk = success;
                _postActions["sqlScripts"] = success ? "ok" : $"failed: {error}";
                _log.Write(success ? "Post-transfer SQL scripts completed successfully." : $"Post-transfer SQL script failed: {error}");
                if (!success)
                    return false;
            }

            // Backup
            bool backupOk = false;
            if (_runConfig.BackupDatabaseEnabled && !string.IsNullOrWhiteSpace(_runConfig.BackupPathPattern) && sqlOk)
            {
                _log.Write("Executing database backup...");
                var service = new BackupService(_runConfig.AxDbConnection, _log.Write);
                var (success, error, resolvedPath) = await service.ExecuteBackupAsync(
                    _runConfig.BackupPathPattern, _runConfig.Alias ?? "default", CancellationToken.None);
                backupOk = success;
                _postActions["backup"] = success ? "ok" : $"failed: {error}";
                if (!success)
                {
                    _log.Write($"Backup failed: {error}");
                    return false;
                }

                _log.Write($"Backup completed: {resolvedPath}");
                _postActions["backupPath"] = resolvedPath;
                _runConfig.LastBackupPath = resolvedPath ?? "";
                _fileConfig.LastBackupPath = resolvedPath ?? "";
                if (!_options.NoSave)
                    _configManager.SaveConfiguration(_fileConfig, updateLastUsed: false);
            }

            // PowerShell
            if (_runConfig.PowerShellAutoExecute && !string.IsNullOrWhiteSpace(_runConfig.PowerShellScriptPath) &&
                backupOk && !string.IsNullOrWhiteSpace(_runConfig.LastBackupPath))
            {
                _log.Write("Executing PowerShell script...");
                var service = new PowerShellService(_log.Write, _log.WriteRaw);
                var (success, error) = await service.ExecuteScriptAsync(
                    _runConfig.PowerShellScriptPath, _runConfig.LastBackupPath, CancellationToken.None);
                _postActions["powerShell"] = success ? "ok" : $"failed: {error}";
                _log.Write(success ? "PowerShell script completed successfully." : $"PowerShell script failed: {error}");
                if (!success)
                    return false;
            }

            return true;
        }

        // ---- saved values ----

        /// <summary>
        /// Saved values are written after every table, as in the window (crash-safe). Only the
        /// three saved-value lists go back to the file: the run configuration carries the
        /// --tables / --workers overrides, which must not be stored.
        /// </summary>
        private void PersistSavedValues()
        {
            _savedValuesChanged = true;
            if (_options.NoSave)
                return;

            try
            {
                lock (_saveSync)
                {
                    _fileConfig.Tier2Timestamps = _runConfig.Tier2Timestamps;
                    _fileConfig.AxDBTimestamps = _runConfig.AxDBTimestamps;
                    _fileConfig.MaxTransferredRecIds = _runConfig.MaxTransferredRecIds;
                    _configManager.SaveConfiguration(_fileConfig, updateLastUsed: false);
                }
            }
            catch (Exception ex)
            {
                if (!_saveWarningLogged)
                {
                    _saveWarningLogged = true;
                    _log.Write($"Warning: could not save the configuration: {ex.Message}");
                }
            }
        }

        // ---- stop / progress ----

        private void RequestStop(string reason)
        {
            _stopRequested = true;
            _stopIssuedInPhase = _phase;
            _log.Write($"Stop requested ({reason})");
            _orchestrator?.Stop();
        }

        private void OnTimer()
        {
            if (Interlocked.Exchange(ref _ticking, 1) == 1)
                return;
            try
            {
                if (!_stopRequested && File.Exists(StopFile))
                {
                    RequestStop("stop file");
                }
                else if (_stopRequested && _stopIssuedInPhase != _phase)
                {
                    // The stop arrived between two phases: cancel the one that started since
                    _stopIssuedInPhase = _phase;
                    _orchestrator?.Stop();
                }

                TryWriteProgress();
            }
            catch
            {
                // Progress is best-effort
            }
            finally
            {
                Interlocked.Exchange(ref _ticking, 0);
            }
        }

        private void TryWriteProgress()
        {
            try
            {
                var tables = _orchestrator?.GetTables() ?? new List<TableInfo>();
                var progress = new Dictionary<string, object?>
                {
                    ["updatedUtc"] = DateTime.UtcNow,
                    ["phase"] = _phase,
                    ["status"] = _lastStatus,
                    ["elapsedSeconds"] = Math.Round(_stopwatch.Elapsed.TotalSeconds, 1),
                    ["stopRequested"] = _stopRequested,
                    ["tables"] = CountByStatus(tables),
                    ["inProgress"] = tables.Where(t => t.Status == TableStatus.Fetching || t.Status == TableStatus.Inserting)
                        .Select(t => t.TableName).ToList(),
                    ["failed"] = tables.Where(IsFailed).Select(t => t.TableName).ToList()
                };
                WriteJsonAtomic(Path.Combine(_outputDir, "progress.json"), progress);
            }
            catch
            {
                // Progress is best-effort
            }
        }

        private static Dictionary<string, object?> CountByStatus(List<TableInfo> tables) => new()
        {
            ["total"] = tables.Count,
            ["copied"] = tables.Count(t => t.Status == TableStatus.Inserted),
            ["failed"] = tables.Count(IsFailed),
            ["inProgress"] = tables.Count(t => t.Status == TableStatus.Fetching || t.Status == TableStatus.Inserting),
            ["notProcessed"] = tables.Count(t => t.Status == TableStatus.Pending || t.Status == TableStatus.Fetched),
            ["excluded"] = tables.Count(t => t.Status == TableStatus.Excluded)
        };

        private static void WriteJsonAtomic(string path, object value)
        {
            string temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(value, JsonOptions));
            File.Move(temp, path, overwrite: true);
        }

        // ---- result.json ----

        private void TryWriteResult(int exitCode, string outcome, string message)
        {
            try
            {
                var tables = _orchestrator?.GetTables() ?? new List<TableInfo>();
                var failedTables = tables.Where(IsFailed).Select(t => new Dictionary<string, object?>
                {
                    ["table"] = t.TableName,
                    ["status"] = t.Status.ToString(),
                    ["error"] = t.Error,
                    ["log"] = _log.LinesFor(t.TableName, FailedTableLogLines)
                }).ToList();

                var counts = CountByStatus(tables);
                counts["recordsFetched"] = tables.Sum(t => (long)t.RecordsFetched);
                counts["secondsInTables"] = Math.Round(tables.Sum(t => t.TotalTimeSeconds), 1);

                var result = new Dictionary<string, object?>
                {
                    ["tool"] = "DBSyncTool",
                    ["version"] = CliRunner.GetVersion(),
                    ["command"] = CliOptions.CommandText(_options.Command),
                    ["config"] = _fileConfig?.ConfigName ?? _options.ConfigName,
                    ["alias"] = _fileConfig?.Alias,
                    ["tier2"] = _runConfig?.Tier2Connection.ServerDatabase,
                    ["axDb"] = _runConfig?.AxDbConnection.ServerDatabase,
                    ["startedUtc"] = _startedUtc,
                    ["finishedUtc"] = DateTime.UtcNow,
                    ["durationSeconds"] = Math.Round(_stopwatch.Elapsed.TotalSeconds, 1),
                    ["outcome"] = outcome,
                    ["exitCode"] = exitCode,
                    ["message"] = message,
                    ["warnings"] = _warnings,
                    ["options"] = new Dictionary<string, object?>
                    {
                        ["tables"] = _options.Tables,
                        ["failedFrom"] = _options.FailedFrom,
                        ["retryFailed"] = _options.RetryFailed,
                        ["maxFailures"] = _options.MaxFailures,
                        ["postActions"] = _options.PostActions,
                        ["noSave"] = _options.NoSave,
                        ["workers"] = _runConfig?.ParallelWorkers
                    },
                    ["summary"] = counts,
                    ["savedValuesUpdated"] = _savedValuesChanged && !_options.NoSave,
                    ["retries"] = _retries,
                    ["postActions"] = _postActions,
                    ["failedTables"] = failedTables,
                    ["notProcessedTables"] = tables
                        .Where(t => t.Status == TableStatus.Pending || t.Status == TableStatus.Fetched)
                        .Select(t => t.TableName).ToList(),
                    ["files"] = new Dictionary<string, object?>
                    {
                        ["log"] = _log.FilePath,
                        ["result"] = Path.Combine(_outputDir, "result.json"),
                        ["progress"] = Path.Combine(_outputDir, "progress.json"),
                        ["stop"] = StopFile
                    },
                    ["tables"] = tables.Select(DescribeTable).ToList()
                };

                WriteJsonAtomic(Path.Combine(_outputDir, "result.json"), result);
            }
            catch (Exception ex)
            {
                _log.Write($"Warning: result.json could not be written: {ex.Message}");
            }
        }

        private static Dictionary<string, object?> DescribeTable(TableInfo t)
        {
            var entry = new Dictionary<string, object?>
            {
                ["table"] = t.TableName,
                ["status"] = t.Status.ToString(),
                ["strategy"] = t.StrategyDisplay,
                ["mode"] = DescribeMode(t),
                ["coverage"] = t.CoverageDisplay,
                ["tier2Rows"] = t.Tier2RowCount,
                ["tier2SizeGB"] = Math.Round(t.Tier2SizeGB, 3),
                ["recordsToCopy"] = t.RecordsToCopy,
                ["estimatedSizeMB"] = Math.Round(t.EstimatedSizeMB, 2),
                ["recordsFetched"] = t.RecordsFetched,
                ["hasSavedTimestamps"] = t.StoredTier2Timestamp != null && t.StoredAxDBTimestamp != null,
                ["hasSavedMaxRecId"] = t.StoredMaxRecId.HasValue,
                ["seconds"] = new Dictionary<string, object?>
                {
                    ["fetch"] = Math.Round(t.FetchTimeSeconds, 2),
                    ["compare"] = Math.Round(t.CompareTimeSeconds, 2),
                    ["delete"] = Math.Round(t.DeleteTimeSeconds, 2),
                    ["insert"] = Math.Round(t.InsertTimeSeconds, 2),
                    ["total"] = Math.Round(t.TotalTimeSeconds, 2)
                }
            };

            if (t.ComparisonUsed)
            {
                entry["comparison"] = new Dictionary<string, object?>
                {
                    ["unchanged"] = t.UnchangedCount,
                    ["modified"] = t.ModifiedCount,
                    ["newInTier2"] = t.NewInTier2Count,
                    ["deletedFromAxDb"] = t.DeletedFromAxDbCount
                };
            }

            if (t.UseOptimizedMode && t.Status == TableStatus.Inserted && t.StrategyType != CopyStrategyType.System)
            {
                entry["changes"] = new Dictionary<string, object?>
                {
                    ["tier2Changed"] = t.Tier2ChangedCount,
                    ["axDbChanged"] = t.AxDBChangedCount,
                    ["changePercent"] = Math.Round(t.ChangePercent, 2),
                    ["excessPercent"] = Math.Round(t.ExcessPercent, 2)
                };
            }

            if (!string.IsNullOrEmpty(t.Error))
                entry["error"] = t.Error;

            return entry;
        }

        /// <summary>
        /// Which path the table took, derived from what the run recorded on it. A hint for
        /// reading the result; run.log has the exact decisions.
        /// </summary>
        private static string DescribeMode(TableInfo t)
        {
            if (t.Status == TableStatus.Excluded)
                return "Excluded";
            if (t.Status != TableStatus.Inserted && !IsFailed(t))
                return "NotProcessed";
            if (t.StrategyType == CopyStrategyType.System)
                return "System";
            if (t.UsedTruncate)
                return "OptimizedTruncate";         // saved timestamps, change above the threshold
            if (t.UseOptimizedMode && !t.UseTruncate)
                return "OptimizedIncremental";      // saved timestamps, only the changes
            if (t.ComparisonUsed)
                return "StandardDelta";             // full fetch, delta comparison
            return "StandardFull";                  // full fetch, TRUNCATE or delete from MinRecId
        }
    }
}
