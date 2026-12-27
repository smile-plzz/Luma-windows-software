using System.Diagnostics;
using System.Text.Json;
using Luma.Core;
using Luma.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace Luma.App;

public sealed partial class MainWindow : Window
{
    private readonly WindowsSourceResolver resolver = new();
    private readonly MediaCache catalog;
    private readonly AppSettings settings = AppSettings.Load();
    private ThumbnailCache? cache;
    private ThumbnailService? thumbnails;
    private CancellationTokenSource? queryCancellation, scanCancellation, searchCancellation;
    private readonly HashSet<Task> cacheTasks = new();
    private bool isClosing;

    private Task[] SnapshotCacheTasks()
    {
        lock (cacheTasks) return cacheTasks.ToArray();
    }
    private readonly HashSet<string> pendingCutIds = new();
    private CancellationTokenSource? preparationCancellation;
    private bool preparing, clearing;
    private bool ready, scanning, operation, clipboardBusy;
    private string sourceSignature = "";
    private bool checkingSources;
    private int activeDialogs;
    private DateTime lastActivatedRefreshUtc = DateTime.MinValue;

    private long total;
    private readonly Stopwatch workClock = new();
    private readonly DispatcherTimer workTimer = new() { Interval=TimeSpan.FromSeconds(1) };
    private readonly System.Collections.ObjectModel.ObservableCollection<MediaCard> cards = new();
    private readonly DispatcherTimer availabilityTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private nint Handle => WinRT.Interop.WindowNative.GetWindowHandle(this);
    private string? SelectedSource => (Sources.SelectedItem as SourceChoice)?.Id;

