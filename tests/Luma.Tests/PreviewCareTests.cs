using Luma.Core;
using Xunit;

namespace Luma.Tests;

public sealed class PreviewCareTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Luma-care-" + Guid.NewGuid());
    private readonly Resolver resolver = new();
    private readonly Generator generator = new();
    private MediaCache catalog = null!;
    private ThumbnailCache cache = null!;
    private PreviewFailures failures = null!;
    private PreviewCare care = null!;
    private string Drive => Path.Combine(root, "drive");

    private sealed class Resolver : ISourceResolver
    {
        public string? Root;
        public string? ResolveRoot(string sourceId) => Root;
    }

    private sealed class Generator : IThumbnailGenerator, IPreviewCompactor
    {
        public int Calls;
        public Task<byte[]?> GenerateAsync(string path, int pixels, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult<byte[]?>(path.Contains("broken") ? null : [1, 2, 3]);
        }
        public Task<byte[]?> CompactAsync(byte[] picture, CancellationToken ct) =>
            Task.FromResult<byte[]?>(picture[0] == 9 ? null : [picture[0]]);
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Drive);
        foreach (var name in new[] { "a.jpg", "b.jpg", "broken.jpg" }) File.WriteAllBytes(Path.Combine(Drive, name), new byte[4]);
        resolver.Root = Drive;
        catalog = new(Path.Combine(root, "catalog.db"), resolver);
        await catalog.InitializeAsync();
        await catalog.ScanAsync("s", Drive);
        cache = new(Path.Combine(root, "cache"));
        failures = new(Path.Combine(root, "failures.txt"));
        care = Create();
    }

    private PreviewCare Create() => new(catalog, cache, new ThumbnailService(cache, resolver, generator), resolver, generator, failures);

    public Task DisposeAsync()
    {
        cache.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(root, true);
        return Task.CompletedTask;
    }

    private async Task<CachedMedia> Media(string name) => (await catalog.QueryAsync(new(Search: name))).Items.Single().Media;

    [Fact]
    public async Task BuildsWhatIsMissingOnceAndLeavesBrokenFilesAlone()
    {
        Assert.Equal(new PreviewBuild(2, 1, PreviewBuildEnd.Finished), await care.BuildMissingAsync());
        Assert.Equal(3, generator.Calls);
        Assert.Equal(new PreviewBuild(0, 0, PreviewBuildEnd.Finished), await care.BuildMissingAsync());
        Assert.Equal(3, generator.Calls);

        // Remembered after a restart, and tried again once the file changes.
        failures = new(Path.Combine(root, "failures.txt"));
        care = Create();
        await care.BuildMissingAsync();
        Assert.Equal(3, generator.Calls);
        File.WriteAllBytes(Path.Combine(Drive, "broken.jpg"), new byte[9]);
        await catalog.ScanAsync("s", Drive);
        await care.BuildMissingAsync();
        Assert.Equal(4, generator.Calls);
    }

    [Fact]
    public async Task UnpluggedDriveIsSkippedWithoutBlamingItsFiles()
    {
        resolver.Root = null;
        Assert.Equal(new PreviewBuild(0, 0, PreviewBuildEnd.Finished), await care.BuildMissingAsync());
        resolver.Root = Drive;
        Assert.Equal(2, (await care.BuildMissingAsync()).Built);
    }

    [Fact]
    public async Task BuildingStopsBeforeItWouldPushOutOtherPreviews()
    {
        await cache.StoreAsync(ThumbnailCache.Key(await Media("a.jpg")), new byte[1000]);
        await cache.SetLimitAsync(1000);
        Assert.Equal(PreviewBuildEnd.Full, (await care.BuildMissingAsync()).End);
        Assert.NotNull(await cache.ReadAsync(ThumbnailCache.Key(await Media("a.jpg"))));
    }

    [Fact]
    public async Task CleanupFollowsDeletedAndChangedFilesButKeepsUnpluggedOnes()
    {
        await care.BuildMissingAsync();
        var map = ThumbnailCache.Key(await Media("b.jpg"), 192);
        await cache.StoreAsync(map, new byte[] { 5 });
        resolver.Root = null;
        Assert.Equal(0, (await care.RemoveUnusedAsync()).Count);

        resolver.Root = Drive;
        var changed = ThumbnailCache.Key(await Media("a.jpg"));
        File.WriteAllBytes(Path.Combine(Drive, "a.jpg"), new byte[7]);
        File.Delete(Path.Combine(Drive, "b.jpg"));
        await catalog.ScanAsync("s", Drive);
        Assert.Equal(3, (await care.RemoveUnusedAsync()).Count);
        Assert.Null(await cache.ReadAsync(changed));
        Assert.Null(await cache.ReadAsync(map));
    }

    [Fact]
    public async Task LargePreviewsAreMadeSmallAndUnreadableOnesKept()
    {
        var a = ThumbnailCache.Key(await Media("a.jpg")); var b = ThumbnailCache.Key(await Media("b.jpg"));
        var large = new byte[100_000]; large[0] = 7;
        var unreadable = new byte[100_000]; unreadable[0] = 9;
        await cache.StoreAsync(a, large); await cache.StoreAsync(b, unreadable);
        Assert.Equal(new CacheRemoval(1, 99_999), await care.CompactAsync());
        Assert.Equal(new byte[] { 7 }, await cache.ReadAsync(a));
        Assert.Equal(unreadable, await cache.ReadAsync(b));
        Assert.Equal(100_001, (await cache.SnapshotAsync()).Bytes);
    }

    [Fact]
    public async Task StoppingHalfWayKeepsWhatIsDone()
    {
        using var stop = new CancellationTokenSource();
        var steps = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(() => care.BuildMissingAsync(_ => { if (++steps == 2) stop.Cancel(); return Task.CompletedTask; }, ct: stop.Token));
        Assert.Single((await cache.SnapshotAsync()).Keys);
        await care.BuildMissingAsync();
        Assert.Equal(2, (await cache.SnapshotAsync()).Keys.Count);
    }

    [Fact]
    public async Task LowerLimitAppliesAtOnceAndDropsTheOldestFirst()
    {
        var a = ThumbnailCache.Key(await Media("a.jpg")); var b = ThumbnailCache.Key(await Media("b.jpg"));
        await cache.StoreAsync(a, new byte[600]); await cache.StoreAsync(b, new byte[600]);
        await cache.ReadAsync(a);
        await cache.SetLimitAsync(1000);
        Assert.NotNull(await cache.ReadAsync(a));
        Assert.Null(await cache.ReadAsync(b));
        Assert.Equal(1000, (await cache.SnapshotAsync()).LimitBytes);
    }

    [Fact]
    public async Task PreviewFollowsAMovedFile()
    {
        await care.BuildMissingAsync();
        var old = await Media("a.jpg"); var moved = old with { RelativePath = Path.Combine("new", "a.jpg") };
        await cache.MoveAsync(old, moved);
        Assert.Null(await cache.ReadAsync(ThumbnailCache.Key(old)));
        Assert.NotNull(await cache.ReadAsync(ThumbnailCache.Key(moved)));
    }
}
