# D365FO Database Sync Tool

A WinForms .NET 9 application for synchronizing data from Dynamics 365 Finance & Operations Azure SQL Database (Tier2) to local SQL Server (AxDB).

## Overview

This tool helps developers synchronize data from D365FO cloud environments to their local development databases, making it easier to test with production-like data.

The main idea: make the last X records (ordered by RecId) the same between Tier2 and AxDB, ensuring your local environment has the most recent data from Tier2.

![Main dialog](Assets/MainDialog.png)

![Connections](Assets/MainDialogConnection.png)

![Post transfer scripts](Assets/MainDialogPostTransfer.png)

## Usage

### Step 1: Save Current AxDB

Before copying data, create a backup or snapshot of your current AxDB for safety:

**Option A: Create Database Snapshot (recommended for quick rollback)**
```sql
-- Create snapshot
CREATE DATABASE AxDB_MyReserveCase ON
( NAME = AxDB, FILENAME = 'E:\MSSQL_BACKUP\AxDB_MyReserveCase.ss' )
AS SNAPSHOT OF AxDB;

-- Restore from snapshot (if needed)
ALTER DATABASE AxDB SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
RESTORE DATABASE AxDB FROM DATABASE_SNAPSHOT = 'AxDB_MyReserveCase';
ALTER DATABASE AxDB SET MULTI_USER;
```

**Option B: Traditional Backup**
```sql
BACKUP DATABASE AxDB TO DISK = 'E:\MSSQL_BACKUP\AxDB_Backup.bak';
```

### Step 2: Get Tier2 Connection

Two steps required to access Tier2 database:

**Step 2.1: Whitelist Your IP Address**
1. Go to LCS environment page
2. Click **Maintain** → **Enable access**
3. Enter your IP address in the dialog

**Step 2.2: Get Database Credentials**
1. In Environment page, go to **Database accounts** section
2. Choose **Reason for access** = "AX troubleshooting (read-only to AX)"
3. Click **Request access**
4. Copy database server and user credentials

**Note:** You can avoid Step 2.2 by creating a permanent read-only user in Tier2:
```sql
CREATE USER [SyncDBReader] WITH PASSWORD = 'YOUR_SECURE_PASSWORD_HERE';
EXEC sp_addrolemember N'db_datareader', N'SyncDBReader';
GRANT VIEW DATABASE PERFORMANCE STATE TO [SyncDBReader];

-- and firewall 
exec sp_set_database_firewall_rule N'SyncDBReader', '<yourIP>', '<yourIP>'
```

**Unified environments (managed in the Power Platform admin center): Request JIT in the tool**

For a unified sandbox (Tier2 source) or unified developer environment (UDE, e.g. an AxDB target in Azure SQL) there is no LCS page. Instead of Visual Studio's **Tools → SQL Credentials for Dynamics 365 FinOps...** you can request the just-in-time credentials directly on the **Connection** tab:
1. Enter the environment's **Environment URL**: the Dataverse URL from Power Platform admin center → Environments → environment, e.g. `https://myenv.crm4.dynamics.com` (not the `...operations.dynamics.com` URL)
2. Click **Request JIT** next to it. The first request of a session opens the browser for the Microsoft Entra sign-in; you need the **System administrator** role in the environment
3. The tool detects this machine's public IPv4 address (via `api.ipify.org`), requests the credentials for it (Tier2: **Reader**, AxDB: **Writer**), fills in **Server\Database**, **Username** and **Password** and waits until a test login works (up to 3 minutes)
4. The remaining validity is shown next to the **Config** dropdown on every tab (e.g. `JIT  AxDB: 11h 51m left (until 00:46)`) and next to the button: orange below 60 minutes, red below 15 minutes / expired, with a warning in the log. Request new credentials before starting a long run when little time is left: **Process Tables**, **Run All** and **Retry Failed** ask for confirmation when less than 60 minutes are left, and every operation asks when the credentials already expired

Notes: a new request invalidates your previous JIT credentials for that environment (also those used in SSMS or Visual Studio). The button is disabled while an operation runs. The Environment URL and the new credentials are saved to the configuration right away, and the next Process Tables / Retry Failed reconnects both Tier2 and AxDB with them (no new Discover Tables needed). Not available for LCS-managed environments. The tool calls the same Dataverse action as Visual Studio (`msprov_getfinopssqljitaccessasync`), which Microsoft does not document as a public API.

