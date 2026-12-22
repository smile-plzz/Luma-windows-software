using System.Globalization;

namespace Luma.Core;

/// <summary>One year on the date scrubber, with its months in the same order as the gallery.</summary>
public sealed record TimelineYear(string Year, IReadOnlyList<MonthBucket> Months)
{
    public long Count => Months.Sum(m => m.Count);
}

/// <summary>Maps months in the date scrubber to positions in the date-sorted gallery.</summary>
public static class TimelinePosition
{
    /// <summary>
    /// Where a month begins in a gallery sorted by date. Everything after this place belongs to the
    /// month or comes later in the scroll order; everything before it comes earlier.
    /// </summary>
    public static GalleryCursor Seek(string month, bool descending, bool favoritesFirst = false)
    {
        var start = DateTime.ParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var edge = descending ? start.AddMonths(1) : start;
        var ticks = DateTime.SpecifyKind(edge, DateTimeKind.Local).ToUniversalTime().Ticks - (descending ? 1 : 0);
        // Empty names sort before every real item, so items on the exact edge stay inside the month.
        return new(ticks.ToString(CultureInfo.InvariantCulture), "", "", favoritesFirst ? 0 : null);
    }

    /// <summary>Groups months into years. Buckets are newest first, as returned by MonthBucketsAsync.</summary>
    public static IReadOnlyList<TimelineYear> Years(IReadOnlyList<MonthBucket> newestFirst, bool descending) =>
        (descending ? newestFirst : newestFirst.Reverse())
            .GroupBy(m => m.Month[..4])
            .Select(g => new TimelineYear(g.Key, g.ToArray()))
            .ToArray();
}
