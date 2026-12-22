using Luma.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Luma.App;

/// <summary>
/// A slim timeline beside the gallery. Hover to preview a month, click or drag to jump there.
/// Keyboard: Up and Down move by month, Page Up and Page Down by year, Enter jumps.
/// </summary>
public sealed partial class DateScrubber : UserControl
{
    private const double Edge = 16, LabelHeight = 20;
    private readonly Canvas canvas = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly Border marker = new() { Width = 20, Height = 3, CornerRadius = new CornerRadius(1.5), IsHitTestVisible = false };
    private readonly Border bubble = new() { Padding = new Thickness(12, 6, 12, 6), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly TextBlock bubbleText = new() { FontSize = LumaType.Caption };
    private IReadOnlyList<MonthBucket> months = Array.Empty<MonthBucket>();
    private int current = -1, preview = -1;
    private bool dragging;

    public event EventHandler<MonthBucket>? MonthInvoked;

    public DateScrubber()
    {
        Width = 48;
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        AutomationProperties.SetName(this, "Date scrubber");
        AutomationProperties.SetHelpText(this, "Jump to a month. Use the arrow keys, then Enter.");
        bubble.Child = bubbleText;
        Content = canvas;
        SizeChanged += (_, _) => Draw();
        ActualThemeChanged += (_, _) => Draw();
        PointerMoved += (_, e) => ShowPreview(IndexAt(e.GetCurrentPoint(canvas).Position.Y));
        PointerPressed += (_, e) => { dragging = CapturePointer(e.Pointer); ShowPreview(IndexAt(e.GetCurrentPoint(canvas).Position.Y)); };
        PointerReleased += (_, e) =>
        {
            if (!dragging) return;
            dragging = false;
            ReleasePointerCapture(e.Pointer);
            Invoke(IndexAt(e.GetCurrentPoint(canvas).Position.Y));
        };
        PointerExited += (_, _) => { if (!dragging) HidePreview(); };
        PointerCaptureLost += (_, _) => { dragging = false; HidePreview(); };
        LostFocus += (_, _) => HidePreview();
        KeyDown += OnKeyDown;
    }

    internal int MonthCount => months.Count;
    internal int CurrentIndex => Math.Max(0, current);
    internal string CurrentLabel => current >= 0 && current < months.Count ? months[current].Label : "";

    /// <summary>Months in the same order as the gallery, first at the top.</summary>
    public void SetMonths(IReadOnlyList<MonthBucket> value)
    {
        if (months.SequenceEqual(value)) return;
        months = value;
        current = -1;
        HidePreview();
        Draw();
    }

    public void SetCurrent(string month)
    {
        for (var i = 0; i < months.Count; i++)
        {
            if (months[i].Month != month) continue;
            current = i;
            PlaceMarker();
            return;
        }
    }

    internal void Invoke(int index)
    {
        if (index < 0 || index >= months.Count) return;
        current = index;
        PlaceMarker();
        MonthInvoked?.Invoke(this, months[index]);
    }

    private double Y(int index) => months.Count < 2 ? Edge : Edge + index * Math.Max(0, ActualHeight - 2 * Edge) / (months.Count - 1);

    private int IndexAt(double y)
    {
        if (months.Count == 0) return -1;
        var span = Math.Max(1, ActualHeight - 2 * Edge);
        return (int)Math.Clamp(Math.Round((y - Edge) / span * (months.Count - 1)), 0, months.Count - 1);
    }

    private static Brush ThemeBrush(FrameworkElement owner, string key)
    {
        // Resolve against the control's own theme, which can differ from the Windows app theme.
        var theme = new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast ? "HighContrast"
            : owner.ActualTheme == ElementTheme.Light ? "Light" : "Default";
        return (Brush)((ResourceDictionary)Application.Current.Resources.ThemeDictionaries[theme])[key];
    }

    private void Draw()
    {
        canvas.Children.Clear();
        if (months.Count == 0 || ActualHeight <= 0) return;
        var lastLabel = double.NegativeInfinity;
        var lastDot = double.NegativeInfinity;
        for (var i = 0; i < months.Count; i++)
        {
            var y = Y(i);
            var year = months[i].Month[..4];
            var startsYear = i == 0 || months[i - 1].Month[..4] != year;
            if (startsYear && y - lastLabel >= LabelHeight)
            {
                var label = new TextBlock { Text = year, FontSize = LumaType.Caption, Opacity = 0.72, Width = Width - 4, TextAlignment = TextAlignment.Center, IsHitTestVisible = false };
                Canvas.SetTop(label, y - LabelHeight / 2 + 2);
                canvas.Children.Add(label);
                lastLabel = lastDot = y;
            }
            else if (y - lastLabel >= LabelHeight * 0.7 && y - lastDot >= 8)
            {
                var dot = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 3, Height = 3, Fill = Foreground, Opacity = 0.35, IsHitTestVisible = false };
                Canvas.SetLeft(dot, Width / 2 - 3.5);
                Canvas.SetTop(dot, y - 1.5);
                canvas.Children.Add(dot);
                lastDot = y;
            }
        }
        marker.Background = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
        canvas.Children.Add(marker);
        bubble.Background = ThemeBrush(this, "LumaElevatedSurface");
        bubble.BorderBrush = ThemeBrush(this, "LumaCardBorder");
        canvas.Children.Add(bubble);
        PlaceMarker();
    }

    private void PlaceMarker()
    {
        marker.Visibility = current >= 0 ? Visibility.Visible : Visibility.Collapsed;
        if (current < 0) return;
        Canvas.SetLeft(marker, Width / 2 - marker.Width / 2 - 2);
        // Sits just under a year label instead of striking through it.
        Canvas.SetTop(marker, Y(current) + LabelHeight / 2 - 1);
    }

    private void ShowPreview(int index)
    {
        if (index < 0) return;
        preview = index;
        bubbleText.Text = $"{months[index].Label} · {months[index].Count:N0}";
        bubble.Visibility = Visibility.Visible;
        bubble.Measure(new global::Windows.Foundation.Size(320, 80));
        Canvas.SetLeft(bubble, -bubble.DesiredSize.Width - 4);
        Canvas.SetTop(bubble, Math.Clamp(Y(index) - bubble.DesiredSize.Height / 2, 0, Math.Max(0, ActualHeight - bubble.DesiredSize.Height)));
    }

    private void HidePreview()
    {
        preview = -1;
        bubble.Visibility = Visibility.Collapsed;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var from = preview >= 0 ? preview : CurrentIndex;
        int? target = e.Key switch
        {
            VirtualKey.Up => from - 1,
            VirtualKey.Down => from + 1,
            VirtualKey.PageUp => from - 12,
            VirtualKey.PageDown => from + 12,
            _ => null
        };
        if (target is int index) { ShowPreview(Math.Clamp(index, 0, months.Count - 1)); e.Handled = true; }
        else if (e.Key == VirtualKey.Enter) { Invoke(from); e.Handled = true; }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed partial class Peer(DateScrubber owner) : FrameworkElementAutomationPeer(owner), IRangeValueProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        protected override string GetItemStatusCore() => owner.CurrentLabel;
        protected override object GetPatternCore(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.RangeValue ? this : base.GetPatternCore(patternInterface);
        public bool IsReadOnly => false;
        public double Minimum => 0;
        public double Maximum => Math.Max(0, owner.MonthCount - 1);
        public double SmallChange => 1;
        public double LargeChange => 12;
        public double Value => owner.CurrentIndex;
        public void SetValue(double value) => owner.Invoke((int)Math.Clamp(value, 0, Maximum));
    }
}
