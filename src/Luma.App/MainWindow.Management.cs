using Luma.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

public sealed partial class MainWindow
{
    private readonly Queue<string> recentActivity=new();
    private static TextBlock Description(string text) => new() { Text=text,TextWrapping=TextWrapping.Wrap,MaxWidth=440 };
    private Button ActionButton(string text,Action action)
    {
        var button=new Button { Style=(Style)Application.Current.Resources["LumaButton"],Content=text,HorizontalAlignment=HorizontalAlignment.Left };
        var help=text switch {
            "Repair missing previews"=>"Create missing previews for this scope. Existing previews and originals are preserved.",
            "Rebuild previews"=>"Regenerate previews. Keep existing previews when originals are offline or generation fails.",
            "Clear selected previews"=>"Remove cached previews for the chosen scope after confirmation. Originals and organization remain.",
            "Clean unused previews"=>"Remove orphaned previews across all sources after confirmation; previews retained for exclusions are kept.",
            "Browse"=>"Open this source from its saved catalog, including while offline.",
            "Remove from Luma"=>"Remove this source's library records and organization after confirmation. Originals remain untouched.",
            "Restore"=>"Remove this exclusion and reveal already cataloged media. Refresh later to discover skipped files.",
            "Exclude file type"=>"Exclude the entered extension across every source after confirmation.",
            "Exclude selected source"=>"Hide the selected registered source and skip its scans until restored.",
            "Exclude a folder…"=>"Choose a folder inside a registered source to exclude along with its subfolders.",
            "Pause current work"=>"Request a safe pause. Saved scan checkpoints and completed metadata batches are retained.",
            "Resume paused indexing"=>"Continue saved discovery checkpoints on connected sources.",
            _=>null };
        if(help is not null) { ToolTipService.SetToolTip(button,help); Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(button,help); }
        button.Click+=(_,_)=>action(); return button;
    }
    private async Task RefreshSources(string? id)
    {
        var sources=await Task.Run(()=>catalog.SourcesAsync());
        var connected=sources.Where(s=>(id is null || s.Id==id) && s.IsOnline).ToArray();
        if(connected.Length==0) { Notify("No connected sources to refresh. Reconnect the drive; saved media remains available."); return; }
        var offline=sources.Count(s=>(id is null || s.Id==id) && !s.IsOnline);
        await Scan(connected);
        if(offline>0) Notify($"Refresh finished. {offline} offline source(s) were retained without scanning. See Activity for results.");
    }
    private async void RefreshAllSources(object sender,RoutedEventArgs e) => await Guard(()=>RefreshSources(null),true);
    private async void RefreshSelectedSource(object sender,RoutedEventArgs e) => await Guard(async () =>
    {
        if(SelectedSource is not string id) { Notify("Choose a source first, or use Refresh all connected sources."); return; }
        await RefreshSources(id);
    },true);
    private async Task RemoveManagedSource(string id)
    {
        var sources=await Task.Run(()=>catalog.SourcesAsync()); var source=sources.FirstOrDefault(s=>s.Id==id); if(source is null)return;
        var count=(await catalog.SourceCountsAsync()).GetValueOrDefault(id);
        var keys=await catalog.PreviewKeysAsync(id);
        var estimate=cache is null ? new CacheRemoval(0,0) : await UseCache(()=>cache.InspectRemovalAsync(keys));
        var removePreviews=new CheckBox { Content=$"Also remove {estimate.Count:N0} current previews ({estimate.Bytes/1048576d:N1} MiB)",IsChecked=false };
        var content=new StackPanel { Spacing=14 };
        content.Children.Add(Description($"Remove {source.RootPath} from Luma?\n\n{count:N0} catalog items, their favorites, tags and album memberships will be removed. Original files will not be deleted or moved. Adding it again will scan it as a new source."));
        content.Children.Add(removePreviews);
        var dialog=new ContentDialog { RequestedTheme=Root.ActualTheme, XamlRoot=Root.XamlRoot,Title="Remove source from Luma?",Content=content,PrimaryButtonText="Remove from Luma",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close };
        if(await ShowDialogAsync(dialog)!=ContentDialogResult.Primary)return;
        await RunLockedAsync(
            "Removing source from library",
            $"Creating safety backup and removing {count:N0} records for {source.RootPath}. Originals stay untouched…",
            async (_, ct) =>
            {
                try
                {
                    var backupDir = Path.Combine(AppSettings.LocalRoot, "backups");
                    Directory.CreateDirectory(backupDir);
                    await Task.Run(() => catalog.CreateBackupAsync(Path.Combine(backupDir, $"catalog-pre-remove-{DateTime.UtcNow:yyyyMMddHHmmss}.db"), ct), ct);
                }
                catch { }
                await catalog.RemoveSourceAsync(id);
                InvalidateMapCache(resetBackfillCheck: true);
                if(SelectedSource==id) { var wasReady=ready; ready=false; FolderFilter.Text=""; ClearDateRange(); ready=wasReady; }
                await LoadSources(); await LoadAlbums(); await Refresh();
            });
        if(removePreviews.IsChecked==true && cache is not null)
            await MaintainCache(async ()=> { var removed=await cache.RemoveAsync(keys); DispatcherQueue.TryEnqueue(()=>Notify($"Removed source and {removed.Count:N0} previews. Originals are untouched.")); }, "Removing source previews");
        else Notify("Source removed from Luma. Originals are untouched. Storage cleanup can remove its unused previews.");
    }

