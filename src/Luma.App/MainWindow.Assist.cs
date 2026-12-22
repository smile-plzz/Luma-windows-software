using Luma.Core;
using Luma.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Luma.App;

/// <summary>Command palette, search suggestions, automatic updates and the first run.</summary>
public sealed partial class MainWindow
{
    private void InitializeAssist()
    {
        Palette.Closed += async (_, item) =>
        {
            (paletteReturnFocus as Control)?.Focus(FocusState.Programmatic);
            paletteReturnFocus = null;
            if (item is not null) await Guard(item.Run);
        };
        folderWatcher.Changed += id => DispatcherQueue.TryEnqueue(() =>
        {
            changedSources.Add(id);
            // Wait for a quiet moment, so copying many files causes one update.
            updateTimer.Stop();
            updateTimer.Start();
        });
        updateTimer.Tick += async (_, _) => await UpdateChangedSources();
        InitializeWelcome();
    }

    // ---- Command palette -----------------------------------------------------------------

    private object? paletteReturnFocus;

    private async void PaletteShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        e.Handled = true;
        if (Palette.Visibility == Visibility.Visible) { Palette.Close(); return; }
        await Guard(OpenPalette);
    }
    private async void OpenPaletteMenu(object sender, RoutedEventArgs e) => await Guard(OpenPalette);

    private async Task OpenPalette()
    {
        if (!ready || IsUiLocked || activeDialogs > 0 || Welcome.Visibility == Visibility.Visible) return;
        var items = PaletteActions();
        foreach (var album in AlbumsBox.Items.OfType<Album>()) items.Add(new("\uE93C", album.Name, "Album", Go(() => AlbumsBox.SelectedItem = album)));
        foreach (var collection in SmartCollectionsBox.Items.OfType<SmartCollection>()) items.Add(new("\uE945", collection.Name, "Smart collection", Go(() => SmartCollectionsBox.SelectedItem = collection)));
        foreach (var source in Sources.Items.OfType<SourceChoice>().Where(s => s.Id is not null))
        {
            items.Add(new(source.Glyph, source.Label, source.Online ? "Folder" : "Folder, offline", () => BrowseFrom(source.Id!, "")));
            foreach (var folder in (await catalog.FoldersAsync(source.Id!)).Take(200))
                items.Add(new("\uE8B7", folder.Name, "Folder in " + source.Label, () => BrowseFrom(source.Id!, folder.RelativePath)));
        }
        foreach (var tag in await catalog.GetTagsWithCountsAsync())
            items.Add(new("\uE8EC", tag.Tag, "Tag", () => SearchLibrary(tag.Tag.Contains(' ') ? $"tag:\"{tag.Tag}\"" : "tag:" + tag.Tag)));
        paletteReturnFocus = FocusManager.GetFocusedElement(Root.XamlRoot);
        Palette.Open(items, text => new("\uE721", $"Search for \"{text}\"", "Search", () => SearchLibrary(text)));
    }

    private List<PaletteItem> PaletteActions()
    {
        PaletteItem Act(string glyph, string title, Func<Task> run) => new(glyph, title, "Action", run);
        PaletteItem Page(string glyph, string title, string page) => new(glyph, title, "Settings", () => { LeaveMap(); return OpenPage(page); });
        Func<Task> Click(RoutedEventHandler handler) => () => { LeaveMap(); handler(this, new RoutedEventArgs()); return Task.CompletedTask; };
        Func<Task> Layout(int index) => () => { LayoutModeBox.SelectedIndex = index; return Task.CompletedTask; };
        Func<Task> Theme(string name) => () => { settings.Theme = name; settings.Save(); ApplyTheme(); return Task.CompletedTask; };
        return
        [
            new("\uE8B9", "Library", "Go to", Go(() => Navigation.SelectedIndex = 0)),
            new("\uE734", "Favorites", "Go to", Go(() => Navigation.SelectedIndex = 1)),
            new("\uE787", "Memories", "Go to", Go(() => Navigation.SelectedIndex = 2)),
            new("\uE707", "Map", "Go to", Click(OpenMapView)),
            Act("\uE710", "Add folder or drive", Click(AddSource)),
            Act("\uE93C", "New album", Click(NewAlbum)),
            Act("\uE72C", "Refresh all connected sources", Click(RefreshAllSources)),
            Act("\uE71C", "Reset filters", Click(ResetFilters)),
            Act("\uE946", "Show or hide details", () => { LeaveMap(); ClosePages(); InspectorToggle.IsChecked = !InspectorToggle.IsChecked; return ShowDetails(InspectorToggle.IsChecked); }),
            Act("\uE700", "Show or hide sidebar labels", Click(ToggleSidebar)),
            Act("\uE9D9", "Activity", Click(ShowActivity)),
            Act("\uE8C8", "Find duplicates", Click(OpenDuplicatesMenu)),
            Act("\uE765", "Keyboard shortcuts", ShowKeyboardShortcutsDialog),
            Act("\uF0E2", "Layout: natural proportions", Layout(1)),
            Act("\uF0E2", "Layout: uniform grid", Layout(0)),
            Act("\uF0E2", "Layout: moments", Layout(2)),
            Act("\uE706", "Theme: light", Theme("Light")),
            Act("\uE708", "Theme: dark", Theme("Dark")),
            Act("\uE790", "Theme: use Windows setting", Theme("Default")),
            Page("\uE713", "Settings", PageGeneral),
            Page("\uE8B7", "Manage folders and drives", PageLibrary),
            Page("\uEDA2", "Storage and previews", PageStorage),
            Page("\uE72E", "Privacy", PagePrivacy),
            Page("\uE946", "About Luma", PageAbout),
            Page("\uE8EC", "Manage tags", PageTags),
            Page("\uED1A", "Manage exclusions", PageExclusions),
        ];
    }

    private void LeaveMap()
    {
        if (MapOverlay.Visibility == Visibility.Visible) CloseMapView(this, new RoutedEventArgs());
    }

    private Func<Task> Go(Action select) => () => { LeaveMap(); ClosePages(); select(); return Task.CompletedTask; };

    private Task BrowseFrom(string source, string folder)
    {
        LeaveMap();
        ClosePages();
        PushNavigationHistory();
        return BrowseSource(source, folder);
    }

    private async Task SearchLibrary(string text)
    {
        LeaveMap();
        ClosePages();
        PushNavigationHistory();
        ready = false;
        LeaveScopes();
        ClearFilterControls();
        SetKind(null);
        Navigation.SelectedIndex = 0;
        MemoryDate.Visibility = Visibility.Collapsed;
        SearchBox.Text = text;
        ready = true;
        await Refresh();
    }

    // ---- Search suggestions --------------------------------------------------------------

    private SearchVocabulary vocabulary = SearchVocabulary.Empty;

    private async void SearchGotFocus(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (!ready) return;
        var tags = (await catalog.GetTagsWithCountsAsync()).Select(t => t.Tag).ToArray();
        var places = await catalog.PlaceNamesAsync();
        var folders = new List<string>();
        foreach (var source in Sources.Items.OfType<SourceChoice>().Where(s => s.Id is not null))
            folders.AddRange((await catalog.FoldersAsync(source.Id!)).Select(f => f.Name));
        vocabulary = new(tags, places, folders.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    });

    private void SearchLostFocus(object sender, RoutedEventArgs e) => SuggestPopup.IsOpen = false;

    private void ShowSuggestions()
    {
        // Text also changes when a view is restored; only suggest while someone is typing.
        var found = SearchBox.FocusState == FocusState.Unfocused ? [] : SearchSuggestions.For(SearchBox.Text, vocabulary);
        SuggestList.ItemsSource = found;
        SuggestList.SelectedIndex = -1;
        SuggestBorder.Width = SearchHost.ActualWidth;
        SuggestPopup.IsOpen = found.Count > 0;
    }

    private void SearchPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!SuggestPopup.IsOpen) return;
        var count = SuggestList.Items.Count;
        switch (e.Key)
        {
            case VirtualKey.Down: SuggestList.SelectedIndex = SuggestList.SelectedIndex + 1 < count ? SuggestList.SelectedIndex + 1 : -1; break;
            case VirtualKey.Up: SuggestList.SelectedIndex = SuggestList.SelectedIndex < 0 ? count - 1 : SuggestList.SelectedIndex - 1; break;
            case VirtualKey.Escape: SuggestPopup.IsOpen = false; break;
            case VirtualKey.Enter when SuggestList.SelectedItem is SearchSuggestion chosen: UseSuggestion(chosen); break;
            case VirtualKey.Enter: SuggestPopup.IsOpen = false; return;
            default: return;
        }
        e.Handled = true;
    }

    private void SuggestionClicked(object sender, ItemClickEventArgs e) { if (e.ClickedItem is SearchSuggestion chosen) UseSuggestion(chosen); }

    private void UseSuggestion(SearchSuggestion chosen)
    {
        SearchBox.Text = chosen.Search;
        SearchBox.SelectionStart = SearchBox.Text.Length;
        SearchBox.Focus(FocusState.Programmatic);
        SuggestPopup.IsOpen = false;
    }

    // ---- Automatic updates ---------------------------------------------------------------

    private readonly FolderWatcher folderWatcher = new();
    private readonly HashSet<string> changedSources = new();
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private DateTime nextUpdateUtc;

    private void SyncFolderWatcher(IEnumerable<SourceInfo> sources)
    {
        if (!isClosing) folderWatcher.Sync(settings.WatchFolders ? sources.Where(s => s.IsOnline).Select(s => (s.Id, s.RootPath)) : []);
    }

    private async Task UpdateChangedSources()
    {
        if (changedSources.Count == 0 || isClosing) { updateTimer.Stop(); return; }
        // Never interrupt: the timer keeps running and tries again when nothing else is going on.
        if (!ready || scanning || preparing || operation || loading || restoringPlace || IsUiLocked || activeDialogs > 0 || PageOpen
            || MapOverlay.Visibility == Visibility.Visible || Welcome.Visibility == Visibility.Visible || Palette.Visibility == Visibility.Visible
            || GetSelectedCards().Length > 0 || DateTime.UtcNow < nextUpdateUtc) return;
        var ids = changedSources.ToHashSet();
        changedSources.Clear();
        updateTimer.Stop();
        await Guard(async () =>
        {
            var sources = (await Task.Run(() => catalog.SourcesAsync())).Where(s => s.IsOnline && ids.Contains(s.Id)).ToArray();
            if (sources.Length == 0) return;
            var before = (await catalog.SourceCountsAsync()).Values.Sum();
            var started = DateTime.UtcNow;
            await Scan(sources, automatic: true);
            // A slow scan earns a longer rest, so busy folders cannot keep the disk working.
            var rest = Math.Max(15, (DateTime.UtcNow - started).TotalSeconds * 10);
            nextUpdateUtc = DateTime.UtcNow.AddSeconds(rest);
            var added = (await catalog.SourceCountsAsync()).Values.Sum() - before;
            Status.Text = IdleStatus;
            if (added > 0) Notify($"{added:N0} new {(added == 1 ? "item" : "items")} added.");
        }, true);
        if (changedSources.Count > 0) updateTimer.Start();
    }

    /// <summary>Reloads the gallery while keeping the photo you are looking at in place.</summary>
    private async Task RefreshInPlace()
    {
        var (card, inset) = VisibleAnchor();
        var scroll = settings.LayoutMode == "Uniform" ? galleryScroll : adaptiveScroll;
        if (card is null || loadedStart == 0 && (scroll?.VerticalOffset ?? 0) < 40) { await Refresh(); return; }
        var media = card.Item.Media;
        var query = CurrentQuery();
        var position = await Task.Run(() => catalog.LocateAsync(query, media.SourceId, media.RelativePath));
        if (position is not int found) { await Refresh(); return; }
        restoringPlace = true;
        try
        {
            await RefreshGallery(false, Math.Max(0, found - 60));
            var anchor = cards.FirstOrDefault(c => c.Item.Media.SourceId == media.SourceId && c.Item.Media.RelativePath == media.RelativePath);
            if (anchor is not null) await PositionAnchor(anchor, inset);
        }
        finally { restoringPlace = false; }
    }

    // ---- First run -----------------------------------------------------------------------

    private void InitializeWelcome()
    {
        Welcome.FolderRequested += async (_, path) => await AddFirstFolder(path);
        Welcome.LayoutChosen += (_, layout) => LayoutModeBox.SelectedIndex = layout switch { "Adaptive" => 1, "Moments" => 2, _ => 0 };
        Welcome.ThemeChosen += (_, theme) => { settings.Theme = theme; settings.Save(); ApplyTheme(); };
        Welcome.Finished += (_, _) =>
        {
            settings.WelcomeSeen = true;
            settings.Save();
            Welcome.Visibility = Visibility.Collapsed;
        };
        Status.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
        {
            if (Welcome.Visibility == Visibility.Visible) Welcome.SetProgress(Status.Text, scanning);
        });
    }

    private Task AddFirstFolder(string? path) => Guard(async () =>
    {
        var folder = path ?? await PickFolder();
        if (folder is null) return;
        var source = await Task.Run(() => resolver.Register(folder));
        Welcome.ShowLook();
        try { await Scan([new(source.Id, source.RootPath, DateTime.UtcNow, true)], reuseExisting: true); }
        finally { Welcome.SetProgress(Status.Text, false); }
    }, true);

    private async void WelcomeDrop(object sender, DragEventArgs e)
    {
        if (scanning || !e.DataView.Contains(global::Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
        var folder = (await e.DataView.GetStorageItemsAsync()).OfType<global::Windows.Storage.StorageFolder>().FirstOrDefault();
        if (folder is not null) await AddFirstFolder(folder.Path);
    }

    private void ShowWelcomeIfNew()
    {
        if (settings.WelcomeSeen || Sources.Items.Count > 1) return;
        Welcome.Start(settings.LayoutMode, settings.Theme);
        Welcome.SetProgress(IdleStatus, false);
        Welcome.Visibility = Visibility.Visible;
    }
}
