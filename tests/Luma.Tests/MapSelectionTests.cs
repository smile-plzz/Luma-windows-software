using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Luma.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Luma.Tests;

public sealed class AreaShapeTests
{
    [Fact]
    public void RectangleIncludesItsEdges()
    {
        var area = AreaShape.Rectangle(new(10, 20), new(12, 25));
        Assert.True(area.Contains(10, 20));
        Assert.True(area.Contains(11, 22));
        Assert.False(area.Contains(12.001, 22));
        Assert.False(area.Contains(11, 25.001));
    }

    [Theory]
    [InlineData(170, 190)]   // Drawn eastwards across the line.
    [InlineData(-190, -170)] // The same place, drawn a turn to the west.
    public void RectangleAcrossTheDateLine(double west, double east)
    {
        var area = AreaShape.Rectangle(new(-20, west), new(-10, east));
        Assert.True(area.Contains(-15, 175));
        Assert.True(area.Contains(-15, -175));
        Assert.True(area.Contains(-15, 180));
        Assert.False(area.Contains(-15, 0));
        Assert.False(area.Contains(-15, 160));
        Assert.True(area.Bounds.MinLon > area.Bounds.MaxLon);
    }

    [Fact]
    public void PolygonIsNotItsBoundingBox()
    {
        // A triangle with the right angle at (0, 0).
        var area = AreaShape.Polygon([new(0, 0), new(0, 10), new(10, 0)]);
        Assert.True(area.Contains(2, 2));
        Assert.False(area.Contains(8, 8));
    }

    [Fact]
    public void PolygonAcrossTheDateLine()
    {
        var area = AreaShape.Polygon([new(-5, 175), new(-5, 185), new(5, 185), new(5, 175)]);
        Assert.True(area.Contains(0, 179));
        Assert.True(area.Contains(0, -178));
        Assert.False(area.Contains(0, -170));
        Assert.False(area.Contains(0, 170));
    }

    [Fact]
    public void CircleMeasuresDistanceAroundTheWorld()
    {
        var area = AreaShape.Circle(new(0, 179.9), 30);
        Assert.True(area.Contains(0, -179.9));
        Assert.False(area.Contains(0, -179.5));
        Assert.Throws<ArgumentException>(() => AreaShape.Polygon([new(0, 0), new(1, 1)]));
    }

    [Fact]
    public void MovingARectangleCornerKeepsTheOppositeOne()
    {
        var area = AreaShape.Rectangle(new(0, 0), new(10, 10));
        var moved = area.WithPoint(0, new(20, -5)); // Top left.
        Assert.Equal(AreaShape.Rectangle(new(0, 10), new(20, -5)), moved);
        Assert.NotEqual(area, moved);
    }

    [Fact]
    public void SimplifyKeepsCornersAndDropsPointsOnALine()
    {
        var traced = Enumerable.Range(0, 11).Select(i => ((double)i * 10, 0.0))
            .Concat(Enumerable.Range(1, 10).Select(i => (100.0, (double)i * 10))).ToArray();
        Assert.Equal([0, 10, 20], AreaShape.Simplify(traced, 2, 40));
    }
}