    private async Task MaintainCache(Func<Task> action, string? lockTitle = null)
    {
        clearing=true; queryCancellation?.Cancel();
        async Task RunWorkAsync()
        {
            try { await Task.WhenAll(SnapshotCacheTasks()); } catch(OperationCanceledException) { }
            await UseCache(async ()=> { await action(); return true; });
        }
        try
        {
            if (lockTitle is not null)
                await RunLockedAsync(lockTitle, "Updating cached thumbnails safely without modifying originals…", (_, _) => RunWorkAsync());
            else
                await RunWorkAsync();
        }
        finally
        {
            clearing=false;
            if(ready) { queryCancellation=new(); foreach(var card in cards)card.Thumbnail=null; foreach(var card in cards.Where(c=>c.Realized).ToArray()) _=LoadThumbnail(card); }
        }
    }
    private async Task RunPreviewMaintenance(string? id,bool rebuild)
    {
        if (!DiskGuard.HasSufficientSpace())
        {
            Notify("Low disk space (< 500 MB free). Free space on your system drive before generating offline previews.", true);
            return;
        }
        var targetSource = id is null ? null : (await catalog.SourcesAsync()).FirstOrDefault(s => s.Id == id);
        if (id is not null && targetSource is null) { Notify("Selected source is no longer registered."); return; }
        var scope = targetSource?.RootPath ?? "all sources";
        if(rebuild && !await Confirm("Rebuild previews?",$"Regenerate previews for {scope}. Offline or failed previews will be kept. This can take time; you can cancel and run it again.","Rebuild"))return;
        preparing=true; preparationCancellation=new(); CancelButton.Visibility=Visibility.Visible; Busy.IsActive=true;
        ShowWork(rebuild ? "Rebuilding previews" : "Repairing missing previews", $"Working on {scope}. Pause anytime; completed previews stay saved.");
        try
        {
            await MaintainCache(async ()=>
            {
                var progress=new Progress<long>(n=>DispatcherQueue.TryEnqueue(()=>
                {
                    var msg = $"{(rebuild ? "Rebuilding" : "Repairing")} previews · {n:N0} checked · {scope}";
                    Status.Text = msg;
                    ShowWork(rebuild ? "Rebuilding previews" : "Repairing missing previews", msg);
                }));
                string message;
                if(rebuild)
                {
                    var result=await Task.Run(()=>Preparation.RebuildAsync(id,progress,preparationCancellation.Token),preparationCancellation.Token);
                    message=$"Rebuilt {result.Updated:N0} of {result.Checked:N0} previews. Offline, unsupported or capacity-limited previews were preserved.";
                }
                else
                {
                    var result=await Task.Run(()=>Preparation.PrepareAsync(id,progress,preparationCancellation.Token),preparationCancellation.Token);
                    message=$"Repair finished: {result.Cached:N0} / {result.Total:N0} previews saved. Remaining gaps may need a connected source, supported codec or more space.";
                }
                DispatcherQueue.TryEnqueue(()=>Notify(message));
            });
        }
        catch(OperationCanceledException) { Notify("Preview work paused. Completed previews are saved; retry Repair or Rebuild in Settings, Storage."); }
        finally { preparing=false; HideWork(); if(ready) { CancelButton.Visibility=Visibility.Collapsed; Busy.IsActive=false; Status.Text="Preview maintenance finished"; } }
    }
    private async Task ClearScopedPreviews(string? id)
    {
        var keys=id is null ? (await cache!.SnapshotAsync()).Keys : await catalog.PreviewKeysAsync(id);
        var estimate=await cache!.InspectRemovalAsync(keys);
        var scope=id is null ? "all sources" : (await catalog.SourcesAsync()).First(s=>s.Id==id).RootPath;
        if(!await Confirm("Clear saved previews?",$"Remove {estimate.Count:N0} previews ({estimate.Bytes/1048576d:N1} MiB) for {scope}? Offline previews will be lost until the source reconnects. Originals, catalog, tags and albums remain intact.","Clear previews"))return;
        await MaintainCache(async ()=> { var result=await cache.RemoveAsync(keys); DispatcherQueue.TryEnqueue(()=>Notify($"Cleared {result.Count:N0} previews. Originals and organization are intact.")); }, "Clearing cached previews");
    }
    private async Task CleanUnusedPreviews()
    {
        var current=await catalog.PreviewKeysAsync(); var snapshot=await cache!.SnapshotAsync();
        var unused=snapshot.Keys.Where(k=>!current.Contains(k)).ToHashSet(StringComparer.Ordinal);
        var estimate=await cache.InspectRemovalAsync(unused);
        if(estimate.Count==0) { Notify("No unused previews to clean up."); return; }
        if(!await Confirm("Clean unused previews?",$"Free {estimate.Bytes/1048576d:N1} MiB by removing {estimate.Count:N0} previews for older file versions or removed sources. Current previews, including offline sources, are retained.","Clean up"))return;
        await MaintainCache(async ()=> { var result=await cache.RemoveAsync(unused); DispatcherQueue.TryEnqueue(()=>Notify($"Cleaned {result.Count:N0} unused previews · {result.Bytes/1048576d:N1} MiB freed.")); }, "Cleaning unused previews");
    }

