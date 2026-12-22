using Luma.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Luma.Tests;

public sealed class MovedFilesTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Luma-moved-" + Guid.NewGuid());
    private readonly List<(string From, string To)> moved = [];
    private MediaCache catalog = null!;
    private string Drive => Path.Combine(root, "drive");
    private string DbPath => Path.Combine(root, "catalog.db");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Drive);
        catalog = new(DbPath) { Moved = list => { moved.AddRange(list.Select(m => (m.From.RelativePath, m.To.RelativePath))); return Task.CompletedTask; } };
        await catalog.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, true);
        return Task.CompletedTask;
    }

    private void Put(string path, int length, int minute)
    {
        var full = Path.Combine(Drive, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, new byte[length]);
        File.SetLastWriteTimeUtc(full, new DateTime(2026, 5, 1, 10, minute, 0, DateTimeKind.Utc));
    }

    private void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Drive, to))!);
        File.Move(Path.Combine(Drive, from), Path.Combine(Drive, to));
    }

    private Task<int> Scan() => catalog.ScanAsync("s", Drive);
    private async Task<LibraryItem> Item(string path) => (await catalog.GetItemAsync("s", path))!;

    [Fact]
    public async Task MovedAndRenamedFilesKeepFavoritesTagsAlbumsAndDates()
    {
        Put("one.jpg", 10, 1); Put("two.jpg", 20, 2);
        await Scan();
        var one = (await Item("one.jpg")).Media; var two = (await Item("two.jpg")).Media;
        await catalog.AnnotateAsync(one, true, "family"); await catalog.AnnotateAsync(two, true, "beach");
        var album = await catalog.SaveAlbumAsync("Trip");
        await catalog.SetAlbumItemsAsync(album, [one, two], true);
        var taken = new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc).Ticks;
        await catalog.SaveMetadataAsync(one, new(taken, "EXIF"));

        Move("one.jpg", Path.Combine("2026", "one.jpg"));
        Move("two.jpg", "renamed.jpg");
        Assert.Equal(2, await Scan());

        var item = await Item(Path.Combine("2026", "one.jpg"));
        Assert.True(item.Favorite); Assert.Equal("family", item.Tags); Assert.Equal(taken, item.Metadata!.TakenTicks);
        Assert.Equal("beach", (await Item("renamed.jpg")).Tags);
        Assert.Equal(2, (await catalog.QueryAsync(new(AlbumId: album))).Items.Count);
        Assert.Equal(2, (await catalog.QueryAsync(new())).Items.Count);
        Assert.Equal([("one.jpg", Path.Combine("2026", "one.jpg")), ("two.jpg", "renamed.jpg")], moved.Order());
    }

    [Fact]
    public async Task RenamedFolderIsFollowedEvenWhenItsFilesLookAlike()
    {
        // Same size and time, as with burst photos: only the names tell them apart.
        for (var i = 0; i < 5; i++) Put(Path.Combine("old", $"burst{i}.raw.jpg"), 10, 1);
        await Scan();
        for (var i = 0; i < 5; i++) await catalog.AnnotateAsync((await Item(Path.Combine("old", $"burst{i}.raw.jpg"))).Media, false, $"tag{i}");
        Directory.Move(Path.Combine(Drive, "old"), Path.Combine(Drive, "new"));
        await Scan();
        for (var i = 0; i < 5; i++) Assert.Equal($"tag{i}", (await Item(Path.Combine("new", $"burst{i}.raw.jpg"))).Tags);
    }

    [Fact]
    public async Task UnclearMatchesAreNotGuessed()
    {
        Put("a.jpg", 10, 1); Put("b.jpg", 10, 1);
        await Scan();
        await catalog.AnnotateAsync((await Item("a.jpg")).Media, true, "mine");
        Move("a.jpg", "x.jpg"); Move("b.jpg", "y.jpg");
        Assert.Equal(2, await Scan());
        Assert.Empty(moved);
        Assert.All((await catalog.QueryAsync(new())).Items, i => Assert.Equal("", i.Tags));
    }

    [Fact]
    public async Task CopiesAndDeletedFilesAreNotMoves()
    {
        Put("a.jpg", 10, 1); Put("gone.jpg", 30, 3);
        await Scan();
        await catalog.AnnotateAsync((await Item("a.jpg")).Media, true, "mine");
        Put(Path.Combine("copy", "a.jpg"), 10, 1);
        File.Delete(Path.Combine(Drive, "gone.jpg"));
        Assert.Equal(2, await Scan());
        Assert.Empty(moved);
        Assert.True((await Item("a.jpg")).Favorite);
        Assert.False((await Item(Path.Combine("copy", "a.jpg"))).Favorite);
        Assert.Null(await catalog.GetItemAsync("s", "gone.jpg"));
    }

    [Fact]
    public async Task MovesMadeInLumaAlsoTellThePreviewCache()
    {
        Put("a.jpg", 10, 1);
        await Scan();
        var media = (await Item("a.jpg")).Media;
        await catalog.RelocateAsync(media, media with { RelativePath = "b.jpg" });
        Assert.Equal([("a.jpg", "b.jpg")], moved);
    }

    [Fact]
    public async Task StartingAgainDoesNotCopyTheLibrary()
    {
        Assert.False(File.Exists(DbPath + ".bak"));
        await new MediaCache(DbPath).InitializeAsync();
        Assert.False(File.Exists(DbPath + ".bak"));
        await using (var db = new SqliteConnection("Data Source=" + DbPath))
        {
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA user_version=0"; // As left by an older version.
            await cmd.ExecuteNonQueryAsync();
        }
        await new MediaCache(DbPath).InitializeAsync();
        Assert.True(File.Exists(DbPath + ".bak"));
    }

    [Fact]
    public async Task WeeklyBackupHoldsRecentChangesAndNeverReplacesAGoodOneWithADamagedOne()
    {
        Put("a.jpg", 10, 1);
        await Scan();
        await catalog.AnnotateAsync((await Item("a.jpg")).Media, true, "just now");
        Assert.Equal(CatalogBackup.Saved, await catalog.BackUpIfDueAsync(TimeSpan.FromDays(7)));
        Assert.Equal(CatalogBackup.NotDue, await catalog.BackUpIfDueAsync(TimeSpan.FromDays(7)));
        Assert.True(await catalog.OpensAsync());

        // The backup must be complete without the write-ahead log beside the original.
        File.Copy(DbPath + ".bak", Path.Combine(root, "copy.db"));
        Assert.Equal("just now", (await new MediaCache(Path.Combine(root, "copy.db")).GetItemAsync("s", "a.jpg"))!.Tags);

        SqliteConnection.ClearAllPools();
        var good = await File.ReadAllBytesAsync(DbPath + ".bak");
        await File.WriteAllBytesAsync(DbPath, new byte[5000]);
        File.SetLastWriteTimeUtc(DbPath + ".bak", DateTime.UtcNow.AddDays(-8));
        Assert.Equal(CatalogBackup.Damaged, await catalog.BackUpIfDueAsync(TimeSpan.FromDays(7)));
        Assert.Equal(good, await File.ReadAllBytesAsync(DbPath + ".bak"));
        Assert.False(await catalog.OpensAsync());
    }
}
