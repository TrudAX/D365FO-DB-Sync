namespace DBSyncTool.Helpers
{
    /// <summary>
    /// A streaming source that delivers rows in ascending RecId order and can restart after a
    /// given RecId. Used by the STREAM route to continue an AxDB bulk insert after the last
    /// committed row instead of truncating and copying the whole table again
    /// (see BulkInsertSchemaChangeRetry).
    /// </summary>
    public interface IRewindableDataReader
    {
        /// <summary>
        /// Drops the current position; the next Read() returns the first row whose RecId is
        /// greater than <paramref name="lastRecId"/> (null: from the start).
        /// </summary>
        void RewindAfter(long? lastRecId);
    }
}
