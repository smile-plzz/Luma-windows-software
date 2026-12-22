using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Luma.App;

/// <summary>Lays children out left to right and wraps to a new line when a row is full.</summary>
public sealed partial class FlowPanel : Panel
{
    public double Spacing { get; set; } = 4;

    protected override Size MeasureOverride(Size available)
    {
        foreach (var child in Children) child.Measure(available);
        return Flow(available.Width, null);
    }

    protected override Size ArrangeOverride(Size final)
    {
        Flow(final.Width, (child, rect) => child.Arrange(rect));
        return final;
    }

    private Size Flow(double width, Action<UIElement, Rect>? place)
    {
        double x = 0, y = 0, row = 0, widest = 0;
        foreach (var child in Children)
        {
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > width) { x = 0; y += row + Spacing; row = 0; }
            place?.Invoke(child, new Rect(x, y, size.Width, size.Height));
            x += size.Width + Spacing;
            widest = Math.Max(widest, x - Spacing);
            row = Math.Max(row, size.Height);
        }
        return new Size(widest, y + row);
    }
}
