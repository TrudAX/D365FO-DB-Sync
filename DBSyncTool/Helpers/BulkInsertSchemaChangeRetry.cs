namespace DBSyncTool.Helpers
{
    /// <summary>
    /// A bulk insert into AxDB can fail when something else changes the target table's metadata
    /// while the INSERT BULK is running: "Insert bulk failed due to a schema change of the target
    /// table." (error 4891) or "INSERT BULK statement does not support recompile.". On D365 unified
    /// developer environments (UDE) this happens on large loads, most likely from the platform's
    /// automatic maintenance (DAMS) working on the table's statistics/indexes; the failure is not
    /// caused by the data, so re-running the same table usually succeeds.
    ///
    /// Such a table is retried on its own (same route, which re-fetches and, for TRUNCATE/STREAM,
    /// empties the table first) instead of failing it - which would make the auto-stop cancel
    /// every other running table. Pure, so the decision can be tested without a database.
    /// </summary>
    public static class BulkInsertSchemaChangeRetry
    {
        /// <summary>Retries per table after the first failed attempt.</summary>
        public const int MaxRetries = 3;

        /// <summary>
        /// STREAM route with a chunked Tier2 reader: resumes of the AxDB bulk insert after the
        /// last committed RecId (no TRUNCATE, indexes stay disabled) before the table fails and
        /// the whole-table retry above applies. Cheap, so more of them than whole-table retries.
        /// </summary>
        public const int MaxResumes = 10;

        /// <summary>Wait before retry 1, 2, 3 (seconds).</summary>
        public static readonly IReadOnlyList<int> DelaysSeconds = new[] { 15, 30, 60 };

        private static readonly string[] MessagePatterns =
        {
            "schema change of the target table",           // 4891
            "insert bulk statement does not support recompile",
        };

        /// <summary>True when <paramref name="message"/> is one of the bulk-insert schema-change errors.</summary>
        public static bool IsSchemaChangeError(string? message) =>
            !string.IsNullOrEmpty(message) &&
            MessagePatterns.Any(p => message.Contains(p, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// True when a table that just failed with <paramref name="error"/> should be retried:
        /// it is a schema-change error, the run is not being cancelled, and fewer than
        /// <see cref="MaxRetries"/> retries were made (<paramref name="retriesDone"/>).
        /// </summary>
        public static bool ShouldRetry(bool failed, string? error, int retriesDone, bool cancellationRequested) =>
            failed && !cancellationRequested && retriesDone < MaxRetries && IsSchemaChangeError(error);

        /// <summary>Delay before retry/resume number <paramref name="retryNumber"/> (1-based; 60 s from the third on).</summary>
        public static int DelayFor(int retryNumber) =>
            DelaysSeconds[Math.Clamp(retryNumber, 1, DelaysSeconds.Count) - 1];
    }
}
