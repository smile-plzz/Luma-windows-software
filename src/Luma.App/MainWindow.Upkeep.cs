using Luma.Core;
using Luma.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

namespace Luma.App;

/// <summary>
/// Looks after saved previews in the background: makes old ones smaller, removes unused ones and
/// creates missing ones. It steps aside whenever you are doing something.
/// </summary>
public sealed partial class MainWindow
{
    private CancellationTokenSource? upkeepCancellation;
    private Task upkeep = Task.CompletedTask;
    private PreviewFailures? previewFailures;
    private bool cleanupDue, buildPaused;
    private long lastInputTicks = DateTime.UtcNow.Ticks;
    private volatile string upkeepStatus = "";
    private readonly DispatcherTimer limitTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };

    private void PreparePreviewUpkeep()
    {
        previewFailures = new(Path.Combine(AppSettings.LocalRoot, "preview-failures.txt"));
        void Busy(object sender, object e) => Interlocked.Exchange(ref lastInputTicks, DateTime.UtcNow.Ticks);
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(Busy), true);
        Root.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(Busy), true);
        Root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(Busy), true);
        limitTimer.Tick += async (_, _) =>
        {
            limitTimer.Stop();
            await Guard(async () =>
            {
                await UseCache(async () => { await cache!.SetLimitAsync(CacheLimit); return true; });
                StartPreviewUpkeep();
            });
        };
        StartPreviewUpkeep();
    }

    private long CacheLimit => Math.Clamp(settings.CacheGiB, 1, 32) * 1024L * 1024 * 1024;

    /// <summary>Call after anything that may leave previews unused or missing. Restarts work in progress.</summary>
    private async void StartPreviewUpkeep(bool cleanup = false)
    {
        cleanupDue |= cleanup;
        await StopPreviewUpkeep();
        if (isClosing || clearing || cache is null || previewFailures is null || !upkeep.IsCompleted) return;
        var cancellation = upkeepCancellation = new();
        upkeep = UseCache(async () => { await RunPreviewUpkeep(cancellation.Token); return true; });
    }

    private async Task StopPreviewUpkeep()
    {
        upkeepCancellation?.Cancel();
        try { await upkeep; } catch (OperationCanceledException) { }
    }

    private async Task RunPreviewUpkeep(CancellationToken ct)
    {
        var care = new PreviewCare(catalog, cache!, thumbnails!, resolver, new WindowsThumbnailGenerator(), previewFailures!);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(AppSettings.IsSmokeTest ? 1 : 10), ct);
            await WaitForQuiet(ct);
            upkeepStatus = "Checking and backing up the library file";
            if (await catalog.BackUpIfDueAsync(TimeSpan.FromDays(7), ct) == CatalogBackup.Damaged)
            {
                DispatcherQueue.TryEnqueue(() => Notify("The library file is damaged. Close and open Luma to repair it from its last backup. Your photos are not affected.", true));
                return;
            }
            if (cleanupDue)
            {
                upkeepStatus = "Removing unused previews";
                await care.RemoveUnusedAsync(ct);
                cleanupDue = false;
            }
            upkeepStatus = "Making saved previews smaller";
            await care.CompactAsync(WaitForQuiet, ct);
            if (buildPaused) return;
            upkeepStatus = "Saving previews in the background";
            var progress = new InlineProgress(p => upkeepStatus = $"Saving previews in the background · {p.Checked:N0} files checked");
            await care.BuildMissingAsync(WaitForQuiet, progress, ct);
        }
        catch (OperationCanceledException) { throw; }
        // Upkeep is optional. It runs again after the next refresh or start.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { }
        finally { upkeepStatus = ""; }
    }

    private sealed class InlineProgress(Action<(long Checked, long Built)> report) : IProgress<(long Checked, long Built)>
    {
        public void Report((long Checked, long Built) value) => report(value);
    }

    private async Task WaitForQuiet(CancellationToken ct)
    {
        while (scanning || preparing || operation || loading || !ready
            || DateTime.UtcNow.Ticks - Interlocked.Read(ref lastInputTicks) < TimeSpan.TicksPerSecond * 3 / 2
            || SavingEnergy() || !DiskGuard.HasSufficientSpace())
            await Task.Delay(500, ct);
    }

    private static bool SavingEnergy()
    {
        try { return global::Windows.System.Power.PowerManager.EnergySaverStatus == global::Windows.System.Power.EnergySaverStatus.On; }
        catch (Exception) { return false; }
    }
}
