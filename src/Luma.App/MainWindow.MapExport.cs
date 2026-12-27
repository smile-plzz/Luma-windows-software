using Luma.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

public sealed record ExportChoice(string Label)
{
    public DateOnly First { get; init; }
    public DateOnly Last { get; init; }
    public override string ToString() => Label;
}

public sealed record PlaceChoice(string Label, Place? Town, string? SavedName)
{
    public override string ToString() => Label;
}

public sealed partial class MainWindow
{
    private const string WhereView = "Visible map view", WhereArea = "Drawn area", WherePlace = "A place by name",
        WhereSelected = "Selected in the filmstrip", WhereAnywhere = "Anywhere";

    private bool exportFilling, exporting;
    private PlaceChoice? exportPlace;
    private IReadOnlyList<string> savedPlaceNames = [];
    private IReadOnlyList<MapItem>? exportItems; // What the count shows, and what Export writes.
    private CancellationTokenSource? exportCountCancellation, exportRunCancellation;
    private string? exportListFolder, exportCopyFolder;
    private ExportChoice[] exportYears = [], exportMonths = [], exportTrips = [];

    private bool ExportOpen => MapExportPanel.Visibility == Visibility.Visible;

    private async void OpenExportClicked(object sender, RoutedEventArgs e) => await Guard(() => OpenExportAsync(null));
    private async void ExportAreaClicked(object sender, RoutedEventArgs e) => await Guard(() => OpenExportAsync(WhereArea));
    private async void ExportSelectedClicked(object sender, RoutedEventArgs e) => await Guard(() => OpenExportAsync(WhereSelected));

    private async Task OpenExportAsync(string? where)
    {
        CancelDrawing();
        if (MapDrawerToggle.IsChecked == true) MapDrawerToggle.IsChecked = false;
        MapDrawerPanel.Visibility = Visibility.Collapsed;
        MapExportPanel.Visibility = Visibility.Visible;
        if (!exporting) ExportResult.Text = "";

        exportFilling = true;
        try
        {
            FillExportWhere(where ?? ExportWhere.SelectedItem as string ?? (drawnArea is not null ? WhereArea : WhereView));
            if (ExportWhen.SelectedIndex < 0) ExportWhen.SelectedIndex = (MapYearFilter.SelectedItem as MapFilterOption)?.Value is null ? 0 : 1;
        }
        finally { exportFilling = false; }
        ExportCount.Text = "Counting…";
        ExportRunButton.IsEnabled = false;

        // Years, months and trips that have located items, under the map's other filters.
        var query = BuildMapFilterQuery(out _) with { FromTicks = null, BeforeTicks = null };
        var (years, months, trips, names) = await Task.Run(async () =>
        {
            var items = await catalog.QueryMapItemsAsync(query);
            var dated = items.Select(i => LocalDates.Day(i.DateTicks)).ToArray();
            var y = dated.GroupBy(d => d.Year).OrderByDescending(g => g.Key)
                .Select(g => new ExportChoice($"{g.Key} · {g.Count():N0}") { First = new(g.Key, 1, 1), Last = new(g.Key, 12, 31) }).ToArray();
            var m = dated.GroupBy(d => new DateOnly(d.Year, d.Month, 1)).OrderByDescending(g => g.Key)
                .Select(g => new ExportChoice($"{g.Key:MMMM yyyy} · {g.Count():N0}") { First = g.Key, Last = g.Key.AddMonths(1).AddDays(-1) }).ToArray();
            var places = PlaceIndex.Shared;
            var t = TripFinder.Find(items).Select(trip =>
            {
                var town = places.Nearest(trip.Latitude, trip.Longitude, 100)?.Name ?? $"{trip.Latitude:0.0}, {trip.Longitude:0.0}";
                var span = trip.First == trip.Last ? $"{trip.First:d MMM yyyy}" : $"{trip.First:d MMM} – {trip.Last:d MMM yyyy}";
                return new ExportChoice($"{span} · {town} · {trip.Count:N0}") { First = trip.First, Last = trip.Last };
            }).ToArray();
            return (y, m, t, await catalog.SavedPlaceNamesAsync());
        });
        (exportYears, exportMonths, exportTrips, savedPlaceNames) = (years, months, trips, names);

        exportFilling = true;
        try { FillExportWhenValue((MapYearFilter.SelectedItem as MapFilterOption)?.Value); }
        finally { exportFilling = false; }
        _ = RefreshExportCountAsync();
    }

