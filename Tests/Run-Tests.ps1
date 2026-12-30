<#
.SYNOPSIS
    Automated tests of the copy logic, run against small local SQL Server databases.

.DESCRIPTION
    Builds the tool into an isolated folder and starts several workers. Each worker has its own
    databases DBSyncToolTest_Src<n> ("Tier2") and DBSyncToolTest_Dst<n> ("AxDB"), SQL login and copy
    of the program, takes the next test that is not taken yet, runs it through the command-line mode
    (dotnet DBSyncTool.dll run ...) and compares source and target row by row afterwards.
    Nothing outside these databases, logins and one backup file is touched. See Tests\README.md.

    Needs: PowerShell 7, the .NET SDK, sqlcmd, and a local SQL Server where the current Windows
    user is sysadmin (a D365FO development VM).

.EXAMPLE
    pwsh Tests\Run-Tests.ps1
    pwsh Tests\Run-Tests.ps1 -Filter '*incremental*'
    pwsh Tests\Run-Tests.ps1 -AppDir .\publish        # test an already built program

.OUTPUTS
    A PASS / FAIL line per test, Tests\out\<time>\results.json, exit code 0 (all passed) or 1.
#>
param(
    [string]$Server = 'localhost',
    [string]$Filter = '*',
    [int]$Rows = 300000,            # rows of the largest test table (at least 250,000: two read chunks)
    [string]$AppDir,                # an already built program; default: build into the output folder
    [string]$OutDir,
    [ValidateRange(1, 8)][int]$Workers = 4,   # tests running at the same time
    [switch]$KeepDatabases,         # leave the test databases and the logins in place afterwards
    # set by the script itself when it starts a worker
    [int]$Worker = 0,
    [string]$BackupFile,
    [switch]$AloneTests
)
$ErrorActionPreference = 'Stop'
if ($Worker -gt 0 -and -not $BackupFile) { throw '-Worker is internal; use -Workers <number>' }
$repo = Split-Path -Parent $PSScriptRoot
if (-not $OutDir) { $OutDir = Join-Path $PSScriptRoot ("out\" + (Get-Date -Format 'yyyyMMdd_HHmmss')) }
New-Item -ItemType Directory -Force $OutDir | Out-Null
$OutDir = (Resolve-Path $OutDir).Path.TrimEnd('\')     # a backslash before the closing quote would break the workers' arguments
Import-Module (Join-Path $PSScriptRoot 'TestLib.psm1') -Force

# ---- program under test ----
if (-not $AppDir) {
    $AppDir = Join-Path $OutDir 'app'
    Write-Host "Building into $AppDir ..."
    $build = & dotnet build (Join-Path $repo 'DBSyncTool\DBSyncTool.csproj') -c Debug -o $AppDir -nologo -v q 2>&1
    if ($LASTEXITCODE -ne 0) { $build | Select-Object -Last 20 | ForEach-Object { Write-Host $_ }; throw 'Build failed' }
}
$AppDir = (Resolve-Path $AppDir).Path.TrimEnd('\')
if (-not (Test-Path (Join-Path $AppDir 'DBSyncTool.dll'))) { throw "DBSyncTool.dll not found in $AppDir" }

$ctx = Initialize-TestContext -Server $Server -AppDir $AppDir -OutDir $OutDir -Rows $Rows -Worker $Worker
$ctx.BackupFile = $BackupFile

$base = $ctx.BaseRecId
$script:SourceDirty = $true      # the databases do not exist yet
$tests = [System.Collections.Generic.List[object]]::new()
function Test([string]$Name, [scriptblock]$Body, [switch]$Alone) {
    # -Alone: the test has to catch a moment of a running copy; it runs after the others, with nothing beside it.
    $tests.Add([pscustomobject]@{ Name = $Name; Body = $Body; Alone = [bool]$Alone; Number = $tests.Count + 1 })
}
function Skip([string]$Why) { throw "SKIP: $Why" }

function Use-Fresh {
    # Identical source and target. The source is only rebuilt when a test changed it.
    if ($script:SourceDirty) { Reset-TestDatabase Both; $script:SourceDirty = $false } else { Reset-TestDatabase Target }
}
function Use-Synced {
    # Fresh databases plus one run, so saved values (timestamps, MaxRecId) exist.
    param([hashtable]$Set = @{})
    Use-Fresh; Set-TestConfig -Set $Set
    $r = Invoke-Tool @('run') 'arrange'
    Assert-RunOk $r
}
function Make-TargetDiffer {
    Invoke-TargetSql @"
DELETE FROM ZZLARGE WHERE RECID % 10 = 0;
UPDATE ZZLARGE SET NAME = 'stale', RECVERSION = RECVERSION + 1000 WHERE RECID % 10 = 1;
DELETE FROM ZZNOROWVER WHERE RECID % 4 = 0;
UPDATE ZZNOROWVER SET QTY = -1, RECVERSION = RECVERSION + 1000 WHERE RECID % 4 = 1;
DELETE FROM ZZCOLSTORE WHERE RECID % 3 = 0;
DELETE FROM ZZCHANGETRACK WHERE RECID % 2 = 0;
UPDATE ZZFKPARENT SET RECVERSION = 5 WHERE RECID % 7 = 0;
UPDATE ZZSMALL SET TXT = 'stale', RECVERSION = RECVERSION + 1 WHERE RECID % 5 = 0;
DELETE FROM ZZSYSTEMTABLE WHERE ID % 3 = 0;
"@
}

# =====================================================================================
# Command line basics
# =====================================================================================
Test 'cli: version, help, usage errors' {
    Set-TestConfig
    $r = Invoke-Tool @('version') -NoConfig -NoOut
    Assert-Equal 0 $r.ExitCode 'version exit code'
    Assert-That (($r.Console -join '') -match '^\d+\.\d+\.\d+\.\d+') "version text '$($r.Console -join '')'"
    $r = Invoke-Tool @('help') -NoConfig -NoOut
    Assert-Equal 0 $r.ExitCode 'help exit code'
    Assert-That (($r.Console -join "`n") -match 'EXIT CODES') 'help lists the exit codes'
    Assert-Equal 2 (Invoke-Tool @('frobnicate') -NoConfig -NoOut).ExitCode 'unknown command'
    Assert-Equal 2 (Invoke-Tool @('run') -NoConfig -NoOut).ExitCode 'run without --config'
    Assert-Equal 2 (Invoke-Tool @('run', '--bogus') -NoOut).ExitCode 'unknown option'
    $r = Invoke-Tool @('run', '--config', 'no_such_configuration') 'missing_config' -NoConfig
    Assert-Equal 2 $r.ExitCode 'missing configuration'
    Assert-Equal 'InvalidConfiguration' $r.Result.outcome 'outcome for a missing configuration'
    $r = Invoke-Tool @('list-configs') -NoConfig -NoOut
    Assert-That ($r.Console -contains 'autotest') 'list-configs shows the test configuration'
}

# =====================================================================================
# The copy routes
# =====================================================================================
Test 'first copy: no saved values, target out of date' {
    Use-Fresh; Make-TargetDiffer; Set-TestConfig
    $r = Invoke-Tool @('run') 'first_copy'
    Assert-RunOk $r
    Assert-Equal 7 $r.Result.summary.copied 'tables copied'
    foreach ($t in 'ZZLARGE', 'ZZCOLSTORE', 'ZZCHANGETRACK', 'ZZFKPARENT', 'ZZSMALL') {
        Assert-That ((Get-SavedValue $t tier2Timestamps) -match '^0x[0-9A-F]{16}$') "Tier2 timestamp saved for $t"
        Assert-That ((Get-SavedValue $t axDBTimestamps) -match '^0x[0-9A-F]{16}$') "AxDB timestamp saved for $t"
    }
    Assert-That ((Get-SavedValue ZZNOROWVER maxTransferredRecIds) -match '^\d+$') 'MaxRecId saved for the table without SysRowVersion'
}

Test 'second run without changes: nothing to do' {
    Use-Synced
    $before = Invoke-TargetSql 'SELECT COUNT(*) FROM ZZLARGE' -Scalar
    $r = Invoke-Tool @('run') 'no_changes'
    Assert-RunOk $r
    Assert-LogContains $r '\[ZZLARGE\] Already in perfect sync' 'incremental route skips an unchanged table'
    Assert-Equal 'OptimizedIncremental' (Get-TableResult $r ZZLARGE).mode 'route of ZZLARGE'
    Assert-Equal 0 (Get-TableResult $r ZZLARGE).recordsFetched 'rows fetched for an unchanged table'
    Assert-Equal $before (Invoke-TargetSql 'SELECT COUNT(*) FROM ZZLARGE' -Scalar) 'row count unchanged'
}

Test 'incremental: changes in the source and in the target' {
    Use-Synced
    $script:SourceDirty = $true
    $max = $base + $Rows
    Invoke-SourceSql @"
UPDATE ZZLARGE SET NAME = 'changed in source', RECVERSION = RECVERSION + 1 WHERE RECID % 1000 = 1;
DELETE FROM ZZLARGE WHERE RECID % 1000 = 2;
INSERT ZZLARGE (RECID, RECVERSION, PARTITION, DATAAREAID, NAME, AMOUNT, MODIFIEDDATETIME, CREATEDDATETIME)
SELECT $max + v.n, 1, 5637144576, 'usmf', CONCAT('New ', v.n), v.n, '2026-02-01', '2026-02-01' FROM (SELECT TOP 30 ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects) v;
UPDATE ZZNOROWVER SET QTY = QTY + 1, RECVERSION = RECVERSION + 1, MODIFIEDDATETIME = '2026-02-01' WHERE RECID % 500 = 1;
DELETE FROM ZZNOROWVER WHERE RECID % 500 = 2;
INSERT ZZNOROWVER SELECT $max + v.n, 1, 5637144576, 'usmf', CONCAT('N', v.n), v.n, '2026-02-01', '2026-02-01' FROM (SELECT TOP 15 ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects) v;
UPDATE ZZSMALL SET TXT = 'changed in source', RECVERSION = RECVERSION + 1 WHERE RECID % 50 = 1;
DELETE FROM ZZSYSTEMTABLE WHERE ID % 100 = 1;
UPDATE ZZCOLSTORE SET AMOUNT = AMOUNT + 1, RECVERSION = RECVERSION + 1 WHERE RECID % 2000 = 1;
"@
    Invoke-TargetSql @"
UPDATE ZZLARGE SET NAME = 'local edit', RECVERSION = RECVERSION + 1000 WHERE RECID % 1000 = 3;
DELETE FROM ZZLARGE WHERE RECID % 1000 = 4;
INSERT ZZLARGE (RECID, RECVERSION, PARTITION, DATAAREAID, NAME, AMOUNT, MODIFIEDDATETIME, CREATEDDATETIME)
SELECT $base + 900000000 + v.n, 1, 5637144576, 'usmf', CONCAT('Junk ', v.n), v.n, '2026-02-01', '2026-02-01' FROM (SELECT TOP 20 ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects) v;
UPDATE ZZNOROWVER SET QTY = -5, RECVERSION = RECVERSION + 1000 WHERE RECID % 500 = 3;
DELETE FROM ZZNOROWVER WHERE RECID % 500 = 4;
UPDATE ZZCOLSTORE SET AMOUNT = -1, RECVERSION = RECVERSION + 1000 WHERE RECID % 2000 = 3;
DELETE FROM ZZCOLSTORE WHERE RECID % 2000 = 4;
"@
    $r = Invoke-Tool @('run') 'incremental'
    Assert-RunOk $r
    $large = Get-TableResult $r ZZLARGE
    Assert-Equal 'OptimizedIncremental' $large.mode 'route of ZZLARGE'
    Assert-That ($large.changes.tier2Changed -ge ($Rows / 1000)) "Tier2 changes detected ($($large.changes.tier2Changed))"
    Assert-That ($large.changes.axDbChanged -ge ($Rows / 1000)) "AxDB changes detected ($($large.changes.axDbChanged))"
    Assert-Equal 'OptimizedIncremental' (Get-TableResult $r ZZCOLSTORE).mode 'route of the columnstore table'
}

Test 'incremental: missing rows that have no SysRowVersion value in the source' {
    # In D365 SYSROWVERSION is a NULLABLE rowversion column, and on a Tier2 (Azure SQL) the rows
    # that were not written since the column was added to their table have no value. A local SQL
    # Server fills existing rows when such a column is added, so the state is built with a plain
    # binary column instead - the tool only reads it. One row in ten carries a value, as if it
    # had been written since (values well below the database's own rowversion counter).
    Use-Fresh; Set-TestConfig
    $script:SourceDirty = $true
    Invoke-SourceSql 'ALTER TABLE ZZSMALL DROP COLUMN SYSROWVERSION; ALTER TABLE ZZSMALL ADD SYSROWVERSION varbinary(8) NULL;'
    Invoke-SourceSql 'UPDATE ZZSMALL SET SYSROWVERSION = CAST(CAST(100 + RECID % 1000 AS bigint) AS binary(8)) WHERE RECID % 10 = 0'
    Assert-Equal 450 (Invoke-SourceSql 'SELECT COUNT(*) FROM ZZSMALL WHERE SYSROWVERSION IS NULL' -Scalar) 'source rows without a SysRowVersion value'
    $r = Invoke-Tool @('run', '--tables', 'ZZSMALL') 'nullrv_first'
    Assert-RunOk $r -Tables ZZSMALL
    Assert-That ((Get-SavedValue ZZSMALL tier2Timestamps) -match '^0x[0-9A-F]{16}$') 'Tier2 timestamp saved (the table goes incremental next time)'

    # Rows go missing in the target: 50 that have a value in the source, 100 that have none
    Invoke-TargetSql 'DELETE FROM ZZSMALL WHERE RECID % 10 IN (0, 3, 4)'
    $r = Invoke-Tool @('run', '--tables', 'ZZSMALL') 'nullrv_missing'
    Assert-RunOk $r -Tables ZZSMALL
    Assert-Equal 'OptimizedIncremental' (Get-TableResult $r ZZSMALL).mode 'route'
    Assert-Equal 150 (Get-TableResult $r ZZSMALL).recordsFetched 'rows inserted: 50 by the timestamp query + 100 by RecId'
    Assert-LogContains $r '\[ZZSMALL\] 100 missing rows not returned by the timestamp query .*: 100 fetched by RecId' 'the rows without a value are read by RecId'

    # Only rows without a value missing: no timestamp query at all (it could only return rows the target already has)
    Invoke-TargetSql 'DELETE FROM ZZSMALL WHERE RECID % 10 = 7'
    $r = Invoke-Tool @('run', '--tables', 'ZZSMALL') 'nullrv_only'
    Assert-RunOk $r -Tables ZZSMALL
    Assert-LogContains $r '\[ZZSMALL\] None of the missing rows has a SysRowVersion value' 'timestamp query skipped'
    Assert-Equal 50 (Get-TableResult $r ZZSMALL).recordsFetched 'rows inserted by RecId'

    $r = Invoke-Tool @('run', '--tables', 'ZZSMALL') 'nullrv_done'
    Assert-RunOk $r -Tables ZZSMALL
    Assert-LogContains $r '\[ZZSMALL\] Already in perfect sync' 'nothing is reported missing any more'
}

Test 'table without SysRowVersion: first copy is streamed, later runs write only the changes' {
    Use-Fresh; Make-TargetDiffer; Set-TestConfig
    $r = Invoke-Tool @('run', '--tables', 'ZZNOROWVER') 'norowver_first'
    Assert-RunOk $r -Tables ZZNOROWVER
    if ($Rows / 5 -ge 50000) { Assert-That ((Get-TableResult $r ZZNOROWVER).strategy -match 'STREAM') 'a first copy of 50,000+ rows is streamed' }
    $script:SourceDirty = $true
    Invoke-SourceSql "UPDATE ZZNOROWVER SET QTY = QTY + 1, RECVERSION = RECVERSION + 1, MODIFIEDDATETIME = '2026-02-01' WHERE RECID IN ($($base + 10), $($base + 20), $($base + 30)); DELETE FROM ZZNOROWVER WHERE RECID = $($base + 40);"
    $r = Invoke-Tool @('run', '--tables', 'ZZNOROWVER') 'norowver_second'
    Assert-RunOk $r -Tables ZZNOROWVER
    $t = Get-TableResult $r ZZNOROWVER
    Assert-That ($t.strategy -notmatch 'STREAM') "a table that was copied before is not reloaded in full (strategy: $($t.strategy))"
    Assert-Equal 'StandardDelta' $t.mode 'route of the second run'
    Assert-Equal 3 $t.comparison.modified 'modified rows found by the delta comparison'
    Assert-Equal 1 $t.comparison.deletedFromAxDb 'deleted rows found by the delta comparison'
}
Test 'comparison first: a table copied before fetches only its changed rows' {
    Use-Synced
    $script:SourceDirty = $true
    $max = $base + [long]($Rows / 5)
    Invoke-SourceSql @"
UPDATE ZZNOROWVER SET QTY = QTY + 1, RECVERSION = RECVERSION + 1, MODIFIEDDATETIME = '2026-02-01' WHERE RECID IN ($($base + 10), $($base + 20), $($base + 30), $($base + 40), $($base + 50));
DELETE FROM ZZNOROWVER WHERE RECID = $($base + 60);
INSERT ZZNOROWVER SELECT $max + v.n, 1, 5637144576, 'usmf', CONCAT('N', v.n), v.n, '2026-02-01', '2026-02-01' FROM (SELECT TOP 2 ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects) v;
"@
    Invoke-TargetSql @"
UPDATE ZZNOROWVER SET QTY = -5, RECVERSION = RECVERSION + 1000 WHERE RECID IN ($($base + 70), $($base + 80), $($base + 90));
DELETE FROM ZZNOROWVER WHERE RECID IN ($($base + 100), $($base + 110));
INSERT ZZNOROWVER SELECT $base + 900000000, 1, 5637144576, 'usmf', 'JUNK', 1, '2026-02-01', '2026-02-01';
"@
    $r = Invoke-Tool @('run', '--tables', 'ZZNOROWVER') 'delta_first'
    Assert-RunOk $r -Tables ZZNOROWVER
    Assert-LogContains $r '\[ZZNOROWVER\] Comparison first' 'the comparison-first route was taken'
    $t = Get-TableResult $r ZZNOROWVER
    Assert-Equal 8 $t.comparison.modified 'modified rows (5 changed in the source, 3 edited in the target)'
    Assert-Equal 4 $t.comparison.newInTier2 'new rows (2 new in the source, 2 deleted in the target)'
    Assert-Equal 2 $t.comparison.deletedFromAxDb 'rows to delete (1 deleted in the source, 1 junk row in the target)'
    Assert-Equal 12 $t.recordsFetched 'only the modified and new rows were fetched in full'
    Assert-That ((Get-SavedValue ZZNOROWVER maxTransferredRecIds) -eq "$($max + 2)") 'MaxRecId saved from the comparison data'

    # nothing changed: nothing is fetched or written
    $r = Invoke-Tool @('run', '--tables', 'ZZNOROWVER') 'delta_first_unchanged'
    Assert-RunOk $r -Tables ZZNOROWVER
    Assert-LogContains $r 'ZZNOROWVER: All records unchanged' 'unchanged table'
    Assert-Equal 0 (Get-TableResult $r ZZNOROWVER).recordsFetched 'rows fetched for an unchanged table'
}

Test 'comparison first: too many changes fall back to the full reload' {
    Use-Synced
    Invoke-TargetSql 'UPDATE ZZNOROWVER SET QTY = -5, RECVERSION = RECVERSION + 1000 WHERE RECID % 5 < 3'
    $r = Invoke-Tool @('run', '--tables', 'ZZNOROWVER') 'delta_first_fallback'
    Assert-RunOk $r -Tables ZZNOROWVER
    Assert-LogContains $r '\[ZZNOROWVER\] Comparison first: .*% changed >= threshold' 'the threshold sends the table to the full route'
    Assert-LogContains $r 'ZZNOROWVER: Change percentage .* switching to TRUNCATE mode' 'the full route reloads the table'
}

Test 'comparison first: SQL strategy that selects * from its own table' {
    Use-Fresh
    $script:SourceDirty = $true
    $limit = [long]($Rows / 6)
    Invoke-TargetSql 'TRUNCATE TABLE ZZNOROWVER'
    Set-TestConfig -Set @{ strategyOverrides = "ZZNOROWVER|sql:SELECT * FROM ZZNOROWVER WHERE QTY <= $limit" }
    $r = Invoke-Tool @('run', '--tables', 'ZZNOROWVER') 'delta_sql_first'
    Assert-Equal 0 $r.ExitCode 'exit code of the first copy'
    Assert-Synced -Tables ZZNOROWVER -SourceFilter "QTY <= $limit"
    Invoke-SourceSql "UPDATE ZZNOROWVER SET CODE = CONCAT(CODE, 'x'), RECVERSION = RECVERSION + 1, MODIFIEDDATETIME = '2026-02-01' WHERE RECID % 1000 = 5; DELETE FROM ZZNOROWVER WHERE RECID % 1000 = 6;"
    $r = Invoke-Tool @('run', '--tables', 'ZZNOROWVER') 'delta_sql_second'
    Assert-Equal 0 $r.ExitCode 'exit code of the second run'
    Assert-LogContains $r '\[ZZNOROWVER\] Comparison first' 'the comparison-first route was taken for the SQL strategy'
    Assert-That ((Get-TableResult $r ZZNOROWVER).recordsFetched -lt 200) "only changed rows fetched ($((Get-TableResult $r ZZNOROWVER).recordsFetched))"
    Assert-Synced -Tables ZZNOROWVER -SourceFilter "QTY <= $limit"
    Assert-Clean
}
Test 'incremental: change above the threshold switches to TRUNCATE' {
    Use-Synced
    Invoke-TargetSql 'UPDATE ZZLARGE SET RECVERSION = RECVERSION + 1000 WHERE RECID % 5 < 3'
    $r = Invoke-Tool @('run') 'threshold'
    Assert-RunOk $r
    Assert-LogContains $r '\[ZZLARGE\] Using TRUNCATE mode' '60% changed rows'
    Assert-Equal 'OptimizedTruncate' (Get-TableResult $r ZZLARGE).mode 'route of ZZLARGE'
}

Test 'truncate: -truncate flag, Force truncate mode, -notruncate' {
    Use-Synced; Make-TargetDiffer
    Set-TestConfig -KeepSavedValues -Set @{ strategyOverrides = 'ZZLARGE -truncate' }
    $r = Invoke-Tool @('run') 'truncate_flag'
    Assert-RunOk $r
    Assert-That ((Get-TableResult $r ZZLARGE).strategy -match '\bTRUNC\b') '-truncate shown in the strategy'

    Make-TargetDiffer
    Set-TestConfig -KeepSavedValues -Set @{ truncateAllTables = $true; strategyOverrides = 'ZZSMALL -notruncate' }
    $r = Invoke-Tool @('run') 'force_truncate'
    Assert-RunOk $r
    Assert-That ((Get-TableResult $r ZZSMALL).strategy -match 'NO-TRUNC') '-notruncate exempts the table'
    Assert-That ((Get-TableResult $r ZZNOROWVER).strategy -match '\bTRUNC\b') 'Force truncate mode applies to the other tables'
    Assert-Equal 'OptimizedIncremental' (Get-TableResult $r ZZSMALL).mode 'the exempt table keeps its normal route'
}

Test 'partial copy: newest N rows' {
    Use-Fresh
    $script:SourceDirty = $true
    Invoke-TargetSql 'TRUNCATE TABLE ZZLARGE'
    Set-TestConfig -Set @{ strategyOverrides = 'ZZLARGE|100000' }
    $r = Invoke-Tool @('run', '--tables', 'ZZLARGE') 'partial_first'
    Assert-Equal 0 $r.ExitCode 'exit code'
    Assert-Synced -Tables ZZLARGE -SourceFilter "RECID > $($base + $Rows - 100000)"
    # the window moves: 10 new rows, plus changes inside and outside the window
    Invoke-SourceSql @"
INSERT ZZLARGE (RECID, RECVERSION, PARTITION, DATAAREAID, NAME, AMOUNT, MODIFIEDDATETIME, CREATEDDATETIME)
SELECT $($base + $Rows) + v.n, 1, 5637144576, 'usmf', CONCAT('New ', v.n), v.n, '2026-02-01', '2026-02-01' FROM (SELECT TOP 10 ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects) v;
UPDATE ZZLARGE SET NAME = 'changed', RECVERSION = RECVERSION + 1 WHERE RECID % 500 = 7;
"@
    $r = Invoke-Tool @('run', '--tables', 'ZZLARGE') 'partial_second'
    Assert-Equal 0 $r.ExitCode 'exit code of the second run'
    Assert-Equal 'OptimizedIncremental' (Get-TableResult $r ZZLARGE).mode 'route of the second run'
    Assert-Synced -Tables ZZLARGE -SourceFilter "RECID > $($base + $Rows + 10 - 100000)"
    Assert-Clean
}

Test 'SQL strategy with and without @sysRowVersionFilter' {
    Use-Fresh
    $script:SourceDirty = $true
    Invoke-TargetSql 'TRUNCATE TABLE ZZLARGE; TRUNCATE TABLE ZZNOROWVER'
    Set-TestConfig -Set @{ strategyOverrides = "ZZLARGE|sql:SELECT * FROM ZZLARGE WHERE AMOUNT < 150000 AND @sysRowVersionFilter ORDER BY RecId DESC`r`nZZNOROWVER|sql:SELECT * FROM ZZNOROWVER WHERE QTY <= 1000" }
    $r = Invoke-Tool @('run', '--tables', 'ZZLARGE,ZZNOROWVER') 'sql_first'
    Assert-Equal 0 $r.ExitCode 'exit code'
    Assert-Synced -Tables ZZLARGE -SourceFilter 'AMOUNT < 150000'
    Assert-Synced -Tables ZZNOROWVER -SourceFilter 'QTY <= 1000'
    Invoke-SourceSql "UPDATE ZZLARGE SET NAME = 'changed', RECVERSION = RECVERSION + 1 WHERE RECID % 300 = 5; DELETE FROM ZZLARGE WHERE RECID % 300 = 6; UPDATE ZZNOROWVER SET CODE = CONCAT(CODE, 'x'), RECVERSION = RECVERSION + 1, MODIFIEDDATETIME = '2026-02-01' WHERE RECID % 100 = 5;"
    $r = Invoke-Tool @('run', '--tables', 'ZZLARGE,ZZNOROWVER') 'sql_second'
    Assert-Equal 0 $r.ExitCode 'exit code of the second run'
    Assert-Equal 'OptimizedIncremental' (Get-TableResult $r ZZLARGE).mode 'SQL strategy with the placeholder runs incrementally'
    Assert-Synced -Tables ZZLARGE -SourceFilter 'AMOUNT < 150000'
    Assert-Synced -Tables ZZNOROWVER -SourceFilter 'QTY <= 1000'
    Assert-Clean
}

Test 'system tables: full copy, missing table, different columns' {
    Use-Synced
    $script:SourceDirty = $true
    Invoke-SourceSql "DELETE FROM ZZSYSTEMTABLE WHERE ID % 50 = 1; UPDATE ZZSYSTEMTABLE SET NAME = 'changed' WHERE ID % 50 = 2;"
    Invoke-TargetSql 'DELETE FROM ZZSYSTEMTABLE WHERE ID % 3 = 0'
    $r = Invoke-Tool @('run', '--tables', 'ZZSYSTEMTABLE') 'system'
    Assert-RunOk $r -Tables ZZSYSTEMTABLE
    Assert-Equal 'System' (Get-TableResult $r ZZSYSTEMTABLE).mode 'route'

    # listed, present in the source, missing in the target: an error row, never created by the tool
    Invoke-SourceSql 'CREATE TABLE ZZSYSMISSING (ID int NOT NULL, NAME nvarchar(20) NOT NULL); INSERT ZZSYSMISSING VALUES (1, N''a'');'
    Set-TestConfig -KeepSavedValues -Set @{ systemTables = "ZZSYSTEMTABLE`r`nZZSYSMISSING" }
    $r = Invoke-Tool @('run', '--tables', 'ZZSYSMISSING') 'system_missing'
    Assert-Equal 1 $r.ExitCode 'exit code when the table is missing in the target'
    Assert-That ([bool](Get-TableResult $r ZZSYSMISSING).error) 'error reported for the missing table'
    Assert-That ($null -eq (Invoke-TargetSql "SELECT OBJECT_ID('dbo.ZZSYSMISSING')" -Scalar) -or (Invoke-TargetSql "SELECT OBJECT_ID('dbo.ZZSYSMISSING')" -Scalar) -is [DBNull]) 'the tool does not create tables'

    # same name, different columns: refused
    Invoke-TargetSql 'CREATE TABLE ZZSYSMISSING (ID int NOT NULL, OTHERNAME nvarchar(20) NOT NULL);'
    $r = Invoke-Tool @('run', '--tables', 'ZZSYSMISSING') 'system_schema'
    Assert-Equal 1 $r.ExitCode 'exit code when the columns differ'
    Assert-That ((Get-TableResult $r ZZSYSMISSING).error -match 'OTHERNAME|NAME') 'the differing columns are named'
}

Test 'special tables in a full reload: columnstore, change tracking, foreign key, trigger' {
    Use-Fresh; Make-TargetDiffer
    Set-TestConfig -Set @{ truncateAllTables = $true }
    $r = Invoke-Tool @('run') 'special_tables'
    Assert-RunOk $r     # includes: no disabled index or trigger, the foreign key still enabled and trusted
    Assert-Equal 7 $r.Result.summary.copied 'tables copied'
    $trusted = Invoke-TargetSql "SELECT COUNT(*) FROM sys.foreign_keys WHERE name = 'FK_ZZFKCHILDKEEP_PARENT' AND is_disabled = 0 AND is_not_trusted = 0" -Scalar
    Assert-Equal 1 $trusted 'foreign key enabled and trusted'
    Assert-Equal 1 (Invoke-TargetSql "SELECT COUNT(*) FROM sys.change_tracking_tables WHERE object_id = OBJECT_ID('dbo.ZZCHANGETRACK')" -Scalar) 'change tracking still enabled'
    $sequence = [long](Invoke-TargetSql "SELECT CAST(current_value AS bigint) FROM sys.sequences WHERE name = 'SEQ_90001'" -Scalar)
    Assert-That ($sequence -gt ($base + $Rows)) "sequence moved above the highest RecId ($sequence)"
}

# =====================================================================================
# Failures, stopping, recovery
# =====================================================================================
Test 'failed table: auto-stop, --max-failures, --retry-failed, --failed-from' {
    Use-Fresh; Make-TargetDiffer
    Invoke-TargetSql 'DELETE FROM ZZNOROWVER; ALTER TABLE ZZNOROWVER ADD EXTRACOL int NOT NULL;'
    Set-TestConfig -Set @{ parallelWorkers = 2 }
    $r = Invoke-Tool @('run') 'fail_default'
    Assert-Equal 1 $r.ExitCode 'exit code with a failed table'
    $failed = $r.Result.failedTables | Where-Object { $_.table -eq 'ZZNOROWVER' }
    Assert-That ([bool]$failed) 'the failing table is listed in failedTables'
    Assert-That ($failed.error -match 'EXTRACOL') "the SQL error is reported ($($failed.error))"
    Assert-That (@($failed.log).Count -gt 0) 'the log lines of the failed table are in result.json'
    Assert-Clean

    $r = Invoke-Tool @('run', '--max-failures', '10', '--retry-failed', '1') 'fail_continue'
    Assert-Equal 1 $r.ExitCode 'exit code with --max-failures'
    Assert-Equal 1 $r.Result.summary.failed 'only the bad table failed'
    Assert-Equal 6 $r.Result.summary.copied 'the other tables were copied'
    Assert-Equal 1 @($r.Result.retries).Count 'one retry, then no progress'
    Assert-Synced -Tables ZZLARGE, ZZCOLSTORE, ZZCHANGETRACK, ZZFKPARENT, ZZSMALL, ZZSYSTEMTABLE

    Invoke-TargetSql 'ALTER TABLE ZZNOROWVER DROP COLUMN EXTRACOL'
    $r2 = Invoke-Tool @('run', '--failed-from', (Join-Path $r.Dir 'result.json')) 'fail_resume'
    Assert-Equal 0 $r2.ExitCode 'exit code after the fix'
    Assert-Equal 'ZZNOROWVER' (@($r2.Result.tables | ForEach-Object table) -join ',') 'only the unfinished table was processed'
    Assert-Synced; Assert-Clean
}

Test 'stop file: clean stop, then a repairing run' {
    Use-Fresh; Make-TargetDiffer
    Set-TestConfig -Set @{ truncateAllTables = $true }
    # another session holds the target table, so the load waits until the stop arrives
    $lock = Open-TestTransaction $ctx.Target 'SELECT TOP 1 RECID FROM ZZLARGE WITH (TABLOCKX, HOLDLOCK)'
    try {
        $run = Start-ToolInBackground @('run', '--tables', 'ZZLARGE')
        $waiting = Wait-ForBlockedSession $lock
        Set-Content (Join-Path $run.Dir 'stop') 'stop'
        $r = Complete-BackgroundTool $run -TimeoutSeconds 120
    } finally { Close-TestTransaction $lock }
    Assert-That $waiting 'the load was waiting for the table when the stop came'
    Assert-Equal 130 $r.ExitCode 'exit code of a stopped run'
    Assert-Equal 'Cancelled' $r.Result.outcome 'outcome'
    Assert-Clean
    $r = Invoke-Tool @('run') 'after_stop'
    Assert-RunOk $r
}

Test 'indexes left disabled: run is blocked until rebuild-indexes' {
    Use-Fresh
    Set-TestConfig
    # what a killed load leaves behind: a disabled index plus its breadcrumb file ...
    Invoke-TargetSql 'ALTER INDEX I_90001NAMEIDX ON ZZLARGE DISABLE'
    $crumbs = Join-Path $ctx.AppDir 'Config\DisabledIndexes'; New-Item -ItemType Directory -Force $crumbs | Out-Null
    [ordered]@{ ConfigName = 'autotest'; TableName = 'ZZLARGE'; Database = $ctx.Target; Server = $ctx.Server; Indexes = @('I_90001NAMEIDX'); DisabledAtUtc = [DateTime]::UtcNow } |
        ConvertTo-Json | Set-Content (Join-Path $crumbs 'autotest_ZZLARGE.json') -Encoding utf8
    # ... or a disabled index carrying the marker of the streamed load
    Invoke-TargetSql "EXEC sys.sp_addextendedproperty @name = N'DBSyncTool_DisabledForLoad', @value = N'test', @level0type = N'SCHEMA', @level0name = N'dbo', @level1type = N'TABLE', @level1name = N'ZZFKPARENT', @level2type = N'INDEX', @level2name = N'I_90005OTHERIDX'; ALTER INDEX I_90005OTHERIDX ON ZZFKPARENT DISABLE;"
    $r = Invoke-Tool @('run') 'blocked'
    Assert-Equal 3 $r.ExitCode 'exit code of a blocked run'
    Assert-Equal 'Blocked' $r.Result.outcome 'outcome'
    $r = Invoke-Tool @('rebuild-indexes') 'rebuild'
    Assert-Equal 0 $r.ExitCode 'rebuild-indexes exit code'
    Assert-Clean
    Assert-That (-not (Test-Path (Join-Path $crumbs 'autotest_ZZLARGE.json'))) 'breadcrumb file removed'
    $r = Invoke-Tool @('run') 'after_rebuild'
    Assert-RunOk $r
}

# =====================================================================================
# Consistency of the saved timestamps (a later incremental run must not miss a change)
# =====================================================================================
Test -Alone 'consistency: row changed in the source while the table is being copied' {
    Use-Fresh
    $script:SourceDirty = $true
    Set-TestConfig
    $early = $base + 1; $late = $base + $Rows
    $run = Start-ToolInBackground @('run', '--tables', 'ZZLARGE')
    $seen = Wait-ForTargetRows -Table ZZLARGE -Min ([long]($Rows / 3)) -BelowFirst ([long]($Rows / 4)) -TimeoutSeconds 60
    if ($seen -gt 0 -and $seen -lt $Rows) {
        # an already copied row changes, then a row that is still to be copied is touched
        Invoke-SourceSql "UPDATE ZZLARGE SET NAME = 'CHANGED-EARLY', RECVERSION = RECVERSION + 1 WHERE RECID = $early; UPDATE ZZLARGE SET RECVERSION = RECVERSION WHERE RECID = $late;"
    }
    $r = Complete-BackgroundTool $run
    Assert-Equal 0 $r.ExitCode 'exit code of the first copy'
    if ($seen -le 0 -or $seen -ge $Rows) { Skip 'the copy was not observed in progress (it is not loaded in batches on this route, or it finished too fast)' }
    $r = Invoke-Tool @('run', '--tables', 'ZZLARGE') 'consistency_stream_second'
    Assert-Equal 0 $r.ExitCode 'exit code of the incremental run'
    Assert-Synced -Tables ZZLARGE
}

Test 'consistency: source transaction still open during the copy' {
    Use-Synced
    $script:SourceDirty = $true
    $rowA = $base + 100; $rowB = $base + 200
    $open = Open-TestTransaction $ctx.Source "UPDATE ZZLARGE SET NAME = 'CHANGED-IN-OPEN-TRAN', RECVERSION = RECVERSION + 1 WHERE RECID = $rowA"
    try {
        Invoke-SourceSql "UPDATE ZZLARGE SET NAME = 'CHANGED-COMMITTED', RECVERSION = RECVERSION + 1 WHERE RECID = $rowB"
        $r = Invoke-Tool @('run', '--tables', 'ZZLARGE') 'consistency_tran_first'     # sees row B, not yet row A
    } finally { Close-TestTransaction $open -Commit }
    Assert-Equal 0 $r.ExitCode 'exit code while the transaction is open'
    $r = Invoke-Tool @('run', '--tables', 'ZZLARGE') 'consistency_tran_second'
    Assert-Equal 0 $r.ExitCode 'exit code after the commit'
    Assert-Synced -Tables ZZLARGE
}

Test -Alone 'source connection lost in the middle of a streamed copy' {
    Use-Fresh
    Set-TestConfig -Set @{ truncateAllTables = $true }
    $run = Start-ToolInBackground @('run', '--tables', 'ZZLARGE')
    $seen = Wait-ForTargetRows -Table ZZLARGE -Min ([long]($Rows / 4)) -BelowFirst ([long]($Rows / 5)) -TimeoutSeconds 60
    $killed = 0
    if ($seen -gt 0 -and $seen -lt $Rows) {
        $sessions = Invoke-TestSql -Query "SELECT s.session_id FROM sys.dm_exec_sessions s WHERE s.database_id = DB_ID('$($ctx.Source)') AND s.login_name = '$($ctx.Login)' AND s.session_id <> @@SPID"
        foreach ($s in $sessions) { try { Invoke-TestSql -NonQuery -Query "KILL $($s.session_id)" | Out-Null; $killed++ } catch { } }
    }
    $r = Complete-BackgroundTool $run
    if ($killed -eq 0) { Skip 'the copy was not observed in progress (not a streamed load, or it finished too fast)' }
    if (-not ($r.Log | Select-String -Pattern 'resume \d+/' -Quiet)) { Skip 'the killed session was idle at that moment' }
    Assert-Equal 0 $r.ExitCode 'exit code after the resume'
    Assert-Synced -Tables ZZLARGE; Assert-Clean
}

# =====================================================================================
# The other commands
# =====================================================================================
Test 'discover, get-sql, clear-saved, unknown table name' {
    Use-Synced
    $rows = Invoke-TargetSql 'SELECT COUNT(*) FROM ZZLARGE' -Scalar
    Invoke-TargetSql 'DELETE FROM ZZLARGE WHERE RECID % 10 = 0'
    $r = Invoke-Tool @('discover') 'discover'
    Assert-Equal 0 $r.ExitCode 'discover exit code'
    Assert-Equal 7 $r.Result.summary.notProcessed 'tables found'
    Assert-That ((Invoke-TargetSql 'SELECT COUNT(*) FROM ZZLARGE' -Scalar) -lt $rows) 'discover copies nothing'

    $r = Invoke-Tool @('get-sql', '--tables', 'ZZLARGE,ZZSMALL') 'get_sql'
    Assert-Equal 0 $r.ExitCode 'get-sql exit code'
    $sql = Join-Path $r.Dir 'sql\ZZLARGE.sql'
    Assert-That (Test-Path $sql) 'SQL preview file written'
    Assert-That ((Get-Content $sql -Raw) -match 'ZZLARGE') 'the preview is about the table'

    $r = Invoke-Tool @('run', '--tables', 'ZZSMALL,ZZTYPO') 'unknown_table'
    Assert-Equal 1 $r.ExitCode 'a requested table that does not exist fails the run'
    Assert-That (@($r.Result.warnings).Count -eq 1 -and $r.Result.warnings[0] -match 'ZZTYPO') 'the warning names the table'

    Assert-Equal 0 (Invoke-Tool @('clear-saved', '--tables', 'ZZLARGE') 'clear_one').ExitCode 'clear-saved exit code'
    Assert-Equal '' (Get-SavedValue ZZLARGE tier2Timestamps) 'saved timestamp of the table cleared'
    Assert-That ((Get-SavedValue ZZSMALL tier2Timestamps) -ne '') 'other tables keep their saved values'
    Assert-Equal 0 (Invoke-Tool @('clear-saved', '--all') 'clear_all').ExitCode 'clear-saved --all exit code'
    Assert-Equal '' ([string](Get-TestConfig).tier2Timestamps) 'all saved timestamps cleared'
    Assert-Equal '' ([string](Get-TestConfig).maxTransferredRecIds) 'all saved MaxRecIds cleared'
}

Test 'post-transfer actions run only with --post-actions' {
    Use-Synced -Set @{ executePostTransferActions = $true; executePostTransferAuto = $true; postTransferSqlScripts = "UPDATE ZZSMALL SET TXT = 'post-transfer' WHERE RECID = $($base + 1)" }
    Assert-Equal 0 (Invoke-TargetSql "SELECT COUNT(*) FROM ZZSMALL WHERE TXT = 'post-transfer'" -Scalar) 'not executed without the option (first run)'
    $r = Invoke-Tool @('run') 'post_off'
    Assert-Equal 0 $r.ExitCode 'exit code'
    Assert-LogContains $r 'NOT executed' 'the log says the actions were skipped'
    Assert-Equal 0 (Invoke-TargetSql "SELECT COUNT(*) FROM ZZSMALL WHERE TXT = 'post-transfer'" -Scalar) 'not executed without the option'
    $r = Invoke-Tool @('run', '--post-actions') 'post_on'
    Assert-Equal 0 $r.ExitCode 'exit code with --post-actions'
    Assert-Equal 'ok' $r.Result.postActions.sqlScripts 'post-transfer SQL result'
    Assert-Equal 1 (Invoke-TargetSql "SELECT COUNT(*) FROM ZZSMALL WHERE TXT = 'post-transfer'" -Scalar) 'executed with the option'
}

Test 'saved values: ten workers finishing tables at the same time' {
    # No database involved: TimestampManager and MaxRecIdManager are driven the way the copy
    # workers drive them (set a table's values, save all values), with tables being added all
    # the time as on a first copy. In a child process, so the program's assembly is not loaded here.
    if ([Environment]::Version.Major -lt 9) { Skip 'needs PowerShell 7.5 or later (.NET 9) to load DBSyncTool.dll' }
    $out = @(& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'SavedValuesRace.ps1') -Dll (Join-Path $AppDir 'DBSyncTool.dll') -Seconds 10 2>&1)
    $line = [string]($out | Select-Object -Last 1)
    Assert-That ($line -like 'PASS*') "no worker failed and every saved value is in the configuration: $($out -join ' ')"
}

Test 'ui-snapshot: every tab rendered to a PNG' {
    $dir = Join-Path $OutDir 'ui'
    $r = Invoke-Tool @('ui-snapshot', '--out', $dir, '--quiet') -NoConfig -NoOut
    Assert-Equal 0 $r.ExitCode 'ui-snapshot exit code'
    $files = @(Get-ChildItem $dir -Filter *.png)
    Assert-That ($files.Count -ge 5) "one PNG per tab ($($files.Count) files)"
    Assert-That (@($files | Where-Object { $_.Length -lt 5000 }).Count -eq 0) 'no empty image'
}

# =====================================================================================
# Run
# =====================================================================================
$selected = @($tests | Where-Object { $_.Name -like $Filter })
$resultDir = Join-Path $OutDir 'results'

if ($Worker -gt 0) {
    # ---- a worker: take tests until none is left ----
    $ctx.AppDir = $AppDir = Join-Path $OutDir "w$Worker\app"
    $ctx.OutDir = $OutDir = Join-Path $OutDir $(if ($AloneTests) { 'alone' } else { "w$Worker" })     # never a folder of an earlier worker process
    Initialize-TestLogin
    foreach ($test in $selected | Where-Object Alone -eq ([bool]$AloneTests)) {
        $file = Join-Path $resultDir ("{0:d3}" -f $test.Number)
        try { [IO.File]::Open("$file.taken", 'CreateNew').Dispose() } catch [IO.IOException] { continue }   # another worker has it
        $sw = [Diagnostics.Stopwatch]::StartNew(); $status = 'PASS'; $message = ''
        try { & $test.Body }
        catch {
            $message = $_.Exception.Message
            if ($message -like 'SKIP:*') { $status = 'SKIP'; $message = $message.Substring(5).Trim() } else { $status = 'FAIL' }
        }
        $seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
        [pscustomobject]@{ test = $test.Name; status = $status; seconds = $seconds; worker = $Worker; message = $message } | ConvertTo-Json | Set-Content "$file.json" -Encoding utf8
        $color = switch ($status) { 'PASS' { 'Green' } 'SKIP' { 'Yellow' } default { 'Red' } }
        Write-Host ("{0}  {1}  ({2}s){3}" -f $status, $test.Name, $seconds, $(if ($message) { "`n      $message" })) -ForegroundColor $color
    }
    exit 0
}

# ---- the main process: build the test data, start the workers, collect the results ----
if (-not $selected) { throw "No test matches the filter '$Filter'" }
if (Test-Path $resultDir) { throw "$OutDir already holds the results of a test run" }
New-Item -ItemType Directory $resultDir | Out-Null
$workerCount = [math]::Max(1, [math]::Min($Workers, @($selected | Where-Object { -not $_.Alone }).Count))
Write-Host "Running $($selected.Count) of $($tests.Count) test(s) against $Server with $workerCount worker(s) (largest table: $Rows rows). Output: $OutDir"
$total = [Diagnostics.Stopwatch]::StartNew()
$processes = [System.Collections.Generic.List[object]]::new()

function Start-Worker([int]$Number, [switch]$Alone) {
    $options = @('-NoProfile', '-File', "`"$PSCommandPath`"", '-Worker', $Number, '-Server', "`"$Server`"", '-Filter', "`"$Filter`"", '-Rows', $Rows,
        '-AppDir', "`"$AppDir`"", '-OutDir', "`"$OutDir`"", '-BackupFile', "`"$($ctx.BackupFile)`"")
    if ($Alone) { $options += '-AloneTests' }
    Start-Process pwsh -ArgumentList $options -NoNewWindow -PassThru
}

try {
    New-TestBackup
    foreach ($n in 1..$workerCount) {
        # its own copy of the program, because the configuration is in the program's folder
        $copy = New-Item -ItemType Directory (Join-Path $OutDir "w$n\app")
        Get-ChildItem $AppDir -Exclude Config, Logs | Copy-Item -Destination $copy -Recurse
    }
    if ($selected | Where-Object { -not $_.Alone }) {
        foreach ($n in 1..$workerCount) { $processes.Add((Start-Worker $n)) }
        $processes | Wait-Process
    }
    if ($selected | Where-Object Alone) {
        $processes.Add((Start-Worker 1 -Alone))
        $processes | Where-Object { -not $_.HasExited } | Wait-Process
    }
} finally {
    $processes | Where-Object { -not $_.HasExited } | ForEach-Object { $_.Kill($true) }     # only after Ctrl+C or an error
    try { Remove-TestBackup } catch { Write-Host "Could not remove the test backup: $($_.Exception.Message)" }
    if (-not $KeepDatabases) {
        foreach ($n in 1..8) {     # all possible workers: an earlier run may have left more of them behind
            [void](Initialize-TestContext -Server $Server -AppDir $AppDir -OutDir $OutDir -Rows $Rows -Worker $n)
            try { Remove-WorkerDatabases } catch { Write-Host "Could not remove the databases of worker ${n}: $($_.Exception.Message)" }
            Remove-Item (Join-Path $OutDir "w$n\app") -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

$results = @(foreach ($test in $selected) {
    $file = Join-Path $resultDir ("{0:d3}.json" -f $test.Number)
    if (Test-Path $file) { Get-Content $file -Raw | ConvertFrom-Json }
    else {
        Write-Host "FAIL  $($test.Name)`n      no result: its worker ended early" -ForegroundColor Red
        [pscustomobject]@{ test = $test.Name; status = 'FAIL'; seconds = 0; worker = 0; message = 'no result: its worker ended early' }
    }
})
$failed = @($results | Where-Object status -eq 'FAIL').Count
$summary = [ordered]@{
    startedLocal = (Get-Date).AddSeconds(-$total.Elapsed.TotalSeconds).ToString('s'); seconds = [math]::Round($total.Elapsed.TotalSeconds, 1)
    server = $Server; rows = $Rows; workers = $workerCount; appDir = $AppDir
    passed = @($results | Where-Object status -eq 'PASS').Count; failed = $failed; skipped = @($results | Where-Object status -eq 'SKIP').Count
    tests = $results
}
$summary | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $OutDir 'results.json') -Encoding utf8
Write-Host ("`n{0} passed, {1} failed, {2} skipped in {3}s. Details: {4}" -f $summary.passed, $failed, $summary.skipped, $summary.seconds, (Join-Path $OutDir 'results.json'))
exit $(if ($failed -gt 0) { 1 } else { 0 })