    public MainWindow()
    {
        catalog = new(Path.Combine(AppSettings.LocalRoot, "catalog.db"), resolver);
        InitializeComponent();
        InitializeShell();
        InitializeSelection();
        InitializePages();
        InitializeDetails();
        InitializeAssist();
        try
        {
            if (Microsoft.UI.Composition.SystemBackdrops.MicaController.IsSupported())
                SystemBackdrop = new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };
        }
        catch { }
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory,"Assets","Luma.ico"));
        var work = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id,
            Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
        var width = Math.Min(1280, work.Width - 32); var height = Math.Min(850, work.Height - 32);
        AppWindow.MoveAndResize(new global::Windows.Graphics.RectInt32(work.X + (work.Width - width) / 2,
            work.Y + (work.Height - height) / 2, width, height));
        Root.ActualThemeChanged += (_, _) => LumaTitleBar.Apply(AppWindow, Root.ActualTheme);
        Closed += OnClosed;
        AppWindow.Closing += (_, _) => OnClosed(this, null);
        placeTimer.Tick+=(_,_)=>SavePlace();
        workTimer.Tick+=(_,_)=>ShowElapsed();
        Activated += async (_, e) =>
        {
            if (e.WindowActivationState != WindowActivationState.Deactivated
                && ready && !scanning && !operation && !IsUiLocked && activeDialogs == 0
                && (DateTime.UtcNow - lastActivatedRefreshUtc).TotalSeconds >= 4)
            {
                lastActivatedRefreshUtc = DateTime.UtcNow;
                await Guard(LoadSources);
            }
        };
        availabilityTimer.Tick += async (_, _) =>
        {
            if (ready && !scanning && !operation && !IsUiLocked && activeDialogs == 0)
                await Guard(async () => await LoadSources());
        };
    }
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (ready) return;
        await Guard(InitializeStartupAsync);
    }

    private async Task InitializeStartupAsync()
    {
        if (ready) return;
        ShowLoadingVeil("Opening your library", "Verifying catalog health. Originals stay untouched.", percent: 15);
        bool keepLockOverlay = false;
        try
        {
            if (AppSettings.IsSmokeTest && !File.Exists(Path.Combine(AppSettings.LocalRoot, "settings.json")))
            {
                settings.ThumbnailSize = 140;
                settings.ShowNames = true;
                settings.LayoutMode = "Uniform";
                settings.WatchFolders = false;
            }
            ApplyTheme();
            if (settings.RestoredFromCorruptedFile)
            {
                Notify("Your settings could not be read, so Luma is using the defaults. The old file is kept as settings.json.corrupt.", true);
            }
            if (!DiskGuard.HasSufficientSpace())
            {
                Notify("Low disk space. New previews are paused until at least 500 MB is free.", true);
            }
            var healthy = await Task.Run(() => catalog.OpensAsync());
            if (!healthy)
            {
                UpdateLoadingVeil(detail: "Repairing catalog structure safely from backup…", percent: 35);
                var outcome = await Task.Run(() => catalog.RepairCatalogDetailedAsync());
                var message = outcome switch
                {
                    CatalogRepairOutcome.RestoredFromBackup => "The library file was damaged and has been restored from its backup. Check your latest favorites, tags and albums.",
                    CatalogRepairOutcome.ReinitializedEmpty => "The library file was damaged and no good backup was found. Luma started an empty library. Add your folders again; your files are untouched.",
                    _ => "The library file is damaged and could not be repaired. Free some disk space and restart, or restore a backup in Settings, Library."
                };
                Notify(message, true);
            }
            else
            {
                UpdateLoadingVeil(detail: "Initializing local catalog schema…", percent: 40);
                await Task.Run(() => catalog.InitializeAsync());
            }

            UpdateLoadingVeil(detail: "Connecting thumbnail cache…", percent: 60);
            try
            {
                cache = await Task.Run(() => new ThumbnailCache(
                    Path.Combine(AppSettings.LocalRoot, "thumbnails"),
                    CacheLimit));
            }
            catch (IOException)
            {
                keepLockOverlay = true;
                HideLoadingVeil(force: true);
                ShowLoadingVeil(
                    "Luma is already open",
                    $"Another Luma window currently owns {Path.Combine(AppSettings.LocalRoot, "thumbnails", "cache.lock")}. Close the other window and click Try again, or Exit.",
                    cts: null,
                    percent: null,
                    showRetryExit: true);
                return;
            }

            thumbnails = new(cache, resolver, new WindowsThumbnailGenerator());
            catalog.Moved = async moves => { foreach (var (from, to) in moves) await cache.MoveAsync(from, to); };
            if (AppSettings.IsSmokeTest)
            {
                UpdateLoadingVeil(detail: "Preparing smoke test fixtures…", percent: 70);
                await SeedSmokeFixtures();
            }

            UpdateLoadingVeil(detail: "Loading registered sources, albums, and collections…", percent: 80);
            await LoadSources();
            await LoadAlbums();
            await LoadSmartCollections();
            ApplyViewSettings();
            settings.Save();
            availabilityTimer.Start();

            UpdateLoadingVeil(detail: "Restoring your previous view and position…", percent: 92);
            await RestorePlace();
            ShowWelcomeIfNew();
            PreparePreviewUpkeep();
        }
        finally
        {
            if (!keepLockOverlay) HideLoadingVeil(force: true);
        }
    }
    private async Task SeedSmokeFixtures()
    {
        if(File.Exists(Path.Combine(AppSettings.LocalRoot,"smoke-seeded")))return;
        var folder = Path.Combine(AppSettings.LocalRoot, "Fixture originals"); Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Path.Combine(folder, "Trips"));
        for (int index = 0; index < 260; index++)
        {
            using var writer = new BinaryWriter(File.Create(Path.Combine(index == 7 ? Path.Combine(folder, "Trips") : folder, $"fixture{index:000}.bmp")));
            writer.Write((ushort)0x4D42); writer.Write(54 + 256 * 256 * 3); writer.Write(0); writer.Write(54);
            writer.Write(40); writer.Write(256); writer.Write(256); writer.Write((ushort)1); writer.Write((ushort)24);
            writer.Write(0); writer.Write(256 * 256 * 3); writer.Write(0); writer.Write(0); writer.Write(0); writer.Write(0);
            for (int y = 0; y < 256; y++) for (int x = 0; x < 256; x++)
            { writer.Write((byte)(80 + index * 15)); writer.Write((byte)y); writer.Write((byte)x); }
            writer.Dispose();
            File.SetLastWriteTimeUtc(Path.Combine(index == 7 ? Path.Combine(folder,"Trips") : folder,$"fixture{index:000}.bmp"),new DateTime(2026,9,30,12,0,0,DateTimeKind.Utc).AddDays(-index));
        }
        var source = resolver.Register(folder);
        await Task.Run(() => catalog.ScanAsync(source.Id, folder));
        await Task.Run(() => catalog.EnrichAsync(new WindowsMetadataReader(),source.Id));
        var memory=(await catalog.QueryAsync(new(SourceId:source.Id,Search:"fixture003.bmp"))).Items.Single();
        await catalog.SaveMetadataAsync(memory.Media,new(DateTime.Now.Date.AddYears(-1).AddHours(12).ToUniversalTime().Ticks,"Smoke capture date"));
        File.WriteAllText(Path.Combine(AppSettings.LocalRoot,"smoke-seeded"),"1");
    }

    private void OnClosed(object? sender, WindowEventArgs? args)
    {
        if (isClosing) return;
        isClosing = true;
        SavePlace();
        placeTimer.Stop();
        ready = false;
        availabilityTimer.Stop();
        updateTimer.Stop();
        folderWatcher.Dispose();
        workTimer.Stop();
        scanCancellation?.Cancel();
        queryCancellation?.Cancel();
        searchCancellation?.Cancel();
        preparationCancellation?.Cancel();
        mapBackfillCts?.Cancel();
        exportRunCancellation?.Cancel();
        stripCancellation?.Cancel();
        limitTimer.Stop();
        upkeepCancellation?.Cancel();
        try { Task.WaitAll(SnapshotCacheTasks(), TimeSpan.FromSeconds(2)); } catch (Exception) { /* Pending work must finish before releasing cache ownership. */ }
        cache?.Dispose();
        App.Current.Exit();
        Environment.Exit(0);
    }
    private async Task Guard(Func<Task> action, bool exclusive = false)
    {
        if (exclusive && operation) { Notify("Luma is still working. Wait for it to finish, or pause it first.", action: ShowActivityAction); return; }
        if (exclusive) operation = true;
        try { await action(); }
        catch (OperationCanceledException) { Status.Text = "Paused · saved library intact"; }
        catch (Exception ex)
        {
            var redacted = PathRedactor.Redact(ex.ToString());
            try { Directory.CreateDirectory(AppSettings.LocalRoot); File.WriteAllText(Path.Combine(AppSettings.LocalRoot, "last-error.txt"), DateTime.Now + "\n" + redacted); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            Notify(string.IsNullOrWhiteSpace(ex.Message) ? "That did not work. Try again. If it keeps happening, use Send feedback in Settings, About." : ex.Message, true);
            Status.Text = "Action could not be completed.";
        }
        finally { if (exclusive) operation = false; }
    }
    private async Task LoadSources()
    {
        if (checkingSources) return;
        checkingSources = true;
        try
        {
            var selected = SelectedSource;
            var all = await Task.Run(() => catalog.SourcesAsync());
            var labels = await catalog.SourceLabelsAsync();
            var signature = string.Join(";", all.Select(s => s.Id + s.IsOnline + s.RootPath + (labels.TryGetValue(s.Id,out var label) ? label : "")));
            var changed = signature != sourceSignature; sourceSignature = signature;
            SyncFolderWatcher(all);
            if (changed) InvalidateMapCache(resetBackfillCheck: true);
            if(!changed && Sources.ItemsSource is not null) return;
            var choices = new List<SourceChoice> { new(null, "All sources") };
            choices.AddRange(all.Select(s => new SourceChoice(s.Id, SourceName(s, labels), s.IsOnline, s.RootPath)));
            suppressFilterEvents++;
            try
            {
                Sources.ItemsSource = choices;
                Sources.SelectedItem = choices.FirstOrDefault(s => s.Id == selected) ?? choices[0];
            }
            finally
            {
                suppressFilterEvents--;
            }
            UpdateSidebarCounts(sourcesCount: all.Count);
            if (ready && changed)
            {
                var online = all.Where(s => s.IsOnline).Select(s => s.Id).ToHashSet();
                foreach (var card in cards) card.SetAvailability(online.Contains(card.Item.Media.SourceId));
                RefreshSelectionDetails();
                // Preserve the collection, scroll and selection; only retry visible missing previews.
                var retry = cards.Where(c => c.Realized && c.Thumbnail is null && c.Item.Media.IsAvailable).ToArray();
                foreach (var card in retry) _ = LoadThumbnail(card);
            }
        }
        finally { checkingSources = false; }
    }
    private async Task<string?> PickFolder()
    {
        var picker = new FolderPicker(); picker.FileTypeFilter.Add("*"); WinRT.Interop.InitializeWithWindow.Initialize(picker, Handle);
        return (await picker.PickSingleFolderAsync())?.Path;
    }
    private async void AddSource(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (!ready) return; var folder = await PickFolder(); if (folder is null) return;
        var source = await Task.Run(() => resolver.Register(folder)); await Scan(new[] { new SourceInfo(source.Id, source.RootPath, DateTime.UtcNow, true) }, reuseExisting: true);
    }, true);
    private async void RefreshDriveStatus(object sender, RoutedEventArgs e) => await Guard(LoadSources, true);
    private async void ResumeIndexing(object sender, RoutedEventArgs e) => await Guard(ResumePausedIndexing, true);
    private async Task ResumePausedIndexing()
    {
        var pending=(await catalog.IndexingCheckpointsAsync()).Select(c=>c.SourceId).ToHashSet();
        var sources=await Task.Run(()=>catalog.SourcesAsync());
        var connected=sources.Where(s=>pending.Contains(s.Id) && s.IsOnline).ToArray();
        if(connected.Length==0) { Notify("Reconnect the drive to continue its scan."); return; }
        await Scan(connected);
    }
    private Task RescanCurrent() => RefreshSources(SelectedSource);
    private async Task Scan(IEnumerable<SourceInfo> sources, bool reuseExisting = false, bool automatic = false)
    {
        scanning = true; workClock.Restart(); workTimer.Start(); scanCancellation = new(); Busy.IsActive = true; CancelButton.Visibility = Visibility.Visible;
        AddSourceButton.IsEnabled = false;
        bool published = false;
        try
        {
            var before = (await catalog.SourceCountsAsync()).Values.Sum();
            long count = 0;
            var batch=sources.ToArray(); int sourceNumber=0;
            var scannedIds = new List<string>();
            foreach (var source in batch)
            {
                sourceNumber++;
                var checkpoint=(await catalog.IndexingCheckpointsAsync()).FirstOrDefault(c=>c.SourceId==source.Id);
                ImportFeedback("discovery",$"Step 1 of 2 · Finding media · Source {sourceNumber} / {batch.Length}",source.RootPath+"\nTotal files are not known until discovery finishes. Existing media remains available. Pause saves your checkpoint.");
                var details=new Progress<DiscoveryProgress>(p=>ImportFeedback("discovery",
                    $"Step 1 of 2 · Finding media · {p.SavedFiles:N0} saved · Source {sourceNumber} / {batch.Length}",
                    $"{source.RootPath}\n{p.Folder}\n{p.ExaminedFiles:N0} files examined this pass · {p.CompletedFolders:N0} folders completed · {p.SkippedFolders:N0} inaccessible.\nTotal is unknown until discovery finishes. Pause saves a checkpoint."));
                var opened = reuseExisting
                    ? await Task.Run(() => catalog.OpenSourceAsync(source.Id, source.RootPath, scanCancellation.Token, details: details))
                    : new SourceOpenResult(false, await Task.Run(() => catalog.ScanAsync(source.Id, source.RootPath, scanCancellation.Token, details: details)));
                count += opened.MediaCount;
                if (!opened.UsedSavedCatalog) scannedIds.Add(source.Id);
            }
            await LoadSources(); InvalidateMapCache(resetBackfillCheck: true); await (automatic ? RefreshInPlace() : Refresh()); published = true;
            if (scannedIds.Count == 0)
            {
                Status.Text = $"{count:N0} saved items · Ready";
                if (reuseExisting) Notify($"Opened {Items(count)} saved earlier.", action: new("Refresh", () => Guard(() => Scan(batch), true)));
                return;
            }
            foreach (var metadataSource in scannedIds)
            {
                var label=batch.First(s=>s.Id==metadataSource).RootPath;
                ImportFeedback("metadata","Step 2 of 2 · Preparing date reading",label+"\nCounting changed files. Your library is ready to browse.");
                var metadataProgress=MetadataFeedback(label);
                await Task.Run(()=>catalog.EnrichAsync(new WindowsMetadataReader(),metadataSource,scanCancellation.Token,details:metadataProgress));
            }
            InvalidateMapCache(resetBackfillCheck: true);
            Status.Text=$"Import complete · {count:N0} items";
            if (automatic) return;
            var warnings=(await catalog.IndexingWarningsAsync()).Count(w=>scannedIds.Contains(w.SourceId));
var found = (await catalog.SourceCountsAsync()).Values.Sum() - before;
            var result = found > 0 ? $"{Items(found)} added." : found < 0 ? $"{Items(-found)} no longer there." : "Nothing new.";
            if (warnings > 0) Notify($"Refreshed. {result} {warnings:N0} {(warnings == 1 ? "folder" : "folders")} could not be opened.", action: ShowActivityAction);
            else Notify($"Refreshed. {result}");
        }
        catch(OperationCanceledException)
        {
            if (published) Notify("Paused while reading dates. A refresh continues from here.");
            else Notify("Scan paused. Finished folders are saved.", action: new("Resume", () => Guard(ResumePausedIndexing, true)));
            throw;
        }
        catch(Exception)
        {
            Status.Text="Indexing paused · checkpoint saved";
            throw;
        }
        finally
        {
            scanning = false; EndImportFeedback(); workClock.Stop(); workTimer.Stop(); ShowElapsed(); Busy.IsActive = false; CancelButton.Visibility = Visibility.Collapsed;
            AddSourceButton.IsEnabled = true;
            await LoadSources(); if(!published && ready) await Refresh();
            StartPreviewUpkeep(cleanup: published);
        }
    }
    private void CancelScan(object sender, RoutedEventArgs e) { scanCancellation?.Cancel(); preparationCancellation?.Cancel(); Status.Text = "Pausing…"; Note("Pause requested."); }
    private void UpdateSelectionChrome(MediaCard[] selected)
    {
        var shouldShow = selected.Length > 0;
        var wasVisible = SelectionBar.Visibility == Visibility.Visible;
        SelectionBar.Visibility = shouldShow ? Visibility.Visible : Visibility.Collapsed;
        if (shouldShow && !wasVisible) AnimatePanelEntrance(SelectionBar, 0f, 10f, 160);
        SelectionCount.Text = $"{selected.Length:N0} selected";
        
        var spanInfo = "";
        if (selected.Length > 1)
        {
            var minD = selected.Min(c => c.Date);
            var maxD = selected.Max(c => c.Date);
            var span = maxD - minD;
            var spanLabel = span.TotalMinutes < 1 ? $"{(int)span.TotalSeconds}s"
                : span.TotalHours < 1 ? $"{(int)span.TotalMinutes}m"
                : span.TotalDays < 1 ? $"{(int)span.TotalHours}h {span.Minutes}m"
                : $"{(int)span.TotalDays}d {span.Hours}h";
            spanInfo = $" · {minD:dd MMM HH:mm} - {maxD:HH:mm} ({spanLabel} span)";
        }

        ToolTipService.SetToolTip(SelectionCount, $"{selected.Sum(c => (double)c.Item.Media.Length) / 1024 / 1024:N1} MB · {selected.Count(c => !c.Item.Media.IsAvailable):N0} offline{spanInfo}. Reconnect offline sources to copy originals.");
        RefreshSelectionDetails();
        PlaceMessages();
        var favorite = selected.Length > 0 && selected.All(c => c.Item.Favorite);
        FavoriteIcon.Glyph = favorite ? "\uE735" : "\uE734";
        FavoriteLabel.Text = favorite ? "Unfavorite" : "Favorite";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(FavoriteButton, FavoriteLabel.Text);
        ToolTipService.SetToolTip(FavoriteButton, FavoriteLabel.Text);
    }

    private void RefreshSelectionDetails()
    {
        if (Details.Visibility == Visibility.Visible) Details.Show(GetSelectedCards(), PrimarySelectedCard());
    }

    private async void EditTags(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        InspectorToggle.IsChecked = true;
        await ShowDetails(true);
        Details.UpdateLayout();
        Details.FocusTags();
    });

    private async Task ShowDetails(bool show)
    {
        var wasVisible = Details.Visibility == Visibility.Visible;
        Details.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        if (!wasVisible) AnimatePanelEntrance(Details, 16f, 0f, 160);
        RefreshSelectionDetails();
        Details.KnownTags = (await catalog.GetTagsWithCountsAsync()).Select(t => t.Tag).ToArray();
    }

    /// <summary>Adds or removes tags on the selection without reloading the gallery or losing the selection.</summary>
    private async Task ChangeTags(string[] add, string[] remove)
    {
        var selected = GetSelectedCards();
        if (selected.Length == 0) return;
        var earlier = selected.Select(c => (c.Item.Media, Tags: TagText.Split(c.Item.Tags).ToHashSet(StringComparer.OrdinalIgnoreCase))).ToArray();
        await catalog.BulkTagAsync(earlier.Select(e => e.Media), add, remove);
        ShowTagChange(earlier.Select(e => e.Media), add, remove);
        await RefreshTagChoices();
        NotifyUndo($"Tags changed on {Items(selected.Length)}.", async () =>
        {
            // Take back only what this change did: a photo that already had the tag keeps it.
            foreach (var tag in add) await Revert(earlier.Where(e => !e.Tags.Contains(tag)).Select(e => e.Media).ToArray(), [], [tag]);
            foreach (var tag in remove) await Revert(earlier.Where(e => e.Tags.Contains(tag)).Select(e => e.Media).ToArray(), [tag], []);
            await RefreshTagChoices();
        }, visible: selected.Length > 1);

        async Task Revert(CachedMedia[] media, string[] give, string[] take)
        {
            if (media.Length == 0) return;
            await catalog.BulkTagAsync(media, give, take);
            ShowTagChange(media, give, take);
        }
    }

    private void ShowTagChange(IEnumerable<CachedMedia> media, string[] add, string[] remove)
    {
        foreach (var card in CardsFor(media)) card.UpdateItem(card.Item with { Tags = TagText.Edit(card.Item.Tags, add, remove) });
        InvalidateMapCache(resetBackfillCheck: false);
        RefreshSelectionDetails();
    }

    private async Task RefreshTagChoices() => Details.KnownTags = (await catalog.GetTagsWithCountsAsync()).Select(t => t.Tag).ToArray();

    private MediaCard[] CardsFor(IEnumerable<CachedMedia> media)
    {
        var wanted = media.Select(m => (m.SourceId, m.RelativePath)).ToHashSet();
        return cards.Where(c => wanted.Contains((c.Item.Media.SourceId, c.Item.Media.RelativePath))).ToArray();
    }
    private string Resolve(CachedMedia media)
    {
        var root = resolver.ResolveRoot(media.SourceId) ?? throw new IOException("This drive is not connected. Reconnect it to use the original file.");
        var path = SourcePaths.Combine(root, media.RelativePath);
        if (!File.Exists(path)) throw new FileNotFoundException("This file was moved or deleted outside Luma. Refresh its folder to update the library.");
        if (!MediaCache.VersionMatches(path, media)) throw new IOException("This file was changed outside Luma. Refresh its folder, then try again.");
        return path;
    }
    private Task Open()
    {
        var target = PrimarySelectedCard();
        if (target is not null) ShellFiles.OpenInDefaultApp(Resolve(target.Item.Media));
        return Task.CompletedTask;
    }
    private async void OpenSelected(object sender, RoutedEventArgs e) => await Guard(Open);
    private async void RevealSelected(object sender, RoutedEventArgs e) => await Guard(() =>
    {
        var target = PrimarySelectedCard();
        if (target is not null) ShellFiles.RevealInExplorer(Resolve(target.Item.Media));
        return Task.CompletedTask;
    });
    private async Task SetClipboardWithRetryAsync(DataPackage data)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                Clipboard.SetContent(data);
                Clipboard.Flush();
                return;
            }
            catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult == unchecked((int)0x800401D0))
            {
                if (attempt == 3)
                    throw new InvalidOperationException("Another app is using the clipboard. Try again, or use Copy to folder.");
                await Task.Delay(60 * (attempt + 1));
            }
        }
    }

    private async void CopyPath(object sender, RoutedEventArgs e) => await ClipboardAction(async () =>
    {
        var selected=GetSelectedCards().Select(c=>c.Item.Media).ToArray();
        if(selected.Length==0)return;
        var paths=await Task.Run(()=>selected.Select(Resolve).ToArray());
        var data=new DataPackage(); data.SetText(string.Join(Environment.NewLine,paths));
        await SetClipboardWithRetryAsync(data);
        Notify(paths.Length == 1 ? "Path copied." : $"{paths.Length:N0} paths copied.");
    });
    // Clipboard preparation is read-only and may run while background indexing owns
    // the mutation guard. Serialize clipboard requests without blocking browsing.
    private async Task ClipboardAction(Func<Task> action)
    {
        if(clipboardBusy) { Notify("Still preparing the files you copied before."); return; }
        clipboardBusy=true;
        try { await Guard(action); }
        finally { clipboardBusy=false; }
    }
    private async Task Copy(bool cut)
    {
        var selected = GetSelectedCards(); if (selected.Length == 0) return;
        var files = new List<IStorageItem>();
        if(!scanning && !preparing)Status.Text=$"Preparing {selected.Length:N0} files for the clipboard…";
        var paths=await Task.Run(()=>selected.Select(c=>Resolve(c.Item.Media)).ToArray());
        foreach(var path in paths)files.Add(await StorageFile.GetFileFromPathAsync(path));
        var data = new DataPackage { RequestedOperation = cut ? DataPackageOperation.Move : DataPackageOperation.Copy };
        data.SetStorageItems(files);
        data.SetData("Luma.FileSelection.v1", JsonSerializer.Serialize(selected.Select(c => c.Item.Media).ToArray()));
        await SetClipboardWithRetryAsync(data);
        pendingCutIds.Clear();
        if(cut) foreach(var card in selected) pendingCutIds.Add(card.Item.Id);
        foreach(var card in cards) card.IsCut=pendingCutIds.Contains(card.Item.Id);
        if(!scanning && !preparing)Status.Text=$"{files.Count:N0} files ready to {(cut ? "move" : "copy")}";
        Notify(cut ? $"{Files(files.Count)} ready to move. Paste them in a folder." : $"{Files(files.Count)} copied. Paste them in a folder.");
    }
    private async void CopySelected(object sender, RoutedEventArgs e) => await ClipboardAction(() => Copy(false));
    private async void CutSelected(object sender, RoutedEventArgs e) => await ClipboardAction(() => Copy(true));
    private async Task Paste()
    {
        var data = Clipboard.GetContent();
        if (!data.Contains(StandardDataFormats.StorageItems)) { Notify("Nothing to paste. Copy or cut files first."); return; }
        var destination = await PickFolder(); if (destination is null) return;
        await TransferData(data, destination, data.RequestedOperation.HasFlag(DataPackageOperation.Move), true);
    }
    private async void PasteSelected(object sender, RoutedEventArgs e) => await Guard(Paste, true);
    private async Task Delete()
    {
        if (scanning) return; var selected = GetSelectedCards(); if (selected.Length == 0) return;
        if (!await Confirm("Delete selected originals?", $"Send {selected.Length} file(s) to the Recycle Bin. Windows may warn if this drive does not support recycling. Check its confirmation carefully.", "Continue")) return;
        var resolved = selected.Select(c => (Card: c, FullPath: Resolve(c.Item.Media))).ToArray();
        var ran = ShellFiles.Run(Handle, 3, resolved.Select(x => x.FullPath));
        var deleted = resolved.Where(x => !File.Exists(x.FullPath)).Select(x => x.Card.Item.Media).ToArray();
        if (!ran && deleted.Length == 0)
        {
            return;
        }
        if (deleted.Length > 0)
        {
            await catalog.RemoveMediaItemsAsync(deleted);
            InvalidateMapCache(resetBackfillCheck: false);
            await LoadAlbums();
            await Refresh();
            Notify($"{Files(deleted.Length)} moved to the Recycle Bin.", action: new("Show", () => { ShellFiles.OpenRecycleBin(); return Task.CompletedTask; }));
        }
    }
    private async void DeleteSelected(object sender, RoutedEventArgs e) => await Guard(Delete, true);
    private async Task Rename()
    {
        if (scanning) return;
        var selected = GetSelectedCards();
        if (selected.Length == 0) return;
        if (selected.Length > 1) { await BatchRenameAsync(selected); return; }

        var single = selected[0];
        var media = single.Item.Media;
        var oldName = Path.GetFileName(media.RelativePath);
        var name = await Prompt("Rename file", "Keep the extension to preserve its file type.", oldName);
        if (name is null || name == oldName) return;
        if (!SourcePaths.ValidateWindowsFileName(name, out var nameError))
            throw new ArgumentException(nameError);
        var oldExt = Path.GetExtension(oldName);
        var newExt = Path.GetExtension(name);
        if (!string.Equals(oldExt, newExt, StringComparison.OrdinalIgnoreCase))
        {
            var warning = string.IsNullOrEmpty(newExt)
                ? $"Removing the \"{oldExt}\" extension will hide this file on future scans and keep Windows from opening it cleanly. Rename anyway?"
                : $"Changing the extension from \"{oldExt}\" to \"{newExt}\" may prevent opening or previewing this file. Rename anyway?";
            if (!await Confirm("Change file extension?", warning, "Rename anyway")) return;
        }
        var original = Resolve(media);
        var target = Path.Combine(Path.GetDirectoryName(original)!, name);
        var isCaseOnly = string.Equals(oldName, name, StringComparison.OrdinalIgnoreCase);
        if (!isCaseOnly && File.Exists(target))
            throw new InvalidOperationException("A file with that name already exists in this folder. No files were overwritten.");
        if (isCaseOnly && File.Exists(target))
        {
            var staging = Path.Combine(Path.GetDirectoryName(original)!, $".luma-case-{Guid.NewGuid():N}{newExt}");
            File.Move(original, staging);
            File.Move(staging, target);
        }
        else
        {
            File.Move(original, target); // Never overwrite a different file.
        }
        var renamed = media with { RelativePath = Path.Combine(Path.GetDirectoryName(media.RelativePath) ?? "", name) };
        try { await catalog.RelocateAsync(media, renamed); }
        catch { Notify("The file was renamed, but the library was not updated. Refresh its folder to fix this.", true); throw; }
        InvalidateMapCache(resetBackfillCheck: false);
        await LoadAlbums(); await Refresh();
    }

    private async Task BatchRenameAsync(MediaCard[] selected)
    {
        var patternBox = new TextBox { Header = "Filename pattern (tokens: {date}, {time}, {orig}, {seq})", Text = "{date}_{orig}" };
        var previewList = new ListView { MaxHeight = 220, SelectionMode = ListViewSelectionMode.None };
        void RefreshPreview()
        {
            previewList.Items.Clear();
            for (int i = 0; i < Math.Min(selected.Length, 40); i++)
            {
                var c = selected[i];
                var nextName = BatchRenameFormatter.FormatName(patternBox.Text, c.Item, i + 1, selected.Length);
                previewList.Items.Add($"{c.Name} -> {nextName}");
            }
            if (selected.Length > 40) previewList.Items.Add($"... and {selected.Length - 40} more");
        }
        patternBox.TextChanged += (_, _) => RefreshPreview();
        RefreshPreview();

        var panel = new StackPanel { Spacing = 10, MinWidth = 420 };
        panel.Children.Add(Description($"Batch rename {selected.Length:N0} selected files. Original extensions are preserved and existing collisions are skipped."));
        panel.Children.Add(patternBox);
        panel.Children.Add(previewList);

        var dialog = new ContentDialog { RequestedTheme = Root.ActualTheme, XamlRoot = Root.XamlRoot, Title = "Batch rename files", Content = panel, PrimaryButtonText = $"Rename {selected.Length:N0} files", CloseButtonText = "Cancel" };
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;

        int renamedCount = 0, skippedCount = 0, catalogErrorCount = 0;
        for (int i = 0; i < selected.Length; i++)
        {
            var c = selected[i];
            var media = c.Item.Media;
            var newName = BatchRenameFormatter.FormatName(patternBox.Text, c.Item, i + 1, selected.Length);
            if (!SourcePaths.ValidateWindowsFileName(newName, out _) || string.Equals(newName, Path.GetFileName(media.RelativePath), StringComparison.OrdinalIgnoreCase)) { skippedCount++; continue; }
            try
            {
                var original = Resolve(media);
                var target = Path.Combine(Path.GetDirectoryName(original)!, newName);
                if (File.Exists(target)) { skippedCount++; continue; }
                File.Move(original, target);
                try
                {
                    var updated = media with { RelativePath = Path.Combine(Path.GetDirectoryName(media.RelativePath) ?? "", newName) };
                    await catalog.RelocateAsync(media, updated);
                    renamedCount++;
                }
                catch { catalogErrorCount++; }
            }
            catch { skippedCount++; }
        }
        InvalidateMapCache(resetBackfillCheck: false);
        await LoadAlbums(); await Refresh();
        var summary = $"{Files(renamedCount)} renamed." + (skippedCount > 0 ? $" {skippedCount:N0} skipped because the name was taken or not allowed." : "");
        if (catalogErrorCount > 0) summary += " Refresh the folder to finish updating the library.";
        Notify(summary, catalogErrorCount > 0);
    }

    private async void RenameSelected(object sender, RoutedEventArgs e) => await Guard(Rename, true);
    private async void ToggleFavorite(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var selected = GetSelectedCards(); if (selected.Length == 0) return;
        await SetFavorite(selected, !selected.All(c => c.Item.Favorite));
    }, true);

    /// <summary>Marks photos without reloading the gallery, unless the mark decides which photos are shown.</summary>
    private async Task SetFavorite(MediaCard[] chosen, bool favorite)
    {
        var changed = chosen.Where(c => c.Item.Favorite != favorite).Select(c => c.Item.Media).ToArray();
        if (changed.Length == 0) return;
        await Apply(favorite);
        var text = changed.Length == 1 ? Path.GetFileName(changed[0].RelativePath) : Items(changed.Length);
        NotifyUndo($"{text} {(favorite ? "added to" : "removed from")} Favorites.", () => Apply(!favorite), visible: changed.Length > 1 || FavoriteDecidesView);

        async Task Apply(bool value)
        {
            await catalog.SetFavoritesAsync(changed, value);
            foreach (var card in CardsFor(changed)) card.UpdateItem(card.Item with { Favorite = value });
            InvalidateMapCache(resetBackfillCheck: false);
            UpdateSelectionChrome(GetSelectedCards());
            if (FavoriteDecidesView) await RefreshInPlace();
        }
    }

    private bool FavoriteDecidesView => activeQuery is { } q && (q.FavoritesOnly || q.FavoritesFirst);
    private async Task<bool> Confirm(string title, string message, string action)
    {
        var dialog = new ContentDialog { RequestedTheme=Root.ActualTheme, XamlRoot = Root.XamlRoot, Title = title, Content = message, PrimaryButtonText = action, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    private readonly List<ContentDialog> retainedDialogs = new();
    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        activeDialogs++;
        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            activeDialogs = Math.Max(0, activeDialogs - 1);
            // Keep cleared shells alive so WinUI's UIAffinityReleaseQueue never runs ~ContentDialog/~CPopup
            // inside a reentrancy-protected tick while UIA or Narrator is attached.
            dialog.Content = null;
            dialog.DataContext = null;
            retainedDialogs.Add(dialog);
            await Task.Yield();
        }
    }

    private async Task<string?> Prompt(string title, string description, string initial)
    {
        var input = new TextBox { Text = initial, Header = description, MinWidth = 320 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(input,"DialogInput");
        var dialog = new ContentDialog { RequestedTheme=Root.ActualTheme, XamlRoot = Root.XamlRoot, Title = title, Content = input, PrimaryButtonText = "Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary ? input.Text.Trim() : null;
    }
    private void ApplyTheme()
    {
        Root.RequestedTheme = Enum.TryParse<ElementTheme>(settings.Theme, out var theme) ? theme : ElementTheme.Default;
        LumaTitleBar.Apply(AppWindow, Root.ActualTheme);
        if (MapOverlay.Visibility == Visibility.Visible)
        {
            RenderOfflineCanvas();
            if (mapWebReady && mapWebView?.CoreWebView2 is not null)
                mapWebView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "setTheme", theme = Root.ActualTheme == ElementTheme.Light ? "light" : "dark" }));
        }
    }
    private bool HandleShortcut(KeyboardAcceleratorInvokedEventArgs e)
    {
        if (!ready || IsUiLocked || PageOpen || Welcome.Visibility == Visibility.Visible || Palette.Visibility == Visibility.Visible || activeDialogs > 0 || Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(Root.XamlRoot) is TextBox) return false;
        e.Handled = true; return true;
    }
    // Keys that act on the gallery's pictures must not reach it while the map covers it.
    private bool HandleItemShortcut(KeyboardAcceleratorInvokedEventArgs e) => MapOverlay.Visibility != Visibility.Visible && HandleShortcut(e);
    private async void CopyShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { if (HandleItemShortcut(e)) await ClipboardAction(() => Copy(false)); }
    private async void CutShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { if (HandleItemShortcut(e)) await ClipboardAction(() => Copy(true)); }
    private async void PasteShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { if (HandleItemShortcut(e)) await Guard(Paste, true); }
    private async void DeleteShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { if (HandleItemShortcut(e)) await Guard(Delete, true); }
    private async void RenameShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { if (HandleItemShortcut(e)) await Guard(Rename, true); }
    private void SelectShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { if (HandleItemShortcut(e)) { SelectLoaded(sender, new RoutedEventArgs()); if (total > cards.Count) Notify($"{Items(cards.Count)} loaded so far are selected.", action: new($"Select all {total:N0}", () => { SelectAllMatching(sender, new RoutedEventArgs()); return Task.CompletedTask; })); } }
    private void SearchShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (HandleShortcut(e)) { SearchBox.Focus(FocusState.Programmatic); SearchBox.SelectAll(); }
    }
    private void ToggleSidebarShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (HandleShortcut(e)) ToggleSidebar(sender, new RoutedEventArgs());
    }
    private async void BackHistoryShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (PageOpen && activeDialogs == 0) { e.Handled = true; await ClosePage(); return; }
        if (HandleShortcut(e)) await DoNavigateBack();
    }
    private async void ScrollTopShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (HandleItemShortcut(e)) await Guard(GoToStart);
    }
    private async void ScrollBottomShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (HandleItemShortcut(e)) await Guard(GoToEnd);
    }
    private async void HelpShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (!ready) return;
        e.Handled = true;
        await Guard(ShowKeyboardShortcutsDialog);
    }
    private async void RefreshShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (HandleShortcut(e)) await Guard(RescanCurrent, true);
    }
    private async void OpenShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (HandleItemShortcut(e)) await Guard(Open);
    }
    private async void EscapeShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (Palette.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            Palette.Close();
        }
        else if (PageOpen)
        {
            if (activeDialogs > 0) return;
            e.Handled = true;
            await ClosePage();
        }
        else if (MapOverlay.Visibility == Visibility.Visible)
        {
            if (drawMode != DrawMode.None)
            {
                CancelDrawing();
            }
            else if (ExportOpen)
            {
                CloseExport();
            }
            else if (mapPinMode)
            {
                mapPinMode = false;
                MapPinModeToggle.IsChecked = false;
                UpdatePinModeVisuals();
            }
            else
            {
                CloseMapView(this, new RoutedEventArgs());
            }
            e.Handled = true;
        }
        else if (GetSelectedCards().Length > 0)
        {
            ClearAllSelections();
            e.Handled = true;
        }
    }

    private async void OpenTagManagerMenu(object sender, RoutedEventArgs e) => await Guard(OpenTagManager, true);
    private async void OpenDuplicatesMenu(object sender, RoutedEventArgs e) => await Guard(OpenDuplicatesFinder, true);

    private async Task CopyDiagnosticInfo()
    {
        var sources = await Task.Run(() => catalog.SourcesAsync());
        var sourceCounts = await catalog.SourceCountsAsync();
        var cacheBytes = cache is null ? 0 : (await cache.SnapshotAsync()).Bytes;
        var driveLetter = Path.GetPathRoot(AppSettings.LocalRoot);
        long freeBytes = 0;
        try
        {
            if (!string.IsNullOrEmpty(driveLetter))
            {
                var dInfo = new DriveInfo(driveLetter);
                freeBytes = dInfo.AvailableFreeSpace;
            }
        }
        catch { }

        string lastError = "None";
        var errPath = Path.Combine(AppSettings.LocalRoot, "last-error.txt");
        if (File.Exists(errPath))
        {
            try { lastError = PathRedactor.Redact(File.ReadAllText(errPath)); } catch { }
        }

        var report = new
        {
            Application = "Luma",
            Version = AppSettings.Version,
            OSVersion = Environment.OSVersion.ToString(),
            Architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
            DotNetRuntime = Environment.Version.ToString(),
            RegisteredSources = sources.Count,
            TotalCatalogItems = sourceCounts.Values.Sum(),
            ThumbnailCacheLimitGiB = settings.CacheGiB,
            ThumbnailCacheUsedMB = Math.Round(cacheBytes / (1024.0 * 1024.0), 2),
            SystemDriveFreeMB = Math.Round(freeBytes / (1024.0 * 1024.0), 2),
            LastError = lastError
        };

        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        var data = new DataPackage();
        data.SetText(json);
        await SetClipboardWithRetryAsync(data);
        Notify("Details copied, without folder names.");
    }

    private async Task BackupCatalogAction()
    {
        var backupDir = Path.Combine(AppSettings.LocalRoot, "backups");
        Directory.CreateDirectory(backupDir);
        var backupFile = Path.Combine(backupDir, $"catalog-backup-{DateTime.UtcNow:yyyyMMddHHmmss}.db");
        await RunLockedAsync(
            "Backing up catalog",
            "Saving a clean SQLite snapshot without touching original photos or videos…",
            (_, ct) => Task.Run(() => catalog.CreateBackupAsync(backupFile, ct), ct));
        Notify("Library backup saved.", action: new("Show", () => { ShellFiles.RevealInExplorer(backupFile); return Task.CompletedTask; }));
    }

    private async Task RestoreCatalogAction()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".db");
        picker.FileTypeFilter.Add(".bak");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Handle);
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        if (!await Confirm("Restore catalog from backup?", $"Restoring from {file.Name} will replace your current catalog. An automatic safety backup will be created first.", "Restore")) return;

        bool restored = false;
        await RunLockedAsync(
            "Restoring catalog backup",
            $"Verifying and restoring {file.Name}. Please wait before browsing…",
            async (progress, ct) =>
            {
                restored = await Task.Run(() => catalog.RestoreBackupAsync(file.Path, ct), ct);
                if (restored)
                {
                    progress.Report(("Reloading sources, albums, and gallery…", 75));
                    await LoadSources();
                    await LoadAlbums();
                    await Refresh();
                }
            });
        if (restored)
        {
            InvalidateMapCache(resetBackfillCheck: true);
            Notify($"Library restored from {file.Name}.");
        }
        else
        {
            Notify("That file is not a usable Luma backup. Your library was not changed.", true);
        }
    }

    private async Task ResetCatalogAction()
    {
        if (scanning || preparing)
        {
            Notify("Luma is still working. Pause it before resetting the library.", action: ShowActivityAction);
            return;
        }
        if (!await Confirm(
            "Reset Luma catalog?",
            "Clears Luma's local database of registered sources, tags, favorites, and albums. Your original files and folders stay 100% untouched. Tip: choose Back up catalog first if you want a snapshot.",
            "Reset catalog")) return;

        await RunLockedAsync(
            "Resetting Luma catalog",
            "Reinitializing catalog database cleanly. Original files remain untouched…",
            async (progress, ct) =>
            {
                await Task.Run(() => catalog.ResetCatalogAsync(ct), ct);
                InvalidateMapCache(resetBackfillCheck: true);
                sourceSignature = "";
                progress.Report(("Reloading clean workspace…", 80));
                await LoadSources();
                await LoadAlbums();
                await LoadSmartCollections();
                await Refresh();
            });
        Note("Library reset. Files untouched.");
    }

    private async Task ShowKeyboardShortcutsDialog()
    {
        var panel = new StackPanel { Spacing = 10, MinWidth = 420 };
        panel.Children.Add(Description(
            "Gallery shortcuts:\n" +
            "  Enter / Double-click: Open selected original in your default Windows app (photos & videos)\n" +
            "  Space: Toggle card selection in Select mode\n" +
            "  Ctrl+K: Find any action, album, folder or tag\n" +
            "  Ctrl+F: Focus Search (supports tag:\"Multi Word\", location:\"New York\", year:2025)\n" +
            "  Ctrl+A / Esc: Select loaded items / Clear selection or close Map\n" +
            "  Ctrl+C / X / V: Copy, Cut, Paste originals\n" +
            "  Ctrl+Z: Undo the last favorite, tag, album, exclusion or move\n" +
            "  F2 / Del: Rename or Batch Rename / Move to Recycle Bin\n" +
            "  Ctrl+B / F5 / F1: Sidebar / Refresh / Shortcuts\n\n" +
            "Capture date precedence & offline mode:\n" +
            "  Luma reads embedded capture dates (EXIF, QuickTime, XMP) first, then falls back to earliest valid file timestamp.\n" +
            "  GPS & map location metadata are cached locally in Luma's SQLite catalog so revisiting Map View never re-scans unchanged files.\n" +
            "  While an external drive is offline, cached thumbnails, map locations, search, Favorites, tags, and virtual albums remain editable; opening or modifying originals requires reconnecting the drive."
        ));
        var dialog = new ContentDialog
        {
            RequestedTheme = Root.ActualTheme,
            XamlRoot = Root.XamlRoot,
            Title = "Keyboard shortcuts & help",
            Content = new ScrollViewer { MaxHeight = 460, Content = panel },
            PrimaryButtonText = "Send feedback…",
            CloseButtonText = "Close"
        };
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary)
            await OpenFeedbackIssue();
    }

    private async Task OpenFeedbackIssue()
    {
        var sources = await Task.Run(() => catalog.SourcesAsync());
        var counts = await catalog.SourceCountsAsync();
        var includeDiag = await Confirm(
            "Report a problem or send feedback",
            "Opens GitHub Issues in your default browser with Luma's version, Windows build, and library counts prefilled (personal paths redacted). Luma never sends data automatically.",
            "Open GitHub Issue");
        if (!includeDiag) return;

        string errSnippet = "None";
        var errPath = Path.Combine(AppSettings.LocalRoot, "last-error.txt");
        if (File.Exists(errPath))
        {
            try
            {
                var redacted = PathRedactor.Redact(File.ReadAllText(errPath));
                errSnippet = redacted.Length > 400 ? redacted[..400] + "..." : redacted;
            }
            catch { }
        }

        var body =
            "### What happened\n(Describe what you expected vs what happened)\n\n" +
            "### Environment (auto-filled, paths redacted)\n" +
            $"- App: Luma {AppSettings.Version} ({System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture})\n" +
            $"- Windows: {Environment.OSVersion}\n" +
            $"- .NET: {Environment.Version}\n" +
            $"- Sources: {sources.Count}, Catalog items: {counts.Values.Sum():N0}, Cache ceiling: {settings.CacheGiB} GiB\n" +
            $"- Last redacted error:\n```\n{errSnippet}\n```\n";

        var url = $"https://github.com/smile-plzz/Luma-windows-software/issues/new?template=bug_report.md&body={Uri.EscapeDataString(body)}";
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Notify("Your browser could not be opened. " + ex.Message, true); }
    }
}
