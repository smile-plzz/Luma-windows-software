using Xunit;
using Luma.Core;

namespace Luma.Tests;

public class TimelinePositionTests
{
    private static readonly MonthBucket[] Buckets = [new("2026-12", 5), new("2026-11", 3), new("2025-01", 7)];

    [Theory]
    [InlineData("2026-12", true, 0L)]
    [InlineData("2025-01", true, 8L)]
    [InlineData("2025-01", false, 0L)]
    [InlineData("2026-12", false, 10L)]
    public void OffsetCountsItemsSortedBeforeTheMonth(string month, bool descending, long expected) =>
        Assert.Equal(expected, TimelinePosition.OffsetOf(Buckets, month, descending));

    [Fact]
    public void UnknownMonthHasNoOffset() => Assert.Null(TimelinePosition.OffsetOf(Buckets, "2024-06", true));
}
