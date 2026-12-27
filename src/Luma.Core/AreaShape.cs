namespace Luma.Core;

public readonly record struct GeoPoint(double Latitude, double Longitude);

public enum AreaKind { Rectangle, Polygon, Circle }

public static class GeoMath
{
    private const double EarthRadiusKm = 6371.0088;
    private const double KmPerDegree = EarthRadiusKm * Math.PI / 180;

    /// <summary>Brings any longitude back into -180 up to (not including) 180.</summary>
    public static double WrapLongitude(double longitude)
    {
        var wrapped = (longitude + 180) % 360;
        return (wrapped < 0 ? wrapped + 360 : wrapped) - 180;
    }

    public static double DistanceKm(double latitude1, double longitude1, double latitude2, double longitude2)
    {
        double Radians(double degrees) => degrees * Math.PI / 180;
        var a = Math.Pow(Math.Sin(Radians(latitude2 - latitude1) / 2), 2)
            + Math.Cos(Radians(latitude1)) * Math.Cos(Radians(latitude2)) * Math.Pow(Math.Sin(Radians(longitude2 - longitude1) / 2), 2);
        return 2 * EarthRadiusKm * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    /// <summary>Degrees of latitude and longitude that cover a distance around a point.</summary>
    public static (double Latitude, double Longitude) DegreesAround(double latitude, double km)
    {
        var degrees = km / KmPerDegree;
        var narrowest = Math.Cos(Math.Min(89.9, Math.Abs(latitude) + degrees) * Math.PI / 180);
        return (degrees, Math.Min(180, degrees / Math.Max(1e-6, narrowest)));
    }
}

/// <summary>
/// A shape drawn on the map, or a distance around a point. Longitudes run on past 180 instead of
/// jumping to -180, so a shape across the date line stays one shape: 170 to 190 is 20 degrees wide.
/// Edges are straight on screen, which means straight in the Web Mercator projection.
/// </summary>
public sealed class AreaShape : IEquatable<AreaShape>
{
    private const double MercatorLimit = 85.0511;
    private readonly GeoPoint[] points;
    private readonly double west, east, south, north;

    public AreaKind Kind { get; }
    public IReadOnlyList<GeoPoint> Points => points;
    public double RadiusKm { get; }

    /// <summary>The box around the shape. MinLon greater than MaxLon means it crosses the date line.</summary>
    public GeoBounds Bounds { get; }

    private AreaShape(AreaKind kind, GeoPoint[] points, double radiusKm = 0)
    {
        Kind = kind;
        this.points = points;
        RadiusKm = radiusKm;
        if (kind == AreaKind.Circle)
        {
            var centre = points[0];
            var (latitude, longitude) = GeoMath.DegreesAround(centre.Latitude, radiusKm);
            (south, north) = (centre.Latitude - latitude, centre.Latitude + latitude);
            (west, east) = (centre.Longitude - longitude, centre.Longitude + longitude);
        }
        else
        {
            south = points.Min(p => p.Latitude);
            north = points.Max(p => p.Latitude);
            west = points.Min(p => p.Longitude);
            east = points.Max(p => p.Longitude);
        }

        var full = east - west >= 360;
        var left = full ? -180 : GeoMath.WrapLongitude(west);
        var right = full ? 180 : GeoMath.WrapLongitude(east);
        if (!full && right == -180) right = 180;
        Bounds = new(Math.Max(-90, south), Math.Min(90, north), left, right);
    }

    public static AreaShape Rectangle(GeoPoint corner, GeoPoint opposite)
    {
        var top = Math.Max(corner.Latitude, opposite.Latitude);
        var bottom = Math.Min(corner.Latitude, opposite.Latitude);
        var left = Math.Min(corner.Longitude, opposite.Longitude);
        var right = Math.Max(corner.Longitude, opposite.Longitude);
        return new(AreaKind.Rectangle, [new(top, left), new(top, right), new(bottom, right), new(bottom, left)]);
    }

    public static AreaShape Polygon(IEnumerable<GeoPoint> vertices)
    {
        var list = vertices.ToArray();
        if (list.Length < 3) throw new ArgumentException("A shape needs at least three points.", nameof(vertices));
        return new(AreaKind.Polygon, list);
    }