public sealed class MapSelectionTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Luma-map-" + Guid.NewGuid());
    private readonly Resolver resolver = new();
    private MediaCache catalog = null!;
    private string Drive => Path.Combine(root, "drive");
    private string Out => Path.Combine(root, "out");

    private sealed class Resolver : ISourceResolver
    {
        public string? Root;
        public string? ResolveRoot(string sourceId) => Root;
    }

    private static long Ticks(int year, int month, int day, int hour = 12) =>
        new DateTime(year, month, day, hour, 0, 0, DateTimeKind.Local).ToUniversalTime().Ticks;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Drive);
        Directory.CreateDirectory(Out);
        foreach (var name in new[] { "dhaka.jpg", "sylhet.heic", "fiji.mp4", "nowhere.jpg", "=sum(1),\"x\".jpg".Replace("\"", "'") })
            File.WriteAllBytes(Path.Combine(Drive, name), new byte[4]);
        resolver.Root = Drive;
        catalog = new(Path.Combine(root, "catalog.db"), resolver);
        await catalog.InitializeAsync();
        await catalog.ScanAsync("s", Drive);

        await Locate("dhaka.jpg", 23.7104, 90.4074, Ticks(2024, 3, 12), null, null);
        await Locate("sylhet.heic", 24.8949, 91.8687, Ticks(2025, 7, 1), "Tea garden, \"north\"", "manual");
        await Locate("fiji.mp4", -17.7, 178.9, Ticks(2025, 8, 2), null, null);
        await Locate("=sum(1),'x'.jpg", 23.72, 90.41, Ticks(2024, 3, 13), "=HYPERLINK", null);
    }

    private async Task Locate(string name, double latitude, double longitude, long taken, string? place, string? origin)
    {
        var media = (await catalog.QueryAsync(new())).Items.Single(i => i.Media.RelativePath == name).Media;
        await catalog.SaveMetadataAsync(media, new(taken, "Capture date", Latitude: latitude, Longitude: longitude, LocationName: place, LocationOrigin: origin));
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, true);
        return Task.CompletedTask;
    }

    private async Task<string[]> Names(LibraryQuery query) =>
        (await catalog.QueryMapItemsAsync(query)).Select(i => i.Name).ToArray();

    [Fact]
    public async Task ItemsAreNewestFirstAndUnlocatedOnesAreLeftOut()
    {
        Assert.Equal(["fiji.mp4", "sylhet.heic", "=sum(1),'x'.jpg", "dhaka.jpg"], await Names(new()));
    }

    [Fact]
    public async Task AreaFilterWorksForListsAndForTheGallery()
    {
        var aroundDhaka = AreaShape.Rectangle(new(23.5, 90.0), new(24.0, 91.0));
        var query = new LibraryQuery(Area: aroundDhaka);
        Assert.Equal(["=sum(1),'x'.jpg", "dhaka.jpg"], await Names(query));

        var page = await catalog.QueryAsync(query);
        Assert.Equal(2, page.Total);
        Assert.Equal(2, page.Items.Count);

        // A shape whose box holds Sylhet but whose outline does not.
        var triangle = AreaShape.Polygon([new(23.0, 89.0), new(23.0, 92.0), new(25.5, 89.0)]);
        Assert.Equal(["=sum(1),'x'.jpg", "dhaka.jpg"], await Names(new(Area: triangle)));
        Assert.Equal(2, (await catalog.QueryAsync(new(Area: triangle, Sort: MediaSort.Captured))).Total);

        Assert.Equal(["fiji.mp4"], await Names(new(Area: AreaShape.Rectangle(new(-20, 175), new(-10, 185)))));
    }

    [Fact]
    public async Task AreaCombinesWithTypeAndDate()
    {
        var everywhere = AreaShape.Rectangle(new(-80, -180), new(80, 180));
        Assert.Equal(["fiji.mp4"], await Names(new(Area: everywhere, Kind: "video")));

        var march = LocalDates.Range(new(2024, 3, 12), new(2024, 3, 12));
        Assert.Equal(["dhaka.jpg"], await Names(new(Area: everywhere, FromTicks: march.From, BeforeTicks: march.Before)));
    }

    [Fact]
    public async Task DateRangesCoverWholeLocalDays()
    {
        var year = LocalDates.Range(new(2025, 1, 1), new(2025, 12, 31));
        Assert.Equal(["fiji.mp4", "sylhet.heic"], await Names(new(FromTicks: year.From, BeforeTicks: year.Before)));
        // Given the wrong way round, the range is still the same.
        Assert.Equal(LocalDates.Range(new(2024, 3, 12), new(2024, 3, 13)), LocalDates.Range(new(2024, 3, 13), new(2024, 3, 12)));
    }

    [Fact]
    public async Task APlaceNameSearchesTheSavedNames()
    {
        Assert.Equal(["sylhet.heic"], await Names(new(Search: "location:\"Tea garden\"")));
        Assert.Equal(["=HYPERLINK", "Tea garden, \"north\""], (await catalog.SavedPlaceNamesAsync()).OrderBy(n => n, StringComparer.Ordinal).ToArray());
    }

    private async Task<IReadOnlyList<ExportRow>> Rows()
    {
        var places = new PlaceIndex([(new Place("Dhaka", "BD", 23.7104, 90.4074, 10_000_000), "")]);
        var roots = (await catalog.SourcesAsync()).ToDictionary(s => s.Id, s => s.RootPath);
        return (await catalog.QueryMapItemsAsync(new())).Select(i => MapExport.Row(i, roots, places)).ToArray();
    }

    [Fact]
    public async Task CsvHasEveryColumnAndCannotRunFormulas()
    {
        var files = MapExport.Write(await Rows(), [ExportFormat.Csv], Out, "trip");
        var bytes = File.ReadAllBytes(Assert.Single(files));
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        var lines = Encoding.UTF8.GetString(bytes[3..]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("file_name,path,date_taken,date_source,latitude,longitude,place_name,place_source,location_source", lines[0]);
        Assert.Equal(5, lines.Length);

        var sylhet = lines.Single(l => l.StartsWith("sylhet.heic,"));
        Assert.Contains(Path.Combine(Drive, "sylhet.heic"), sylhet);
        Assert.Contains("24.8949,91.8687,\"Tea garden, \"\"north\"\"\",saved,pinned by hand", sylhet);
        Assert.Contains("2025-07-01T12:00:00", sylhet);

        var dhaka = lines.Single(l => l.StartsWith("dhaka.jpg,"));
        Assert.EndsWith("\"Dhaka, Bangladesh\",nearest town,file", dhaka);

        // Text that starts like a formula is neutralised; negative numbers stay numbers.
        Assert.Contains(lines, l => l.StartsWith("\"'=sum(1),'x'.jpg\",") && l.Contains(",'=HYPERLINK,saved,file"));
        Assert.Contains(lines, l => l.Contains(",-17.7,178.9,"));
    }

    [Fact]
    public async Task GeoJsonPutsLongitudeFirst()
    {
        var files = MapExport.Write(await Rows(), [ExportFormat.GeoJson], Out, "trip");
        using var json = JsonDocument.Parse(File.ReadAllBytes(Assert.Single(files)));
        Assert.Equal("FeatureCollection", json.RootElement.GetProperty("type").GetString());
        var features = json.RootElement.GetProperty("features").EnumerateArray().ToArray();
        Assert.Equal(4, features.Length);
        var fiji = features.Single(f => f.GetProperty("properties").GetProperty("file_name").GetString() == "fiji.mp4");
        var at = fiji.GetProperty("geometry").GetProperty("coordinates").EnumerateArray().Select(v => v.GetDouble()).ToArray();
        Assert.Equal([178.9, -17.7], at);
        Assert.Equal("file", fiji.GetProperty("properties").GetProperty("location_source").GetString());
        Assert.Equal("camera", fiji.GetProperty("properties").GetProperty("date_source").GetString());
    }

    [Fact]
    public async Task KmlIsValidXmlWithEveryPlace()
    {
        var files = MapExport.Write(await Rows(), [ExportFormat.Kml], Out, "trip");
        XNamespace kml = "http://www.opengis.net/kml/2.2";
        var marks = XDocument.Load(Assert.Single(files)).Descendants(kml + "Placemark").ToArray();
        Assert.Equal(4, marks.Length);
        var sylhet = marks.Single(m => m.Element(kml + "name")!.Value == "sylhet.heic");
        Assert.Equal("91.8687,24.8949", sylhet.Element(kml + "Point")!.Element(kml + "coordinates")!.Value);
        Assert.Contains(sylhet.Descendants(kml + "Data"), d => (string?)d.Attribute("name") == "location_source" && d.Value == "pinned by hand");
    }

    [Fact]
    public async Task ExportNeverReplacesAFile()
    {
        var rows = await Rows();
        var first = Assert.Single(MapExport.Write(rows, [ExportFormat.Csv], Out, "trip"));
        var second = Assert.Single(MapExport.Write(rows.Take(1).ToArray(), [ExportFormat.Csv], Out, "trip"));
        Assert.NotEqual(first, second);
        Assert.Equal(5, File.ReadAllLines(first).Length);
        Assert.Empty(Directory.GetFiles(Out, "*.tmp"));
    }

    [Fact]
    public async Task CopyLeavesOriginalsAndReportsUnpluggedDrives()
    {
        var items = await catalog.QueryMapItemsAsync(new());
        var roots = new Dictionary<string, string> { ["s"] = Drive };

        var done = await MapCopy.RunAsync(items, resolver, roots, Out);
        Assert.Equal((4, 0, 0, false), (done.Copied, done.Unplugged.Count, done.Failed.Count, done.Cancelled));
        Assert.Equal(4, Directory.GetFiles(Out).Length);
        Assert.Equal(5, Directory.GetFiles(Drive).Length);

        // A second copy keeps the first ones.
        Assert.Equal(4, (await MapCopy.RunAsync(items, resolver, roots, Out)).Copied);
        Assert.Equal(8, Directory.GetFiles(Out).Length);

        resolver.Root = null;
        var unplugged = await MapCopy.RunAsync(items, resolver, roots, Out);
        Assert.Equal((0, 4), (unplugged.Copied, unplugged.Unplugged.Count));
        Assert.Contains(Path.Combine(Drive, "dhaka.jpg"), unplugged.Unplugged);
    }

    [Fact]
    public async Task CopyReportsAFileThatChanged()
    {
        var items = await catalog.QueryMapItemsAsync(new(Kind: "video"));
        File.WriteAllBytes(Path.Combine(Drive, "fiji.mp4"), new byte[9]);
        var done = await MapCopy.RunAsync(items, resolver, new Dictionary<string, string>(), Out);
        Assert.Equal((0, 0, 1), (done.Copied, done.Unplugged.Count, done.Failed.Count));
        Assert.Empty(Directory.GetFiles(Out));
    }
}

