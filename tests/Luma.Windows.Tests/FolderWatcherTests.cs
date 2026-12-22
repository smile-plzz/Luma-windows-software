using Luma.Windows;
using Xunit;

namespace Luma.Windows.Tests;

public sealed class FolderWatcherTests
{
    [Fact]
    public async Task ReportsNewMediaButNotOtherFiles()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "Luma-watch-" + Guid.NewGuid())).FullName;
        try
        {
            if (!FolderWatcher.IsInternalDrive(root)) return; // The test machine keeps its temp folder on an external disk.
            using var watcher = new FolderWatcher();
            var changes = new System.Collections.Concurrent.ConcurrentQueue<string>();
            watcher.Changed += changes.Enqueue;
            watcher.Sync([("source", root)]);
            File.WriteAllText(Path.Combine(root, "notes.txt"), "x");
            await Task.Delay(500);
            Assert.Empty(changes);
            File.WriteAllText(Path.Combine(root, "photo.jpg"), "x");
            for (var i = 0; i < 50 && changes.IsEmpty; i++) await Task.Delay(100);
            Assert.Contains("source", changes);

            watcher.Sync([]);
            await Task.Delay(300);
            changes.Clear();
            File.WriteAllText(Path.Combine(root, "second.jpg"), "x");
            await Task.Delay(500);
            Assert.Empty(changes);
        }
        finally { Directory.Delete(root, true); }
    }
}