### Step 3: Create Local Database User

Create a user with db_owner role on your local SQL Server:
```sql
CREATE LOGIN [SyncDBReaderLocal] WITH PASSWORD = 'YourPassword';
USE AxDB;
CREATE USER [SyncDBReaderLocal] FOR LOGIN [SyncDBReaderLocal];
EXEC sp_addrolemember 'db_owner', [SyncDBReaderLocal];
```

### Step 4: Configure Application

1. **Enter Connection Details** (Connection tab):
   - Tier2: Server address, database name, username, password from Step 2
   - AxDB: localhost\AxDB, username, password from Step 3
   - Unified environments: Environment URL + **Request JIT** fills in the credentials (see Step 2)

2. **Set Tables and Strategies** (Tables tab):

**Sample Tables to Exclude:**
```
Sys*
Batch*
*Staging
EVENTCUD
SALESCONFIRMHEADERTMP
FPREPORTCOLUMNLOG
EVENTINBO*
BUSINESSEVENTSCOMMITLOG
LAC*
DOCUHISTORY
LICENSING*
DMF*
UNITOFMEASURECONVERSIONCACHE
SECURITY*
USERSEC*
USERDATAAREAFILTER
RETAILTAB*
*ARCHIVE
SRSREPORTQUERY
BUSINESSEVENTSEXCEPTIONLOG
SALESLINEDELETE
SALESTABLEDELETE
WHSWORKUSERSESSIONLOG
SMMTRANSLOG
INVENTCLOSINGLOG
WHSWORKUSERSESSIONSTATE
WHSWORKUSERSESSION
INVENTSUMDELTADIM
INVENTSUMDELTA
COSTOBJECTSTATEMENTCACHE
```

**Copy Strategy Examples:**
```
InventDim|sql: SELECT * FROM InventDim WHERE RecId IN (SELECT RecId FROM (SELECT RecId FROM InventDim WHERE LICENSEPLATEID = '' AND PARTITION = 5637144576 AND DATAAREAID = 'USMF' UNION SELECT RecId FROM (SELECT TOP 50000 RecId FROM InventDim ORDER BY RecId DESC) t UNION SELECT d.RecId FROM InventDim d JOIN InventSum s ON s.INVENTDIMID = d.INVENTDIMID AND s.DATAAREAID = d.DATAAREAID AND s.PARTITION = d.PARTITION WHERE s.CLOSED = 0 AND s.CLOSEDQTY = 0) u) AND @sysRowVersionFilter ORDER BY RecId DESC
InventSum|sql: SELECT * FROM InventSum WHERE Closed = 0 AND @sysRowVersionFilter ORDER BY RecId DESC
ECORESPRODUCTIMAGE|1000
WHSCONTAINERTABLE|50000
WHSINVENTRESERVE|sql: SELECT * FROM WHSINVENTRESERVE WHERE ((HIERARCHYLEVEL = 1 AND AVAILPHYSICAL <> 0) OR MODIFIEDDATETIME > DATEADD(DAY, -93, GETUTCDATE())) AND PARTITION = 5637144576 AND DATAAREAID = 'USMF' AND @sysRowVersionFilter ORDER BY RecId DESC
```

The last `UNION` in the InventDim example also copies the dimensions of open on-hand records (InventSum), so on-hand stock on older license plates stays visible in AxDB.

**Records to Copy:** `100000` (default record count for RecId strategy)

### Step 5: Discover Tables

1. Click **Discover Tables**
2. The system will query Tier2 and display ~data to copy
3. Click **Copy to Clipboard** to export table list to Excel
4. Review tables with large **Est Size(MB)** values
5. Check all tables that exceed **Records to Copy** threshold

By default, the system matches the last X records between AxDB and Tier2. For some tables, you may need more complex logic using SQL strategies.

### Step 6: Process Tables

1. Click **Process Tables** to start copying all discovered tables
2. The system will copy all tables to AxDB using parallel workers
3. Monitor progress in the log window
4. If a table fails, use **Process Selected** (right-click menu) to retry just that table

**Tips:**
- First run may take longer as it performs delta comparison
- Subsequent runs use INCREMENTAL mode optimization (much faster)
- Tables are processed in parallel (default: 10 workers, configurable)
- **Auto retry failed** (Other Settings) re-runs **Process Tables** automatically when a run ends with failed tables (at most 3 times, stops when a retry makes no progress, never after **Stop**)

