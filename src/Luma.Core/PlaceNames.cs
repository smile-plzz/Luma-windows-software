using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Luma.Core;

public sealed record Place(string Name, string Country, double Latitude, double Longitude, int Population)
{
    public string Label => Country.Length == 0 ? Name : Name + ", " + PlaceIndex.CountryName(Country);
}

/// <summary>
/// Names coordinates from a list shipped with Luma, so no location ever leaves this PC.
/// Data: GeoNames (geonames.org), CC BY 4.0. Built by scripts/Build-Places.py.
/// </summary>
public sealed class PlaceIndex
{
    private static readonly ConcurrentDictionary<string, string> Countries = new(StringComparer.Ordinal);
    private static readonly Lazy<PlaceIndex> Bundled = new(() =>
    {
        using var data = typeof(PlaceIndex).Assembly.GetManifestResourceStream("Luma.Core.places.tsv.gz")
            ?? throw new InvalidOperationException("The place list is missing from this build.");
        return Load(data);
    });

    private readonly Place[] places;      // Largest first.
    private readonly string[] plainNames; // The same names without accents, or empty.
    private readonly Dictionary<(int, int), List<int>> cells = [];

    public static PlaceIndex Shared => Bundled.Value;

    public PlaceIndex(IEnumerable<(Place Place, string PlainName)> source)
    {
        var list = source.OrderByDescending(p => p.Place.Population).ToArray();
        places = list.Select(p => p.Place).ToArray();
        plainNames = list.Select(p => p.PlainName).ToArray();
        for (var i = 0; i < places.Length; i++)
        {
            var cell = Cell(places[i].Latitude, places[i].Longitude);
            if (!cells.TryGetValue(cell, out var members)) cells[cell] = members = [];
            members.Add(i);
        }
    }

    /// <summary>Reads the gzip list: name, plain name, country code, latitude, longitude, population.</summary>
    public static PlaceIndex Load(Stream gzipped)
    {
        var list = new List<(Place, string)>();
        var codes = new Dictionary<string, string>(StringComparer.Ordinal);
        using var unzipped = new GZipStream(gzipped, CompressionMode.Decompress);
        using var reader = new StreamReader(unzipped, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            var f = line.Split('\t');
            if (f.Length < 6) continue;
            if (!codes.TryGetValue(f[2], out var code)) codes[f[2]] = code = f[2];
            list.Add((new(f[0], code,
                double.Parse(f[3], CultureInfo.InvariantCulture),
                double.Parse(f[4], CultureInfo.InvariantCulture),
                int.Parse(f[5], CultureInfo.InvariantCulture)), f[1]));
        }
        return new(list);
    }

    public static string CountryName(string code) => Countries.GetOrAdd(code, c =>
    {
        try { return new RegionInfo(c).EnglishName; }
        catch (ArgumentException) { return c; }
    });

    private static (int, int) Cell(double latitude, double longitude) =>
        ((int)Math.Floor(latitude), (int)Math.Floor(GeoMath.WrapLongitude(longitude)));

    public Place? Nearest(double latitude, double longitude, double maxKm = 50)
    {
        var (spanLatitude, spanLongitude) = GeoMath.DegreesAround(latitude, maxKm);
        var (row, column) = Cell(latitude, longitude);
        int rows = (int)Math.Ceiling(spanLatitude), columns = (int)Math.Min(180, Math.Ceiling(spanLongitude));
        Place? best = null;
        var bestKm = maxKm;
        for (var y = row - rows; y <= row + rows; y++)
        for (var x = column - columns; x <= column + columns; x++)
        {
            if (!cells.TryGetValue((y, (int)GeoMath.WrapLongitude(x)), out var members)) continue;
            foreach (var i in members)
            {
                var km = GeoMath.DistanceKm(latitude, longitude, places[i].Latitude, places[i].Longitude);
                if (km <= bestKm) (best, bestKm) = (places[i], km);
            }
        }
        return best;
    }

    /// <summary>Names that start with the text come first, then names that contain it. Larger places first.</summary>
    public IReadOnlyList<Place> Search(string text, int limit = 8)
    {
        text = text.Trim();
        if (text.Length < 2 || limit < 1) return [];
        var starts = new List<Place>(limit);
        var contains = new List<Place>(limit);
        for (var i = 0; i < places.Length && starts.Count < limit; i++)
        {
            var name = places[i].Name;
            var plain = plainNames[i];
            if (name.StartsWith(text, StringComparison.OrdinalIgnoreCase) || plain.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                starts.Add(places[i]);
            else if (contains.Count < limit && (name.Contains(text, StringComparison.OrdinalIgnoreCase) || plain.Contains(text, StringComparison.OrdinalIgnoreCase)))
                contains.Add(places[i]);
        }
        return starts.Concat(contains).Take(limit).ToArray();
    }
}