    private void CloseExport()
    {
        MapExportPanel.Visibility = Visibility.Collapsed;
        exportCountCancellation?.Cancel();
    }

    private void CloseExportClicked(object sender, RoutedEventArgs e) => CloseExport();

    private void FillExportWhere(string wanted)
    {
        var options = new List<string> { WhereView };
        if (drawnArea is not null) options.Add(WhereArea);
        options.Add(WherePlace);
        if (MapFilmstripList.SelectedItems.Count > 0) options.Add(WhereSelected);
        options.Add(WhereAnywhere);
        ExportWhere.ItemsSource = options;
        ExportWhere.SelectedItem = options.Contains(wanted) ? wanted : WhereView;
        ExportPlacePanel.Visibility = ExportWhere.SelectedItem as string == WherePlace ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FillExportWhenValue(string? preferredYear = null)
    {
        var choices = ExportWhen.SelectedIndex switch { 1 => exportYears, 2 => exportMonths, 3 => exportTrips, _ => [] };
        var previous = (ExportWhenValue.SelectedItem as ExportChoice)?.First;
        ExportWhenValue.ItemsSource = choices;
        ExportWhenValue.SelectedIndex = choices.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(choices,
            c => preferredYear is not null ? c.First.Year.ToString() == preferredYear : c.First == previous));
        ExportWhenValue.Visibility = ExportWhen.SelectedIndex is 1 or 2 or 3 ? Visibility.Visible : Visibility.Collapsed;
        ExportCustomDates.Visibility = ExportWhen.SelectedIndex == 4 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ExportWhenChanged(object sender, SelectionChangedEventArgs e)
    {
        if (exportFilling) return;
        exportFilling = true;
        try { FillExportWhenValue(); }
        finally { exportFilling = false; }
        _ = RefreshExportCountAsync();
    }

    private void ExportWhereChanged(object sender, SelectionChangedEventArgs e)
    {
        if (exportFilling) return;
        ExportPlacePanel.Visibility = ExportWhere.SelectedItem as string == WherePlace ? Visibility.Visible : Visibility.Collapsed;
        _ = RefreshExportCountAsync();
    }

    private void ExportScopeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!exportFilling) _ = RefreshExportCountAsync();
    }

    private void ExportDateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        if (!exportFilling) _ = RefreshExportCountAsync();
    }

    private void ExportOptionChanged(object sender, RoutedEventArgs e)
    {
        if (ExportCopy is null || ExportCopyFolderPanel is null) return; // While the panel is being built.
        ExportCopyFolderPanel.Visibility = ExportCopy.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ExportListFolderPanel.Visibility = ExportFormats().Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateExportButton();
    }

    // ---- Place by name ----------------------------------------------------------------------

    private void ExportPlaceTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        exportPlace = null;
        sender.ItemsSource = PlaceChoices(sender.Text);
        _ = RefreshExportCountAsync();
    }

    private PlaceChoice[] PlaceChoices(string text)
    {
        text = text.Trim();
        if (text.Length < 2) return [];
        var saved = savedPlaceNames.Where(n => n.Contains(text, StringComparison.CurrentCultureIgnoreCase)).Take(5)
            .Select(n => new PlaceChoice(n + " (saved in your library)", null, n));
        var towns = PlaceIndex.Shared.Search(text, 8).Select(t => new PlaceChoice(t.Label, t, null));
        return saved.Concat(towns).ToArray();
    }

    private void ExportPlaceChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args) =>
        ChoosePlace(args.SelectedItem as PlaceChoice);

    private void ExportPlaceSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) =>
        ChoosePlace(args.ChosenSuggestion as PlaceChoice ?? PlaceChoices(args.QueryText).FirstOrDefault());

    private void ChoosePlace(PlaceChoice? choice)
    {
        if (choice is null) return;
        exportPlace = choice;
        ExportPlaceBox.Text = choice.Label;
        ExportRadius.Visibility = choice.Town is not null ? Visibility.Visible : Visibility.Collapsed;
        _ = RefreshExportCountAsync();
    }

    // ---- What will be exported --------------------------------------------------------------

    private void SelectionForExportChanged()
    {
        if (!ExportOpen) return;
        var wanted = ExportWhere.SelectedItem as string ?? WhereView;
        exportFilling = true;
        try { FillExportWhere(wanted); }
        finally { exportFilling = false; }
        if (wanted == WhereSelected) _ = RefreshExportCountAsync();
    }

    private void ViewForExportChanged()
    {
        if (ExportOpen && ExportWhere.SelectedItem as string == WhereView) _ = RefreshExportCountAsync();
    }

    private void AreaForExportChanged()
    {
        if (ExportOpen) SelectionForExportChanged();
        if (ExportOpen && ExportWhere.SelectedItem as string is WhereArea or WhereView) _ = RefreshExportCountAsync();
    }

    /// <summary>The query for the chosen dates and place, or why there is none yet.</summary>
    private LibraryQuery? ExportQuery(out string problem)
    {
        problem = "";
        var query = BuildMapFilterQuery(out _);
        query = query with { FromTicks = null, BeforeTicks = null };
        if (ExportWhen.SelectedIndex is 1 or 2 or 3)
        {
            if (ExportWhenValue.SelectedItem is not ExportChoice choice)
            {
                problem = ExportWhen.SelectedIndex == 3 ? "No trips found. A trip is a run of days more than 50 km from home." : "No dated items with a location.";
                return null;
            }
            var (from, before) = LocalDates.Range(choice.First, choice.Last);
            query = query with { FromTicks = from, BeforeTicks = before };
        }
        else if (ExportWhen.SelectedIndex == 4)
        {
            if (ExportFrom.Date is not { } first || ExportTo.Date is not { } last) { problem = "Choose both dates."; return null; }
            var (from, before) = LocalDates.Range(DateOnly.FromDateTime(first.LocalDateTime), DateOnly.FromDateTime(last.LocalDateTime));
            query = query with { FromTicks = from, BeforeTicks = before };
        }

        switch (ExportWhere.SelectedItem as string)
        {
            case WhereView:
                query = query with { MapBounds = GetMapViewBounds() };
                break;
            case WhereArea:
                if (drawnArea is null) { problem = "Draw an area on the map first."; return null; }
                query = query with { Area = drawnArea };
                break;
            case WherePlace:
                if (exportPlace is null) { problem = "Type a place and choose it from the list."; return null; }
                if (exportPlace.Town is { } town)
                {
                    var km = ExportRadius.SelectedIndex switch { 0 => 10, 2 => 50, 3 => 100, _ => 25 };
                    query = query with { Area = AreaShape.Circle(new(town.Latitude, town.Longitude), km) };
                }
                else query = query with { Search = $"{query.Search} location:\"{exportPlace.SavedName!.Replace("\"", "")}\"".Trim() };
                break;
        }
        return query;
    }

    private async Task RefreshExportCountAsync()
    {
        // A running export keeps the list it started with; counting again waits until it ends.
        if (!ExportOpen || exporting) return;
        exportCountCancellation?.Cancel();
        var cancellation = exportCountCancellation = new();
        var ct = cancellation.Token;
        exportItems = null;
        UpdateExportButton();
        ExportNote.Text = "";
        try
        {
            await Task.Delay(120, ct);
            IReadOnlyList<MapItem> items;
            if (ExportWhere.SelectedItem as string == WhereSelected)
            {
                items = SelectedStripItems().Select(i => i.Item).OrderByDescending(i => i.DateTicks).ToArray();
                ExportNote.Text = "Exactly the selected items. The date choice does not apply.";
            }
            else
            {
                var query = ExportQuery(out var problem);
                if (query is null) { ExportCount.Text = problem; return; }
                ExportCount.Text = "Counting…";
                items = await Task.Run(() => catalog.QueryMapItemsAsync(query, ct), ct);
                ct.ThrowIfCancellationRequested();
                BuildMapFilterQuery(out var filters);
                ExportNote.Text = "Only items with a location are exported." + (filters > 0 ? " The map's filters apply too." : "");
            }
            exportItems = items;
            ExportCount.Text = items.Count == 1 ? "1 item matches" : $"{items.Count:N0} items match";
            UpdateExportButton();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!ct.IsCancellationRequested) ExportCount.Text = "Could not count the items. Change a choice to try again.";
        }
    }

    private List<ExportFormat> ExportFormats()
    {
        var formats = new List<ExportFormat>();
        if (ExportCsv.IsChecked == true) formats.Add(ExportFormat.Csv);
        if (ExportGeoJson.IsChecked == true) formats.Add(ExportFormat.GeoJson);
        if (ExportKml.IsChecked == true) formats.Add(ExportFormat.Kml);
        return formats;
    }

    private void UpdateExportButton()
    {
        if (ExportRunButton is null || ExportCopy is null) return;
        var formats = ExportFormats().Count;
        var copy = ExportCopy.IsChecked == true;
        ExportRunButton.IsEnabled = !exporting && exportItems is { Count: > 0 } && (formats > 0 || copy)
            && (formats == 0 || exportListFolder is not null) && (!copy || exportCopyFolder is not null);
    }

    private async void ChooseListFolderClicked(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (await PickFolder() is not { } folder) return;
        exportListFolder = folder;
        ExportListFolderText.Text = "Files go to " + folder;
        ExportListFolderText.Visibility = Visibility.Visible;
        UpdateExportButton();
    });

    private async void ChooseCopyFolderClicked(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (await PickFolder() is not { } folder) return;
        exportCopyFolder = folder;
        ExportCopyFolderText.Text = $"Copies go to {folder}. Originals are only read, never moved or changed.";
        UpdateExportButton();
    });

    private void CancelExportClicked(object sender, RoutedEventArgs e) => exportRunCancellation?.Cancel();

    private async void RunExportClicked(object sender, RoutedEventArgs e) => await Guard(RunExportAsync);

    private async Task RunExportAsync()
    {
        if (exporting || exportItems is not { Count: > 0 } items) return;
        var formats = ExportFormats();
        var copyTo = ExportCopy.IsChecked == true ? exportCopyFolder : null;
        var listTo = formats.Count > 0 ? exportListFolder : null;
        if (copyTo is null && listTo is null) return;

        exporting = true;
        var cancellation = exportRunCancellation = new();
        var ct = cancellation.Token;
        ExportProgressPanel.Visibility = Visibility.Visible;
        ExportProgress.IsIndeterminate = true;
        ExportResult.Text = "";
        UpdateExportButton();
        var report = new List<string>();
        try
        {
            var roots = (await Task.Run(() => catalog.SourcesAsync(ct), ct)).ToDictionary(s => s.Id, s => s.RootPath, StringComparer.Ordinal);
            if (listTo is not null)
            {
                var name = $"luma-map-{DateTime.Now:yyyy-MM-dd}";
                var written = await Task.Run(() =>
                {
                    var places = PlaceIndex.Shared;
                    var rows = items.Select(i => MapExport.Row(i, roots, places)).ToArray();
                    return MapExport.Write(rows, formats, listTo, name, ct);
                }, ct);
                report.Add($"Saved {string.Join(", ", written.Select(Path.GetFileName))} to {listTo}.");
            }
            if (copyTo is not null)
            {
                ExportProgress.IsIndeterminate = false;
                var progress = new Progress<(int Done, int Total)>(p =>
                {
                    ExportProgress.Value = p.Total == 0 ? 0 : (double)p.Done / p.Total;
                    ExportCount.Text = $"Copying {p.Done:N0} of {p.Total:N0}";
                });
                var copied = await Task.Run(() => MapCopy.RunAsync(items, resolver, roots, copyTo, progress, ct));
                report.Add(copied.Cancelled ? $"Stopped. {copied.Copied:N0} copied." : $"Copied {copied.Copied:N0} to {copyTo}.");
                var skipped = copied.Unplugged.Select(p => "Drive unplugged: " + p).Concat(copied.Failed.Select(p => "Could not copy: " + p)).ToArray();
                if (skipped.Length > 0)
                {
                    var list = FileTransfer.ResolveUniquePath(Path.Combine(copyTo, "luma-skipped-files.txt"));
                    await File.WriteAllLinesAsync(list, skipped, CancellationToken.None);
                    if (copied.Unplugged.Count > 0) report.Add($"{copied.Unplugged.Count:N0} skipped because their drive is unplugged.");
                    if (copied.Failed.Count > 0) report.Add($"{copied.Failed.Count:N0} could not be copied.");
                    report.AddRange(skipped.Take(5));
                    report.Add($"The full list is in {Path.GetFileName(list)}.");
                }
            }
            ExportCount.Text = items.Count == 1 ? "1 item matches" : $"{items.Count:N0} items match";
        }
        catch (OperationCanceledException) { report.Add("Export cancelled. Files already finished are kept."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { report.Add(ex.Message); }
        finally
        {
            exporting = false;
            ExportProgressPanel.Visibility = Visibility.Collapsed;
            ExportResult.Text = string.Join("\n", report);
            // The panel scrolls; skipped files must not be left out of sight.
            ExportResult.UpdateLayout();
            ExportResult.StartBringIntoView();
            UpdateExportButton();
            _ = RefreshExportCountAsync();
        }
    }
}