public sealed class PlaceAndTripTests
{
    [Fact]
    public void TheShippedListNamesKnownCoordinates()
    {
        var places = PlaceIndex.Shared;
        Assert.Equal("Sylhet, Bangladesh", places.Nearest(24.8949, 91.8687)!.Label);
        Assert.Null(places.Nearest(0, -140)); // Open ocean.
        Assert.Contains(places.Search("sylh"), p => p.Label == "Sylhet, Bangladesh");
        Assert.Empty(places.Search("a"));
    }

    private static MapItem Item(int day, double latitude, double longitude) => new("s", $"{day}-{latitude}.jpg", 1, 0, "photo", latitude, longitude,
        new DateTime(2024, 3, day, 12, 0, 0, DateTimeKind.Local).ToUniversalTime().Ticks);

    [Fact]
    public void ATripIsARunOfDaysAwayFromHome()
    {
        const double home = 23.71, away = 21.43;
        var items = new List<MapItem>();
        foreach (var day in new[] { 1, 2, 3, 4, 5, 9 }) items.Add(Item(day, home, 90.41));
        // First trip: 12 to 14, with no pictures on the 13th.
        items.AddRange([Item(12, away, 92.0), Item(12, away, 92.0), Item(14, away, 92.0)]);
        // Second trip after a long gap without pictures.
        items.AddRange([Item(22, away, 92.0), Item(23, away, 92.0), Item(24, away, 92.0)]);

        var trips = TripFinder.Find(items);
        Assert.Equal(2, trips.Count);
        Assert.Equal((new DateOnly(2024, 3, 22), new DateOnly(2024, 3, 24), 3), (trips[0].First, trips[0].Last, trips[0].Count));
        Assert.Equal((new DateOnly(2024, 3, 12), new DateOnly(2024, 3, 14), 3), (trips[1].First, trips[1].Last, trips[1].Count));
        Assert.Equal(away, trips[0].Latitude, 2);
        Assert.Empty(TripFinder.Find([]));
    }

    [Fact]
    public void ADayAtHomeEndsATrip()
    {
        var items = new List<MapItem>();
        foreach (var day in new[] { 1, 2, 3, 4, 5, 13 }) items.Add(Item(day, 23.71, 90.41));
        foreach (var day in new[] { 10, 11, 12, 14, 15, 16 }) items.Add(Item(day, 21.43, 92.0));
        Assert.Equal(2, TripFinder.Find(items).Count);
    }
}
