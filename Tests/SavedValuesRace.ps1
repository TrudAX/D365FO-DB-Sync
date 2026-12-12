<#
.SYNOPSIS
    Stress test of the saved-values classes (TimestampManager, MaxRecIdManager), no database needed.

.DESCRIPTION
    Ten threads do what the copy workers do when a table is finished: set the table's saved
    values, then write all saved values to the configuration. Tables keep being added and
    removed, as on a first copy. Prints one line that starts with PASS or FAIL.
    Called by Run-Tests.ps1 in a child process (the program's assembly is loaded here).

.EXAMPLE
    pwsh -NoProfile -File Tests\SavedValuesRace.ps1 -Dll .\publish\DBSyncTool.dll -Seconds 10
#>
param(
    [Parameter(Mandatory)][string]$Dll,
    [int]$Seconds = 10
)
$ErrorActionPreference = 'Stop'
Add-Type -Path $Dll
$code = @'
using System;
using System.Threading;
using System.Threading.Tasks;
using DBSyncTool.Helpers;
using DBSyncTool.Models;

public static class SavedValuesRace
{
    private const int Workers = 10;
    private const int TablesPerWorker = 200;

    public static string Run(int seconds)
    {
        var timestamps = new TimestampManager();
        var maxRecIds = new MaxRecIdManager();
        var config = new AppConfiguration();
        DateTime stop = DateTime.UtcNow.AddSeconds(seconds);
        long saves = 0;
        string error = null;
        var value = new byte[] { 0, 0, 0, 0, 1, 2, 3, 4 };

        Parallel.For(0, Workers, new ParallelOptions { MaxDegreeOfParallelism = Workers }, worker =>
        {
            int n = 0;
            while ((DateTime.UtcNow < stop || n < TablesPerWorker) && error == null)
            {
                try
                {
                    // keep a realistic number of tables (10 x 200): drop this worker's oldest one
                    if (n >= TablesPerWorker)
                    {
                        timestamps.ClearTable("T" + worker + "_" + (n - TablesPerWorker));
                        maxRecIds.ClearTable("T" + worker + "_" + (n - TablesPerWorker));
                    }

                    // a table without saved values so far: a new entry, as on a first copy.
                    // Every change is followed by this worker's own save, as in the program.
                    string table = "T" + worker + "_" + n;
                    timestamps.SetTimestamps(table, value, value);
                    timestamps.SaveToConfig(config);
                    maxRecIds.SetMaxRecId(table, n);
                    maxRecIds.SaveToConfig(config);
                    Interlocked.Add(ref saves, 2);
                    n++;
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref error, ex.GetType().Name + ": " + ex.Message, null);
                }
            }
        });

        if (error != null)
            return "FAIL | saves: " + saves + " | " + error;

        // The text written by the workers' own last saves must hold every table that still has
        // values - without another save after the workers have finished.
        int expected = Workers * TablesPerWorker;
        int tier2 = Count(config.Tier2Timestamps), axdb = Count(config.AxDBTimestamps), recIds = Count(config.MaxTransferredRecIds);
        bool complete = tier2 == expected && axdb == expected && recIds == expected;
        return (complete ? "PASS" : "FAIL") + " | saves: " + saves + " | saved entries: tier2=" + tier2 + " axdb=" + axdb +
               " maxRecId=" + recIds + " (expected " + expected + " each)";
    }

    private static int Count(string text)
    {
        return string.IsNullOrEmpty(text) ? 0 : text.Split('\n').Length;
    }
}
'@
Add-Type -TypeDefinition $code -ReferencedAssemblies $Dll, 'System.Threading.Tasks.Parallel', 'System.Collections.Concurrent', 'System.Runtime', 'System.Threading'
[SavedValuesRace]::Run($Seconds)
