using System.Collections.ObjectModel;
using Luma.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;

namespace Luma.App;

public sealed partial class MainWindow
{
    private readonly ObservableCollection<GalleryRow> galleryRows = new();
    private ScrollViewer? galleryScroll;
    private LibraryQuery? activeQuery;
    private GalleryCursor? cursor;
    private bool loading, exhausted;
    private int suppressFilterEvents;
    private int GridColumns { get; set; } = 1;
    private int peakDecoded;
    private long? beforeTicks, fromTicks;
    private string? selectedMonth;
    private IReadOnlyList<MonthBucket> monthBuckets = Array.Empty<MonthBucket>();
    private LibraryQuery? monthQuery;
    private long libraryTotal;

    // Visual Filter Fields
    private string? filterOrientation;
    private bool filterUntaggedOnly;
    private long? filterMinLength;
    private bool filterHasGpsOnly;
    private GeoBounds? activeMapBounds;

    private int cachedAlbumsCount, cachedCollectionsCount, cachedSourcesCount;

    private bool IsMemories => NavKey == "Memories";
    private DateOnly MemoryDay => DateOnly.FromDateTime((MemoryDate.Date ?? DateTimeOffset.Now).LocalDateTime);
    private bool Grouped => settings.GroupIndex > 0 && settings.SortIndex is 0 or 1 or 4;
    private string? SelectedAlbum => (AlbumsBox.SelectedItem as Album)?.Id;

    private void ApplyViewSettings()
    {
        settings.SortIndex = Math.Clamp(settings.SortIndex, 0, 8);
        settings.GroupIndex = Math.Clamp(settings.GroupIndex, 0, 4);
        settings.ThumbnailSize = Math.Clamp(settings.ThumbnailSize, 120, 320);
        SortBox.SelectedIndex = settings.SortIndex;
        GroupBox.SelectedIndex = settings.GroupIndex;
        DescendingButton.IsChecked = settings.Descending;
        DescendingIcon.Glyph = settings.Descending ? "\uE74B" : "\uE74A";
        ThumbnailSlider.Value = settings.ThumbnailSize;
        NamesToggle.IsChecked = settings.ShowNames;
        DetailsToggle.IsChecked = settings.ShowDetails;
        ShowExactTimeToggle.IsChecked = settings.ShowExactTime;
        FitToggle.IsChecked = settings.FitImages;
        CompactToggle.IsChecked = settings.Compact;
        CommonToggle.IsChecked = settings.CommonOnly;
        RecursiveToggle.IsChecked = settings.IncludeDescendants;
        FavoritesFirstToggle.IsChecked = settings.FavoritesFirst;
        StackSimilarToggle.IsChecked = settings.StackSimilar;
        LayoutModeBox.SelectedIndex = settings.LayoutMode switch
        {
            "Adaptive" => 1,
            "Moments" => 2,
            _ => 0
        };
        ApplyCollapsibleState();
    }

    private void ToggleAlbumsSection(object sender, RoutedEventArgs e) { settings.AlbumsExpanded = !settings.AlbumsExpanded; ApplyCollapsibleState(); settings.Save(); }
    private void ToggleSmartCollectionsSection(object sender, RoutedEventArgs e) { settings.SmartCollectionsExpanded = !settings.SmartCollectionsExpanded; ApplyCollapsibleState(); settings.Save(); }
    private void ToggleSourcesSection(object sender, RoutedEventArgs e) { settings.SourcesExpanded = !settings.SourcesExpanded; ApplyCollapsibleState(); settings.Save(); }

    private ScrollViewer? GalleryScroll => galleryScroll ??= Descendant<ScrollViewer>(GalleryList);

