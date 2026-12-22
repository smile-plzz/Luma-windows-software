using Luma.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Luma.App;

/// <summary>Sidebar, header, date scrubber and toasts: everything around the gallery itself.</summary>
public sealed partial class MainWindow
{
    private const string IdleStatus = "Up to date";
    private const double RailWidth = 56, SidebarWidth = 232, NarrowWindow = 860;

    private string? kindFilter;
    private Album? contextAlbum;
    private SmartCollection? contextCollection;
    private bool narrowSidebarOpen;
    private readonly DispatcherTimer scrubberTimer = new() { Interval = TimeSpan.FromMilliseconds(90) };
    private readonly DispatcherTimer toastTimer = new();

    private void InitializeShell()
    {
        Busy.RegisterPropertyChangedCallback(ProgressRing.IsActiveProperty, (_, _) =>
            IdleIcon.Visibility = Busy.IsActive ? Visibility.Collapsed : Visibility.Visible);
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 720;
            presenter.PreferredMinimumHeight = 540;
        }
        scrubberTimer.Tick += (_, _) => { scrubberTimer.Stop(); UpdateScrubberPosition(); };
        toastTimer.Tick += (_, _) => HideToast();
        Root.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width >= NarrowWindow) narrowSidebarOpen = false;
            ApplySidebarWidth();
        };
    }

    // ---- Where you are -------------------------------------------------------------------

    /// <summary>The highlighted view, or null when an album, collection or drive is highlighted instead.</summary>
    private string? NavKey => (Navigation.SelectedItem as FrameworkElement)?.Tag as string;

    /// <summary>
    /// Saved views keep the numbering used before v0.8 (Photos and Videos were separate destinations),
    /// so settings files stay readable in both directions.
    /// </summary>
    private int SavedNavigation => NavKey switch
    {
        "Favorites" => 3,
        "Memories" => 4,
        _ => kindFilter switch { "photo" => 1, "video" => 2, _ => 0 }
    };

    private void RestoreNavigation(int saved, string? kind)
    {
        var scoped = SelectedAlbum is not null || SelectedSource is not null;
        Navigation.SelectedIndex = saved switch { 3 => 1, 4 => 2, _ => scoped ? -1 : 0 };
        SetKind(kind ?? saved switch { 1 => "photo", 2 => "video", _ => null });
    }

    private void UpdateHeading() => Heading.Text =
        (SmartCollectionsBox.SelectedItem as SmartCollection)?.Name
        ?? (AlbumsBox.SelectedItem as Album)?.Name
        ?? (IsMemories ? "On this day" : NavKey == "Favorites" ? "Favorites" : SourceHeading() ?? "Library");

    private string? SourceHeading()
    {
        if (SelectedSource is null) return null;
        var folder = FolderFilter.Text.Trim().TrimEnd('\\', '/');
        return folder.Length > 0 ? Path.GetFileName(folder) : ((SourceChoice)Sources.SelectedItem).Label;
    }

    private static string SourceName(SourceInfo source, IReadOnlyDictionary<string, string> labels)
    {
        if (labels.TryGetValue(source.Id, out var label) && label.Length > 0) return label;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(source.RootPath));
        return name.Length > 0 ? name : source.RootPath;
    }

    /// <summary>Leaves the current album, collection and drive. A collection takes its own filters with it.</summary>
    private void LeaveScopes(bool keepAlbum = false, bool keepSource = false)
    {
        if (SmartCollectionsBox.SelectedItem is not null)
        {
            SmartCollectionsBox.SelectedItem = null;
            ClearFilterControls();
            SetKind(null);
        }
        if (!keepAlbum) AlbumsBox.SelectedItem = null;
        if (!keepSource) Sources.SelectedIndex = 0;
        FolderFilter.Text = "";
    }

    /// <summary>Clears search and every filter control. Callers hold <c>ready</c> false so nothing re-queries.</summary>
    private void ClearFilterControls()
    {
        SearchBox.Text = "";
        filterOrientation = null; OrientationFilterBox.SelectedIndex = 0;
        filterMinLength = null; MinSizeFilterBox.SelectedIndex = 0;
        filterUntaggedOnly = false; UntaggedFilterToggle.IsChecked = false;
        filterHasGpsOnly = false; HasGpsFilterToggle.IsChecked = false;
        activeMapBounds = null; FilterFromDate.Date = null; FilterToDate.Date = null; TagFilterBox.SelectedItem = null;
        settings.CommonOnly = false; CommonToggle.IsChecked = false;
        settings.IncludeDescendants = true; RecursiveToggle.IsChecked = true;
        ClearDateRange();
    }

    private async void ClearFiltersClicked(object sender, RoutedEventArgs e)
    {
        PushNavigationHistory();
        ready = false;
        ClearFilterControls();
        settings.Save();
        ready = true;
        await Guard(Refresh);
    }

    private async void NavigationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || restoringPlace || Navigation.SelectedIndex < 0) return;
        ClosePages();
        PushNavigationHistory();
        ready = false;
        LeaveScopes();
        MemoryDate.Visibility = IsMemories ? Visibility.Visible : Visibility.Collapsed;
        if (IsMemories)
        {
            MemoryDate.MaxDate = DateTimeOffset.Now; MemoryDate.Date = DateTimeOffset.Now;
            settings.GroupIndex = 1; GroupBox.SelectedIndex = 1;
            settings.SortIndex = 4; SortBox.SelectedIndex = 4;
            settings.Descending = true; DescendingButton.IsChecked = true;
        }
        ready = true;
        settings.Save(); ClearDateRange(); await Guard(Refresh);
    }

    private async void SourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (suppressFilterEvents > 0 || !ready || restoringPlace) return;
        if (Sources.SelectedItem is null) { Navigation.SelectedIndex = 0; return; }
        if (SelectedSource == activeQuery?.SourceId && activeQuery is not null) return;
        ClosePages();
        PushNavigationHistory();
        ready = false;
        LeaveScopes(keepSource: true);
        Navigation.SelectedIndex = SelectedSource is null ? 0 : -1; MemoryDate.Visibility = Visibility.Collapsed;
        ready = true;
        ClearDateRange(); await Guard(Refresh);
    }

    private void SetKind(string? kind)
    {
        kindFilter = kind;
        KindBar.SelectedItem = KindBar.Items[kind switch { "photo" => 1, "video" => 2, _ => 0 }];
    }

    private async void KindChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var kind = sender.Items.IndexOf(sender.SelectedItem) switch { 1 => "photo", 2 => "video", _ => (string?)null };
        if (kind == kindFilter || !ready || restoringPlace) return;
        PushNavigationHistory();
        kindFilter = kind;
        ClearDateRange(); await Guard(Refresh);
    }

    // ---- Sidebar -------------------------------------------------------------------------

    private bool SidebarIsRail => Root.ActualWidth is > 0 and < NarrowWindow ? !narrowSidebarOpen : settings.SidebarCollapsed;

    private void ToggleSidebar(object sender, RoutedEventArgs e)
    {
        if (Root.ActualWidth < NarrowWindow) narrowSidebarOpen = !narrowSidebarOpen;
        else { settings.SidebarCollapsed = !settings.SidebarCollapsed; settings.Save(); }
        ApplySidebarWidth();
    }

    private void ApplySidebarWidth()
    {
        var rail = SidebarIsRail;
        var width = rail ? RailWidth : SidebarWidth;
        if (SidebarColumn.Width.Value == width && SidebarSections.Visibility == (rail ? Visibility.Collapsed : Visibility.Visible)) return;
        SidebarColumn.Width = new GridLength(width);
        var labels = rail ? Visibility.Collapsed : Visibility.Visible;
        SidebarSections.Visibility = labels;
        foreach (var label in new FrameworkElement[] { NavLibraryText, NavFavoritesText, NavMemoriesText, NavMapText, NavSettingsText, ActivityText })
            label.Visibility = labels;
    }

    private void ApplyCollapsibleState()
    {
        ApplySidebarWidth();
        AlbumsSection.Visibility = settings.AlbumsExpanded ? Visibility.Visible : Visibility.Collapsed;
        SmartCollectionsSection.Visibility = settings.SmartCollectionsExpanded ? Visibility.Visible : Visibility.Collapsed;
        SourcesSection.Visibility = settings.SourcesExpanded ? Visibility.Visible : Visibility.Collapsed;
        AnimateChevronRotation(AlbumsChevron, settings.AlbumsExpanded);
        AnimateChevronRotation(SmartCollectionsChevron, settings.SmartCollectionsExpanded);
        AnimateChevronRotation(SourcesChevron, settings.SourcesExpanded);
        UpdateSidebarCounts();
    }

    private void UpdateSidebarCounts(int? albumsCount = null, int? collectionsCount = null, int? sourcesCount = null)
    {
        if (albumsCount.HasValue) cachedAlbumsCount = albumsCount.Value;
        if (collectionsCount.HasValue) cachedCollectionsCount = collectionsCount.Value;
        if (sourcesCount.HasValue) cachedSourcesCount = sourcesCount.Value;
        AlbumsEmpty.Visibility = cachedAlbumsCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        AlbumsHeaderLabel.Text = settings.AlbumsExpanded ? "Albums" : $"Albums ({cachedAlbumsCount})";
        SmartCollectionsHeaderLabel.Text = settings.SmartCollectionsExpanded ? "Smart collections" : $"Smart collections ({cachedCollectionsCount})";
        SourcesHeaderLabel.Text = settings.SourcesExpanded ? "Folders & drives" : $"Folders & drives ({cachedSourcesCount})";
    }

    private void SidebarItemChanging(ListViewBase sender, ContainerContentChangingEventArgs e)
    {
        if (e.InRecycleQueue) return;
        AutomationProperties.SetName(e.ItemContainer, e.Item is CachedFolder folder ? folder.Name : e.Item?.ToString() ?? "");
        // "All sources" is the unfiltered state behind Library, so it needs no row of its own.
        e.ItemContainer.Visibility = e.Item is SourceChoice { Id: null } ? Visibility.Collapsed : Visibility.Visible;
    }

    private static T? ItemUnder<T>(object source) where T : class
    {
        for (var element = source as FrameworkElement; element is not null; element = VisualTreeHelper.GetParent(element) as FrameworkElement)
            if (element.DataContext is T item) return item;
        return null;
    }

    private void AlbumRightTapped(object sender, RightTappedRoutedEventArgs e) => contextAlbum = ItemUnder<Album>(e.OriginalSource);
    private void SmartCollectionRightTapped(object sender, RightTappedRoutedEventArgs e) => contextCollection = ItemUnder<SmartCollection>(e.OriginalSource);
    // Click handlers read the context item before this runs, so the next keyboard menu uses the selection.
    private void AlbumMenuClosed(object sender, object e) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => contextAlbum = null);
    private void SmartCollectionMenuClosed(object sender, object e) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => contextCollection = null);

    private void ShowElapsed()
    {
        WorkElapsed.Text = workClock.IsRunning ? workClock.Elapsed.ToString(@"hh\:mm\:ss") : "";
        WorkElapsed.Visibility = workClock.IsRunning ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FinishSelecting(object sender, RoutedEventArgs e)
    {
        SelectMode.IsChecked = false;
        ClearAllSelections();
        SelectModeChanged(sender, e);
    }

    /// <summary>The selection bar drops its labels when the gallery is too narrow to show them.</summary>
    private void UpdateSelectionLabels(double galleryWidth)
    {
        var labels = galleryWidth >= 700 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var label in new[] { FavoriteLabel, AlbumActionLabel, TagActionLabel, MoveActionLabel, DeleteActionLabel }) label.Visibility = labels;
    }

    // Clicking the destination that is already selected still leaves an open page.
    private void SidebarItemClick(object sender, ItemClickEventArgs e) => ClosePages();

    private void InitializeDetails()
    {
        // Menu toggles have no Checked event, so watch the property to catch both clicks and code.
        foreach (var toggle in new[] { MapDrawerToggle, MapStripToggle })
            toggle.RegisterPropertyChangedCallback(ToggleMenuFlyoutItem.IsCheckedProperty, (_, _) => MapChromeToggled(this, new RoutedEventArgs()));
        MapPinModeToggle.RegisterPropertyChangedCallback(ToggleMenuFlyoutItem.IsCheckedProperty, (_, _) => MapPinModeToggled(this, new RoutedEventArgs()));
        Details.CloseRequested += (s, e) => { InspectorToggle.IsChecked = false; InspectorChanged(s, e); };
        Details.OpenRequested += OpenSelected;
        Details.RevealRequested += RevealSelected;
        Details.MapRequested += ShowSelectedOnMap;
        Details.PinRequested += PinSelectedOnMap;
        Details.AlbumRequested += AddToAlbum;
        Details.TagsAdded += async (_, tags) => await Guard(() => ChangeTags(TagText.Split(tags), []), true);
        Details.TagRemoved += async (_, tag) => await Guard(() => ChangeTags([], [tag]), true);
    }

    // ---- Date scrubber -------------------------------------------------------------------

    private bool ScrubberApplies => !IsMemories && !settings.FavoritesFirst && settings.SortIndex is (0 or 1 or 4) && fromTicks is null && beforeTicks is null;

    private void UpdateScrubber()
    {
        var show = ScrubberApplies && monthBuckets.Count > 1;
        Scrubber.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        Scrubber.SetMonths(settings.Descending ? monthBuckets : monthBuckets.Reverse().ToArray());
        ScheduleScrubberUpdate();
    }

    private void ScheduleScrubberUpdate()
    {
        if (!scrubberTimer.IsEnabled) scrubberTimer.Start();
    }

    private void UpdateScrubberPosition()
    {
        if (Scrubber.Visibility == Visibility.Visible && VisibleAnchor().Card is MediaCard card)
            Scrubber.SetCurrent(MonthOf(card));
    }

    private static string MonthOf(MediaCard card) => card.Date.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);

    private async void ScrubberMonthInvoked(object? sender, MonthBucket month) => await Guard(() => JumpToMonth(month));

    /// <summary>Scrolls the whole timeline to a month, loading a window around it only when needed.</summary>
    private async Task JumpToMonth(MonthBucket month)
    {
        if (!ready || restoringPlace || loading) return;
        var index = -1;
        for (var i = 0; i < cards.Count; i++) if (MonthOf(cards[i]) == month.Month) { index = i; break; }
        // The first loaded card only marks the start of its month when nothing earlier is missing.
        if (index > 0 || (index == 0 && loadedStart == 0))
        {
            restoringPlace = true;
            try { await PositionAnchor(cards[index], 52); }
            finally { restoringPlace = false; }
            SchedulePlaceSave();
        }
        else if (TimelinePosition.OffsetOf(monthBuckets, month.Month, settings.Descending) is long offset)
        {
            await RefreshGallery(true, (int)Math.Min(offset, int.MaxValue));
        }
        ScheduleScrubberUpdate();
    }

    // ---- Toasts --------------------------------------------------------------------------

    private void ShowToast(string text)
    {
        ToastText.Text = text;
        Toast.Margin = new Thickness(16, 0, 16, MapOverlay.Visibility == Visibility.Visible ? 112 : 72);
        if (Toast.Visibility != Visibility.Visible)
        {
            Toast.Visibility = Visibility.Visible;
            AnimatePanelEntrance(Toast, 0f, 12f, 160);
        }
        // Longer messages stay longer: about 60 ms per character, between 4 and 10 seconds.
        toastTimer.Stop();
        toastTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(text.Length * 60, 4000, 10000));
        toastTimer.Start();
        (FrameworkElementAutomationPeer.FromElement(ToastText) ?? FrameworkElementAutomationPeer.CreatePeerForElement(ToastText))
            ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void HideToast()
    {
        toastTimer.Stop();
        Toast.Visibility = Visibility.Collapsed;
    }

    private void ToastPointerEntered(object sender, PointerRoutedEventArgs e) => toastTimer.Stop();
    private void ToastPointerExited(object sender, PointerRoutedEventArgs e) => toastTimer.Start();
}
