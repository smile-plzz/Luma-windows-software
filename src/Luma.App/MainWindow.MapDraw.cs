using System.Text.Json;
using Luma.Core;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI;
using WinPoint = global::Windows.Foundation.Point;

namespace Luma.App;

public sealed partial class MainWindow
{
    private enum DrawMode { None, Rectangle, Freehand, Edit }

    private DrawMode drawMode;
    private AreaShape? drawnArea;      // The shape on the map.
    private AreaShape? activeArea;     // The shape the gallery is filtered by.
    private AreaShape? areaBeforeEdit;
    private readonly List<GeoPoint> draftPoints = [];
    private List<WinPoint>? trace;     // A freehand line being dragged.
    private WinPoint? rectangleStart, rectangleEnd;
    private WinPoint keyCursor;
    private bool keyCursorShown;
    private readonly List<CursorHost> handles = [];
    private int draggedHandle = -1;
    private CancellationTokenSource? areaCountCancellation;
    private long areaCount = -1;

    // ---- Screen and map positions -----------------------------------------------------------

    private (double Width, double Height) MapAreaSize() =>
        (Math.Max(320, MapDrawLayer.ActualWidth), Math.Max(200, MapDrawLayer.ActualHeight));

    /// <summary>The same Web Mercator view as both maps. Longitude is not wrapped, so shapes can cross 180°.</summary>
    private GeoPoint ScreenToGeo(WinPoint point)
    {
        var (w, h) = MapAreaSize();
        var (scale, ox, oy) = GetOfflineProjection(w, h);
        return new(OfflineWorldMap.NormYToLat((point.Y + oy) / scale), (point.X + ox) / scale * 360 - 180);
    }

    private WinPoint GeoToScreen(GeoPoint point, double shift = 0)
    {
        var (w, h) = MapAreaSize();
        var (scale, ox, oy) = GetOfflineProjection(w, h);
        return new(OfflineWorldMap.LonToNormX(point.Longitude) * scale - ox + shift, OfflineWorldMap.LatToNormY(point.Latitude) * scale - oy);
    }

    /// <summary>Whole-world offset that puts the shape closest to the middle of the view.</summary>
    private double ShapeShift(IReadOnlyList<GeoPoint> points)
    {
        var (w, h) = MapAreaSize();
        var (scale, _, _) = GetOfflineProjection(w, h);
        if (points.Count == 0) return 0;
        var middle = GeoToScreen(new(0, (points.Min(p => p.Longitude) + points.Max(p => p.Longitude)) / 2)).X;
        return -scale * Math.Round((middle - w / 2) / scale);
    }

    /// <summary>Moves a longitude by whole turns until it is next to another one.</summary>
    private static GeoPoint Near(GeoPoint point, double longitude) =>
        point with { Longitude = point.Longitude - 360 * Math.Round((point.Longitude - longitude) / 360) };

    private static IReadOnlyList<GeoPoint> Outline(AreaShape shape)
    {
        if (shape.Kind != AreaKind.Circle) return shape.Points;
        var centre = shape.Points[0];
        var (latitude, longitude) = GeoMath.DegreesAround(centre.Latitude, shape.RadiusKm);
        return Enumerable.Range(0, 72).Select(i => i * Math.PI / 36)
            .Select(a => new GeoPoint(centre.Latitude + latitude * Math.Sin(a), centre.Longitude + longitude * Math.Cos(a))).ToArray();
    }

    // ---- Starting and ending ----------------------------------------------------------------

    private void DrawRectangleClicked(object sender, RoutedEventArgs e) => StartDrawing(DrawMode.Rectangle);
    private void DrawFreehandClicked(object sender, RoutedEventArgs e) => StartDrawing(DrawMode.Freehand);
    private void RedrawAreaClicked(object sender, RoutedEventArgs e) =>
        StartDrawing(drawnArea?.Kind == AreaKind.Polygon ? DrawMode.Freehand : DrawMode.Rectangle);

