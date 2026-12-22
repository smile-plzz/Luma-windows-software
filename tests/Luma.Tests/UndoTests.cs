using Luma.Core;
using Xunit;

namespace Luma.Tests;

/// <summary>Undo relies on knowing exactly what a change did, so that nothing older is taken back.</summary>
public class UndoTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "luma-undo-" + Guid.NewGuid().ToString("N"));
    private readonly string media;

    public UndoTests()
    {
        media = Path.Combine(root, "media");
        Directory.CreateDirectory(media);
        foreach (var name in new[] { "a.jpg", "b.jpg", "c.jpg" }) File.WriteAllBytes(Path.Combine(media, name), [1, 2, 3]);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(root, true);
    }

    private async Task<(MediaCache Catalog, CachedMedia[] Items)> Open()
    {
        var catalog = new MediaCache(Path.Combine(root, "catalog.db"));
        await catalog.InitializeAsync();
        await catalog.ScanAsync("s", media);
        var page = await catalog.QueryAsync(new LibraryQuery(Sort: MediaSort.Name));
        return (catalog, page.Items.Select(i => i.Media).OrderBy(m => m.RelativePath).ToArray());
    }

    [Fact]
    public async Task AddingToAnAlbumReportsOnlyNewMembers()
    {
        var (catalog, items) = await Open();
        var album = await catalog.SaveAlbumAsync("Trip");
        Assert.Single(await catalog.SetAlbumItemsAsync(album, items[..1], true));

        var added = await catalog.SetAlbumItemsAsync(album, items, true);
        Assert.Equal(["b.jpg", "c.jpg"], added.Select(m => m.RelativePath));

        await catalog.SetAlbumItemsAsync(album, added, false);
        var left = await catalog.QueryAsync(new LibraryQuery(AlbumId: album));
        Assert.Equal("a.jpg", Assert.Single(left.Items).Media.RelativePath);
    }

    [Fact]
    public async Task RemovingFromAnAlbumReportsOnlyFormerMembers()
    {
        var (catalog, items) = await Open();
        var album = await catalog.SaveAlbumAsync("Trip");
        await catalog.SetAlbumItemsAsync(album, items[..2], true);
        Assert.Equal(["a.jpg", "b.jpg"], (await catalog.SetAlbumItemsAsync(album, items, false)).Select(m => m.RelativePath));
    }

    [Fact]
    public async Task ChangingFavoritesKeepsTags()
    {
        var (catalog, items) = await Open();
        await catalog.AnnotateAsync(items[0], false, "beach, family");

        await catalog.SetFavoritesAsync(items[..2], true);
        var marked = await catalog.QueryAsync(new LibraryQuery(FavoritesOnly: true));
        Assert.Equal(2, marked.Items.Count);
        Assert.Contains(marked.Items, i => i.Tags == "beach, family");

        await catalog.SetFavoritesAsync(items[..2], false);
        Assert.Empty((await catalog.QueryAsync(new LibraryQuery(FavoritesOnly: true))).Items);
        Assert.Contains((await catalog.QueryAsync(new LibraryQuery())).Items, i => i.Tags == "beach, family");
    }
}