    public static AreaShape Circle(GeoPoint centre, double km)
    {
        if (km <= 0) throw new ArgumentOutOfRangeException(nameof(km));
        return new(AreaKind.Circle, [centre], km);
    }

    /// <summary>Moves one corner. A rectangle stays a rectangle: the opposite corner does not move.</summary>
    public AreaShape WithPoint(int index, GeoPoint point)
    {
        if (Kind == AreaKind.Circle) return Circle(point, RadiusKm);
        if (Kind == AreaKind.Rectangle) return Rectangle(point, points[(index + 2) % 4]);
        var moved = (GeoPoint[])points.Clone();
        moved[index] = point;
        return Polygon(moved);
    }

    public bool Contains(double latitude, double longitude)
    {
        if (latitude < south || latitude > north) return false;
        var x = GeoMath.WrapLongitude(longitude);
        if (Kind == AreaKind.Circle)
            return GeoMath.DistanceKm(points[0].Latitude, points[0].Longitude, latitude, x) <= RadiusKm;
        if (Kind == AreaKind.Rectangle && east - west >= 360) return true;

        // The shape may be drawn a whole turn away from where the photo's longitude is stored.
        for (var turn = -720; turn <= 720; turn += 360)
        {
            var candidate = x + turn;
            if (candidate < west || candidate > east) continue;
            if (Kind == AreaKind.Rectangle || InsidePolygon(candidate, latitude)) return true;
        }
        return false;
    }

    private bool InsidePolygon(double x, double latitude)
    {
        var y = Project(latitude);
        var inside = false;
        for (int i = 0, j = points.Length - 1; i < points.Length; j = i++)
        {
            double xi = points[i].Longitude, yi = Project(points[i].Latitude), xj = points[j].Longitude, yj = Project(points[j].Latitude);
            if (yi > y != yj > y && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
        }
        return inside;
    }

    private static double Project(double latitude) =>
        Math.Log(Math.Tan(Math.PI / 4 + Math.Clamp(latitude, -MercatorLimit, MercatorLimit) * Math.PI / 360));

    public bool Equals(AreaShape? other) =>
        other is not null && Kind == other.Kind && RadiusKm == other.RadiusKm && points.AsSpan().SequenceEqual(other.points);

    public override bool Equals(object? obj) => Equals(obj as AreaShape);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind);
        hash.Add(RadiusKm);
        foreach (var point in points) hash.Add(point);
        return hash.ToHashCode();
    }

    /// <summary>
    /// Fewer points for a traced outline, so its corners can be dragged. Works on screen positions
    /// (Ramer-Douglas-Peucker), and returns the positions to keep.
    /// </summary>
    public static IReadOnlyList<int> Simplify(IReadOnlyList<(double X, double Y)> traced, double tolerance, int maximum)
    {
        if (traced.Count <= 3) return Enumerable.Range(0, traced.Count).ToArray();
        while (true)
        {
            var keep = new SortedSet<int> { 0, traced.Count - 1 };
            var pending = new Stack<(int, int)>();
            pending.Push((0, traced.Count - 1));
            while (pending.Count > 0)
            {
                var (first, last) = pending.Pop();
                var (ax, ay) = traced[first];
                var (bx, by) = traced[last];
                double length = Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay)), farthest = 0;
                var index = -1;
                for (var i = first + 1; i < last; i++)
                {
                    var (px, py) = traced[i];
                    var distance = length < 1e-9
                        ? Math.Sqrt((px - ax) * (px - ax) + (py - ay) * (py - ay))
                        : Math.Abs((bx - ax) * (ay - py) - (ax - px) * (by - ay)) / length;
                    if (distance > farthest) (farthest, index) = (distance, i);
                }
                if (index < 0 || farthest <= tolerance) continue;
                keep.Add(index);
                pending.Push((first, index));
                pending.Push((index, last));
            }
            if (keep.Count <= maximum) return keep.ToArray();
            tolerance *= 1.5;
        }
    }
}
