using Luma.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Luma.Tests;

/// <summary>One bad file must never hide the other pictures of the same type.</summary>
public sealed class CodecFallbackTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Luma-codec-" + Guid.NewGuid());
    private readonly Generator generator = new();
    private readonly Resolver resolver = new();
    private MediaCache catalog = null!;
    private ThumbnailCache cache = null!;
    private ThumbnailService thumbnails = null!;
    private string Drive => Path.Combine(root, "drive");

    private sealed class Resolver : ISourceResolver
    {
        public string? Root;
        public string? ResolveRoot(string sourceId) => Root;
    }

    private sealed class Generator : IThumbnailGenerator
    {
        public int Calls;
        public bool Installed = true;
        public bool CanDecode(string extension) => Installed;
        public Task<byte[]?> GenerateAsync(string path, int pixels, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult<byte[]?>(!Installed || Path.GetFileName(path).StartsWith("._") ? null : [1, 2, 3]);
        }
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Drive);
        // "._" files are the small leftovers macOS writes next to real pictures.
        foreach (var name in new[] { "._a.heic", "a.heic", "b.heic" }) File.WriteAllBytes(Path.Combine(Drive, name), new byte[4]);
        resolver.Root = Drive;
        catalog = new(Path.Combine(root, "catalog.db"), resolver);
        await catalog.InitializeAsync();
        await catalog.ScanAsync("s", Drive);
        cache = new(Path.Combine(root, "cache"));
        thumbnails = new(cache, resolver, generator);
    }

    public Task DisposeAsync()
    {
        cache.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, true);
        return Task.CompletedTask;
    }

    private async Task<CachedMedia> Media(string name) =>
        (await catalog.QueryAsync(new())).Items.Single(i => i.Media.RelativePath == name).Media;

    [Fact]
    public async Task AnUnreadableFileDoesNotHideOthersOfItsType()
    {
        Assert.Null(await thumbnails.GetAsync(await Media("._a.heic")));
        Assert.False(thumbnails.IsCodecMissing(".heic"));
        Assert.NotNull(await thumbnails.GetAsync(await Media("a.heic")));
    }

    [Fact]
    public async Task SavedPreviewsShowEvenWhenTheCodecIsGone()
    {
        Assert.NotNull(await thumbnails.GetAsync(await Media("a.heic")));
        generator.Installed = false;
        Assert.Null(await thumbnails.GetAsync(await Media("b.heic")));
        Assert.True(thumbnails.IsCodecMissing(".heic"));
        Assert.NotNull(await thumbnails.GetAsync(await Media("a.heic")));
    }

    [Fact]
    public async Task AMissingCodecIsNotTriedAgainUntilReset()
    {
        generator.Installed = false;
        Assert.Null(await thumbnails.GetAsync(await Media("a.heic")));
        Assert.Null(await thumbnails.GetAsync(await Media("b.heic")));
        Assert.Equal(1, generator.Calls);

        generator.Installed = true;
        thumbnails.ResetCodecCache();
        Assert.NotNull(await thumbnails.GetAsync(await Media("b.heic")));
    }
}
