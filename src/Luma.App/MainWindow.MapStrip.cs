using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Luma.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Windows.System;

namespace Luma.App;

/// <summary>One size for every filmstrip tile, so resizing the strip updates them all at once.</summary>
public sealed class StripMetrics : INotifyPropertyChanged
{
    private double imageHeight = 110;
    public double ImageHeight => imageHeight;
    public double Width => Math.Round(imageHeight * 4 / 3);
    public event PropertyChangedEventHandler? PropertyChanged;

    public void Resize(double height)
    {
        if (Math.Abs(height - imageHeight) < 0.5) return;
        imageHeight = height;
        PropertyChanged?.Invoke(this, new(nameof(ImageHeight)));
        PropertyChanged?.Invoke(this, new(nameof(Width)));
    }
}

public sealed class MapStripItem : INotifyPropertyChanged
{
    private BitmapImage? thumbnail;
    private bool selected, linked;

    public required MapItem Item { get; init; }
    public required StripMetrics Metrics { get; init; }
    public required string DateText { get; init; }
    public required string Place { get; init; }
    public string Key => Item.SourceId + "\n" + Item.RelativePath;
    public string Tooltip => $"{Item.Name}\n{DateText}{(Place.Length > 0 ? "\n" + Place : "")}\n{Item.Latitude:0.0000}, {Item.Longitude:0.0000}\nEnter or double-click to open";
    public string AccessibleName => $"{Item.Name}, {DateText}{(Place.Length > 0 ? ", " + Place : "")}{(Item.Kind == "video" ? ", video" : "")}";
    public Visibility VideoVisibility => Item.Kind == "video" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MarkVisibility => selected || linked ? Visibility.Visible : Visibility.Collapsed;
    internal CancellationTokenSource? Load;

    public BitmapImage? Thumbnail
    {
        get => thumbnail;
        set { if (ReferenceEquals(thumbnail, value)) return; thumbnail = value; Changed(); }
    }

    public bool Selected
    {
        get => selected;
        set { if (selected == value) return; selected = value; Changed(nameof(MarkVisibility)); }
    }

