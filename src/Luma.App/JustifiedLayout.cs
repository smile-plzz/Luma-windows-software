using System.ComponentModel;
using Luma.Core;
using Microsoft.UI.Xaml;

namespace Luma.App;

public sealed class GalleryRow(string? header, IReadOnlyList<MediaCard> items, bool full) : INotifyPropertyChanged
{
    private string? groupHeader = header;
    /// <summary>Shown above the first row of a group. Moves up when earlier photos of the same group arrive.</summary>
    public string? GroupHeader
    {
        get => groupHeader;
        set
        {
            if (groupHeader == value) return;
            groupHeader = value;
            PropertyChanged?.Invoke(this, new(nameof(GroupHeader)));
            PropertyChanged?.Invoke(this, new(nameof(HeaderVisibility)));
        }
    }
    public Visibility HeaderVisibility => string.IsNullOrEmpty(groupHeader) ? Visibility.Collapsed : Visibility.Visible;
    public IReadOnlyList<MediaCard> Items { get; } = items;
    public bool Full { get; } = full;
    public event PropertyChangedEventHandler? PropertyChanged;
}

public readonly record struct RowLayout(double ViewportWidth, double BaseSize, bool Compact, bool Grouped, bool LargerFavorites,
    int Columns = 0, double TileWidth = 0);

public static class JustifiedRowBuilder
{
    /// <param name="continues">The group of the last card goes on in rows that are already shown below.</param>
    public static List<GalleryRow> Build(IReadOnlyList<MediaCard> cards, RowLayout layout, bool continues = false)
    {
        var rows = new List<GalleryRow>();
        var width = Math.Max(360, layout.ViewportWidth - 20);
        var gap = layout.Compact ? 2.0 : 4.0;
        var target = Math.Clamp(layout.BaseSize * 0.92, 110, 310);
        double Shape(MediaCard c) => c.AspectRatio * (layout.LargerFavorites && (c.Item.Favorite || c.IsStack) ? 1.28 : 1.0);

        for (int start = 0, end; start < cards.Count; start = end)
        {
            var group = layout.Grouped ? cards[start].Group : null;
            end = start + 1;
            while (end < cards.Count && (!layout.Grouped || cards[end].Group == group)) end++;
            var section = cards.Skip(start).Take(end - start).ToArray();
            var last = continues && end == cards.Count;
            if (layout.Columns > 0) { rows.AddRange(EvenRows(section, group, layout, last)); continue; }
            var shapes = section.Select(Shape).ToArray();
            var plan = last
                ? RowPlanner.Filled(shapes, width, gap, target)
                : RowPlanner.Forward(shapes, width, gap, target);
            foreach (var row in plan)
            {
                var used = 0.0;
                var budget = width - (row.Count - 1) * gap;
                for (var i = row.Start; i < row.Start + row.Count; i++)
                {
                    var w = Math.Max(64, Math.Floor(shapes[i] * row.Height));
                    // The last photo takes up the rounding, so right edges line up.
                    if (row.Full && i == row.Start + row.Count - 1 && Math.Abs(budget - used - w) < 40) w = Math.Max(64, Math.Floor(budget - used));
                    section[i].AdaptiveWidth = w;
                    section[i].AdaptiveHeight = Math.Floor(row.Height);
                    used += w;
                }
                rows.Add(new(row.Start == 0 ? group : null, section[row.Start..(row.Start + row.Count)], row.Full));
            }
        }
        return rows;
    }

    /// <summary>Rows of equal tiles. A section that continues below is filled from its end, so columns match.</summary>
    private static IEnumerable<GalleryRow> EvenRows(MediaCard[] section, string? group, RowLayout layout, bool continues)
    {
        foreach (var card in section)
        {
            card.AdaptiveWidth = layout.TileWidth;
            card.AdaptiveHeight = Math.Round(layout.TileWidth * 0.75);
        }
        var first = continues && section.Length % layout.Columns != 0 ? section.Length % layout.Columns : Math.Min(layout.Columns, section.Length);
        for (int start = 0, count = first; start < section.Length; start += count, count = Math.Min(layout.Columns, section.Length - start))
            yield return new(start == 0 ? group : null, section[start..(start + count)], count == layout.Columns);
    }
}
