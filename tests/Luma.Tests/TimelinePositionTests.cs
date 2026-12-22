using Luma.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Luma.Tests;

public sealed class TimelinePositionTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("Luma-timeline-").FullName;
    private readonly MediaCache catalog;

    public TimelinePositionTests() => catalog = new(Path.Combine(root, "catalog.db"));
    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }

    private static long Local(int year, int month, int day, int hour = 12) =>
        new DateTime(year, month, day, hour, 0, 0, DateTimeKind.Local).ToUniversalTime().Ticks;

    /// <summary>Two sources and many identical dates, so ties decide much of the order.</summary>
    private async Task Seed()
    {
        await catalog.InitializeAsync();
        await using var db = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.db")}");
        await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO sources VALUES('a','one','2026-01-01T00:00:00Z'),('b','two','2026-01-01T00:00:00Z')";
        await cmd.ExecuteNonQueryAsync();
        for (var i = 0; i < 240; i++)
        {
            await using var add = db.CreateCommand();
            add.CommandText = "INSERT INTO media VALUES($s,$p,$l,$t,$k)";
            add.Parameters.AddWithValue("$s", i % 3 == 0 ? "b" : "a");
            add.Parameters.AddWithValue("$p", $"f{i * 7 % 240:000}.{(i % 5 == 0 ? "mp4" : "jpg")}");
            add.Parameters.AddWithValue("$l", 1000 + i % 11);
            add.Parameters.AddWithValue("$t", Local(2024 + i % 3, 1 + i % 12, 1 + i % 4));
            add.Parameters.AddWithValue("$k", i % 5 == 0 ? "video" : "photo");
            await add.ExecuteNonQueryAsync();
        }
        await using var favorites = db.CreateCommand();
        favorites.CommandText = "INSERT INTO annotations(source_id,relative_path,favorite,tags) SELECT source_id,relative_path,1,'' FROM media WHERE length=1003";
        await favorites.ExecuteNonQueryAsync();
    }

    private static string Key(LibraryItem item) => item.Media.SourceId + "/" + item.Media.RelativePath;

    public static TheoryData<MediaSort, bool, bool> Orders()
    {
        var data = new TheoryData<MediaSort, bool, bool>();
        foreach (var sort in Enum.GetValues<MediaSort>())
            foreach (var descending in new[] { true, false })
                foreach (var favorites in new[] { true, false }) data.Add(sort, descending, favorites);
        return data;
    }

    [Theory]
    [MemberData(nameof(Orders))]
    public async Task PagesReadUpwardsMatchTheFullOrder(MediaSort sort, bool descending, bool favoritesFirst)
    {
        await Seed();
        var query = new LibraryQuery(Sort: sort, Descending: descending, FavoritesFirst: favoritesFirst);
        var all = (await catalog.QueryAsync(query with { Limit = 500 })).Items.Select(Key).ToArray();
        Assert.Equal(240, all.Length);
        var page = await catalog.QueryAsync(query with { Limit = 50, Backward = true });
        var upwards = page.Items.Select(Key).ToList();
        while (page.Items.Count == 50)
        {
            Assert.Equal(page.Items.Count, page.Cursors.Count);
            page = await catalog.QueryAsync(query with { Limit = 50, Backward = true, Cursor = page.Cursors[0], KnownTotal = page.Total });
            upwards.InsertRange(0, page.Items.Select(Key));
        }
        Assert.Equal(all, upwards);
    }

    [Theory]
    [MemberData(nameof(Orders))]
    public async Task AnItemCanBeReopenedWithBothSidesAroundIt(MediaSort sort, bool descending, bool favoritesFirst)
    {
        await Seed();
        var query = new LibraryQuery(Sort: sort, Descending: descending, FavoritesFirst: favoritesFirst);
        var all = (await catalog.QueryAsync(query with { Limit = 500 })).Items;
        var item = all[130].Media;
        var cursor = await catalog.CursorForAsync(query, item.SourceId, item.RelativePath);
        var after = await catalog.QueryAsync(query with { Cursor = cursor, Inclusive = true, Limit = 20 });
        var before = await catalog.QueryAsync(query with { Cursor = cursor, Backward = true, Limit = 20 });
        Assert.Equal(all.Skip(110).Take(40).Select(Key), before.Items.Concat(after.Items).Select(Key));
        Assert.Null(await catalog.CursorForAsync(query with { Search = "nothing" }, item.SourceId, item.RelativePath));
    }

    [Theory]
    [InlineData(true, false)] [InlineData(false, false)] [InlineData(true, true)]
    public async Task EveryMonthOpensAtItsFirstPhotoWithLaterMonthsAbove(bool descending, bool favoritesFirst)
    {
        await Seed();
        foreach (var sort in new[] { MediaSort.Captured, MediaSort.Newest })
        {
            var query = new LibraryQuery(Sort: sort, Descending: descending, FavoritesFirst: favoritesFirst);
            var all = (await catalog.QueryAsync(query with { Limit = 500 })).Items.Where(i => !favoritesFirst || !i.Favorite).ToArray();
            foreach (var month in await catalog.MonthBucketsAsync(query))
            {
                string MonthOf(LibraryItem i) => new DateTime(i.Media.ModifiedTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM");
                var first = Array.FindIndex(all, i => MonthOf(i) == month.Month);
                var cursor = TimelinePosition.Seek(month.Month, descending, favoritesFirst);
                Assert.Equal(Key(all[first]), Key((await catalog.QueryAsync(query with { Cursor = cursor, Limit = 1 })).Items[0]));
                var above = await catalog.QueryAsync(query with { Cursor = cursor, Limit = 1, Backward = true });
                if (first > 0) Assert.Equal(Key(all[first - 1]), Key(above.Items[0]));
                else if (!favoritesFirst) Assert.Empty(above.Items);
            }
        }
    }

    [Fact]
    public async Task CountFollowsTheDateRange()
    {
        await Seed();
        var query = new LibraryQuery(Sort: MediaSort.Captured);
        Assert.Equal(240, await catalog.CountAsync(query));
        Assert.Equal(20, await catalog.CountAsync(query with { FromTicks = Local(2024, 1, 1, 0), BeforeTicks = Local(2024, 2, 1, 0) - 1 }));
    }

    [Fact]
    public void YearsKeepEveryMonthInGalleryOrder()
    {
        MonthBucket[] buckets = [new("2026-12", 5), new("2026-11", 3), new("2025-01", 7)];
        var newest = TimelinePosition.Years(buckets, true);
        Assert.Equal(["2026", "2025"], newest.Select(y => y.Year));
        Assert.Equal(["2026-12", "2026-11"], newest[0].Months.Select(m => m.Month));
        Assert.Equal(8, newest[0].Count);
        var oldest = TimelinePosition.Years(buckets, false);
        Assert.Equal(["2025-01", "2026-11", "2026-12"], oldest.SelectMany(y => y.Months).Select(m => m.Month));
    }
}