    private async void ShowActivity(object sender,RoutedEventArgs e) => await Guard(async () =>
    {
        var checkpoints=await catalog.IndexingCheckpointsAsync(); var warnings=await catalog.IndexingWarningsAsync();
        var sources=await catalog.SourcesAsync();
        string Name(string id)=>sources.FirstOrDefault(s=>s.Id==id)?.RootPath ?? id;
        var live=Description(ActivityStatus()); var panel=new StackPanel { Spacing=12,MinWidth=400 }; panel.Children.Add(live);
        var pause=ActionButton("Pause current work",()=> { CancelScan(sender,e); });
        panel.Children.Add(pause);
        panel.Children.Add(Description(string.Join("\n",checkpoints.Select(c=>$"Paused: {Name(c.SourceId)} · {c.MediaCount:N0} file records saved"))));
        panel.Children.Add(Description(string.Join("\n",warnings.Select(w=>$"Skipped {Name(w.SourceId)} / {w.Folder}: {w.Message}"))));
        panel.Children.Add(Description("Recent activity this session\n"+string.Join("\n\n",recentActivity.Reverse())));
        var timer=new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(500) };
        timer.Tick+=(_,_)=> { live.Text=ActivityStatus(); pause.IsEnabled=scanning || preparing; };
        pause.IsEnabled=scanning || preparing;
        var dialog=new ContentDialog { RequestedTheme=Root.ActualTheme, XamlRoot=Root.XamlRoot,Title="Activity",Content=new ScrollViewer { MaxHeight=440,Content=panel },CloseButtonText="Close" };
        var resume=ActionButton("Resume paused indexing",()=>dialog.Hide());
        bool retry=false; resume.Click+=(_,_)=>retry=true; resume.IsEnabled=!operation && checkpoints.Count>0; panel.Children.Add(resume);
        timer.Start(); try { await ShowDialogAsync(dialog); } finally { timer.Stop(); }
        if(retry) ResumeIndexing(sender,e);
    });
}
