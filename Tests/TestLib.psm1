# Helpers for Tests\Run-Tests.ps1: test databases, configuration, running the tool, assertions.
# SQL here uses Windows authentication (the person running the tests is sysadmin on a dev VM);
# the tool itself connects with a dedicated SQL login that the test run creates.

$script:Ctx = $null

function Initialize-TestContext {
    param([string]$Server, [string]$AppDir, [string]$OutDir, [int]$Rows, [int]$Worker)
    # Every worker has its own databases, login and program folder, so tests can run side by side.
    $script:Ctx = [pscustomobject]@{
        Server = $Server; AppDir = $AppDir; OutDir = $OutDir; Rows = $Rows
        Source = "DBSyncToolTest_Src$Worker"; Target = "DBSyncToolTest_Dst$Worker"
        Base = 'DBSyncToolTest_Base'; BackupFile = ''
        Login = "DBSyncToolTest$Worker"; Password = 'T' + [guid]::NewGuid().ToString('N') + '!a1'   # new password every run
        ConfigName = 'autotest'; RunNumber = 0
        BaseRecId = 5637144576L
    }
    $script:Ctx
}

function Get-TestContext { $script:Ctx }

# ---- SQL ----

function Invoke-TestSql {
    # Rows of a query (as objects), or with -Scalar the first value, or with -NonQuery the affected rows.
    param([Parameter(Mandatory)][string]$Query, [string]$Database = 'master', [switch]$Scalar, [switch]$NonQuery, [int]$Timeout = 300)
    $conn = New-Object System.Data.SqlClient.SqlConnection "Server=$($script:Ctx.Server);Database=$Database;Integrated Security=true;TrustServerCertificate=true;Application Name=DBSyncToolTests"
    $conn.Open()
    try {
        $cmd = $conn.CreateCommand(); $cmd.CommandText = $Query; $cmd.CommandTimeout = $Timeout
        if ($NonQuery) { return $cmd.ExecuteNonQuery() }
        if ($Scalar) { return $cmd.ExecuteScalar() }
        $table = New-Object System.Data.DataTable
        [void](New-Object System.Data.SqlClient.SqlDataAdapter $cmd).Fill($table)
        $result = foreach ($row in $table.Rows) {
            $o = [ordered]@{}; foreach ($col in $table.Columns) { $o[$col.ColumnName] = $row[$col] }; [pscustomobject]$o
        }
        return @($result)
    } finally { $conn.Dispose() }
}

function Invoke-SourceSql { param([string]$Query, [switch]$Scalar) if ($Scalar) { Invoke-TestSql -Database $script:Ctx.Source -Query $Query -Scalar } else { Invoke-TestSql -Database $script:Ctx.Source -Query $Query -NonQuery | Out-Null } }
function Invoke-TargetSql { param([string]$Query, [switch]$Scalar) if ($Scalar) { Invoke-TestSql -Database $script:Ctx.Target -Query $Query -Scalar } else { Invoke-TestSql -Database $script:Ctx.Target -Query $Query -NonQuery | Out-Null } }