    private void StartDrawing(DrawMode mode)
    {
        EndDrawing();
        if (mapPinMode)
        {
            mapPinMode = false;
            MapPinModeToggle.IsChecked = false;
            UpdatePinModeVisuals();
        }
        drawMode = mode;
        areaBeforeEdit = drawnArea;
        var (w, h) = MapAreaSize();
        keyCursor = new(w / 2, h / 2);
        MapDrawHost.IsHitTestVisible = true;
        MapDrawHost.IsTabStop = true;
        MapDrawHost.Cursor = mode == DrawMode.Edit ? InputSystemCursorShape.Arrow : InputSystemCursorShape.Cross;
        PushShapeToWeb();
        RenderDrawLayer();
        UpdateShapeBar();
        // The button that started this still has focus until the click ends.
        DispatcherQueue.TryEnqueue(() => MapDrawHost.Focus(FocusState.Programmatic));
    }

    private void EndDrawing()
    {
        drawMode = DrawMode.None;
        draftPoints.Clear();
        trace = null;
        rectangleStart = rectangleEnd = null;
        keyCursorShown = false;
        draggedHandle = -1;
        handles.Clear();
        MapHandleLayer.Children.Clear();
        MapDrawHost.IsHitTestVisible = false;
        MapDrawHost.IsTabStop = false;
        MapDrawHost.Cursor = null;
    }

    /// <summary>Leaves drawing or editing and keeps the shape as it was before.</summary>
    private void CancelDrawing()
    {
        if (drawMode == DrawMode.None) return;
        drawnArea = areaBeforeEdit;
        EndDrawing();
        PushShapeToWeb();
        RenderDrawLayer();
        UpdateShapeBar();
    }

    private void CancelDrawingClicked(object sender, RoutedEventArgs e) => CancelDrawing();

    private void FinishDrawingClicked(object sender, RoutedEventArgs e)
    {
        if (drawMode == DrawMode.Edit) FinishShape(drawnArea);
        else if (draftPoints.Count >= 3) FinishShape(AreaShape.Polygon(draftPoints.ToArray()));
    }

    private void FinishShape(AreaShape? shape)
    {
        drawnArea = shape;
        EndDrawing();
        PushShapeToWeb();
        RenderDrawLayer();
        AreaChanged();
    }

    private void ClearAreaClicked(object sender, RoutedEventArgs e) => FinishShape(null);

    private void EditAreaClicked(object sender, RoutedEventArgs e)
    {
        if (drawnArea is null) return;
        StartDrawing(DrawMode.Edit);
        BuildHandles();
        RenderDrawLayer();
        DispatcherQueue.TryEnqueue(() => handles.FirstOrDefault()?.Focus(FocusState.Programmatic));
    }

    private void AreaChanged()
    {
        areaCount = -1;
        UpdateShapeBar();
        _ = RefreshAreaCountAsync();
        _ = RefreshMapFilmstripAsync();
        AreaForExportChanged();
    }

    private void UpdateShapeBar()
    {
        var drawing = drawMode is DrawMode.Rectangle or DrawMode.Freehand;
        var editing = drawMode == DrawMode.Edit;
        var idle = drawMode == DrawMode.None && drawnArea is not null;
        MapShapeBar.Visibility = drawing || editing || idle ? Visibility.Visible : Visibility.Collapsed;
        foreach (var button in new[] { MapShapeShowButton, MapShapeExportButton, MapShapeEditButton, MapShapeRedrawButton, MapShapeClearButton })
            button.Visibility = idle ? Visibility.Visible : Visibility.Collapsed;
        MapShapeDoneButton.Visibility = editing || drawMode == DrawMode.Freehand && draftPoints.Count >= 3 ? Visibility.Visible : Visibility.Collapsed;
        MapShapeCancelButton.Visibility = drawing || editing ? Visibility.Visible : Visibility.Collapsed;
        MapShapeShowButton.IsEnabled = areaCount != 0;

        MapShapeText.Text = drawMode switch
        {
            DrawMode.Rectangle => "Drag a rectangle. Keyboard: arrows move, Enter sets two corners, Esc cancels.",
            DrawMode.Freehand => "Drag around the area. Keyboard: arrows move, Enter adds a point, Backspace removes one, Done closes it.",
            DrawMode.Edit => "Drag a point. Keyboard: Tab to a point, then use the arrows.",
            _ => areaCount < 0 ? "Counting…" : areaCount == 0 ? "Nothing in this area" : areaCount == 1 ? "1 item in this area" : $"{areaCount:N0} items in this area"
        };
    }