### Step 7: Post-Transfer Actions (Optional)

The **Post-Transfer Actions** tab lets you configure actions that run automatically after a successful transfer. Actions execute in chain: SQL Scripts → Database Backup → PowerShell Script.

**SQL Scripts:**
1. Enter SQL commands (one per line, lines starting with `--` are skipped as comments)
2. Check **Execute automatically after successful transfer** to run on every sync
3. Or click **Execute** button to run manually

**Database Backup:**
1. Enter backup path pattern using `[format]` for date-time tokens (e.g., `J:\MSSQL_BACKUP\AxDB_[yyyy_MM_dd_HHmm].bak`)
2. Check **Execute automatically** to run after successful SQL scripts
3. Progress is polled in real-time via SQL Server DMVs

**PowerShell Script:**
1. Specify path to a `.ps1` script (use **...** button to browse)
2. The script receives `-BackupFilePath` parameter with the resolved backup path
3. Check **Execute automatically after successful backup** for auto-execution
4. Click **?** button to copy a sample script template to clipboard

**Example PowerShell script** (upload backup to Azure Blob):
```powershell
param(
    [Parameter(Mandatory=$true)]
    [string]$BackupFilePath
)
Write-Host "Uploading $BackupFilePath..."
# Copy-Item -Path $BackupFilePath -Destination "\\server\share\backups\" -Force
```

## Running without the window (command line)

Started with arguments, the tool runs one command without a window and without prompts, writes its
log and a result file, and exits with a result code. This is how a script, a scheduled task or an AI
agent runs a configuration and reads the outcome. Started without arguments, the window opens as always.

```powershell
dotnet DBSyncTool.dll run --config MyConfig
```

`dotnet DBSyncTool.dll ...` is a console program: it waits, prints the log and sets the exit code.
`DBSyncTool.exe ...` does the same, but it is a windowed program, so start it with
`Start-Process -Wait -PassThru` or pipe its output. Both use the `Config` folder next to the
program, i.e. the same configurations as the window.

| Command | |
|---|---|
| `run` | Discover Tables + Process Tables (the **Run All** button) |
| `discover` | Discover Tables only: lists what would be copied, changes nothing |
| `get-sql` | Discover, then write the **Get SQL** preview of each table to `<out>\sql` |
| `rebuild-indexes` | Rebuild the indexes an interrupted load of this tool left disabled |
| `clear-saved` | Clear saved values (timestamps / MaxRecId) of `--tables`, or of `--all` tables |
| `list-configs` | List the configurations |
| `ui-snapshot` | Render the window, one PNG per tab, without showing it (to check a layout change) |
| `help`, `version` | |

| Option | |
|---|---|
| `--config <name>` | Configuration to use, as named in the Config dropdown |
| `--tables <A,B,...>` | Only these tables: replaces **Tables to Copy** for this run (wildcards allowed), not saved |
| `--failed-from <result.json>` | `run`: process only the tables an earlier run left unfinished |
| `--retry-failed <n>` | `run`: when tables fail, run Process Tables again up to n times; finished tables are not copied again |
| `--max-failures <n>` | `run`: keep going past failed tables and stop only at n failures (default 1: the first failure stops the run, as in the window) |
| `--post-actions` | `run`: after a run without failed tables, execute the post-transfer actions enabled in the configuration. **Without this option they are never executed.** |
| `--workers <n>` | Parallel workers for this run, not saved |
| `--no-save` | Do not write saved values back to the configuration file |
| `--out <dir>` | Output folder (default `Logs\<config>_<yyyyMMdd_HHmmss>` next to the program) |
| `--quiet` | Nothing on the console; the log file is still written |

**Output folder**

| File | |
|---|---|
| `run.log` | The full log, the same lines the window shows |
| `result.json` | Outcome, exit code, totals, and one entry per table: status, strategy, route taken, row counts, timings, error. Failed tables also carry their own log lines. |
| `progress.json` | Rewritten every few seconds during a run: phase, counts, tables in progress |
| `stop` | Create a file with this name to stop the run cleanly, like the **Stop** button |

**Exit codes**

| Code | Meaning |
|---|---|
| 0 | Success |
| 1 | Finished, but tables failed or were not processed (see `failedTables` in `result.json`) |
| 2 | Bad arguments or invalid configuration |
| 3 | Blocked: indexes left disabled by an earlier load; run `rebuild-indexes` first |
| 4 | The operation itself failed (connection, SQL error) |
| 5 | The copy succeeded, a post-transfer action failed |
| 130 | Stopped (Ctrl+C or the stop file) |

