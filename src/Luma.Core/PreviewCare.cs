using System.Collections.Concurrent;

namespace Luma.Core;

/// <summary>Makes a saved preview smaller. Returns null when the picture cannot be read.</summary>
public interface IPreviewCompactor
{
    Task<byte[]?> CompactAsync(byte[] picture, CancellationToken ct);
}

/// <summary>
/// Files that could not be turned into a preview, by preview key. A changed file has a new key, so it is
/// tried again; everything else is left alone until the list is cleared.
/// </summary>
public sealed class PreviewFailures(string path)
{
    private readonly ConcurrentDictionary<string, bool> keys = new(Read(path), StringComparer.Ordinal);

    private static IEnumerable<KeyValuePair<string, bool>> Read(string path)
    {
        try { return File.Exists(path) ? File.ReadAllLines(path).Where(l => l.Length == 64).Distinct().Select(l => new KeyValuePair<string, bool>(l, true)).ToArray() : []; }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    public bool Contains(string key) => keys.ContainsKey(key);
    public void Add(string key) => keys.TryAdd(key, true);
    public void Clear() { keys.Clear(); Save(); }

    public void Save()
    {
        try { File.WriteAllLines(path, keys.Keys); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

public enum PreviewBuildEnd { Finished, Full }
public sealed record PreviewBuild(long Built, long Failed, PreviewBuildEnd End);

/// <summary>
/// Keeps saved previews in step with the library without being asked: smaller files, nothing unused,
/// nothing missing. Every step can stop at any item and continue later.
/// </summary>
public sealed class PreviewCare(MediaCache catalog, ThumbnailCache cache, ThumbnailService thumbnails,
    ISourceResolver sources, IPreviewCompactor compactor, PreviewFailures failures)
{
    /// <summary>Compact previews are about 11 KB. Anything above this was saved by an older version.</summary>
    public const int CompactBytes = 64 * 1024;
    private const int Batch = 1000;

    /// <summary>
    /// Removes previews of deleted, changed or removed files. Previews of files on unplugged drives stay,
    /// because those files are still in the library.
    /// </summary>
    public async Task<CacheRemoval> RemoveUnusedAsync(CancellationToken ct = default)
    {
        // Saved previews are listed first: one added meanwhile belongs to a file that is already in the library.
        var saved = (await cache.SnapshotAsync(ct, verify: false)).Keys;
        var used = await catalog.PreviewKeysAsync(ct: ct);
        var unused = saved.Where(k => !used.Contains(k)).ToHashSet(StringComparer.Ordinal);
        long count = 0, bytes = 0;
        // In small groups, so pictures on screen never wait for a long cleanup.
        foreach (var group in unused.Chunk(200))
        {
            var removed = await cache.RemoveAsync(group.ToHashSet(StringComparer.Ordinal), ct);
            count += removed.Count;
            bytes += removed.Bytes;
        }
        return new(count, bytes);
    }

    /// <summary>Rewrites large previews as small ones. Returns the space freed.</summary>
    public async Task<CacheRemoval> CompactAsync(Func<CancellationToken, Task>? wait = null, CancellationToken ct = default)
    {
        long count = 0, freed = 0;
        foreach (var key in await cache.KeysLargerThanAsync(CompactBytes, ct))
        {
            if (wait is not null) await wait(ct);
            ct.ThrowIfCancellationRequested();
            if (await cache.PeekAsync(key, ct) is not { } before) continue;
            var after = await compactor.CompactAsync(before, ct);
            if (after is null || after.Length >= before.Length) continue;
            if (!await cache.ReplaceAsync(key, before.Length, after, ct)) continue;
            count++;
            freed += before.Length - after.Length;
        }
        return new(count, freed);
    }

    /// <summary>Creates previews that are missing for files on connected drives.</summary>
    public async Task<PreviewBuild> BuildMissingAsync(Func<CancellationToken, Task>? wait = null, IProgress<(long Checked, long Built)>? progress = null, CancellationToken ct = default)
    {
        long built = 0, failed = 0, visited = 0;
        var saved = (await cache.SnapshotAsync(ct, verify: false)).Keys;
        CachedMedia? last = null;
        try
        {
            while (true)
            {
                // Short reads: holding one open for hours would keep the catalog's log from being tidied.
                var page = await catalog.MediaAfterAsync(last, Batch, ct);
                if (page.Count == 0) return new(built, failed, PreviewBuildEnd.Finished);
                foreach (var media in page)
                {
                    visited++;
                    var key = ThumbnailCache.Key(media);
                    if (saved.Contains(key) || failures.Contains(key) || thumbnails.IsCodecMissing(Path.GetExtension(media.RelativePath)) || sources.ResolveRoot(media.SourceId) is not { } root) continue;
                    if (wait is not null) await wait(ct);
                    ct.ThrowIfCancellationRequested();
                    if (await cache.IsFullAsync(ct)) return new(built, failed, PreviewBuildEnd.Full);
                    if (await thumbnails.GetAsync(media, ct: ct, allowEviction: false) is not null) built++;
                    // An unplugged drive says nothing about the file.
                    else if (!thumbnails.IsCodecMissing(Path.GetExtension(media.RelativePath)) && sources.ResolveRoot(media.SourceId) == root && !await cache.IsFullAsync(ct)) { failures.Add(key); failed++; }
                    progress?.Report((visited, built));
                }
                last = page[^1];
            }
        }
        finally { failures.Save(); }
    }
}