    /// <summary>The pointer is over this item's point on the map.</summary>
    public bool Linked
    {
        get => linked;
        set { if (linked == value) return; linked = value; Changed(nameof(MarkVisibility)); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}

public sealed class MapStripGroup : List<MapStripItem>
{
    public required string Title { get; init; }
}

public sealed partial class MainWindow
{
    private readonly StripMetrics stripMetrics = new();
    private readonly ConcurrentDictionary<(double, double), string> nearestTowns = new();
    private Dictionary<string, MapStripItem> stripItems = new(StringComparer.Ordinal);
    private CancellationTokenSource? stripCancellation;
    private (int Count, int Hash) stripSignature = (-1, 0);
    private MapStripItem? hoveredStripItem;
    private bool stripPrepared, stripRebuilding, stripPressed, stripDragging, gripPressed;
    private double stripPressX, stripPressOffset, gripPressY, gripPressHeight;

    private void PrepareMapStrip()
    {
        if (stripPrepared) return;
        stripPrepared = true;
        MapStripByPlace.IsChecked = settings.MapStripByPlace;
        MapStripByDay.IsChecked = !settings.MapStripByPlace;

        // The items handle the pointer too, so these must also see handled events.
        MapFilmstripList.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(StripPressed), true);
        MapFilmstripList.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(StripDragged), true);
        MapFilmstripList.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(StripReleased), true);
        MapFilmstripList.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(StripReleased), true);

        MapStripGrip.Cursor = InputSystemCursorShape.SizeNorthSouth;
        MapStripGrip.PointerPressed += (_, e) =>
        {
            gripPressed = true;
            gripPressY = e.GetCurrentPoint(MapOverlay).Position.Y;
            gripPressHeight = MapFilmstripBar.Height;
            MapStripGrip.CapturePointer(e.Pointer);
            e.Handled = true;
        };
        MapStripGrip.PointerMoved += (_, e) =>
        {
            if (gripPressed) ResizeStrip(gripPressHeight + gripPressY - e.GetCurrentPoint(MapOverlay).Position.Y);
        };
        MapStripGrip.PointerReleased += (_, e) =>
        {
            gripPressed = false;
            MapStripGrip.ReleasePointerCapture(e.Pointer);
            SaveStripSettings();
        };
        MapStripGrip.PointerCaptureLost += (_, _) => gripPressed = false;
        MapStripGrip.KeyDown += (_, e) =>
        {
            if (e.Key is not (VirtualKey.Up or VirtualKey.Down)) return;
            ResizeStrip(MapFilmstripBar.Height + (e.Key == VirtualKey.Up ? 20 : -20));
            SaveStripSettings();
            e.Handled = true;
        };
        MapOverlay.SizeChanged += (_, _) => ResizeStrip(settings.MapStripHeight, remember: false);
        ResizeStrip(settings.MapStripHeight, remember: false);
    }

    private void ResizeStrip(double height, bool remember = true)
    {
        // The map keeps most of a small window.
        var most = MapOverlay.ActualHeight > 0 ? Math.Clamp(MapOverlay.ActualHeight * 0.55, 180, 400) : 400;
        height = Math.Round(Math.Clamp(height, 180, most));
        if (remember) settings.MapStripHeight = height;
        MapFilmstripBar.Height = height;
        // Grip, header, group title, two caption lines, spacing and the scroll bar take about 128.
        stripMetrics.Resize(height - 128);
        PlaceMessages();
    }

    private void SaveStripSettings()
    {
        try { settings.Save(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ---- What the strip shows -------------------------------------------------------------

    private async Task RefreshMapFilmstripAsync()
    {
        if (MapStripToggle?.IsChecked != true || MapOverlay.Visibility != Visibility.Visible) return;
        PrepareMapStrip();
        stripCancellation?.Cancel();
        var cancellation = stripCancellation = new();
        var ct = cancellation.Token;
        try
        {
            await Task.Delay(150, ct); // Panning and zooming send several changes in a row.
            var area = drawnArea;
            var query = BuildMapFilterQuery(out _);
            query = area is null ? query with { MapBounds = GetMapViewBounds() } : query with { Area = area };
            var byPlace = MapStripByPlace.IsChecked == true;

            // Everything is prepared off the interface thread; a whole library can be in view.
            var (groups, lookup, signature) = await Task.Run(async () =>
            {
                var items = await catalog.QueryMapItemsAsync(query, ct);
                var places = PlaceIndex.Shared;
                var named = new (MapItem Item, string Place)[items.Count];
                for (var i = 0; i < items.Count; i++)
                {
                    if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
                    named[i] = (items[i], PlaceFor(items[i], places));
                }
                var grouped = byPlace
                    ? named.GroupBy(n => n.Place.Length > 0 ? n.Place : "No town nearby", StringComparer.CurrentCultureIgnoreCase)
                        .Select(g => (Title: g.Key, Items: g.ToArray()))
                    : named.GroupBy(n => LocalDates.Day(n.Item.DateTicks))
                        .Select(g => (Title: g.Key.ToString("ddd, d MMM yyyy"), Items: g.ToArray()));

                var shownGroups = new List<MapStripGroup>();
                var byKey = new Dictionary<string, MapStripItem>(items.Count, StringComparer.Ordinal);
                var hash = new HashCode();
                hash.Add(byPlace);
                foreach (var (title, members) in grouped)
                {
                    ct.ThrowIfCancellationRequested();
                    var shown = new MapStripGroup { Title = $"{title} · {members.Length:N0}" };
                    foreach (var (item, place) in members)
                    {
                        var tile = new MapStripItem
                        {
                            Item = item,
                            Metrics = stripMetrics,
                            DateText = LocalDates.Local(item.DateTicks).ToString("d MMM yyyy, HH:mm"),
                            Place = place
                        };
                        shown.Add(tile);
                        byKey[tile.Key] = tile;
                        hash.Add(tile.Key); hash.Add(item.DateTicks); hash.Add(place);
                    }
                    shownGroups.Add(shown);
                }
                return (shownGroups, byKey, (items.Count, hash.ToHashCode()));
            }, ct);
            ct.ThrowIfCancellationRequested();

            MapFilmstripHeader.Text = $"{(area is null ? "Visible on map" : "In drawn area")} · {signature.Item1:N0}";
            if (signature == stripSignature) return; // Keep scroll and selection when nothing changed.
            stripSignature = signature;
            ShowStripGroups(groups, lookup);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!ct.IsCancellationRequested) MapFilmstripHeader.Text = "The list could not be loaded. Move the map to try again.";
        }
    }

    private string PlaceFor(MapItem item, PlaceIndex places)
    {
        if (!string.IsNullOrWhiteSpace(item.LocationName)) return item.LocationName.Trim();
        // Photos taken within about 100 m share the lookup.
        return nearestTowns.GetOrAdd((Math.Round(item.Latitude, 3), Math.Round(item.Longitude, 3)),
            at => places.Nearest(at.Item1, at.Item2)?.Label ?? "");
    }

    private void ShowStripGroups(List<MapStripGroup> groups, Dictionary<string, MapStripItem> lookup)
    {
        var chosen = SelectedStripItems().Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var old in stripItems.Values) old.Load?.Cancel();
        hoveredStripItem = null;
        stripRebuilding = true;
        try
        {
            stripItems = lookup;
            MapFilmstripList.ItemsSource = new CollectionViewSource { IsSourceGrouped = true, Source = groups }.View;
            foreach (var key in chosen)
                if (stripItems.TryGetValue(key, out var item))
                {
                    item.Selected = true;
                    MapFilmstripList.SelectedItems.Add(item);
                }
        }
        finally { stripRebuilding = false; }
        ShowStripSelection();
    }

    private void StripGroupClicked(object sender, RoutedEventArgs e)
    {
        var byPlace = ReferenceEquals(sender, MapStripByPlace);
        MapStripByPlace.IsChecked = byPlace;
        MapStripByDay.IsChecked = !byPlace;
        settings.MapStripByPlace = byPlace;
        SaveStripSettings();
        _ = RefreshMapFilmstripAsync();
    }

    // ---- Thumbnails -----------------------------------------------------------------------

    private void StripContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs e)
    {
        if (e.Item is not MapStripItem item) return;
        if (e.InRecycleQueue)
        {
            item.Load?.Cancel();
            item.Load = null;
            item.Thumbnail = null;
            return;
        }
        AutomationProperties.SetName(e.ItemContainer, item.AccessibleName);
        _ = LoadStripThumbnail(item);
    }

    /// <summary>Uses the saved preview, so items on unplugged drives still show their picture.</summary>
    private async Task LoadStripThumbnail(MapStripItem item)
    {
        if (thumbnails is null || item.Thumbnail is not null || item.Load is not null) return;
        var load = item.Load = new CancellationTokenSource();
        var ct = load.Token;
        try
        {
            var media = item.Item.ToMedia();
            var bytes = DiskGuard.HasSufficientSpace()
                ? await UseCache(() => thumbnails.GetAsync(media, 256, ct))
                : await UseCache(() => thumbnails.TryReadCachedAsync(media, 256, ct));
            if (bytes is null || ct.IsCancellationRequested) return;
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0))) { writer.WriteBytes(bytes); await writer.StoreAsync(); await writer.FlushAsync(); }
            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            if (!ct.IsCancellationRequested) item.Thumbnail = bitmap;
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* A missing codec or damaged preview keeps the placeholder. */ }
        finally
        {
            if (ReferenceEquals(item.Load, load)) item.Load = null;
            load.Dispose();
        }
    }

    // ---- Selecting and opening --------------------------------------------------------------

    private IEnumerable<MapStripItem> SelectedStripItems() => MapFilmstripList.SelectedItems.OfType<MapStripItem>();

    private void StripSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        foreach (var item in e.RemovedItems.OfType<MapStripItem>()) item.Selected = false;
        foreach (var item in e.AddedItems.OfType<MapStripItem>()) item.Selected = true;
        if (stripRebuilding) return;
        ShowStripSelection();
    }

    private void ShowStripSelection()
    {
        var count = MapFilmstripList.SelectedItems.Count;
        MapStripExportButton.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MapStripExportButton.Content = $"Export selected ({count:N0})";
        AutomationProperties.SetName(MapStripExportButton, $"Export selected ({count:N0})");
        ShowMapHighlights();
        SelectionForExportChanged();
    }

    private void StripTileEntered(object sender, PointerRoutedEventArgs e)
    {
        if (stripDragging || sender is not FrameworkElement { DataContext: MapStripItem item }) return;
        hoveredStripItem = item;
        ShowMapHighlights();
    }

    private void StripTileExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: MapStripItem item } || !ReferenceEquals(item, hoveredStripItem)) return;
        hoveredStripItem = null;
        ShowMapHighlights();
    }

    private async void StripDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is MapStripItem item)
            await OpenMediaExternallyAsync(item.Item.SourceId, item.Item.RelativePath);
    }

    private async void StripKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        if (FocusManager.GetFocusedElement(Root.XamlRoot) is not ListViewItem container
            || MapFilmstripList.ItemFromContainer(container) is not MapStripItem item) return;
        e.Handled = true;
        await OpenMediaExternallyAsync(item.Item.SourceId, item.Item.RelativePath);
    }

    /// <summary>Marks the strip items under the pointer on the map.</summary>
    private void LinkStripItems(Func<MapItem, bool>? match)
    {
        foreach (var item in stripItems.Values) item.Linked = match is not null && match(item.Item);
    }

    /// <summary>Selects the strip items for a point chosen on the map and scrolls to the first.</summary>
    private void SelectStripItems(Func<MapItem, bool> match)
    {
        if (MapStripToggle.IsChecked != true) return;
        var found = stripItems.Values.Where(i => match(i.Item)).OrderByDescending(i => i.Item.DateTicks).Take(500).ToArray();
        if (found.Length == 0) return;
        stripRebuilding = true;
        try
        {
            foreach (var old in SelectedStripItems().ToArray()) old.Selected = false;
            MapFilmstripList.SelectedItems.Clear();
            foreach (var item in found) { item.Selected = true; MapFilmstripList.SelectedItems.Add(item); }
        }
        finally { stripRebuilding = false; }
        ShowStripSelection();
        MapFilmstripList.ScrollIntoView(found[0], ScrollIntoViewAlignment.Leading);
    }

    // ---- Scrolling --------------------------------------------------------------------------

    private void StripWheel(object sender, PointerRoutedEventArgs e)
    {
        if (Descendant<ScrollViewer>(MapFilmstripList) is not { } scroll) return;
        var delta = e.GetCurrentPoint(MapFilmstripList).Properties.MouseWheelDelta;
        scroll.ChangeView(scroll.HorizontalOffset - delta, null, null);
        e.Handled = true;
    }

    private void StripPressed(object sender, PointerRoutedEventArgs e)
    {
        // Touch already pans the list; a mouse drag needs help.
        var point = e.GetCurrentPoint(MapFilmstripList);
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse || !point.Properties.IsLeftButtonPressed
            || Descendant<ScrollViewer>(MapFilmstripList) is not { } scroll) return;
        // The scroll bar does its own dragging.
        if (point.Position.Y > MapFilmstripList.ActualHeight - 16) return;
        stripPressed = true;
        stripDragging = false;
        stripPressX = point.Position.X;
        stripPressOffset = scroll.HorizontalOffset;
    }

    private void StripDragged(object sender, PointerRoutedEventArgs e)
    {
        if (!stripPressed || Descendant<ScrollViewer>(MapFilmstripList) is not { } scroll) return;
        var point = e.GetCurrentPoint(MapFilmstripList);
        if (!point.Properties.IsLeftButtonPressed) { stripPressed = stripDragging = false; return; }
        var moved = point.Position.X - stripPressX;
        if (!stripDragging)
        {
            if (Math.Abs(moved) < 8) return;
            // Taking the pointer stops the drag from also selecting the item.
            stripDragging = MapFilmstripList.CapturePointer(e.Pointer);
        }
        scroll.ChangeView(stripPressOffset - moved, null, null, true);
    }

    private void StripReleased(object sender, PointerRoutedEventArgs e)
    {
        if (stripDragging) MapFilmstripList.ReleasePointerCapture(e.Pointer);
        stripPressed = stripDragging = false;
    }
}