**Typical unattended run**

```powershell
dotnet DBSyncTool.dll run --config MyConfig --max-failures 20 --retry-failed 2 --out C:\Temp\sync
# exit code 1: look at failedTables in C:\Temp\sync\result.json, fix the cause, then finish the rest:
dotnet DBSyncTool.dll run --config MyConfig --failed-from C:\Temp\sync\result.json
```

Saved values (timestamps, MaxRecIds) are written to the configuration after every table, as in the
window. Do not run a configuration from the command line while the same configuration is open and
running in the window.

## Features

### Core Functionality
- **Selective Table Copying**: Use patterns to include/exclude tables (e.g., `CUST*`, `Sys*`)
- **Simplified Copy Strategies**:
  - **RecId Strategy**: Copy top N records by RecId DESC (e.g., `CUSTTABLE|5000`)
  - **SQL Strategy**: Custom SQL queries with placeholders (e.g., `CUSTTABLE|sql:SELECT * FROM CUSTTABLE WHERE DATAAREAID='USMF'`)
  - **Truncate Option**: Force TRUNCATE before insert with `-truncate` flag, or exempt a table from the global **Force truncate mode** with `-notruncate`
- **SysRowVersion Optimization**: Intelligent change detection for incremental sync
  - **INCREMENTAL Mode**: Only sync changed records when changes < 40% threshold
  - **TRUNCATE Mode**: Full table refresh when changes > 40% threshold
  - **Timestamp Tracking**: Automatic persistence of sync state for future optimizations
- **Smart Field Mapping**: Automatically maps common fields between source and destination
- **Parallel Execution**: Configurable parallel workers (1-50) for concurrent table processing
- **Streaming for Large Tables**: A table with 50,000+ rows or 100+ MB to copy whose AxDB content is replaced by the fetched rows anyway (the first copy of a whole table, `-truncate` / Force truncate mode, System tables; a table that was copied before keeps the normal route, which writes only the changed rows) is streamed from Tier2 straight into AxDB (TRUNCATE + SqlBulkCopy from a data reader) instead of being loaded into memory, so memory stays flat even with several parallel workers on multi-GB tables. Tier2 is read in short RecId chunks of 200,000 rows; when Azure drops the connection or kills the session, the copy waits and resumes after the last copied RecId (up to 5 times per table) instead of starting the table over. Like the in-memory TRUNCATE-mode load, the AxDB table's nonclustered indexes (except those a foreign key needs) are disabled during the load and rebuilt afterwards when the table has at least **Disable indexes over N records** rows — also after an error or Stop; a unique index that finds duplicates is reported with the SQL to fix it. Each index the tool disables is marked with the extended property `DBSyncTool_DisabledForLoad` until it is rebuilt, so an interrupted run is finished by the next one, while indexes that D365 itself keeps disabled (switched-off configuration keys) are never touched. A rebuilt index keeps its ROW or PAGE compression. Shown as `STREAM` in the Strategy column and in **Get SQL**. Like every bulk insert it is not transactional: a table that finally fails is left partly filled and is truncated again on retry
- **Columnstore Guard** (not needed and not applied on SQL Server 2022 or later, the supported versions; still applied when the target is Azure SQL or an older, unsupported SQL Server): works around a SQL Server 2019 bug: a bulk insert into a table that has a nonclustered columnstore index *and* a nonclustered index on `SYSROWVERSION` (D365 creates both, e.g. on GENERALJOURNALACCOUNTENTRY, CUSTINVOICETRANS, the RETAILTRANSACTION* tables) fails with error 3624 and a stack dump, and the session is killed. Before every bulk insert into such a table the columnstore index is disabled and rebuilt afterwards (a few seconds for 500,000 rows), in every outcome. It is marked with the extended property `DBSyncTool_DisabledForLoad` while it is disabled, so the pre-run check and **Rebuild Indexes** cover it like the indexes of the in-memory TRUNCATE-mode load; in INCREMENTAL mode it runs inside the table's transaction, so a rollback re-enables it by itself
- **Auto Retry Failed**: optional bounded re-run of **Process Tables** after a run with failed tables (failed and not-yet-started tables only; already inserted tables are not copied again)
- **Delta Comparison**: Smart comparison using RECVERSION + datetime fields to skip unchanged records
  - **Comparison first**: a table that was copied before (10,000+ rows or 10+ MB) is compared on those few columns *before* its rows are fetched, and only the changed and new rows are then read from Tier2 in full. Tables without SysRowVersion never reach the incremental mode and were fetched completely on every run just to be found unchanged; this removes most of that transfer and of the memory it needed. Above the truncate threshold the table is fetched and reloaded in full as before
