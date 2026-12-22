using Luma.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

/// <summary>
/// The gallery as one continuous timeline. A window of photos is loaded around the place you are
/// looking at and grows in both directions as you scroll. Photos on screen never move when more arrive.
/// </summary>
public sealed partial class MainWindow
{
    private const int LaterPage = 120, EarlierPage = 240, SeekLead = 120;

    /// <summary>Where to open the gallery: at an item or month, or at the very end.</summary>
    private sealed record GalleryPlace(GalleryCursor? Cursor, double Inset = 0, bool AtEnd = false);

    private GalleryCursor? firstCursor;
    private long firstIndex = -1;
    private bool startReached = true;
    private bool pendingEdgeCheck;
    private bool scrollMoving;
    private readonly Dictionary<string, long> groupTotals = new();
    private readonly DispatcherTimer resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private (MediaCard? Card, double Inset)? resizeAnchor;

    // ---- Opening a view ------------------------------------------------------------------

    private async Task RefreshGallery(bool reuseMonths, GalleryPlace? place = null, bool keepVisible = false)
    {
        if (!ready) return;
        var myVersion = Interlocked.Increment(ref galleryRequestVersion);
        queryCancellation?.Cancel();

        await galleryGate.WaitAsync();
        using var veilDelayCts = new CancellationTokenSource();
        CancellationTokenSource? mine = null;
        try
        {
            if (myVersion != Interlocked.Read(ref galleryRequestVersion) || !ready) return;

            mine = queryCancellation = new(); var token = mine.Token;
            // Photos already shown stay until the new ones are ready, but must not load more of the old view.
            loading = true;
            var query = CurrentQuery();
            var sameView = keepVisible && query == activeQuery;
            activeQuery = query;
            UpdateHeading();
            Busy.IsActive = true;
            GalleryLoadingBar.Visibility = Visibility.Visible;
            if (!scanning && !preparing) Status.Text = "Loading…";
            if (!keepVisible) ShowVeilAfter(160, myVersion, veilDelayCts.Token);

            var known = sameView ? total : (long?)null;
            groupTotals.Clear();
            firstIndex = -1;
            if (!sameView) libraryTotal = (await Task.Run(() => catalog.SourceCountsAsync(token), token)).Values.Sum();
            BuildFilterChips();
            var (before, after) = await Task.Run(() => ReadAround(query, place, known, token), token);
            token.ThrowIfCancellationRequested();

            var later = MakeCards(after.Items);
            var kept = before is null ? 0 : await WholeRows(before, before.Items.Count == SeekLead, later, after.Cursors.FirstOrDefault(), token);

            // From here until the new photos are in place nothing waits, so the change is one clean step.
            foreach (var card in cards) card.Discard();
            GalleryList.ItemsSource = null;
            cards.Clear(); galleryRows.Clear();
            selectionAnchor = focusedCard = null;
            ClearAllSelections();
            total = after.Total;
            cursor = after.Next ?? before?.Next;
            exhausted = place?.AtEnd == true || after.Items.Count < LaterPage;
            startReached = before is null || (kept == before.Items.Count && before.Items.Count < SeekLead);
            firstCursor = kept > 0 ? before!.Cursors[^kept] : after.Cursors.FirstOrDefault();
            firstIndex = startReached ? 0 : firstIndex >= 0 ? Math.Max(0, firstIndex - kept) : -1;
            AppendCards(later);
            var target = cards.FirstOrDefault();
            if (kept > 0) PrependCards(MakeCards(before!.Items.Skip(before.Items.Count - kept).ToArray()));
            target ??= cards.LastOrDefault();
            GalleryList.ItemsSource = galleryRows;

            GalleryScroll?.ChangeView(null, 0, null, true);
            if (place?.AtEnd == true) { GalleryList.UpdateLayout(); GalleryScroll?.ChangeView(null, double.MaxValue, null, true); }
            else if (place is not null && target is not null)
            {
                await PositionAnchor(target, place.Inset);
                token.ThrowIfCancellationRequested();
            }
            ShowGalleryTotals();
            UpdateEmptyState();
            UpdateMonthNavigationControls();
            if (!sameView)
            {
                RefreshMonths(query with { BeforeTicks = null, FromTicks = null }, reuseMonths, token);
                await LoadFolders(token);
            }
            SchedulePlaceSave();
            ScheduleScrubberUpdate();
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            // The photos on screen belong to the previous view, so nothing may be added to them.
            exhausted = startReached = true;
            throw;
        }
        finally
        {
            veilDelayCts.Cancel();
            GalleryResetRing.IsActive = false;
            GalleryResetVeil.Visibility = Visibility.Collapsed;
            GalleryLoadingBar.Visibility = Visibility.Collapsed;
            if (mine is not null && mine == queryCancellation)
            {
                loading = false;
                if (!scanning && !preparing) Status.Text = IdleStatus;
                CheckEdgesSoon();
            }
            Busy.IsActive = scanning || preparing || loading;
            galleryGate.Release();
        }
    }

