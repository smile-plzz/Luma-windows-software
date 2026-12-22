using Microsoft.Data.Sqlite;

namespace Luma.Core;

public enum CatalogBackup { NotDue, Saved, Damaged, NoSpace }

public sealed partial class MediaCache
{
    /// <summary>Raise this whenever InitializeAsync changes existing tables, so a backup is made first.</summary>
    private const int SchemaVersion = 1;
    private string BackupPath => Path.GetFullPath(databasePath) + ".bak";

    /// <summary>A quick look at startup. The full check reads the whole file, so it runs with the weekly backup.</summary>
    public async Task<bool> OpensAsync(CancellationToken ct = default)
    {
        if (!File.Exists(databasePath)) return true;
        if (File.Exists(DamagedMark)) return await QuickCheckAsync(ct);
        try
        {
            await using var db = CreateConnection();
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name IN('sources','media','annotations','metadata')";
            var tables = new List<string>();
            await using (var r = await cmd.ExecuteReaderAsync(ct)) while (await r.ReadAsync(ct)) tables.Add(r.GetString(0));
            foreach (var table in tables) { cmd.CommandText = $"SELECT * FROM {table} LIMIT 1"; await cmd.ExecuteScalarAsync(ct); }
            return true;
        }
        catch (SqliteException) { return false; }
    }

    // Left behind when the background check finds damage, so the next start repairs it.
    private string DamagedMark => Path.GetFullPath(databasePath) + ".damaged";

    /// <summary>Checks the whole catalog and saves a copy beside it when the last copy is older than <paramref name="age"/>.</summary>
    public async Task<CatalogBackup> BackUpIfDueAsync(TimeSpan age, CancellationToken ct = default)
    {
        if (!File.Exists(databasePath)) return CatalogBackup.NotDue;
        if (File.Exists(BackupPath) && DateTime.UtcNow - File.GetLastWriteTimeUtc(BackupPath) < age) return CatalogBackup.NotDue;
        if (!await QuickCheckAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            await File.WriteAllTextAsync(DamagedMark, "", ct);
            return CatalogBackup.Damaged;
        }
        if (!HasRoomForBackup(BackupPath)) return CatalogBackup.NoSpace;
        await CreateBackupAsync(BackupPath, ct);
        return CatalogBackup.Saved;
    }

    private bool HasRoomForBackup(string target)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(target))!).AvailableFreeSpace > new FileInfo(databasePath).Length + 500L * 1024 * 1024; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Saves a complete copy, including changes SQLite has not merged yet. An older copy is replaced only once the new one is finished.</summary>
    public async Task CreateBackupAsync(string targetPath, CancellationToken ct = default)
    {
        if (!File.Exists(databasePath)) return;
        targetPath = Path.GetFullPath(targetPath);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        var temporary = targetPath + ".tmp";
        try
        {
            File.Delete(temporary);
            await using (var db = CreateConnection())
            await using (var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temporary, Pooling = false }.ToString()))
            {
                await db.OpenAsync(ct);
                await target.OpenAsync(ct);
                db.BackupDatabase(target);
                // A single file that opens anywhere, without a log beside it.
                await using var cmd = target.CreateCommand();
                cmd.CommandText = "PRAGMA journal_mode=DELETE;";
                await cmd.ExecuteNonQueryAsync(ct);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, targetPath, true);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                try { File.Delete(temporary + suffix); } catch (IOException) { }
        }
    }

    private static async Task<int> UserVersionAsync(SqliteConnection db, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(); cmd.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }
}