- **Post-Transfer Actions**: Configurable chain of actions after successful sync:
  - **SQL Scripts**: Run custom SQL commands (e.g., cleanup, index rebuild)
  - **Database Backup**: Automated backup with date-time tokens in path and real-time progress
  - **PowerShell Script**: Run a .ps1 script with backup file path as parameter (e.g., upload to blob storage)

### Strategy Syntax

**Format:**
```
TableName|RecordCount|sql:CustomQuery -truncate|-notruncate
```

**Examples:**
```
CUSTTABLE                    # RecId: default count
SALESLINE|10000              # RecId: top 10000
INVENTTRANS|sql:SELECT * FROM INVENTTRANS WHERE DATAAREAID='USMF' ORDER BY RecId DESC
CUSTTRANS|5000|sql:SELECT TOP (@recordCount) * FROM CUSTTRANS WHERE BLOCKED=0 ORDER BY RecId DESC
VENDTABLE|5000 -truncate     # Force truncate
INVENTTRANS|50000 -notruncate  # Ignore the "Force truncate mode" checkbox for this table
```

**SQL Placeholders:**
- `*` - Replaced with actual field list (only common fields between Tier2 and AxDB)
- `@recordCount` - Replaced with record count (default or explicitly specified)
- `@sysRowVersionFilter` - Replaced with `SysRowVersion >= @Threshold AND RecId >= @MinRecId`
  - **Required for SQL strategies to enable INCREMENTAL mode optimization**
  - Without this placeholder, SQL strategies fall back to standard mode

### SysRowVersion Optimization

For tables with `SysRowVersion` column:

**First Run:**
- Standard mode with delta comparison
- Saves Tier2 and AxDB timestamps after successful sync
- Smart TRUNCATE detection: auto-enables TRUNCATE if AxDB has excess records (> 40%)

**Subsequent Runs:**
- **Control Query**: Fetches only RecId + SysRowVersion (~1KB per 1000 records vs ~100MB for full data)
- **Change Detection**: Compares timestamps to calculate change percentage
- **Mode Selection**:
  - **INCREMENTAL Mode** (changes < 40%): 3-step incremental delete + selective insert
  - **TRUNCATE Mode** (changes ≥ 40%): Full table refresh

**Benefits:**
- 99%+ reduction in data transfer when no changes detected
- 20x+ faster sync for tables with minimal changes
- Automatic fallback to full refresh when needed
- Timestamps auto-saved after each table (crash-safe)

## Requirements

- Windows OS
- .NET 9.0 Runtime
- SQL Server 2022 or later (for local AxDB). Older versions are not supported.
- Access to D365FO Azure SQL Database (Tier2)

## Performance

*Actual results vary based on network, table structure, and data complexity*

Typical timings for 100k records:
- Initial synchronization: 4h
- Subsequent synchronization: 20-30 min

### Real-world example: last 500,000 rows of every table

Measured on 1 / 2 Nov 2026 with the classic setup of this tool: copy the newest 500,000 rows of every table (master data tables completely, plus the latest transactions) once with **Force truncate mode**, then keep the database current with incremental runs. Local dev VM: 32 GB RAM, SQL Server 2019 Developer, `max server memory` 8 GB, `DELAYED_DURABILITY = FORCED` during the runs; 6 parallel workers, the sample **Tables to Exclude** list from Step 4, no Copy strategy lines.

| Run | Settings | Tables | Rows | Duration |
|---|---|---|---|---|
| A: full copy | Records to copy 500,000 · Force truncate mode | 1,773, 0 failed | 183.7 million (Tier2: 2.46 TB in these tables) | **2 h 44 min** |
| A2: incremental run right after A | Force truncate mode off | 1,771, 0 failed | 680,334 modified rows copied; 378 tables without changes, 272 incremental, 5 truncated; 33.2M fetched rows found unchanged by the delta comparison | **9 min 52 s** |
| B: full copy like A, but indexes kept enabled during the STREAM load | (test build) | 1,771, 0 failed | 183.7 million | **7 h 34 min** |