    private async Task RefreshAreaCountAsync()
    {
        areaCountCancellation?.Cancel();
        if (drawnArea is null || MapOverlay.Visibility != Visibility.Visible) return;
        var cancellation = areaCountCancellation = new();
        var ct = cancellation.Token;
        var query = BuildMapFilterQuery(out _) with { Area = drawnArea };
        try
        {
            var items = await Task.Run(() => catalog.QueryMapItemsAsync(query, ct), ct);
            ct.ThrowIfCancellationRequested();
            areaCount = items.Count;
            UpdateShapeBar();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!ct.IsCancellationRequested) MapShapeText.Text = "Could not count the items in this area";
        }
    }

    // ---- Mouse drawing ----------------------------------------------------------------------

    private void MapDrawPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(MapDrawLayer);
        if (drawMode is not (DrawMode.Rectangle or DrawMode.Freehand) || !point.Properties.IsLeftButtonPressed && e.Pointer.PointerDeviceType == PointerDeviceType.Mouse) return;
        keyCursorShown = false;
        draftPoints.Clear();
        MapDrawHost.Focus(FocusState.Pointer);
        if (drawMode == DrawMode.Rectangle) rectangleStart = rectangleEnd = point.Position;
        else trace = [point.Position];
        MapDrawLayer.CapturePointer(e.Pointer);
        e.Handled = true;
        RenderDrawLayer();
    }

    private void MapDrawMoved(object sender, PointerRoutedEventArgs e)
    {
        var position = e.GetCurrentPoint(MapDrawLayer).Position;
        if (rectangleStart is not null) rectangleEnd = position;
        else if (trace is { } line)
        {
            var last = line[^1];
            if (Math.Abs(position.X - last.X) + Math.Abs(position.Y - last.Y) < 3) return;
            line.Add(position);
        }
        else return;
        e.Handled = true;
        RenderDrawLayer();
    }

    private void MapDrawReleased(object sender, PointerRoutedEventArgs e)
    {
        var position = e.GetCurrentPoint(MapDrawLayer).Position;
        if (rectangleStart is { } start)
        {
            rectangleStart = rectangleEnd = null;
            MapDrawLayer.ReleasePointerCapture(e.Pointer);
            // A click is not a rectangle.
            if (Math.Abs(position.X - start.X) >= 6 && Math.Abs(position.Y - start.Y) >= 6)
                FinishShape(AreaShape.Rectangle(ScreenToGeo(start), ScreenToGeo(position)));
            else RenderDrawLayer();
        }
        else if (trace is { } line)
        {
            trace = null;
            MapDrawLayer.ReleasePointerCapture(e.Pointer);
            var points = line.Select(p => (p.X, p.Y)).ToArray();
            var kept = AreaShape.Simplify(points, 3, 40);
            var outline = kept.Select(i => points[i]).ToArray();
            double area = 0;
            for (int i = 0, j = outline.Length - 1; i < outline.Length; j = i++)
                area += (outline[j].X - outline[i].X) * (outline[j].Y + outline[i].Y);
            if (outline.Length >= 3 && Math.Abs(area) / 2 >= 100)
                FinishShape(AreaShape.Polygon(outline.Select(p => ScreenToGeo(new(p.X, p.Y))).ToArray()));
            else RenderDrawLayer();
        }
        e.Handled = true;
    }

    private void MapDrawCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (rectangleStart is null && trace is null) return;
        rectangleStart = rectangleEnd = null;
        trace = null;
        RenderDrawLayer();
    }

    private void MapDrawWheel(object sender, PointerRoutedEventArgs e)
    {
        if (drawMode == DrawMode.None) return;
        var point = e.GetCurrentPoint(MapDrawLayer);
        ZoomMapAt(point.Position, point.Properties.MouseWheelDelta > 0 ? 1 : -1);
        e.Handled = true;
    }

    /// <summary>Zooms either map while the drawing surface has the pointer.</summary>
    private void ZoomMapAt(WinPoint at, int direction)
    {
        var (w, h) = MapAreaSize();
        var focus = ScreenToGeo(at);
        var online = MapWebHost.Visibility == Visibility.Visible;
        offlineZoom = online
            ? Math.Clamp(Math.Round(offlineZoom) + direction, 2, 18)
            : Math.Clamp(offlineZoom + 0.65 * direction, 1.2, 18);
        var scale = 256.0 * Math.Pow(2.0, offlineZoom);
        var centreX = OfflineWorldMap.LonToNormX(focus.Longitude) * scale - (at.X - w / 2);
        var centreY = OfflineWorldMap.LatToNormY(focus.Latitude) * scale - (at.Y - h / 2);
        SetMapCentre(OfflineWorldMap.NormYToLat(centreY / scale), centreX / scale * 360 - 180);
    }

    private void SetMapCentre(double latitude, double longitude)
    {
        offlineCenterLat = Math.Clamp(latitude, -85.0, 85.0);
        offlineCenterLon = GeoMath.WrapLongitude(longitude);
        PersistOfflineViewport();
        if (MapWebHost.Visibility == Visibility.Visible)
            PostToMap(new { type = "setView", centerLat = offlineCenterLat, centerLon = offlineCenterLon, zoom = offlineZoom });
        RenderOfflineCanvas();
        RenderDrawLayer();
    }

    private void MapDrawSizeChanged(object sender, SizeChangedEventArgs e)
    {
        MapDrawLayer.Clip = new RectangleGeometry { Rect = new global::Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
        MapHandleLayer.Clip = new RectangleGeometry { Rect = new global::Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
        RenderDrawLayer();
    }

    // ---- Keyboard drawing -------------------------------------------------------------------

    private void MapDrawKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (drawMode == DrawMode.None) return;
        var step = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down) ? 64 : 16;
        var (dx, dy) = e.Key switch
        {
            VirtualKey.Left => (-step, 0),
            VirtualKey.Right => (step, 0),
            VirtualKey.Up => (0, -step),
            VirtualKey.Down => (0, step),
            _ => (0, 0)
        };

        if (drawMode == DrawMode.Edit)
        {
            // Arrows move the point that has focus.
            var index = handles.FindIndex(h => ReferenceEquals(h, e.OriginalSource));
            if (index < 0 || (dx, dy) == (0, 0) || drawnArea is null) return;
            var old = drawnArea.Points[index];
            var at = GeoToScreen(old, ShapeShift(drawnArea.Points));
            drawnArea = drawnArea.WithPoint(index, Near(ScreenToGeo(new(at.X + dx, at.Y + dy)), old.Longitude));
            RenderDrawLayer();
            e.Handled = true;
            return;
        }

        var key = (int)e.Key;
        if ((dx, dy) != (0, 0)) MoveKeyCursor(dx, dy);
        else if (key is 187 or 107) ZoomMapAt(keyCursor, 1);        // + on the main row or number pad.
        else if (key is 189 or 109) ZoomMapAt(keyCursor, -1);       // -
        else if (e.Key == VirtualKey.Enter) AddKeyboardPoint();
        else if (e.Key == VirtualKey.Back && draftPoints.Count > 0) draftPoints.RemoveAt(draftPoints.Count - 1);
        else return;
        keyCursorShown = true;
        e.Handled = true;
        RenderDrawLayer();
        if (drawMode != DrawMode.None) UpdateShapeBar();
    }

    private void MoveKeyCursor(int dx, int dy)
    {
        var (w, h) = MapAreaSize();
        const double edge = 24;
        double x = keyCursor.X + dx, y = keyCursor.Y + dy;
        double panX = x < edge ? x - edge : x > w - edge ? x - (w - edge) : 0;
        double panY = y < edge ? y - edge : y > h - edge ? y - (h - edge) : 0;
        keyCursor = new(x - panX, y - panY);
        if (panX == 0 && panY == 0) return;
        // At the edge the map moves instead, so shapes can be larger than the view.
        var (scale, ox, oy) = GetOfflineProjection(w, h);
        SetMapCentre(OfflineWorldMap.NormYToLat((oy + h / 2 + panY) / scale), (ox + w / 2 + panX) / scale * 360 - 180);
    }

    private void AddKeyboardPoint()
    {
        var point = ScreenToGeo(keyCursor);
        if (draftPoints.Count > 0) point = Near(point, draftPoints[^1].Longitude);
        if (drawMode == DrawMode.Rectangle)
        {
            if (draftPoints.Count == 0) draftPoints.Add(point);
            else if (Math.Abs(point.Latitude - draftPoints[0].Latitude) > 1e-6 && Math.Abs(point.Longitude - draftPoints[0].Longitude) > 1e-6)
                FinishShape(AreaShape.Rectangle(draftPoints[0], point));
            return;
        }
        // Enter on the first point closes the shape.
        if (draftPoints.Count >= 3)
        {
            var first = GeoToScreen(draftPoints[0], ShapeShift(draftPoints));
            if (Math.Abs(first.X - keyCursor.X) <= 8 && Math.Abs(first.Y - keyCursor.Y) <= 8)
            {
                FinishShape(AreaShape.Polygon(draftPoints.ToArray()));
                return;
            }
        }
        draftPoints.Add(point);
    }

    // ---- Editing handles --------------------------------------------------------------------

    private void BuildHandles()
    {
        handles.Clear();
        MapHandleLayer.Children.Clear();
        if (drawnArea is null || drawnArea.Kind == AreaKind.Circle) return;
        var count = drawnArea.Points.Count;
        for (var i = 0; i < count; i++)
        {
            var index = i;
            var handle = new CursorHost
            {
                Width = 20,
                Height = 20,
                UseSystemFocusVisuals = true,
                Cursor = InputSystemCursorShape.Hand,
                Background = new SolidColorBrush(Colors.Transparent)
            };
            handle.Children.Add(new Ellipse
            {
                Width = 14,
                Height = 14,
                Fill = new SolidColorBrush(Colors.White),
                Stroke = new SolidColorBrush(Color.FromArgb(255, 37, 99, 235)),
                StrokeThickness = 3
            });
            AutomationProperties.SetName(handle, drawnArea.Kind == AreaKind.Rectangle ? $"Corner {i + 1} of 4" : $"Point {i + 1} of {count}");
            handle.PointerPressed += (_, e) =>
            {
                draggedHandle = index;
                handle.CapturePointer(e.Pointer);
                handle.Focus(FocusState.Pointer);
                e.Handled = true;
            };
            handle.PointerMoved += (_, e) =>
            {
                if (draggedHandle != index || drawnArea is null) return;
                var old = drawnArea.Points[index];
                drawnArea = drawnArea.WithPoint(index, Near(ScreenToGeo(e.GetCurrentPoint(MapDrawLayer).Position), old.Longitude));
                RenderDrawLayer();
                e.Handled = true;
            };
            handle.PointerReleased += (_, e) => { draggedHandle = -1; handle.ReleasePointerCapture(e.Pointer); e.Handled = true; };
            handle.PointerCaptureLost += (_, _) => draggedHandle = -1;
            handles.Add(handle);
            MapHandleLayer.Children.Add(handle);
        }
    }

    // ---- Drawing on screen ------------------------------------------------------------------

    /// <summary>
    /// Draws what sits over the map: the shape and highlights on the offline map, and the shape being
    /// drawn or edited over either map. The online map draws its own shape so it moves with the tiles.
    /// </summary>
    private void RenderDrawLayer()
    {
        if (MapDrawLayer is null || MapOverlay.Visibility != Visibility.Visible) return;
        MapDrawLayer.Children.Clear();
        var online = MapWebHost.Visibility == Visibility.Visible;
        var accent = Color.FromArgb(255, 37, 99, 235);
        var line = new SolidColorBrush(accent);
        var fill = new SolidColorBrush(Color.FromArgb(46, 59, 130, 246));
        var halo = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255));

        void Outlined(IReadOnlyList<WinPoint> points, bool closed)
        {
            // A light edge under the colored one keeps it visible on dark and light maps.
            foreach (var (brush, thickness) in new[] { (halo, 4.5), (line, 2.0) })
            {
                Shape shape = closed && ReferenceEquals(brush, line) ? new Polygon { Fill = fill } : closed ? new Polygon() : new Polyline();
                var collection = new PointCollection();
                foreach (var point in points) collection.Add(point);
                if (shape is Polygon polygon) polygon.Points = collection; else ((Polyline)shape).Points = collection;
                shape.Stroke = brush;
                shape.StrokeThickness = thickness;
                shape.StrokeLineJoin = PenLineJoin.Round;
                shape.IsHitTestVisible = false;
                MapDrawLayer.Children.Add(shape);
            }
        }

        var (w, h) = MapAreaSize();
        var (scale, _, _) = GetOfflineProjection(w, h);
        var drawingNew = drawMode is DrawMode.Rectangle or DrawMode.Freehand;
        if (drawnArea is not null && !drawingNew && (!online || drawMode == DrawMode.Edit))
        {
            var outline = Outline(drawnArea);
            var shift = ShapeShift(outline);
            foreach (var turn in new[] { -scale, 0, scale })
                Outlined(outline.Select(p => GeoToScreen(p, shift + turn)).ToArray(), closed: true);
        }

        if (rectangleStart is { } a && rectangleEnd is { } b)
            Outlined([a, new(b.X, a.Y), b, new(a.X, b.Y)], closed: true);
        if (trace is { Count: > 1 }) Outlined(trace, closed: false);
        if (draftPoints.Count > 0)
        {
            var shift = ShapeShift(draftPoints);
            var points = draftPoints.Select(p => GeoToScreen(p, shift)).ToList();
            if (keyCursorShown && drawMode == DrawMode.Rectangle)
                Outlined([points[0], new(keyCursor.X, points[0].Y), keyCursor, new(points[0].X, keyCursor.Y)], closed: true);
            else
            {
                if (keyCursorShown) points.Add(keyCursor);
                if (points.Count > 1) Outlined(points, closed: false);
            }
            foreach (var point in points) AddDot(point, 8, halo, line, 2);
        }

        if (keyCursorShown && drawingNew)
        {
            foreach (var (brush, thickness) in new[] { (halo, 4.0), (line, 2.0) })
            {
                MapDrawLayer.Children.Add(new Line { X1 = keyCursor.X - 12, X2 = keyCursor.X + 12, Y1 = keyCursor.Y, Y2 = keyCursor.Y, Stroke = brush, StrokeThickness = thickness });
                MapDrawLayer.Children.Add(new Line { Y1 = keyCursor.Y - 12, Y2 = keyCursor.Y + 12, X1 = keyCursor.X, X2 = keyCursor.X, Stroke = brush, StrokeThickness = thickness });
            }
        }

        if (!online && drawMode == DrawMode.None)
        {
            var gold = new SolidColorBrush(Color.FromArgb(255, 245, 158, 11));
            var seen = new HashSet<(int, int)>();
            foreach (var (point, hovered) in HighlightedPoints())
            {
                var at = GeoToScreen(point, ShapeShift([point]));
                if (at.X < -20 || at.Y < -20 || at.X > w + 20 || at.Y > h + 20 || !seen.Add(((int)at.X / 4, (int)at.Y / 4))) continue;
                AddDot(at, hovered ? 30 : 22, null, gold, hovered ? 4 : 3);
            }
        }

        if (drawMode == DrawMode.Edit && drawnArea is not null && handles.Count == drawnArea.Points.Count)
        {
            var shift = ShapeShift(drawnArea.Points);
            for (var i = 0; i < handles.Count; i++)
            {
                var at = GeoToScreen(drawnArea.Points[i], shift);
                Canvas.SetLeft(handles[i], at.X - 10);
                Canvas.SetTop(handles[i], at.Y - 10);
            }
        }

        void AddDot(WinPoint at, double size, Brush? background, Brush stroke, double thickness)
        {
            var dot = new Ellipse { Width = size, Height = size, Fill = background, Stroke = stroke, StrokeThickness = thickness, IsHitTestVisible = false };
            Canvas.SetLeft(dot, at.X - size / 2);
            Canvas.SetTop(dot, at.Y - size / 2);
            MapDrawLayer.Children.Add(dot);
        }
    }

    /// <summary>Points of the selected filmstrip items, and the one under the pointer.</summary>
    private IEnumerable<(GeoPoint Point, bool Hovered)> HighlightedPoints()
    {
        if (MapStripToggle?.IsChecked != true) yield break;
        foreach (var item in SelectedStripItems().Take(300)) yield return (new(item.Item.Latitude, item.Item.Longitude), false);
        if (hoveredStripItem is { } hovered) yield return (new(hovered.Item.Latitude, hovered.Item.Longitude), true);
    }

    private void ShowMapHighlights()
    {
        if (MapWebHost.Visibility == Visibility.Visible)
            PostToMap(new { type = "highlight", points = HighlightedPoints().Select(p => new { lat = p.Point.Latitude, lon = p.Point.Longitude, hover = p.Hovered }) });
        else
            RenderDrawLayer();
    }

    private void PushShapeToWeb()
    {
        // While drawing or editing, the surface above the map shows the shape instead.
        var points = drawnArea is null || drawMode != DrawMode.None ? [] : Outline(drawnArea);
        PostToMap(new { type = "setShape", points = points.Select(p => new { lat = p.Latitude, lon = p.Longitude }) });
    }

    private void PostToMap(object message)
    {
        if (mapWebReady && mapWebView?.CoreWebView2 is not null)
            mapWebView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    // ---- The gallery ------------------------------------------------------------------------

    private async void ShowAreaClicked(object sender, RoutedEventArgs e) => await ShowAreaInGalleryAsync();

    private async Task ShowAreaInGalleryAsync()
    {
        if (drawnArea is null) return;
        var year = (MapYearFilter?.SelectedItem as MapFilterOption)?.Value;
        var kind = mapSelectedKind;
        PersistOfflineViewport();
        SaveMapPreferencesToSettings();

        PushNavigationHistory();
        restoringPlace = true;
        ready = false;
        try
        {
            // The map covers the whole library, so the area is shown there, not inside Favorites, an album or a folder.
            LeaveScopes();
            Navigation.SelectedIndex = 0; MemoryDate.Visibility = Visibility.Collapsed;
            // Set after leaving the scopes: leaving a smart collection clears the filters.
            activeArea = drawnArea;
            activeMapBounds = null;
            if (kind is not null) SetKind(kind);
            // The year token uses the date taken, the same rule as the map, whatever the sort order is.
            if (year is not null)
            {
                var other = SearchBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => !t.StartsWith("year:", StringComparison.OrdinalIgnoreCase));
                SearchBox.Text = string.Join(' ', other.Append("year:" + year));
            }
        }
        finally { restoringPlace = false; ready = true; }
        CloseMapView(this, new RoutedEventArgs());
        await Guard(Refresh);
    }

    /// <summary>Opens the map at the last position with the gallery's shape ready to edit.</summary>
    private async Task EditGalleryAreaAsync()
    {
        if (activeArea is null) return;
        drawnArea = activeArea;
        await OpenMapAsync(null);
        areaCount = -1;
        _ = RefreshAreaCountAsync();
        EditAreaClicked(this, new RoutedEventArgs());
    }
}
