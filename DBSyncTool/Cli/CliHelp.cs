namespace DBSyncTool.Cli
{
    public static class CliHelp
    {
        public const string Text = @"D365FO Database Sync Tool - command-line mode (no window, no prompts)

Starting the program without arguments opens the normal window. Any argument switches to
this mode, which runs one command and exits with a result code.

USAGE
  dotnet DBSyncTool.dll <command> [options]      console program: waits, prints the log, sets the exit code
  DBSyncTool.exe <command> [options]             same, but a windowed program - start it with
                                                 Start-Process -Wait -PassThru or pipe its output

COMMANDS
  run               Discover Tables + Process Tables (the Run All button)
  discover          Discover Tables only - lists what would be copied, changes nothing
  get-sql           Discover, then write the Get SQL preview of each table to <out>\sql
  rebuild-indexes   Rebuild the indexes an interrupted load of this tool left disabled
  clear-saved       Clear saved values (timestamps / MaxRecId) of --tables, or of --all tables
  list-configs      List the configurations in the Config folder
  ui-snapshot       Render the window, one PNG per tab, to the output folder without showing it
                    (to check a layout change; opens the last used configuration, runs nothing)
  version           Print the program version
  help              This text

OPTIONS
  --config, -c <name>     Configuration to use (Config\<name>.json next to the program)
  --tables, -t <A,B,..>   Only these tables: replaces ""Tables to Copy"" for this run, wildcards
                          allowed (CUST*). Not saved to the configuration.
  --failed-from <file>    run: process only the tables that an earlier run left unfinished
                          (its result.json)
  --retry-failed <n>      run: when tables fail, run Process Tables again up to n times.
                          Finished tables are not copied again. Stops early without progress.
  --max-failures <n>      run: keep going past failed tables and stop only when n tables have
                          failed (default 1: the first failure stops the run, as in the window)
  --post-actions          run: after a run with no failed table, execute the post-transfer
                          actions enabled in the configuration (SQL scripts, backup,
                          PowerShell). Without this option they are never executed.
  --workers <n>           Parallel workers for this run (1-50). Not saved.
  --no-save               Do not write saved values (timestamps, MaxRecIds) back to the
                          configuration file
  --out, -o <dir>         Output folder (default: Logs\<config>_<yyyyMMdd_HHmmss> next to the
                          program)
  --quiet, -q             Nothing on the console; the log file is still written

OUTPUT (in the output folder)
  run.log          The full log, the same lines the window shows
  result.json      Outcome, exit code, totals and one entry per table: status, strategy, mode,
                   row counts, timings, error. Failed tables also carry their log lines.
  progress.json    Rewritten every few seconds while a run is in progress
  stop             Create a file with this name to stop the run cleanly (same as the Stop
                   button: running tables are cancelled, triggers and indexes are restored)

EXIT CODES
  0    success
  1    finished, but tables failed or were not processed - see failedTables in result.json
  2    bad arguments or invalid configuration
  3    blocked: indexes left disabled by an earlier load - run rebuild-indexes first
  4    the operation failed (connection, SQL error, ...)
  5    the copy succeeded, a post-transfer action failed
  130  stopped (Ctrl+C or the stop file)

EXAMPLES
  dotnet DBSyncTool.dll list-configs
  dotnet DBSyncTool.dll discover --config MyConfig
  dotnet DBSyncTool.dll run --config MyConfig --retry-failed 2
  dotnet DBSyncTool.dll run --config MyConfig --tables CUSTTABLE,SALESLINE --no-save
  dotnet DBSyncTool.dll run --config MyConfig --failed-from Logs\MyConfig_20260101_120000\result.json
  dotnet DBSyncTool.dll run --config MyConfig --post-actions
";
    }
}
