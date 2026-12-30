# Automated tests

`Run-Tests.ps1` tests the copy logic end to end without a Tier2 environment and without the window.
It creates small databases on the local SQL Server, runs the tool in its command-line mode
through every copy route, and compares source and target row by row afterwards. By default four
tests run at the same time, each worker with its own source and target.

```powershell
pwsh Tests\Run-Tests.ps1
```

The run takes a few minutes and ends with one line per test, a summary, and exit code 0 (all
passed) or 1.

```
PASS  first copy: no saved values, target out of date  (9.8s)
PASS  incremental: changes in the source and in the target  (11.2s)
...
25 passed, 0 failed, 0 skipped in 155.9s. Details: Tests\out\20260101_120000\results.json
```

## What it needs

- PowerShell 7, the .NET SDK and `sqlcmd`
- a local SQL Server where the current Windows user is sysadmin (any D365FO development VM)

## What it touches

Only what it creates, and it removes it at the end (keep it with `-KeepDatabases`):

| | |
|---|---|
| Databases | per worker `DBSyncToolTest_Src<n>` (plays Tier2) and `DBSyncToolTest_Dst<n>` (plays AxDB), in the folder of tempdb; `DBSyncToolTest_Base` and its backup file, from which they are restored |
| SQL logins | `DBSyncToolTest<n>`, db_owner of the worker's two databases only, new random password every run |
| Files | `Tests\out\<time>\` : the program built for the test (`app`), per worker `w<n>` with the output folder of every tool run (`alone` for the tests that run by themselves), `results`, `results.json`. The workers' program copies are removed at the end |

Your configurations and your AxDB are not used: every worker has its own copy of the program with its
own `Config` folder. The names are fixed, so start only one test run at a time on a SQL Server.

## Options

| Option | |
|---|---|
| `-Filter '*incremental*'` | run only the tests whose name matches |
| `-AppDir .\publish` | test an already built program instead of building one |
| `-Rows 300000` | rows of the largest test table (default 300,000; at least 250,000 so it is read in two chunks) |
| `-Server localhost` | SQL Server instance |
| `-Workers 4` | tests running at the same time (1 to 8, default 4) |
| `-KeepDatabases` | leave the databases and the logins in place to look at them; with `-Workers 1` and a filter for one test they show the state after that test. The next run removes them |

## The test databases

`TestDatabase.sql` builds a D365-like database: upper-case table names, `SQLDICTIONARY`, `RECID` /
`RECVERSION`, `SEQ_<TableId>` sequences. Each table is there for a reason:

| Table | Why |
|---|---|
| `ZZLARGE` | rowversion table, big enough for index disabling, streaming and chunked reads |
| `ZZNOROWVER` | no `SYSROWVERSION`: delta comparison route, MaxRecId saved value |
| `ZZCOLSTORE` | nonclustered columnstore index + rowversion index (SQL Server bug 3624 combination) |
| `ZZCHANGETRACK` | change tracking with a nonclustered primary key (that index cannot be disabled) |
| `ZZFKPARENT` | unique index referenced by a foreign key (must stay enabled and trusted) |
| `ZZSMALL` | small table with a trigger in the target (must be enabled again) |
| `ZZSYSTEMTABLE` | System-tab table: not in `SQLDICTIONARY`, no `RECID` |

## What is covered

- first copy, unchanged second run, incremental run with changes on both sides, threshold switch to TRUNCATE
- incremental run with rows missing in the target that have no SysRowVersion value in the source
- `-truncate`, Force truncate mode, `-notruncate`, partial copy (newest N), SQL strategies with and without `@sysRowVersionFilter`
- System tables, including a missing table and differing columns
- full reload of the columnstore / change-tracked / foreign-key / trigger tables, sequence update
- a failing table: auto-stop, `--max-failures`, `--retry-failed`, `--failed-from`
- stop file, a run blocked by indexes left disabled, `rebuild-indexes`
- saved-timestamp consistency: a row changed in the source while its table is copied, and a source
  transaction still open during the copy - the next incremental run must pick both up
- a source connection killed in the middle of a streamed copy
- saved values written by ten workers at the same time (`SavedValuesRace.ps1`, no database: drives
  `TimestampManager` / `MaxRecIdManager` directly; needs PowerShell 7.5+, otherwise SKIP)
- `discover`, `get-sql`, `clear-saved`, post-transfer actions only with `--post-actions`, `ui-snapshot`

Not covered: the window's own click handlers, Request JIT (needs a unified environment and a browser
sign-in), backup and PowerShell post-transfer steps.

## Adding a test

Add a `Test 'name' { ... }` block to `Run-Tests.ps1`. Typical shape:

```powershell
Test 'my scenario' {
    Use-Synced                                   # identical databases + one run, so saved values exist
    Invoke-SourceSql "UPDATE ZZLARGE SET ..."     # change the source ...
    $script:SourceDirty = $true                  # ... and say so, the next test gets a fresh source
    $r = Invoke-Tool @('run') 'my_scenario'      # runs: dotnet DBSyncTool.dll run --config autotest --out ...
    Assert-RunOk $r                              # exit code 0, target equals source, nothing left disabled
    Assert-Equal 'OptimizedIncremental' (Get-TableResult $r ZZLARGE).mode 'route'
}
```

`$r.Result` is the run's `result.json`, `$r.Log` its `run.log`, `$r.Dir` its output folder.
Tests run in any order and beside each other, so a test uses only its own source and target. One that
has to catch a moment of a running copy is declared with `Test -Alone 'name' { ... }`: it runs at the
end with nothing beside it. To hold a lock or keep a transaction open, use `Open-TestTransaction` /
`Close-TestTransaction` instead of a fixed waiting time.
A test that depends on timing calls `Skip 'reason'` when it could not catch the moment; that is
reported as SKIP, not as a failure.
