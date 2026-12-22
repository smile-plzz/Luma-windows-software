namespace Luma.Core;

/// <summary>Maps a month in the date scrubber to a position in the date-sorted result set.</summary>
public static class TimelinePosition
{
    /// <summary>
    /// Number of items sorted before <paramref name="month"/>, or null when the month is not listed.
    /// Buckets are newest first, as returned by MonthBucketsAsync.
    /// </summary>
    public static long? OffsetOf(IReadOnlyList<MonthBucket> newestFirst, string month, bool descending)
    {
        long before = 0;
        for (var step = 0; step < newestFirst.Count; step++)
        {
            var bucket = newestFirst[descending ? step : newestFirst.Count - 1 - step];
            if (string.Equals(bucket.Month, month, StringComparison.Ordinal)) return before;
            before += bucket.Count;
        }
        return null;
    }
}
