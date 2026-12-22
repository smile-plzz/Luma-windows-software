using System.Runtime.InteropServices;
using Luma.Core;
using Microsoft.Win32.SafeHandles;

namespace Luma.Windows;

/// <summary>
/// Reports when media changes in folders on internal drives. It only listens; the caller decides when to scan.
/// External drives are never watched, so they can always be ejected.
/// </summary>
public sealed class FolderWatcher : IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<string, (string Root, FileSystemWatcher? Watcher)> watched = new();

    /// <summary>Raised on a background thread with the source id.</summary>
    public event Action<string>? Changed;

    public void Sync(IEnumerable<(string Id, string Root)> online)
    {
        var wanted = online.ToDictionary(s => s.Id, s => s.Root);
        lock (gate)
        {
            foreach (var id in watched.Keys.ToArray())
                if (!wanted.TryGetValue(id, out var root) || root != watched[id].Root) { watched[id].Watcher?.Dispose(); watched.Remove(id); }
            foreach (var (id, root) in wanted)
                if (!watched.ContainsKey(id)) watched[id] = (root, IsInternalDrive(root) ? Watch(id, root) : null);
        }
    }

    private FileSystemWatcher? Watch(string id, string root)
    {
        try
        {
            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            void Report(string path, bool folderMayMatter)
            {
                if (MediaCache.IsSupportedFile(path) || folderMayMatter && !Path.HasExtension(path)) Changed?.Invoke(id);
            }
            watcher.Created += (_, e) => Report(e.FullPath, true);
            watcher.Deleted += (_, e) => Report(e.FullPath, true);
            watcher.Changed += (_, e) => Report(e.FullPath, false);
            watcher.Renamed += (_, e) => { Report(e.FullPath, true); Report(e.OldFullPath, false); };
            // The buffer overflows during very large copies; a scan finds whatever was missed.
            watcher.Error += (_, _) => Changed?.Invoke(id);
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException) { return null; }
    }

    /// <summary>USB, FireWire and memory-card disks report as fixed drives, so ask for the bus type too.</summary>
    public static bool IsInternalDrive(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (root is not { Length: 3 } || new DriveInfo(root).DriveType != DriveType.Fixed) return false;
            using var volume = CreateFile($@"\\.\{root[0]}:", 0, 3, 0, 3, 0, 0);
            if (volume.IsInvalid) return false;
            var query = new byte[12]; // StorageDeviceProperty, PropertyStandardQuery
            var descriptor = new byte[1024];
            if (!DeviceIoControl(volume, 0x2D1400, query, query.Length, descriptor, descriptor.Length, out var length, 0) || length < 32) return false;
            const int firewire = 4, usb = 7, sd = 12, mmc = 13;
            return BitConverter.ToInt32(descriptor, 28) is not (firewire or usb or sd or mmc);
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return false; }
    }

    public void Dispose()
    {
        lock (gate)
        {
            foreach (var (_, watcher) in watched.Values) watcher?.Dispose();
            watched.Clear();
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, nint overlapped);
}
