namespace Luma.Core;

/// <summary>A located photo or video, with just what the map's lists and exports need.</summary>
public sealed record MapItem(
    string SourceId,
    string RelativePath,
    long Length,
    long ModifiedTicks,
    string Kind,
    double Latitude,
    double Longitude,
    long? TakenTicks = null,
    string? LocationName = null,
    string? LocationOrigin = null)
{
    public long DateTicks => TakenTicks ?? ModifiedTicks;
    public bool DateFromFile => TakenTicks is null;
    public bool PinnedByHand => LocationOrigin == "manual";
    public string Name => Path.GetFileName(RelativePath);
    public CachedMedia ToMedia(bool available = false) => new(SourceId, RelativePath, Length, ModifiedTicks, Kind, available);

    /// <summary>The saved place name, or else the nearest town.</summary>
    public string PlaceLabel(PlaceIndex places) =>
        !string.IsNullOrWhiteSpace(LocationName) ? LocationName.Trim() : places.Nearest(Latitude, Longitude)?.Label ?? "";
}

/// <summary>Whole local days as the UTC tick range that queries compare against.</summary>
public static class LocalDates
{
    public static (long From, long Before) Range(DateOnly first, DateOnly last)
    {
        if (last < first) (first, last) = (last, first);
        var from = first.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime().Ticks;
        var next = last.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime().Ticks;
        return (from, next - 1);
    }

    public static DateTime Local(long utcTicks) =>
        new DateTime(Math.Clamp(utcTicks, 0, DateTime.MaxValue.Ticks), DateTimeKind.Utc).ToLocalTime();

    public static DateOnly Day(long utcTicks) => DateOnly.FromDateTime(Local(utcTicks));
}

public sealed partial class MediaCache
{
    /// <summary>
    /// Every located item that matches, newest first. Unlike the map's markers this has no limit, so
    /// lists, counts and exports cover the whole library.
    /// </summary>
    public async Task<IReadOnlyList<MapItem>> QueryMapItemsAsync(LibraryQuery query, CancellationToken ct = default)
    {
        await using var db = await OpenConfiguredConnectionAsync(ct);
        var scoped = query with { HasGpsOnly = true, Sort = MediaSort.Newest };
        var parsed = ParseSearch(scoped.Search);
        RegisterQueryFunctions(db, scoped.Sort, scoped, parsed.Year);
        var hasExclusions = await HasExclusionsAsync(db, ct: ct);
        await using var cmd = db.CreateCommand();
        var from = AppendDateBounds(BuildFilteredFrom(
            scoped, parsed, cmd, hasExclusions,
            includeAnnotations: false, includeMediaIds: false, includeMetadata: true,
            requireMedia: true,
            allowBrowseDatesIndexHint: false,
            allowBrowseDatesAlone: false), cmd, scoped, useBrowseDates: false);
        cmd.CommandText =
            "SELECT m.source_id,m.relative_path,m.length,m.modified_ticks,m.kind,d.latitude,d.longitude,d.taken_ticks,d.location_name,d.location_origin " +
            from + " ORDER BY COALESCE(d.taken_ticks,m.modified_ticks) DESC,m.source_id,m.relative_path";

        var items = new List<MapItem>();
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            var source = r.GetString(0);
            if (!sources.TryGetValue(source, out var shared)) sources[source] = shared = source;
            items.Add(new(shared, r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4), r.GetDouble(5), r.GetDouble(6),
                r.IsDBNull(7) ? null : r.GetInt64(7), r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9)));
        }
        return items;
    }

    /// <summary>Place names saved in the library for located items, most used first.</summary>
    public async Task<IReadOnlyList<string>> SavedPlaceNamesAsync(CancellationToken ct = default)
    {
        await using var db = await OpenConfiguredConnectionAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT trim(location_name) FROM metadata WHERE location_name IS NOT NULL AND latitude IS NOT NULL AND longitude IS NOT NULL AND trim(location_name)!='' GROUP BY 1 ORDER BY COUNT(*) DESC,1 LIMIT 500";
        var names = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) names.Add(r.GetString(0));
        return names;
    }
}