    private async Task<(LibraryPage? Before, LibraryPage After)> ReadAround(LibraryQuery query, GalleryPlace? place, long? known, CancellationToken ct)
    {
        if (place is null) return (null, await catalog.QueryAsync(query with { Limit = LaterPage, KnownTotal = known }, ct));
        if (place.AtEnd)
        {
            var last = await catalog.QueryAsync(query with { Limit = SeekLead, Backward = true, KnownTotal = known }, ct);
            return (last, new([], last.Total));
        }
        var after = await catalog.QueryAsync(query with { Limit = LaterPage, Cursor = place.Cursor, Inclusive = true, KnownTotal = known }, ct);
        var before = await catalog.QueryAsync(query with { Limit = SeekLead, Cursor = place.Cursor, Backward = true, KnownTotal = after.Total }, ct);
        return (before, after);
    }

    private void ShowVeilAfter(int milliseconds, long version, CancellationToken ct) => _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(milliseconds, ct);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (ct.IsCancellationRequested || version != Interlocked.Read(ref galleryRequestVersion)) return;
                GalleryResetRing.IsActive = true;
                GalleryResetVeil.Visibility = Visibility.Visible;
            });
        }
        catch (OperationCanceledException) { }
    });

    private void RefreshMonths(LibraryQuery navQuery, bool reuse, CancellationToken token) => _ = Task.Run(async () =>
    {
        try
        {
            var buckets = reuse && navQuery == monthQuery ? null : await catalog.MonthBucketsAsync(navQuery, token);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (token.IsCancellationRequested) return;
                if (buckets is not null)
                {
                    monthBuckets = buckets;
                    monthQuery = navQuery;
                    suppressFilterEvents++;
                    try { DateJump.ItemsSource = monthBuckets; } finally { suppressFilterEvents--; }
                }
                UpdateMonthNavigationControls();
                UpdateEmptyState();
            });
        }
        catch (OperationCanceledException) { }
    }, token);

    private void ShowGalleryTotals() => LibrarySummary.Text = IsMemories
        ? $"{MemoryDay:MMMM d} · {total:N0} {(total == 1 ? "memory" : "memories")}"
        : ActiveFilters.Children.Count > 0
            ? $"{total:N0} of {libraryTotal:N0} items · Filtered"
            : $"{total:N0} {(total == 1 ? "item" : "items")}";

    // ---- Growing the window --------------------------------------------------------------

    private MediaCard[] MakeCards(IReadOnlyList<LibraryItem> items)
    {
        DateOnly? day = IsMemories ? MemoryDay : null;
        var made = settings.StackSimilar
            ? PhotoStackBuilder.Build(items, settings.SortIndex is 0 or 1 or 4).Select(s => new MediaCard(s.Cover, settings, day, s.Items, s.Kind))
            : items.Select(i => new MediaCard(i, settings, day));
        return made.Select(c => { c.IsCut = pendingCutIds.Contains(c.Item.Id); return c; }).ToArray();
    }

    private void AppendCards(IReadOnlyList<MediaCard> added)
    {
        foreach (var card in added) cards.Add(card);
        if (added.Count == 0) return;
        // Only the last row can change: it was short because the rest of its photos were not loaded yet.
        var open = galleryRows.Count > 0 && !galleryRows[^1].Full && SameGroup(galleryRows[^1].Items[0], added[0]) ? galleryRows[^1] : null;
        var follows = galleryRows.Count > 0 && SameGroup(galleryRows[^1].Items[0], added[0]);
        var rows = JustifiedRowBuilder.Build(open is null ? added : open.Items.Concat(added).ToArray(), CurrentRowLayout());
        if (follows && rows.Count > 0) rows[0].GroupHeader = open?.GroupHeader;
        if (open is not null) { galleryRows[^1] = rows[0]; rows.RemoveAt(0); }
        foreach (var row in rows) galleryRows.Add(row);
    }

    private void PrependCards(IReadOnlyList<MediaCard> added)
    {
        for (var i = 0; i < added.Count; i++) cards.Insert(i, added[i]);
        if (added.Count == 0) return;
        IReadOnlyList<MediaCard> chunk = added;
        if (galleryRows.Count > 0 && !galleryRows[0].Full && SameGroup(added[^1], galleryRows[0].Items[0]))
        {
            chunk = added.Concat(galleryRows[0].Items).ToArray();
            galleryRows.RemoveAt(0);
        }
        var continues = galleryRows.Count > 0 && SameGroup(chunk[^1], galleryRows[0].Items[0]);
        if (continues) galleryRows[0].GroupHeader = null;
        var rows = JustifiedRowBuilder.Build(chunk, CurrentRowLayout(), continues);
        for (var i = rows.Count - 1; i >= 0; i--) galleryRows.Insert(0, rows[i]);
    }

    private bool SameGroup(MediaCard a, MediaCard b) => !Grouped || a.Group == b.Group;

    private RowLayout CurrentRowLayout() => new(
        GalleryList.ActualWidth > 100 ? GalleryList.ActualWidth : Math.Max(480, Root.ActualWidth - (settings.SidebarCollapsed ? 40 : 264)),
        settings.ThumbnailSize, settings.Compact, Grouped, settings.LayoutMode == "Moments", settings.LayoutMode == "Uniform" ? GridColumns : 0, settings.TileWidth);

    private async Task LoadMore()
    {
        if (!ready || loading || exhausted || activeQuery is null || queryCancellation is null) return;
        var generation = queryCancellation; var ct = generation.Token;
        var query = activeQuery with { Limit = LaterPage, Cursor = cursor, KnownTotal = cursor is null ? null : total };
        loading = true;
        try
        {
            var page = await Task.Run(() => catalog.QueryAsync(query, ct), ct);
            if (generation != queryCancellation) return;
            total = page.Total; cursor = page.Next ?? cursor;
            exhausted = page.Items.Count < LaterPage;
            AppendCards(MakeCards(page.Items));
            ScheduleScrubberUpdate();
        }
        catch (OperationCanceledException) { }
        finally { if (generation == queryCancellation) { loading = false; CheckEdgesSoon(); } }
    }

    private async Task LoadEarlier()
    {
        if (!ready || loading || startReached || firstCursor is null || activeQuery is null || queryCancellation is null) return;
        var generation = queryCancellation; var ct = generation.Token;
        var query = activeQuery with { Limit = EarlierPage, Cursor = firstCursor, Backward = true, KnownTotal = total };
        loading = true;
        try
        {
            var page = await Task.Run(() => catalog.QueryAsync(query, ct), ct);
            var kept = await WholeRows(page, page.Items.Count == EarlierPage, cards, firstCursor, ct);
            // Adding photos above stops a scroll that is still gliding, so wait for it unless the top is close.
            var scroll = GalleryScroll;
            while (scrollMoving && scroll is not null && scroll.VerticalOffset > scroll.ViewportHeight) await Task.Delay(30, ct);
            if (generation != queryCancellation) return;
            startReached = page.Items.Count < EarlierPage && kept == page.Items.Count;
            if (kept == 0) return;
            firstCursor = page.Cursors[^kept];
            if (firstIndex >= 0) firstIndex = Math.Max(0, firstIndex - kept);
            var (anchor, inset) = VisibleAnchor();
            PrependCards(MakeCards(page.Items.Skip(page.Items.Count - kept).ToArray()));
            if (anchor is not null) await PositionAnchor(anchor, inset);
            ScheduleScrubberUpdate();
        }
        catch (OperationCanceledException) { }
        finally { if (generation == queryCancellation) { loading = false; CheckEdgesSoon(); } }
    }

    /// <summary>
    /// How many of the page's last items to add above the gallery so that tiles already shown keep
    /// their column. The rest are read again with the next page. Rows of natural shapes never shift.
    /// </summary>
    private async Task<int> WholeRows(LibraryPage page, bool more, IReadOnlyList<MediaCard> below, GalleryCursor? at, CancellationToken ct)
    {
        var count = page.Items.Count;
        if (!more || settings.LayoutMode != "Uniform" || settings.StackSimilar || activeQuery is null) return count;
        long missing;
        if (Grouped)
        {
            var dates = page.Items.Select(i => new MediaCard(i, settings, IsMemories ? MemoryDay : null)).ToArray();
            var cut = Array.FindIndex(dates, c => c.Group != dates[0].Group);
            if (cut > 0) return count - cut;
            if (IsMemories) return count;
            if (!groupTotals.TryGetValue(dates[0].Group, out var size))
            {
                var (from, to) = GroupRange(dates[0].Date);
                var query = activeQuery with
                {
                    FromTicks = Math.Max(from, activeQuery.FromTicks ?? long.MinValue),
                    BeforeTicks = Math.Min(to, activeQuery.BeforeTicks ?? long.MaxValue)
                };
                groupTotals[dates[0].Group] = size = await Task.Run(() => catalog.CountAsync(query, ct), ct);
            }
            missing = size - below.TakeWhile(c => c.Group == dates[0].Group).Count();
        }
        else
        {
            if (firstIndex < 0 && at is not null)
            {
                var query = activeQuery;
                firstIndex = await Task.Run(() => catalog.LocateAsync(query, at.SourceId, at.RelativePath, ct), ct) ?? 0;
            }
            missing = firstIndex;
        }
        if (missing <= count) return count;
        var over = (int)((missing - count) % GridColumns);
        return over == 0 ? count : Math.Max(1, count - (GridColumns - over));
    }

    private (long From, long To) GroupRange(DateTime date)
    {
        var day = date.Date;
        var (start, end) = settings.GroupIndex switch
        {
            1 => (new DateTime(day.Year, 1, 1), new DateTime(day.Year, 1, 1).AddYears(1)),
            3 => (day, day.AddDays(1)),
            4 => date.Hour switch
            {
                < 6 => (day, day.AddHours(6)),
                < 12 => (day.AddHours(6), day.AddHours(12)),
                < 17 => (day.AddHours(12), day.AddHours(17)),
                < 21 => (day.AddHours(17), day.AddHours(21)),
                _ => (day.AddHours(21), day.AddDays(1))
            },
            _ => (new DateTime(day.Year, day.Month, 1), new DateTime(day.Year, day.Month, 1).AddMonths(1))
        };
        static long Ticks(DateTime local) => DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime().Ticks;
        return (Ticks(start), Ticks(end) - 1);
    }

    /// <summary>How far below the top of the gallery a photo is, or 0 when it is not on screen.</summary>
    private double InsetOf(MediaCard card) =>
        galleryRows.FirstOrDefault(r => r.Items.Contains(card)) is { } row && GalleryList.ContainerFromItem(row) is FrameworkElement shown
            ? shown.TransformToVisual(GalleryList).TransformPoint(new(0, 0)).Y : 0;

    private void CheckEdgesSoon()
    {
        if (pendingEdgeCheck) return;
        pendingEdgeCheck = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            pendingEdgeCheck = false;
            await CheckEdges();
        });
    }

    /// <summary>Loads more when either end of the loaded photos is near, including when they do not fill the window.</summary>
    private async Task CheckEdges()
    {
        if (!ready || loading || restoringPlace || clearing || cards.Count == 0) return;
        if (GalleryScroll is not ScrollViewer sv || sv.ViewportHeight <= 0) return;
        if (!exhausted && sv.VerticalOffset + sv.ViewportHeight >= sv.ExtentHeight - Math.Max(1400, sv.ViewportHeight * 1.8)) await Guard(LoadMore);
        else if (!startReached && sv.VerticalOffset < Math.Max(2000, sv.ViewportHeight * 2.5)) await Guard(LoadEarlier);
    }

    private async void OnGalleryScrollViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        scrollMoving = e.IsIntermediate;
        SchedulePlaceSave();
        ScheduleScrubberUpdate();
        await CheckEdges();
    }

    // ---- Moving around -------------------------------------------------------------------

    private MonthBucket? wantedMonth;
    private bool jumping;

    /// <summary>Moves the timeline to a month. The latest choice wins when several arrive quickly.</summary>
    private async Task JumpToMonth(MonthBucket month)
    {
        wantedMonth = month;
        if (jumping) return;
        jumping = true;
        try
        {
            while (wantedMonth is { } next && ready)
            {
                wantedMonth = null;
                await OpenMonth(next.Month);
            }
        }
        finally { jumping = false; }
        ScheduleScrubberUpdate();
    }

    private async Task OpenMonth(string month)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var filtered = fromTicks is not null || beforeTicks is not null;
        if (filtered)
        {
            PushNavigationHistory();
            ready = false;
            try { ClearDateRange(); FilterFromDate.Date = null; FilterToDate.Date = null; } finally { ready = true; }
        }
        var index = -1;
        for (var i = 0; i < cards.Count && !filtered && !loading; i++) if (MonthOf(cards[i]) == month) { index = i; break; }
        // The first loaded card only marks the start of its month when nothing earlier is missing.
        if ((index > 0 || (index == 0 && startReached)) && !settings.FavoritesFirst)
        {
            await PositionAnchor(cards[index]);
            SchedulePlaceSave();
            CheckEdgesSoon();
        }
        else await RefreshGallery(true, new(TimelinePosition.Seek(month, settings.Descending, settings.FavoritesFirst)), keepVisible: true);
        if (AppSettings.IsSmokeTest) File.AppendAllText(Path.Combine(AppSettings.LocalRoot, "month-jumps.txt"), $"{month} {clock.ElapsedMilliseconds}{Environment.NewLine}");
    }

    private async Task GoToStart()
    {
        if (startReached) GalleryScroll?.ChangeView(null, 0, null, GalleryScroll!.VerticalOffset > 6000);
        else await RefreshGallery(true, keepVisible: true);
    }

    private async Task GoToEnd()
    {
        if (exhausted) GalleryScroll?.ChangeView(null, double.MaxValue, null, true);
        else await RefreshGallery(true, new(null, AtEnd: true), keepVisible: true);
    }

    private async void BackToStart(object sender, RoutedEventArgs e) => await Guard(GoToStart);

    private void UpdateBackToStart()
    {
        var far = cards.Count > 0 && (!startReached || (GalleryScroll is { } sv && sv.VerticalOffset > sv.ViewportHeight * 2));
        BackToStartButton.Visibility = far ? Visibility.Visible : Visibility.Collapsed;
        BackToStartText.Text = settings.SortIndex is 0 or 1 or 4 && !settings.FavoritesFirst && !IsMemories
            ? settings.Descending ? "Back to newest" : "Back to oldest" : "Back to top";
    }

    // ---- Resizing ------------------------------------------------------------------------

    private void GalleryResized(object sender, SizeChangedEventArgs e)
    {
        UpdateSelectionLabels(e.NewSize.Width);
        if (!ready) { FitTilesToWidth(); return; }
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) < 1 && Math.Abs(e.NewSize.Height - e.PreviousSize.Height) < 1) return;
        // Keep the same photo in view through a whole drag of the window edge.
        if (resizeAnchor is null && !restoringPlace) resizeAnchor = VisibleAnchor();
        resizeTimer.Stop();
        resizeTimer.Start();
    }

    private async void ResizeSettled(object? sender, object e)
    {
        resizeTimer.Stop();
        var anchor = resizeAnchor;
        resizeAnchor = null;
        await Guard(() => Relayout(anchor?.Card, anchor?.Inset ?? 0));
    }

    /// <summary>Lays the loaded photos out again for a new width or tile size, keeping one of them in place.</summary>
    private async Task Relayout(MediaCard? anchor, double inset)
    {
        FitTilesToWidth();
        RebuildRows();
        var atTop = startReached && anchor is not null && cards.Count > 0 && ReferenceEquals(anchor, cards[0]);
        if (anchor is not null && !atTop && !restoringPlace && cards.Contains(anchor)) await PositionAnchor(anchor, inset);
        LoadVisibleThumbnails();
        CheckEdgesSoon();
    }

    private void LoadVisibleThumbnails()
    {
        foreach (var card in cards.Where(c => c.Realized && c.Thumbnail is null).ToArray()) _ = LoadThumbnail(card);
    }
}