    private void LayoutModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || restoringPlace) return;
        var (anchor, inset) = VisibleAnchor();
        settings.LayoutMode = LayoutModeBox.SelectedIndex switch
        {
            1 => "Adaptive",
            2 => "Moments",
            _ => "Uniform"
        };
        settings.Save();
        foreach (var card in cards) card.UpdateView();
        _ = Guard(async () => { await Relayout(anchor, inset); ScheduleScrubberUpdate(); });
    }

    private async void StackModeChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || restoringPlace) return;
        settings.StackSimilar = StackSimilarToggle.IsChecked == true;
        settings.Save();
        await Guard(Refresh);
    }

    /// <summary>Builds every row again from the first loaded photo. Loading more photos never needs this.</summary>
    private void RebuildRows()
    {
        var built = JustifiedRowBuilder.Build(cards, CurrentRowLayout());
        var same = 0;
        while (same < galleryRows.Count && same < built.Count
            && galleryRows[same].GroupHeader == built[same].GroupHeader
            && galleryRows[same].Items.SequenceEqual(built[same].Items)) same++;
        for (var i = same; i < built.Count; i++)
            if (i < galleryRows.Count) galleryRows[i] = built[i];
            else galleryRows.Add(built[i]);
        while (galleryRows.Count > built.Count) galleryRows.RemoveAt(galleryRows.Count - 1);
    }

    /// <summary>Picks the column count for the chosen thumbnail size, then widens tiles so columns fill the row.</summary>
    private bool FitTilesToWidth()
    {
        const double scrollBarReserve = 16;
        var available = GalleryList.ActualWidth - scrollBarReserve;
        double width = settings.ThumbnailSize;
        if (available > width)
        {
            var columns = Math.Max(1, Math.Floor(available / (width + settings.TileGap)));
            width = Math.Floor(available / columns - settings.TileGap);
            GridColumns = (int)columns;
        }
        if (Math.Abs(width - settings.TileWidth) < 1) return false;
        settings.TileWidth = width;
        return true;
    }

    private LibraryQuery CurrentQuery() => new(
        SelectedSource,
        SearchBox.Text.Trim(),
        kindFilter,
        NavKey == "Favorites" || (SmartCollectionsBox.SelectedItem as SmartCollection)?.Favorite == true,
        (MediaSort)settings.SortIndex,
        0,
        120,
        FolderFilter.Text.Trim(),
        settings.Descending,
        SelectedAlbum,
        settings.IncludeDescendants,
        settings.CommonOnly,
        beforeTicks,
        MemoriesOn: IsMemories ? MemoryDay : null,
        FromTicks: fromTicks,
        FavoritesFirst: settings.FavoritesFirst,
        Orientation: filterOrientation,
        UntaggedOnly: filterUntaggedOnly,
        MinLength: filterMinLength,
        HasGpsOnly: filterHasGpsOnly,
        MapBounds: activeMapBounds);

    private readonly SemaphoreSlim galleryGate = new(1, 1);
    private long galleryRequestVersion;

    private Task Refresh() => RefreshGallery(false);

    private static T? Descendant<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i); if (child is T result) return result;
            if (Descendant<T>(child) is T nested) return nested;
        }
        return null;
    }

    private void GalleryLoaded(object sender, RoutedEventArgs e)
    {
        if (GalleryScroll is not { } scroll) return;
        scroll.ViewChanged -= OnGalleryScrollViewChanged;
        scroll.ViewChanged += OnGalleryScrollViewChanged;
    }

    private void JustifiedRowChanging(ListViewBase sender, ContainerContentChangingEventArgs e)
    {
        var shown = e.InRecycleQueue || e.Item is not GalleryRow row ? [] : row.Items;
        PrepareContainer(e, shown);
        if (!e.InRecycleQueue && e.ItemContainer.ContentTemplateRoot is DependencyObject root) ResetPictures(root);
        foreach (var card in shown) _ = LoadThumbnail(card);
    }

    /// <summary>A reused picture keeps its hover zoom or half-finished fade unless it is reset.</summary>
    private static void ResetPictures(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Image { Name: "CardImage" } image) ResetThumbnailVisual(image);
            else ResetPictures(child);
        }
    }

    /// <summary>
    /// Records which photos a container shows. A photo can move to a new container before its old one is
    /// recycled, so a container only lets go of the photos it still holds. Otherwise tiles go blank.
    /// </summary>
    private static void PrepareContainer(ContainerContentChangingEventArgs e, IReadOnlyList<MediaCard> shown)
    {
        var container = e.ItemContainer;
        foreach (var old in container.Tag as IReadOnlyList<MediaCard> ?? [])
        {
            if (!ReferenceEquals(old.ShownIn, container) || shown.Contains(old)) continue;
            old.ShownIn = null;
            old.IsHovered = false;
            old.Realized = false;
            old.Thumbnail = null;
            old.ThumbnailRequest?.Cancel();
            old.ThumbnailRequest = null;
        }
        foreach (var card in shown) { card.ShownIn = container; card.Realized = true; }
        container.Tag = shown;
        var view = e.InRecycleQueue ? AccessibilityView.Raw : AccessibilityView.Content;
        AutomationProperties.SetAccessibilityView(container, view);
        if (container.ContentTemplateRoot is DependencyObject root) AutomationProperties.SetAccessibilityView(root, view);
    }

    private async Task LoadThumbnail(MediaCard card)
    {
        if (!ready || clearing || !card.Realized || card.ThumbnailRequest is not null || card.Thumbnail is not null || queryCancellation is null) return;
        var lowSpace = !DiskGuard.HasSufficientSpace();
        var request = CancellationTokenSource.CreateLinkedTokenSource(queryCancellation.Token); card.ThumbnailRequest = request; var ct = request.Token;
        try
        {
            var bytes = lowSpace
                ? await UseCache(() => thumbnails!.TryReadCachedAsync(card.Item.Media, 256, ct))
                : await UseCache(() => thumbnails!.GetAsync(card.Item.Media, 256, ct));
            if (bytes is null || !card.Realized || ct.IsCancellationRequested) return;
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0))) { writer.WriteBytes(bytes); await writer.StoreAsync(); await writer.FlushAsync(); }
            stream.Seek(0);
            var bitmap = new BitmapImage
            {
                DecodePixelWidth = (int)Math.Max(card.AdaptiveWidth, 160),
                DecodePixelType = DecodePixelType.Logical
            };
            await bitmap.SetSourceAsync(stream);
            if (bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0)
            {
                card.DecodedWidth = bitmap.PixelWidth;
                card.DecodedHeight = bitmap.PixelHeight;
            }
            if (card.Realized && !ct.IsCancellationRequested) card.Thumbnail = bitmap;
            if (AppSettings.IsSmokeTest)
            {
                peakDecoded = Math.Max(peakDecoded, cards.Count(c => c.Thumbnail is not null));
                File.WriteAllText(Path.Combine(AppSettings.LocalRoot, "gallery-metrics.json"), System.Text.Json.JsonSerializer.Serialize(new { Loaded = cards.Count, Decoded = cards.Count(c => c.Thumbnail is not null), PeakDecoded = peakDecoded, ManagedBytes = GC.GetTotalMemory(false) }));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* A missing codec or corrupt preview keeps the accessible placeholder. */ }
        finally { if (ReferenceEquals(card.ThumbnailRequest, request)) card.ThumbnailRequest = null; request.Dispose(); }
    }

    private void CardImageOpened(object sender, RoutedEventArgs e)
    {
        if (sender is UIElement el) FadeInVisual(el, 130);
    }

    private void CardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is MediaCard card)
        {
            card.IsHovered = true;
            if (FindDescendantByName<FrameworkElement>(fe, "CardImage") is FrameworkElement img)
                AnimateThumbnailScale(img, 1.035f, 180);
        }
    }

    private void CardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is MediaCard card)
        {
            card.IsHovered = false;
            if (FindDescendantByName<FrameworkElement>(fe, "CardImage") is FrameworkElement img)
                AnimateThumbnailScale(img, 1.0f, 180);
        }
    }

    private async void CardQuickFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: MediaCard card }) return;
        await Guard(async () =>
        {
            var fav = !card.Item.Favorite;
            await catalog.AnnotateAsync(card.Item.Media, fav, card.Item.Tags);
            InvalidateMapCache(resetBackfillCheck: false);
            card.UpdateItem(card.Item with { Favorite = fav });
            Notify(fav ? $"Added {card.Name} to Favorites." : $"Removed {card.Name} from Favorites.");
        });
    }

    private void CardStackBadgeClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MediaCard card } && card.IsStack)
            ToggleStackExpansion(card);
    }

    private void ToggleSelectedStack(object sender, RoutedEventArgs e)
    {
        var card = PrimarySelectedCard() ?? contextCard;
        if (card is not null && card.IsStack) ToggleStackExpansion(card);
    }

    private void ToggleStackExpansion(MediaCard coverCard)
    {
        if (!coverCard.IsStack) return;
        int idx = cards.IndexOf(coverCard);
        if (idx < 0) return;
        var inset = InsetOf(coverCard);

        if (!coverCard.IsExpandedStack)
        {
            coverCard.IsExpandedStack = true;
            int insertPos = idx + 1;
            foreach (var child in coverCard.StackItems)
            {
                if (child.Media.SourceId == coverCard.Item.Media.SourceId && child.Media.RelativePath == coverCard.Item.Media.RelativePath) continue;
                var childCard = new MediaCard(child, settings, IsMemories ? MemoryDay : null)
                {
                    IsCut = pendingCutIds.Contains(child.Id)
                };
                cards.Insert(insertPos++, childCard);
            }
            Notify($"Expanded stack of {coverCard.StackItems.Count} items.");
        }
        else
        {
            coverCard.IsExpandedStack = false;
            var childKeys = coverCard.StackItems
                .Where(c => !(c.Media.SourceId == coverCard.Item.Media.SourceId && c.Media.RelativePath == coverCard.Item.Media.RelativePath))
                .Select(c => c.Media.SourceId + "\n" + c.Media.RelativePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (int i = cards.Count - 1; i >= 0; i--)
            {
                var k = cards[i].Item.Media.SourceId + "\n" + cards[i].Item.Media.RelativePath;
                if (childKeys.Contains(k))
                {
                    cards[i].ThumbnailRequest?.Cancel();
                    cards[i].Thumbnail = null;
                    cards.RemoveAt(i);
                }
            }
            Notify($"Collapsed stack of {coverCard.StackItems.Count} items.");
        }

        _ = Guard(() => Relayout(coverCard, inset));
    }

    private void GalleryContextMenuOpening(object? sender, object e)
    {
        var card = contextCard ?? PrimarySelectedCard();
        ContextStackToggle.Visibility = card?.IsStack == true ? Visibility.Visible : Visibility.Collapsed;
        ContextShowOnMap.Visibility = card?.Item.Metadata?.Latitude is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BuildFilterChips()
    {
        ActiveFilters.Children.Clear();
        void Add(string label, Action clear)
        {
            var button = new Button { Content = label + " ×", MaxWidth = 240 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, "Remove filter: " + label);
            ToolTipService.SetToolTip(button, label);
            button.Click += async (_, _) =>
            {
                ready = false;
                try { clear(); settings.Save(); }
                finally { ready = true; }
                await Guard(Refresh);
            };
            ActiveFilters.Children.Add(button);
        }
        if (SearchBox.Text.Trim().Length > 0) Add("Search: " + SearchBox.Text.Trim(), () => SearchBox.Text = "");
        if (settings.CommonOnly) Add("Everyday formats only", () => { settings.CommonOnly = false; CommonToggle.IsChecked = false; });
        if (!settings.IncludeDescendants) Add("This folder only", () => { settings.IncludeDescendants = true; RecursiveToggle.IsChecked = true; });
        if (beforeTicks is not null || fromTicks is not null)
        {
            var monthLabel = selectedMonth is not null ? "Month: " + monthBuckets.FirstOrDefault(m => m.Month == selectedMonth)?.Label : "Date range";
            Add(monthLabel, () => { ClearDateRange(); FilterFromDate.Date = null; FilterToDate.Date = null; });
        }
        if (filterOrientation is not null) Add("Orientation: " + filterOrientation, () => { filterOrientation = null; OrientationFilterBox.SelectedIndex = 0; });
        if (filterMinLength is long minLen) Add($"Size >= {minLen / (1024 * 1024)} MB", () => { filterMinLength = null; MinSizeFilterBox.SelectedIndex = 0; });
        if (filterUntaggedOnly) Add("Untagged only", () => { filterUntaggedOnly = false; UntaggedFilterToggle.IsChecked = false; });
        if (filterHasGpsOnly) Add("Has GPS", () => { filterHasGpsOnly = false; HasGpsFilterToggle.IsChecked = false; });
        if (activeMapBounds is not null) Add("Map area", () => activeMapBounds = null);

        FilterBar.Visibility = FilterBadge.Visibility = ActiveFilters.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void MemoryDateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        if (!ready || restoringPlace || !IsMemories) return;
        ClearDateRange(); await Guard(Refresh);
    }

    private async void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (suppressFilterEvents > 0 || !ready || restoringPlace) return;
        if (ReferenceEquals(sender, SortBox) && Math.Max(0, SortBox.SelectedIndex) == settings.SortIndex && activeQuery is not null) return;
        PushNavigationHistory();
        settings.SortIndex = Math.Max(0, SortBox.SelectedIndex);
        if (settings.SortIndex == 1) { settings.Descending = false; DescendingButton.IsChecked = false; }
        settings.Save(); ClearDateRange(); await Guard(Refresh);
    }

    private async void SearchChanged(object sender, TextChangedEventArgs e)
    {
        // The clear button takes this spot while there is text.
        SearchHelperButton.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!ready || restoringPlace) return;
        ShowSuggestions();
        searchCancellation?.Cancel();
        if (activeQuery is not null
            && string.Equals(SearchBox.Text.Trim(), activeQuery.Search ?? "", StringComparison.Ordinal)
            && string.Equals(FolderFilter.Text.Trim(), activeQuery.Folder ?? "", StringComparison.Ordinal))
        {
            return;
        }
        var cts = new CancellationTokenSource(); searchCancellation = cts;
        try { await Task.Delay(300, cts.Token); RecordRecentSearch(SearchBox.Text.Trim()); ClearDateRange(); await Guard(Refresh); } catch (OperationCanceledException) { }
    }

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) RecordRecentSearch(SearchBox.Text.Trim());
    }

    private void RecordRecentSearch(string term)
    {
        if (string.IsNullOrWhiteSpace(term) || term.Length < 2) return;
        settings.RecentSearches.RemoveAll(s => string.Equals(s, term, StringComparison.OrdinalIgnoreCase));
        settings.RecentSearches.Insert(0, term);
        if (settings.RecentSearches.Count > 8) settings.RecentSearches.RemoveRange(8, settings.RecentSearches.Count - 8);
        try { settings.Save(); } catch { }
    }

    private void SearchHelperFlyout_Opening(object? sender, object e)
    {
        SearchHelperPanel.Children.Clear();
        SearchHelperPanel.Children.Add(new TextBlock { Text = "Quick search operators", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = LumaType.Body });
        var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var chips2 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        void AddOp(StackPanel target, string op)
        {
            var b = new Button { Content = op, Padding = new Thickness(7, 3, 7, 3), FontSize = LumaType.Caption, Background = (Brush)Application.Current.Resources["LumaControl"] };
            b.Click += (_, _) =>
            {
                SearchBox.Text = string.IsNullOrWhiteSpace(SearchBox.Text) ? op : SearchBox.Text.TrimEnd() + " " + op;
                SearchBox.SelectionStart = SearchBox.Text.Length;
                SearchHelperFlyout.Hide();
                SearchBox.Focus(FocusState.Programmatic);
            };
            target.Children.Add(b);
        }
        AddOp(chips, "tag:"); AddOp(chips, "ext:jpg"); AddOp(chips, "year:2026"); AddOp(chips, "size:>10mb");
        AddOp(chips2, "is:untagged"); AddOp(chips2, "is:portrait"); AddOp(chips2, "has:gps"); AddOp(chips2, "is:fav");
        SearchHelperPanel.Children.Add(chips);
        SearchHelperPanel.Children.Add(chips2);

        if (settings.RecentSearches.Count > 0)
        {
            SearchHelperPanel.Children.Add(new TextBlock { Text = "Recent searches", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = LumaType.Caption, Margin = new Thickness(0, 6, 0, 0) });
            foreach (var rs in settings.RecentSearches.ToArray())
            {
                var btn = new Button { Content = rs, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 4, 8, 4) };
                btn.Click += (_, _) =>
                {
                    SearchBox.Text = rs;
                    SearchHelperFlyout.Hide();
                };
                SearchHelperPanel.Children.Add(btn);
            }
        }
    }

    private async void FilterDateRangeChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        if (!ready || restoringPlace) return;
        selectedMonth = null;
        fromTicks = FilterFromDate.Date is DateTimeOffset fd ? DateTime.SpecifyKind(fd.Date, DateTimeKind.Local).ToUniversalTime().Ticks : null;
        beforeTicks = FilterToDate.Date is DateTimeOffset td ? DateTime.SpecifyKind(td.Date.AddDays(1), DateTimeKind.Local).ToUniversalTime().Ticks - 1 : null;
        await Guard(Refresh);
    }

    private async void VisualFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || restoringPlace) return;
        filterOrientation = OrientationFilterBox.SelectedIndex switch { 1 => "landscape", 2 => "portrait", 3 => "square", _ => null };
        filterMinLength = MinSizeFilterBox.SelectedIndex switch
        {
            1 => 5L * 1024 * 1024,
            2 => 25L * 1024 * 1024,
            3 => 100L * 1024 * 1024,
            4 => 1024L * 1024 * 1024,
            _ => null
        };
        await Guard(Refresh);
    }

    private async void VisualFilterToggleChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || restoringPlace) return;
        filterUntaggedOnly = UntaggedFilterToggle.IsChecked == true;
        filterHasGpsOnly = HasGpsFilterToggle.IsChecked == true;
        await Guard(Refresh);
    }

    private async void TagFilterBox_DropDownOpened(object? sender, object e)
    {
        var tags = await catalog.GetTagsWithCountsAsync();
        TagFilterBox.ItemsSource = tags;
    }

    private void TagFilterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || TagFilterBox.SelectedItem is not TagCount tc) return;
        SearchBox.Text = $"tag:{tc.Tag}";
    }

    private async void DirectionChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || restoringPlace) return;
        settings.Descending = DescendingButton.IsChecked == true;
        DescendingIcon.Glyph = settings.Descending ? "\uE74B" : "\uE74A";
        settings.Save();
        await Guard(Refresh);
    }

    private async void GroupChanged(object sender, SelectionChangedEventArgs e)
    { if (!ready || restoringPlace) return; settings.GroupIndex = Math.Max(0, GroupBox.SelectedIndex); settings.Save(); await Guard(Refresh); }

    private void ThumbnailSizeChanged(object sender, RangeBaseValueChangedEventArgs e)
    { if (!ready) return; settings.ThumbnailSize = (int)e.NewValue; UpdateAppearance(); }

    private void AppearanceChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        settings.ShowNames = NamesToggle.IsChecked == true;
        settings.ShowDetails = DetailsToggle.IsChecked == true;
        settings.ShowExactTime = ShowExactTimeToggle.IsChecked == true;
        settings.FitImages = FitToggle.IsChecked == true;
        settings.Compact = CompactToggle.IsChecked == true;
        UpdateAppearance();
    }

    private void UpdateAppearance()
    {
        var (anchor, inset) = VisibleAnchor();
        foreach (var card in cards) card.UpdateView();
        settings.Save();
        _ = Guard(() => Relayout(anchor, inset));
    }

    private async void ContentFilterChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || restoringPlace) return;
        settings.CommonOnly = CommonToggle.IsChecked == true;
        settings.IncludeDescendants = RecursiveToggle.IsChecked == true;
        settings.FavoritesFirst = FavoritesFirstToggle.IsChecked == true;
        settings.Save();
        await Guard(Refresh);
    }

    private void ClearDateRange() { beforeTicks = null; fromTicks = null; selectedMonth = null; }

    private async void JumpDate(object sender, SelectionChangedEventArgs e)
    {
        if (suppressFilterEvents > 0 || !ready || restoringPlace || DateJump.SelectedItem is not MonthBucket month) return;
        if (string.Equals(month.Month, selectedMonth, StringComparison.Ordinal) && activeQuery is not null) return;
        await ChooseMonth(month);
    }

    private async Task ChooseMonth(MonthBucket month)
    {
        searchCancellation?.Cancel();
        PushNavigationHistory();
        var date = DateTime.ParseExact(month.Month + "-01", "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        SetMonth(date);
        await Guard(() => RefreshGallery(true));
    }

    private void UpdateMonthNavigationControls()
    {
        suppressFilterEvents++;
        try
        {
            var matched = selectedMonth is null ? null : monthBuckets.FirstOrDefault(m => string.Equals(m.Month, selectedMonth, StringComparison.Ordinal));
            if (!ReferenceEquals(DateJump.SelectedItem, matched))
                DateJump.SelectedItem = matched;
            UpdateScrubber();
        }
        finally
        {
            suppressFilterEvents--;
        }
    }

    private async void ResetFilters(object sender, RoutedEventArgs e)
    {
        FiltersFlyout.Hide();
        PushNavigationHistory();
        ready = false;
        ClearFilterControls();
        LeaveScopes();
        Navigation.SelectedIndex = 0; SetKind(null); MemoryDate.Visibility = Visibility.Collapsed;
        settings.Save(); ready = true;
        await Guard(Refresh);
    }

    private async void InspectorChanged(object sender, RoutedEventArgs e) => await Guard(() => ShowDetails(InspectorToggle.IsChecked));

    private void GalleryWheel(object sender, PointerRoutedEventArgs e)
    {
        if (!Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
        ThumbnailSlider.Value = Math.Clamp(ThumbnailSlider.Value + Math.Sign(e.GetCurrentPoint(GalleryList).Properties.MouseWheelDelta) * 10, 120, 320); e.Handled = true;
    }

    private async void SelectAllMatching(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (!await Confirm("Select all matching results?", $"Load and select {total:N0} matching items. File actions will affect this full selection.", "Select all")) return;
        var generation = queryCancellation; scanCancellation = new(); CancelButton.Visibility = Visibility.Visible;
        try
        {
            while ((!exhausted || !startReached) && ready && generation == queryCancellation && !scanCancellation.IsCancellationRequested)
            {
                if (loading) await Task.Delay(20);
                else if (!exhausted) await LoadMore();
                else await LoadEarlier();
            }
            if (generation != queryCancellation || scanCancellation.IsCancellationRequested) { Notify("Full-result selection cancelled. No files were changed."); return; }
            SelectLoaded(sender, e);
        }
        finally { CancelButton.Visibility = Visibility.Collapsed; }
    }, true);

    private async void UpdateEmptyState()
    {
        var generation = queryCancellation;
        if (cards.Count > 0)
        {
            EmptyState.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyState.Visibility = Visibility.Visible;
        EmptyAddButton.Visibility = Visibility.Collapsed;
        EmptyResetButton.Visibility = Visibility.Collapsed;
        EmptyClearSearchButton.Visibility = Visibility.Collapsed;
        EmptyExclusionsButton.Visibility = Visibility.Collapsed;
        EmptyStoreCodecButton.Visibility = Visibility.Collapsed;

        // Index 0 in Sources is always the virtual "All sources" entry; > 1 means at least one registered source.
        var hasSources = Sources.Items.Count > 1;
        var hasSearch = !string.IsNullOrWhiteSpace(SearchBox.Text);
        var hasActiveFilters = ActiveFilters.Children.Count > 0 || selectedMonth is not null || AlbumsBox.SelectedItem is not null;
        var exclusionsActive = false;
        try { exclusionsActive = (await catalog.ExclusionsAsync()).Count > 0; } catch { }
        if (isClosing || generation != queryCancellation || cards.Count > 0)
        {
            if (cards.Count > 0) EmptyState.Visibility = Visibility.Collapsed;
            return;
        }

        if (!hasSources)
        {
            EmptyIcon.Glyph = "\uEB9F";
            EmptyTitle.Text = "A little room for memories";
            EmptyText.Text = "Add a folder or drive to begin (or drop a folder here). Scanning is strictly read-only, keeps originals untouched, and stores previews on this PC.";
            EmptyAddButton.Visibility = Visibility.Visible;
        }
        else if (hasSearch)
        {
            EmptyIcon.Glyph = "\uE721";
            EmptyTitle.Text = "No matching moments";
            EmptyText.Text = "Try another name, folder or tag, or choose Reset to clear browsing filters.";
            if (exclusionsActive) EmptyText.Text += " Exclusions are active. Open More, then Manage exclusions, to review or restore hidden media.";
            EmptyClearSearchButton.Visibility = Visibility.Visible;
            if (hasActiveFilters) EmptyResetButton.Visibility = Visibility.Visible;
        }
        else if (kindFilter is not null && ActiveFilters.Children.Count == 0)
        {
            EmptyIcon.Glyph = kindFilter == "video" ? "\uE714" : "\uE8B9";
            EmptyTitle.Text = kindFilter == "video" ? "No videos here" : "No photos here";
            EmptyText.Text = "Choose All at the top to see everything in this view.";
        }
        else if (SelectedAlbum is not null && ActiveFilters.Children.Count == 0)
        {
            EmptyIcon.Glyph = "\uE93C";
            EmptyTitle.Text = "This album is empty";
            EmptyText.Text = "Drag photos onto the album in the sidebar, or select photos and choose Add to album.";
        }
        else if (hasActiveFilters)
        {
            EmptyIcon.Glyph = "\uE71C";
            EmptyTitle.Text = "No moments match these filters";
            EmptyText.Text = "Try loosening your active filters or date range, or choose Reset to return to your full library.";
            EmptyResetButton.Visibility = Visibility.Visible;
        }
        else if (IsMemories)
        {
            EmptyIcon.Glyph = "\uE787";
            EmptyTitle.Text = "No memories for this day yet";
            EmptyText.Text = "Memories look for photos and videos captured on this day in past years. Try picking another date.";
        }
        else if (exclusionsActive)
        {
            EmptyIcon.Glyph = "\uE72E";
            EmptyTitle.Text = "Library media is hidden";
            EmptyText.Text = "Exclusion rules are active for this view. You can review and restore hidden sources, folders, or file types.";
            EmptyExclusionsButton.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyIcon.Glyph = "\uEB9F";
            EmptyTitle.Text = "Your library is ready";
            EmptyText.Text = "No media files were found in this source. Refresh to scan or choose another folder.";
            EmptyAddButton.Visibility = Visibility.Visible;
        }
    }

    private void ResetFiltersAction(object sender, RoutedEventArgs e) => ResetFilters(sender, e);
    private void ClearSearchAction(object sender, RoutedEventArgs e) { SearchBox.Text = ""; }
    private void InstallCodecAction(object sender, RoutedEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-windows-store://pdp/?ProductId=9pmmsr1c69tx") { UseShellExecute = true }); } catch { }
    }
    private void EmptyStateDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
            e.AcceptedOperation = DataPackageOperation.Link;
    }
    private async void EmptyStateDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        await Guard(async () =>
        {
            var items = await e.DataView.GetStorageItemsAsync();
            foreach (var item in items)
            {
                if (item is StorageFolder folder)
                {
                    var source = await Task.Run(() => resolver.Register(folder.Path));
                    await Scan(new[] { new SourceInfo(source.Id, source.RootPath, DateTime.UtcNow, true) }, reuseExisting: true);
                }
            }
        }, true);
    }
}
