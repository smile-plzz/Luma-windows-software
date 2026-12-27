namespace Luma.Core;

public sealed record Trip(DateOnly First, DateOnly Last, int Count, double Latitude, double Longitude);

/// <summary>
/// A trip is a run of days with pictures far from home. Home is where pictures were taken on the most
/// days. A day with pictures at home, or too many days without any far away, ends the trip.
/// </summary>
public static class TripFinder
{
    public static IReadOnlyList<Trip> Find(IReadOnlyList<MapItem> items, double awayKm = 50, int maxGapDays = 2, int minItems = 3)
    {
        if (items.Count == 0) return [];
        var dated = items.Select(i => (Item: i, Day: LocalDates.Day(i.DateTicks))).ToArray();
        var home = Busiest(dated, group => group.Select(x => x.Day).Distinct().Count());

        var trips = new List<Trip>();
        var run = new List<(MapItem Item, DateOnly Day)>();
        void Finish()
        {
            if (run.Count >= minItems)
            {
                var centre = Busiest(run, group => group.Count());
                trips.Add(new(run[0].Day, run[^1].Day, run.Count, centre.Latitude, centre.Longitude));
            }
            run.Clear();
        }

        foreach (var day in dated.GroupBy(x => x.Day).OrderBy(g => g.Key))
        {
            var away = day.Where(x => GeoMath.DistanceKm(home.Latitude, home.Longitude, x.Item.Latitude, x.Item.Longitude) > awayKm).ToArray();
            // A whole day at home ends the trip. The day you leave or return has pictures in both places.
            if (away.Length == 0) { Finish(); continue; }
            if (run.Count > 0 && day.Key.DayNumber - run[^1].Day.DayNumber > maxGapDays + 1) Finish();
            run.AddRange(away);
        }
        Finish();
        trips.Reverse();
        return trips;
    }

    /// <summary>The centre of the roughly 10 km square that scores highest.</summary>
    private static (double Latitude, double Longitude) Busiest(
        IReadOnlyCollection<(MapItem Item, DateOnly Day)> items, Func<IGrouping<(double, double), (MapItem Item, DateOnly Day)>, int> score)
    {
        var best = items.GroupBy(x => (Math.Round(x.Item.Latitude, 1), Math.Round(x.Item.Longitude, 1)))
            .OrderByDescending(score).ThenByDescending(g => g.Count()).First();
        return (best.Average(x => x.Item.Latitude), best.Average(x => x.Item.Longitude));
    }
}
