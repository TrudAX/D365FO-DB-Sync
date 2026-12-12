using System.Collections.Concurrent;
using DBSyncTool.Models;

namespace DBSyncTool.Helpers
{
    /// <summary>
    /// Manages timestamp storage for SysRowVersion optimization.
    ///
    /// Every worker calls SetTimestamps + SaveToConfig when its table is done, so several
    /// threads are in here at the same time. All changes and the save run under one lock:
    ///  - a save always contains both values of a table (never the Tier2 one without the
    ///    AxDB one), and everything that was set before it started
    ///  - a save that started earlier cannot write its older text over a newer one
    /// </summary>
    public class TimestampManager
    {
        private readonly object _sync = new();
        private ConcurrentDictionary<string, byte[]> _tier2Timestamps = new(StringComparer.OrdinalIgnoreCase);
        private ConcurrentDictionary<string, byte[]> _axdbTimestamps = new(StringComparer.OrdinalIgnoreCase);

        public void LoadFromConfig(AppConfiguration config)
        {
            lock (_sync)
            {
                _tier2Timestamps = new ConcurrentDictionary<string, byte[]>(ParseTimestampText(config.Tier2Timestamps), StringComparer.OrdinalIgnoreCase);
                _axdbTimestamps = new ConcurrentDictionary<string, byte[]>(ParseTimestampText(config.AxDBTimestamps), StringComparer.OrdinalIgnoreCase);
            }
        }

        public void SaveToConfig(AppConfiguration config)
        {
            lock (_sync)
            {
                config.Tier2Timestamps = FormatTimestampText(_tier2Timestamps);
                config.AxDBTimestamps = FormatTimestampText(_axdbTimestamps);
            }
        }

        public byte[]? GetTier2Timestamp(string tableName)
        {
            return _tier2Timestamps.TryGetValue(tableName.ToUpper(), out var ts) ? ts : null;
        }

        public byte[]? GetAxDBTimestamp(string tableName)
        {
            return _axdbTimestamps.TryGetValue(tableName.ToUpper(), out var ts) ? ts : null;
        }

        public void SetTimestamps(string tableName, byte[] tier2Timestamp, byte[] axdbTimestamp)
        {
            lock (_sync)
            {
                _tier2Timestamps[tableName.ToUpper()] = tier2Timestamp;
                _axdbTimestamps[tableName.ToUpper()] = axdbTimestamp;
            }
        }

        public void ClearTable(string tableName)
        {
            lock (_sync)
            {
                _tier2Timestamps.TryRemove(tableName.ToUpper(), out _);
                _axdbTimestamps.TryRemove(tableName.ToUpper(), out _);
            }
        }

        public void ClearAll()
        {
            lock (_sync)
            {
                _tier2Timestamps.Clear();
                _axdbTimestamps.Clear();
            }
        }

        private Dictionary<string, byte[]> ParseTimestampText(string text)
        {
            var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(text)) return result;

            foreach (var line in text.Split('\n', '\r'))
            {
                var trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;

                var parts = trimmed.Split(',');
                if (parts.Length == 2)
                {
                    var tableName = parts[0].Trim();
                    var timestamp = TimestampHelper.FromHexString(parts[1].Trim());
                    if (timestamp != null)
                    {
                        result[tableName] = timestamp;
                    }
                }
            }
            return result;
        }

        private string FormatTimestampText(ConcurrentDictionary<string, byte[]> timestamps)
        {
            // ToArray() here is the dictionary's own method: one consistent copy. LINQ straight
            // on the dictionary (OrderBy reads Count, then CopyTo) failed a table with "The index
            // is equal to or greater than the length of the array, or the number of elements in
            // the dictionary is greater than the available space ..." whenever another worker
            // added a table between the two calls - and that stopped the whole run.
            var lines = timestamps.ToArray()
                .OrderBy(kvp => kvp.Key)
                .Select(kvp => $"{kvp.Key},{TimestampHelper.ToHexString(kvp.Value)}");
            return string.Join("\r\n", lines);
        }
    }
}