51 tables (24.1M rows, 1,032 nonclustered indexes) took the STREAM route. Summed per table (they run in parallel):

| | A: indexes disabled, rebuilt afterwards | B: indexes enabled during the load |
|---|---|---|
| 51 STREAM tables | 133 min load + 102 min index rebuild = **235 min** | **1,668 min** (7.1×) |
| the other 1,720 tables (in memory) | 747 min | 1,055 min (slower because the disk was busy with the STREAM tables) |

| Table | Nonclustered indexes | A: load + rebuild | B: indexes enabled | Faster |
|---|---:|---:|---:|---:|
| SALESLINE | 83 | 28 min (8.4 + 19.8) | 4 h 19 min | 9.2× |
| WHSWORKLINE | 51 | 8.2 min (1.5 + 6.7) | 2 h 26 min | 17.8× |
| WHSWORKTABLE | 42 | 5.2 min (3.0 + 2.2) | 2 h 12 min | 25.1× |
| SALESTABLE | 67 | 11.2 min (4.9 + 6.3) | 2 h 16 min | 12.1× |
| CUSTTRANS | 23 | 6.0 min (3.7 + 2.3) | 70 min | 11.6× |
| INVENTTABLE | 36 | 4.9 min (3.6 + 1.2) | 44 min | 9.0× |
| INVENTTRANS | 30 | 4.3 min (1.1 + 3.2) | 30 min | 7.0× |
| INVENTDIM | 29 | 4.3 min (0.6 + 3.7) | 26 min | 6.0× |
| JOURNALERROR | 3 | 3.8 min (3.4 + 0.4) | 5.6 min | 1.5× |

Even at 500,000 rows the index rebuild pays off: in 12 of the 51 tables the rebuild took longer than the load, but loading with the indexes enabled took 6–25× as long for index-heavy tables; tables with very few indexes gain least (1.1–1.5×).

The first attempt of run A stopped after 2 minutes with error 3624 on GENERALJOURNALACCOUNTENTRY — the SQL Server bug described under **Columnstore Guard**. Runs A, A2 and B were made with the 11 affected columnstore indexes disabled by hand; the guard now does this automatically (verified afterwards on the affected tables with Force truncate mode and in INCREMENTAL mode: 0 failed, each columnstore index rebuilt in 2–10 s).

**What limits the speed on a dev VM: the local disk, not Tier2.**
- **Index maintenance**: loading into a table with dozens of enabled nonclustered indexes is what makes large loads slow (see run B); disabling them for the load and rebuilding once afterwards is the biggest single gain.
- **SQL Server memory**: with `max server memory` = 4 GB most inserts waited on page reads (`PAGEIOLATCH`); 8–12 GB on a 32 GB VM helps noticeably.
- **Log flushes**: every batch commit waits on the transaction log (`WRITELOG`). `ALTER DATABASE AxDB SET DELAYED_DURABILITY = FORCED` for the duration of the copy made the inserts about 4–5× faster. Set it back to `DISABLED` afterwards.
- **Parallel workers**: with streaming, 6 workers are safe on a 32 GB VM.
- Pause Windows Update for the duration of a long run — a restart of SQL Server in the middle of the copy fails the tables that were running (**Auto retry failed** or **Process Tables** copies them again).

## Automated tests

`Tests\Run-Tests.ps1` tests the copy logic end to end without a Tier2 environment: it creates two small
databases on the local SQL Server, runs the tool in its command-line mode through every copy route and
compares source and target row by row. It needs PowerShell 7, the .NET SDK, `sqlcmd` and a local SQL
Server where you are sysadmin, takes a few minutes and touches nothing but its own two databases.

```powershell
pwsh Tests\Run-Tests.ps1
```

Exit code 0 means every test passed. See [Tests/README.md](Tests/README.md).

## Notes

- Configuration files stored in `Config/` directory (gitignored)
- Passwords obfuscated (not encrypted) using Base64
- Last used configuration tracked in `Config/.lastconfig`
- Timestamps auto-saved after each table completion
- Ensure proper database permissions before running
- Large tables may take significant time on first run (subsequent runs optimized)
- SQL queries in SQL strategy are passed directly to SQL Server - ensure proper formatting
- System Excluded Tables are combined with user-defined exclusions during execution
- For best performance, use parallel workers = number of CPU cores (default: 10, can be 20-30)
- Optimization threshold configurable per environment (default: 40%)
