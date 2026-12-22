using Luma.Core;
using Xunit;

namespace Luma.Tests;

public class RowPlannerTests
{
    private static double[] Photos(int count, int seed)
    {
        var random = new Random(seed);
        double[] shapes = [0.56, 0.75, 1, 1.33, 1.5, 1.78, 2.4];
        return Enumerable.Range(0, count).Select(_ => shapes[random.Next(shapes.Length)]).ToArray();
    }

    private static double RowWidth(PlannedRow row, double[] photos, double gap) =>
        photos.Skip(row.Start).Take(row.Count).Sum() * row.Height + (row.Count - 1) * gap;

    [Theory]
    [InlineData(700)] [InlineData(1100)] [InlineData(1800)]
    public void EveryPhotoIsPlacedOnceAndFullRowsReachTheEdge(double width)
    {
        for (var count = 1; count < 260; count += 7)
        {
            var photos = Photos(count, count);
            foreach (var rows in new[] { RowPlanner.Forward(photos, width, 4, 175), RowPlanner.Filled(photos, width, 4, 175) })
            {
                Assert.Equal(Enumerable.Range(0, count), rows.SelectMany(r => Enumerable.Range(r.Start, r.Count)));
                foreach (var row in rows.Where(r => r.Full)) Assert.InRange(RowWidth(row, photos, 4), width * 0.75, width * 1.02);
            }
        }
    }

    [Fact]
    public void FilledLeavesNoShortRowOnceThereIsEnoughForOne()
    {
        for (var count = 12; count < 260; count++)
            Assert.All(RowPlanner.Filled(Photos(count, count), 1100, 4, 175), row => Assert.True(row.Full));
    }

    [Fact]
    public void AddingPhotosBelowKeepsTheRowsAbove()
    {
        var photos = Photos(240, 3);
        var before = RowPlanner.Forward(photos[..120], 1100, 4, 175);
        var after = RowPlanner.Forward(photos, 1100, 4, 175);
        Assert.Equal(before.SkipLast(1), after.Take(before.Count - 1));
    }
}
