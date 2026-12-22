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
/// Every year beside the gallery. Point at a year or click it to choose one of its months; drag along
/// the years to move through all months. Keyboard: Up and Down move by month, Page Up and Page Down by
/// year, Enter goes there.
/// </summary>
public sealed partial class DateScrubber : UserControl
{
    private const double Edge = 12, LabelHeight = 16, MaxBand = 48, DragStart = 6;
    private readonly Canvas canvas = new();
    private readonly Canvas rail = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly Border marker = new() { Width = 3, Height = 14, CornerRadius = new CornerRadius(1.5), IsHitTestVisible = false };
    private readonly Border bubble = new() { Padding = new Thickness(12, 6, 12, 6), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly TextBlock bubbleText = new() { FontSize = LumaType.Caption };
    private readonly Border panel = new() { Padding = new Thickness(12), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Visibility = Visibility.Collapsed };
    private readonly DispatcherTimer closeTimer = new() { Interval = TimeSpan.FromMilliseconds(280) };
    private readonly Dictionary<string, TextBlock> labels = new();
    private IReadOnlyList<TimelineYear> years = Array.Empty<TimelineYear>();
    private IReadOnlyList<MonthBucket> months = Array.Empty<MonthBucket>();
    private int current = -1, preview = -1, openYear = -1;
    private bool pressed, dragging;
    private double pressedAt;

    public event EventHandler<MonthBucket>? MonthInvoked;

    public DateScrubber()
    {
        Width = 48;
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        AutomationProperties.SetName(this, "Date scrubber");
        AutomationProperties.SetHelpText(this, "Go to a month. Up and Down move by month, Page Up and Page Down by year, Enter goes there.");
        bubble.Child = bubbleText;
        Content = canvas;
        canvas.Children.Add(rail);
        canvas.Children.Add(panel);
        canvas.Children.Add(bubble);
        SizeChanged += (_, _) => Draw();
        ActualThemeChanged += (_, _) => { ClosePanel(); Draw(); };

        rail.PointerMoved += (_, e) =>
        {
            var y = e.GetCurrentPoint(rail).Position.Y;
            if (pressed && !dragging && Math.Abs(y - pressedAt) >= DragStart) { dragging = true; ClosePanel(); }
            if (dragging) ShowPreview(MonthAt(y));
            else if (!pressed && e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch) OpenPanel(YearAt(y));
        };
        rail.PointerPressed += (_, e) =>
        {
            pressedAt = e.GetCurrentPoint(rail).Position.Y;
            pressed = rail.CapturePointer(e.Pointer);
            e.Handled = true;
        };
        rail.PointerReleased += (_, e) =>
        {
            if (!pressed) return;
            var y = e.GetCurrentPoint(rail).Position.Y;
            var month = dragging ? MonthAt(y) : -1;
            var year = dragging ? -1 : YearAt(y);
            pressed = dragging = false;
            rail.ReleasePointerCapture(e.Pointer);
            HidePreview();
            if (month >= 0) Invoke(month);
            else if (year >= 0) { OpenPanel(year); Invoke(FirstMonthOf(year)); }
            e.Handled = true;
        };
        rail.PointerCaptureLost += (_, _) => { pressed = dragging = false; HidePreview(); };
        rail.PointerExited += (_, _) => closeTimer.Start();
        rail.PointerEntered += (_, _) => closeTimer.Stop();
        panel.PointerEntered += (_, _) => closeTimer.Stop();
        panel.PointerExited += (_, _) => closeTimer.Start();
        closeTimer.Tick += (_, _) => { closeTimer.Stop(); ClosePanel(); };
        LostFocus += (_, _) => HidePreview();
        KeyDown += OnKeyDown;
    }

    internal int MonthCount => months.Count;
    internal int CurrentIndex => Math.Max(0, current);
    internal string CurrentLabel => current >= 0 && current < months.Count ? months[current].Label : "";

    /// <summary>Years and months in the same order as the gallery, first at the top.</summary>
    public void SetMonths(IReadOnlyList<TimelineYear> value)
    {
        var flat = value.SelectMany(y => y.Months).ToArray();
        if (months.SequenceEqual(flat)) return;
        years = value;
        months = flat;
        current = -1;
        HidePreview();
        ClosePanel();
        Draw();
    }

    public void SetCurrent(string month)
    {
        for (var i = 0; i < months.Count; i++)
        {
            if (months[i].Month != month) continue;
            if (current == i) return;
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

    // ---- Positions -----------------------------------------------------------------------

    private double Band => years.Count == 0 ? 0 : Math.Min(MaxBand, Math.Max(1, ActualHeight - 2 * Edge) / years.Count);

    private int YearAt(double y) => years.Count == 0 ? -1 : Math.Clamp((int)((y - Edge) / Band), 0, years.Count - 1);

    private int FirstMonthOf(int year) => years.Take(year).Sum(y => y.Months.Count);

    private int MonthAt(double y)
    {
        var year = YearAt(y);
        if (year < 0) return -1;
        var inside = Math.Clamp((y - Edge - year * Band) / Band, 0, 0.999);
        return FirstMonthOf(year) + (int)(inside * years[year].Months.Count);
    }

    private double YOf(int index)
    {
        for (var year = 0; year < years.Count; year++)
        {
            var count = years[year].Months.Count;
            if (index < count) return Edge + (year + (index + 0.5) / count) * Band;
            index -= count;
        }
        return Edge;
    }

    // ---- Drawing -------------------------------------------------------------------------

    private static Brush ThemeBrush(FrameworkElement owner, string key)
    {
        // Resolve against the control's own theme, which can differ from the Windows app theme.
        var theme = new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast ? "HighContrast"
            : owner.ActualTheme == ElementTheme.Light ? "Light" : "Default";
        return (Brush)((ResourceDictionary)Application.Current.Resources.ThemeDictionaries[theme])[key];
    }

    private void Draw()
    {
        rail.Children.Clear();
        labels.Clear();
        rail.Width = Width;
        rail.Height = ActualHeight;
        if (years.Count == 0 || ActualHeight <= 0) return;
        // A short window shows some years as dots. They still open when pointed at.
        var every = Math.Max(1, (int)Math.Ceiling((LabelHeight - 1) / Band));
        for (var i = 0; i < years.Count; i++)
        {
            var middle = Edge + (i + 0.5) * Band;
            if (i % every == 0)
            {
                var label = new TextBlock { Text = years[i].Year, FontSize = LumaType.Caption, Opacity = 0.72, Width = Width - 4, TextAlignment = TextAlignment.Center, IsHitTestVisible = false };
                Canvas.SetTop(label, middle - LabelHeight / 2);
                rail.Children.Add(label);
                labels[years[i].Year] = label;
            }
            else if (Band >= 5)
            {
                var dot = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 3, Height = 3, Fill = Foreground, Opacity = 0.35, IsHitTestVisible = false };
                Canvas.SetLeft(dot, Width / 2 - 3.5);
                Canvas.SetTop(dot, middle - 1.5);
                rail.Children.Add(dot);
            }
        }
        marker.Background = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
        rail.Children.Add(marker);
        foreach (var surface in new[] { bubble, panel })
        {
            surface.Background = ThemeBrush(this, "LumaElevatedSurface");
            surface.BorderBrush = ThemeBrush(this, "LumaCardBorder");
        }
        PlaceMarker();
    }

    private void PlaceMarker()
    {
        marker.Visibility = current >= 0 ? Visibility.Visible : Visibility.Collapsed;
        if (current < 0) return;
        Canvas.SetLeft(marker, 1);
        Canvas.SetTop(marker, YOf(current) - marker.Height / 2);
        foreach (var (year, label) in labels)
        {
            var here = months[current].Month.StartsWith(year, StringComparison.Ordinal);
            label.Opacity = here ? 1 : 0.72;
            label.FontWeight = here ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        }
    }

    private void ShowPreview(int index)
    {
        if (index < 0 || index >= months.Count) return;
        preview = index;
        bubbleText.Text = $"{months[index].Label} · {months[index].Count:N0}";
        bubble.Visibility = Visibility.Visible;
        PlaceBeside(bubble, YOf(index), 4);
    }

    private void HidePreview()
    {
        preview = -1;
        bubble.Visibility = Visibility.Collapsed;
    }

    private void PlaceBeside(Border surface, double y, double gap)
    {
        surface.Measure(new global::Windows.Foundation.Size(400, 400));
        Canvas.SetLeft(surface, -surface.DesiredSize.Width - gap);
        Canvas.SetTop(surface, Math.Clamp(y - surface.DesiredSize.Height / 2, 0, Math.Max(0, ActualHeight - surface.DesiredSize.Height)));
    }

    // ---- Months of a year ----------------------------------------------------------------

    private void OpenPanel(int year)
    {
        closeTimer.Stop();
        if (year < 0 || (year == openYear && panel.Visibility == Visibility.Visible)) return;
        openYear = year;
        var data = years[year];
        var content = new StackPanel { Spacing = 8 };
        var title = new Grid();
        title.Children.Add(new TextBlock { Text = data.Year, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        title.Children.Add(new TextBlock { Text = $"{data.Count:N0} {(data.Count == 1 ? "item" : "items")}", FontSize = LumaType.Caption, Opacity = 0.65, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(title);
        var grid = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
        for (var c = 0; c < 4; c++) grid.ColumnDefinitions.Add(new() { Width = new GridLength(64) });
        for (var r = 0; r < 3; r++) grid.RowDefinitions.Add(new());
        for (var m = 0; m < 12; m++)
        {
            var month = data.Months.FirstOrDefault(b => b.Month.EndsWith($"-{m + 1:00}", StringComparison.Ordinal));
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedMonthName(m + 1), HorizontalAlignment = HorizontalAlignment.Center });
            text.Children.Add(new TextBlock { Text = month is null ? "–" : $"{month.Count:N0}", FontSize = LumaType.Caption, Opacity = 0.65, HorizontalAlignment = HorizontalAlignment.Center });
            var here = current >= 0 && month is not null && months[current].Month == month.Month;
            var button = new Button { Content = text, IsEnabled = month is not null, IsTabStop = false, Padding = new Thickness(0, 4, 0, 4), HorizontalAlignment = HorizontalAlignment.Stretch };
            if (here) button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            if (month is not null)
            {
                AutomationProperties.SetName(button, $"{month.Label}, {month.Count:N0} {(month.Count == 1 ? "item" : "items")}");
                var index = FirstMonthOf(year) + data.Months.ToList().IndexOf(month);
                button.Click += (_, _) => { ClosePanel(); Invoke(index); };
            }
            Grid.SetColumn(button, m % 4);
            Grid.SetRow(button, m / 4);
            grid.Children.Add(button);
        }
        content.Children.Add(grid);
        panel.Child = content;
        panel.Visibility = Visibility.Visible;
        PlaceBeside(panel, Edge + (year + 0.5) * Band, 0);
    }

    private void ClosePanel()
    {
        closeTimer.Stop();
        openYear = -1;
        panel.Visibility = Visibility.Collapsed;
        panel.Child = null;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var from = preview >= 0 ? preview : CurrentIndex;
        int YearStep(int step)
        {
            var year = 0;
            for (var seen = 0; year < years.Count && seen + years[year].Months.Count <= from; year++) seen += years[year].Months.Count;
            return FirstMonthOf(Math.Clamp(year + step, 0, years.Count - 1));
        }
        int? target = e.Key switch
        {
            VirtualKey.Up => from - 1,
            VirtualKey.Down => from + 1,
            VirtualKey.PageUp => YearStep(-1),
            VirtualKey.PageDown => YearStep(1),
            _ => null
        };
        if (target is int index) { ClosePanel(); ShowPreview(Math.Clamp(index, 0, months.Count - 1)); e.Handled = true; }
        else if (e.Key == VirtualKey.Enter) { HidePreview(); Invoke(from); e.Handled = true; }
        else if (e.Key == VirtualKey.Escape && (panel.Visibility == Visibility.Visible || preview >= 0)) { HidePreview(); ClosePanel(); e.Handled = true; }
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
