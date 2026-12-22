namespace Luma.Core;

/// <summary>One gallery row: which items it holds and how tall it is.</summary>
/// <param name="Full">False when the row is too short to reach the right edge.</param>
public readonly record struct PlannedRow(int Start, int Count, double Height, bool Full);

/// <summary>Splits photos into rows that fill the width without cropping.</summary>
public static class RowPlanner
{
    private const double Shortest = 0.65, Tallest = 1.45;

    /// <summary>Fills rows from the first item. The last row stays short until more items arrive.</summary>
    public static IReadOnlyList<PlannedRow> Forward(IReadOnlyList<double> aspects, double width, double gap, double targetHeight)
    {
        var rows = new List<PlannedRow>();
        var start = 0;
        double sum = 0;
        for (var i = 0; i < aspects.Count; i++)
        {
            // A very wide photo after an almost full row would not fit, so it starts the next one.
            if (i > start && (sum + aspects[i]) * targetHeight * Shortest + (i - start) * gap > width)
            {
                rows.Add(Fit(start, i - start, sum, width, gap, targetHeight));
                start = i;
                sum = 0;
            }
            sum += aspects[i];
            if (sum * targetHeight + (i - start) * gap < width) continue;
            rows.Add(Fit(start, i - start + 1, sum, width, gap, targetHeight));
            start = i + 1;
            sum = 0;
        }
        if (start < aspects.Count) rows.Add(new(start, aspects.Count - start, targetHeight, false));
        return rows;
    }

    /// <summary>
    /// Spreads items so that the last row is full too. Used for items placed above photos that are
    /// already on screen, where a short last row would leave a hole in the middle of a month.
    /// </summary>
    public static IReadOnlyList<PlannedRow> Filled(IReadOnlyList<double> aspects, double width, double gap, double targetHeight)
    {
        // Choose the breaks that keep every row closest to the wanted height.
        var cost = new double[aspects.Count + 1];
        var from = new int[aspects.Count + 1];
        for (var end = 1; end <= aspects.Count; end++)
        {
            cost[end] = double.PositiveInfinity;
            double sum = 0;
            for (var start = end - 1; start >= 0; start--)
            {
                sum += aspects[start];
                var ratio = (width - (end - start - 1) * gap) / sum / targetHeight;
                if (ratio < Shortest && start < end - 1) break;
                var off = Math.Log(Math.Max(ratio, 0.01));
                var here = cost[start] + off * off + (ratio > Tallest ? 100 : 0);
                if (here < cost[end]) { cost[end] = here; from[end] = start; }
            }
        }
        var rows = new List<PlannedRow>();
        for (var end = aspects.Count; end > 0; end = from[end])
            rows.Add(Fit(from[end], end - from[end], aspects.Skip(from[end]).Take(end - from[end]).Sum(), width, gap, targetHeight));
        rows.Reverse();
        return rows;
    }

    private static PlannedRow Fit(int start, int count, double sum, double width, double gap, double targetHeight)
    {
        var exact = (width - (count - 1) * gap) / sum;
        return new(start, count, Math.Clamp(exact, targetHeight * Shortest, targetHeight * Tallest), exact <= targetHeight * Tallest);
    }
}