function Get-ScratchFolder {
    # Folder of tempdb: the SQL Server service can write there, and these databases are as short-lived as tempdb.
    $file = Invoke-TestSql -Scalar -Query 'SELECT physical_name FROM tempdb.sys.database_files WHERE file_id = 1'
    $file.Substring(0, $file.LastIndexOf('\'))
}

function New-TestBackup {
    # Builds the test database once and backs it up; every test restores it from there, which is faster than building it.
    $ctx = $script:Ctx; $db = $ctx.Base
    $ctx.BackupFile = "$(Get-ScratchFolder)\$db.bak"
    $output = & sqlcmd -S $ctx.Server -E -I -b -v "DB=$db" "ROWS=$($ctx.Rows)" -i (Join-Path $PSScriptRoot 'TestDatabase.sql') 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Creating $db failed: $($output -join ' ')" }
    # a small log file: a restore has to write the whole file
    Invoke-TestSql -Database $db -NonQuery -Query "CHECKPOINT; DBCC SHRINKFILE (2, 8) WITH NO_INFOMSGS;" | Out-Null
    Invoke-TestSql -NonQuery -Query "BACKUP DATABASE [$db] TO DISK = N'$($ctx.BackupFile)' WITH INIT, FORMAT, COPY_ONLY" | Out-Null
    Remove-TestDatabase $db
}

function Remove-TestBackup {
    $ctx = $script:Ctx
    Remove-TestDatabase $ctx.Base
    if ($ctx.BackupFile) { Invoke-TestSql -NonQuery -Query "EXEC master.sys.xp_delete_files N'$($ctx.BackupFile)'" | Out-Null }
}

function Initialize-TestLogin {
    $ctx = $script:Ctx
    Invoke-TestSql -NonQuery -Query "IF SUSER_ID('$($ctx.Login)') IS NULL CREATE LOGIN [$($ctx.Login)] WITH PASSWORD = '$($ctx.Password)', CHECK_POLICY = OFF ELSE ALTER LOGIN [$($ctx.Login)] WITH PASSWORD = '$($ctx.Password)';" | Out-Null
}

function Reset-TestDatabase {
    # Restores the source and/or the target with identical content and gives the tool's login access.
    param([ValidateSet('Source', 'Target', 'Both')][string]$Which = 'Both')
    $ctx = $script:Ctx; $folder = $ctx.BackupFile.Substring(0, $ctx.BackupFile.LastIndexOf('\'))
    $list = @(if ($Which -ne 'Target') { $ctx.Source }; if ($Which -ne 'Source') { $ctx.Target })
    foreach ($db in $list) {
        Remove-TestDatabase $db     # restoring over an existing database takes several times as long
        Invoke-TestSql -NonQuery -Query @"
RESTORE DATABASE [$db] FROM DISK = N'$($ctx.BackupFile)' WITH
    MOVE N'$($ctx.Base)' TO N'$folder\$db.mdf', MOVE N'$($ctx.Base)_log' TO N'$folder\$db.ldf';
"@ | Out-Null
        Invoke-TestSql -Database $db -NonQuery -Query "CREATE USER [$($ctx.Login)] FOR LOGIN [$($ctx.Login)]; ALTER ROLE db_owner ADD MEMBER [$($ctx.Login)];" | Out-Null
    }
    # the trigger exists only in the target: it must be enabled again after every load
    if ($Which -ne 'Source') { Invoke-TargetSql 'CREATE TRIGGER ZZSMALL_TRG ON ZZSMALL AFTER INSERT, UPDATE, DELETE AS BEGIN SET NOCOUNT ON; END' }
}

function Remove-TestDatabase {
    param([Parameter(Mandatory)][string]$Name)
    Invoke-TestSql -NonQuery -Query "IF DATABASEPROPERTYEX('$Name', 'Status') = 'ONLINE' ALTER DATABASE [$Name] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE IF EXISTS [$Name];" | Out-Null
}

function Remove-WorkerDatabases {
    # The databases and the login of this context's worker.
    $ctx = $script:Ctx
    Remove-TestDatabase $ctx.Source
    Remove-TestDatabase $ctx.Target
    Invoke-TestSql -NonQuery -Query "IF SUSER_ID('$($ctx.Login)') IS NOT NULL DROP LOGIN [$($ctx.Login)]" | Out-Null
}

function Open-TestTransaction {
    # Runs a statement in a transaction that stays open until Close-TestTransaction, in its own session.
    param([Parameter(Mandatory)][string]$Database, [Parameter(Mandatory)][string]$Query)
    $conn = New-Object System.Data.SqlClient.SqlConnection "Server=$($script:Ctx.Server);Database=$Database;Integrated Security=true;TrustServerCertificate=true;Pooling=false;Application Name=DBSyncToolTests"
    $conn.Open()
    $cmd = $conn.CreateCommand(); $cmd.CommandText = "BEGIN TRAN; $Query"; [void]$cmd.ExecuteNonQuery()
    $cmd.CommandText = 'SELECT @@SPID'
    [pscustomobject]@{ Connection = $conn; SessionId = [int]$cmd.ExecuteScalar() }
}

function Close-TestTransaction {
    param([Parameter(Mandatory)]$Transaction, [switch]$Commit)
    try { $cmd = $Transaction.Connection.CreateCommand(); $cmd.CommandText = $(if ($Commit) { 'COMMIT' } else { 'ROLLBACK' }); [void]$cmd.ExecuteNonQuery() }
    finally { $Transaction.Connection.Dispose() }
}

function Wait-ForBlockedSession {
    # True as soon as another session waits for a lock of this transaction, false when the time is up.
    param([Parameter(Mandatory)]$Transaction, [int]$TimeoutSeconds = 60)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
        if ((Invoke-TestSql -Scalar -Query "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = $($Transaction.SessionId)") -gt 0) { return $true }
        Start-Sleep -Milliseconds 100
    }
    $false
}

# ---- configuration ----

function Set-TestConfig {
    # Writes Config\autotest.json. -Set overrides top-level properties (camelCase, as in the file);
    # -KeepSavedValues keeps the timestamps / MaxRecIds of the previous run.
    param([hashtable]$Set = @{}, [switch]$KeepSavedValues)
    $ctx = $script:Ctx
    $path = Join-Path $ctx.AppDir "Config\$($ctx.ConfigName).json"
    $secret = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($ctx.Password))
    $cfg = [ordered]@{
        configName = $ctx.ConfigName; alias = 'autotest'
        tier2Connection = [ordered]@{ serverDatabase = "$($ctx.Server)\$($ctx.Source)"; username = $ctx.Login; password = $secret; connectionTimeout = 15; commandTimeout = 600 }
        axDbConnection = [ordered]@{ serverDatabase = "$($ctx.Server)\$($ctx.Target)"; username = $ctx.Login; password = $secret; connectionTimeout = 15; commandTimeout = 0 }
        tablesToInclude = 'ZZ*'; tablesToExclude = ''; systemExcludedTables = "SQL*`r`nSys*"; showExcludedTables = $false; fieldsToExclude = ''
        defaultRecordCount = 1000000; strategyOverrides = ''; parallelWorkers = 4
        disableIndexesThreshold = 50000; truncateThresholdPercent = 40; truncateAllTables = $false
        tier2Timestamps = ''; axDBTimestamps = ''; maxTransferredRecIds = ''
        systemTables = 'ZZSYSTEMTABLE'; copySystemTables = $true; systemTables2 = ''; copySystemTables2 = $false; systemTables3 = ''; copySystemTables3 = $false
        postTransferSqlScripts = ''; executePostTransferAuto = $false; backupDatabaseEnabled = $false; backupPathPattern = ''
        powerShellScriptPath = ''; powerShellAutoExecute = $false; lastBackupPath = ''; executePostTransferActions = $false
    }
    if ($KeepSavedValues -and (Test-Path $path)) {
        $old = Get-Content $path -Raw | ConvertFrom-Json
        foreach ($p in 'tier2Timestamps', 'axDBTimestamps', 'maxTransferredRecIds') { $cfg[$p] = [string]$old.$p }
    }
    foreach ($key in $Set.Keys) { $cfg[$key] = $Set[$key] }
    New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
    $cfg | ConvertTo-Json -Depth 5 | Set-Content $path -Encoding utf8
}

function Get-TestConfig { Get-Content (Join-Path $script:Ctx.AppDir "Config\$($script:Ctx.ConfigName).json") -Raw | ConvertFrom-Json }

function Get-SavedValue {
    # The saved Tier2 timestamp / AxDB timestamp / MaxRecId of a table ('' when none).
    param([Parameter(Mandatory)][string]$Table, [ValidateSet('tier2Timestamps', 'axDBTimestamps', 'maxTransferredRecIds')][string]$Kind = 'tier2Timestamps')
    $line = ([string](Get-TestConfig).$Kind -split "`r?`n") | Where-Object { $_ -like "$Table,*" } | Select-Object -First 1
    if ($line) { ($line -split ',', 2)[1].Trim() } else { '' }
}

# ---- running the tool ----

function Invoke-Tool {
    # Runs the command-line mode. Returns ExitCode, Result (result.json), Log (run.log lines), Dir.
    param([Parameter(Mandatory)][string[]]$Arguments, [string]$Name = 'run', [switch]$NoConfig, [switch]$NoOut)
    $ctx = $script:Ctx; $ctx.RunNumber++
    $dir = Join-Path $ctx.OutDir ("{0:d3}_{1}" -f $ctx.RunNumber, ($Name -replace '[^A-Za-z0-9_-]', '_'))
    $all = @($Arguments)
    if (-not $NoConfig) { $all += @('--config', $ctx.ConfigName) }
    if (-not $NoOut) { $all += @('--out', $dir, '--quiet') }
    $console = & dotnet (Join-Path $ctx.AppDir 'DBSyncTool.dll') @all 2>&1
    $exit = $LASTEXITCODE
    $resultFile = Join-Path $dir 'result.json'; $logFile = Join-Path $dir 'run.log'
    [pscustomobject]@{
        ExitCode = $exit; Dir = $dir; Console = @($console | ForEach-Object { "$_" })
        Result = $(if (Test-Path $resultFile) { Get-Content $resultFile -Raw | ConvertFrom-Json } else { $null })
        Log = $(if (Test-Path $logFile) { @(Get-Content $logFile) } else { @() })
    }
}

function Start-ToolInBackground {
    # Starts a run without waiting (for tests that act while it is running). Returns the process and its folder.
    param([Parameter(Mandatory)][string[]]$Arguments, [string]$Name = 'run')
    $ctx = $script:Ctx; $ctx.RunNumber++
    $dir = Join-Path $ctx.OutDir ("{0:d3}_{1}" -f $ctx.RunNumber, ($Name -replace '[^A-Za-z0-9_-]', '_'))
    New-Item -ItemType Directory -Force $dir | Out-Null
    $all = @("`"$(Join-Path $ctx.AppDir 'DBSyncTool.dll')`"") + $Arguments + @('--config', $ctx.ConfigName, '--out', "`"$dir`"", '--quiet')
    $process = Start-Process dotnet -ArgumentList $all -NoNewWindow -PassThru
    [pscustomobject]@{ Process = $process; Dir = $dir }
}

function Complete-BackgroundTool {
    param([Parameter(Mandatory)]$Run, [int]$TimeoutSeconds = 300)
    if (-not $Run.Process.WaitForExit($TimeoutSeconds * 1000)) { try { $Run.Process.Kill() } catch { }; throw "The tool did not finish within $TimeoutSeconds s" }
    $resultFile = Join-Path $Run.Dir 'result.json'; $logFile = Join-Path $Run.Dir 'run.log'
    [pscustomobject]@{
        ExitCode = $Run.Process.ExitCode; Dir = $Run.Dir; Console = @()
        Result = $(if (Test-Path $resultFile) { Get-Content $resultFile -Raw | ConvertFrom-Json } else { $null })
        Log = $(if (Test-Path $logFile) { @(Get-Content $logFile) } else { @() })
    }
}

function Get-TableResult { param($Run, [string]$Table) $Run.Result.tables | Where-Object { $_.table -eq $Table } | Select-Object -First 1 }

# ---- assertions ----

function Assert-That {
    param([bool]$Condition, [Parameter(Mandatory)][string]$Message)
    if (-not $Condition) { throw "Assertion failed: $Message" }
}

function Assert-Equal {
    param($Expected, $Actual, [Parameter(Mandatory)][string]$What)
    if ("$Expected" -ne "$Actual") { throw "Assertion failed: $What - expected '$Expected', got '$Actual'" }
}

function Assert-LogContains {
    param($Run, [Parameter(Mandatory)][string]$Pattern, [string]$What)
    if (-not ($Run.Log | Select-String -Pattern $Pattern -Quiet)) { throw "Assertion failed: the log does not contain '$Pattern'$(if ($What) { " ($What)" })" }
}

function Compare-TestTable {
    # Exact comparison of one table between source and target: every column except the rowversion.
    # -SourceFilter restricts the source side (the set a partial or filtered copy must hold).
    param([Parameter(Mandatory)][string]$Table, [string]$SourceFilter = '', [string]$TargetFilter = '')
    $ctx = $script:Ctx
    $cols = (Invoke-TestSql -Database $ctx.Source -Query "SELECT name FROM sys.columns WHERE object_id = OBJECT_ID('$Table') AND system_type_id <> 189 AND name <> 'SYSROWVERSION' ORDER BY column_id" | ForEach-Object { "[$($_.name)]" }) -join ', '
    $src = "SELECT $cols FROM [$($ctx.Source)].dbo.[$Table]" + $(if ($SourceFilter) { " WHERE $SourceFilter" })
    $dst = "SELECT $cols FROM [$($ctx.Target)].dbo.[$Table]" + $(if ($TargetFilter) { " WHERE $TargetFilter" })
    # Every table has a unique key, so with equal row counts one direction is enough: if each source row is in
    # the target, there is no room for another one. The other direction is only read for the failure message.
    $r = (Invoke-TestSql -Query "SELECT (SELECT COUNT(*) FROM ($src) s) AS src_rows, (SELECT COUNT(*) FROM ($dst) d) AS dst_rows, (SELECT COUNT(*) FROM ($src EXCEPT $dst) a) AS only_src, 0 AS only_dst")[0]
    if ($r.only_src -ne 0 -or $r.src_rows -ne $r.dst_rows) { $r.only_dst = Invoke-TestSql -Scalar -Query "SELECT COUNT(*) FROM ($dst EXCEPT $src) b" }
    [pscustomobject]@{ Table = $Table; SourceRows = $r.src_rows; TargetRows = $r.dst_rows; OnlyInSource = $r.only_src; OnlyInTarget = $r.only_dst
        Equal = ($r.only_src -eq 0 -and $r.only_dst -eq 0 -and $r.src_rows -eq $r.dst_rows) }
}

function Assert-Synced {
    # The target table(s) must hold exactly the source rows.
    param([string[]]$Tables = @('ZZLARGE', 'ZZNOROWVER', 'ZZCOLSTORE', 'ZZCHANGETRACK', 'ZZFKPARENT', 'ZZSMALL', 'ZZSYSTEMTABLE'), [string]$SourceFilter = '')
    foreach ($t in $Tables) {
        $c = Compare-TestTable -Table $t -SourceFilter $SourceFilter
        if (-not $c.Equal) { throw "Assertion failed: $t differs - source $($c.SourceRows) rows, target $($c.TargetRows) rows, only in source $($c.OnlyInSource), only in target $($c.OnlyInTarget)" }
    }
}

function Get-TargetLeftovers {
    # Things a copy must never leave behind: disabled triggers / indexes, untrusted foreign keys, markers.
    Invoke-TestSql -Database $script:Ctx.Target -Query @"
SELECT 'disabled trigger' AS kind, OBJECT_NAME(parent_id) + '.' + name AS name FROM sys.triggers WHERE is_disabled = 1 AND parent_class = 1
UNION ALL SELECT 'disabled index', OBJECT_NAME(object_id) + '.' + name FROM sys.indexes WHERE is_disabled = 1
UNION ALL SELECT 'disabled or untrusted foreign key', OBJECT_NAME(parent_object_id) + '.' + name FROM sys.foreign_keys WHERE is_disabled = 1 OR is_not_trusted = 1
UNION ALL SELECT 'marker left on index', OBJECT_NAME(ep.major_id) + '.' + i.name FROM sys.extended_properties ep JOIN sys.indexes i ON i.object_id = ep.major_id AND i.index_id = ep.minor_id WHERE ep.class = 7 AND ep.name = N'DBSyncTool_DisabledForLoad'
"@
}

function Assert-Clean {
    $left = @(Get-TargetLeftovers)
    if ($left.Count -gt 0) { throw "Assertion failed: left behind in the target - $(($left | ForEach-Object { "$($_.kind): $($_.name)" }) -join '; ')" }
}

function Assert-RunOk {
    # A run that must have copied everything: exit code 0, target equals source, nothing left behind.
    param($Run, [string[]]$Tables)
    Assert-Equal 0 $Run.ExitCode "exit code (message: $($Run.Result.message); failed: $(($Run.Result.failedTables | ForEach-Object { "$($_.table): $($_.error)" }) -join ' | '))"
    if ($Tables) { Assert-Synced -Tables $Tables } else { Assert-Synced }
    Assert-Clean
}

function Wait-ForTargetRows {
    # Blocks until the target table has at least -Min rows (after it was first seen below -BelowFirst), or the time is up.
    param([string]$Table, [long]$Min, [long]$BelowFirst = -1, [int]$TimeoutSeconds = 60)
    $sw = [Diagnostics.Stopwatch]::StartNew(); $armed = ($BelowFirst -lt 0)
    $q = "SELECT ISNULL(SUM(row_count), 0) FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID('dbo.$Table') AND index_id IN (0, 1)"
    while ($sw.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
        $rows = [long](Invoke-TestSql -Database $script:Ctx.Target -Query $q -Scalar)
        if (-not $armed) { if ($rows -lt $BelowFirst) { $armed = $true } }
        elseif ($rows -ge $Min) { return $rows }
        Start-Sleep -Milliseconds 10
    }
    -1
}

Export-ModuleMember -Function *
