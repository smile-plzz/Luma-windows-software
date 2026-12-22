using Microsoft.Data.Sqlite;

namespace Luma.Core;

public sealed record MovedMedia(CachedMedia From, CachedMedia To);

public sealed partial class MediaCache
{
    /// <summary>Called after files got a new name or folder, so their previews can follow.</summary>
    public Func<IReadOnlyList<MovedMedia>, Task>? Moved { get; set; }

    private async Task NotifyMovedAsync(IReadOnlyList<MovedMedia> moves)
    {
        if (moves.Count == 0 || Moved is null) return;
        try { await Moved(moves); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException) { /* Previews are made again when needed. */ }
    }

    // Follows an item to its new place. media_ids keeps the same ID, so albums need no change.
    private const string FollowSql = """
        INSERT OR REPLACE INTO media VALUES($newid,$newpath,$len,$ticks,$kind);
        UPDATE OR REPLACE media_ids SET source_id=$newid,relative_path=$newpath WHERE source_id=$id AND relative_path=$path;
        UPDATE OR REPLACE annotations SET source_id=$newid,relative_path=$newpath WHERE source_id=$id AND relative_path=$path;
        UPDATE OR REPLACE metadata SET source_id=$newid,relative_path=$newpath WHERE source_id=$id AND relative_path=$path;
        DELETE FROM media WHERE source_id=$id AND relative_path=$path;
        """;

    /// <summary>
    /// Pairs files that disappeared with files that are new in this scan. A pair needs the same size and time
    /// and either the same name or being the only candidates. Anything unclear is left alone, never guessed.
    /// </summary>
    internal static List<MovedMedia> MatchMoves(IReadOnlyList<CachedMedia> gone, IReadOnlyList<CachedMedia> added)
    {
        var result = new List<MovedMedia>();
        if (gone.Count == 0 || added.Count == 0) return result;
        var paired = new HashSet<CachedMedia>();

        void Pair(Func<CachedMedia, object> key)
        {
            var candidates = added.Where(m => !paired.Contains(m)).ToLookup(key);
            foreach (var group in gone.Where(m => !paired.Contains(m)).GroupBy(key))
            {
                if (group.Skip(1).Any() || candidates[group.Key].Take(2).ToArray() is not [var target]) continue;
                var from = group.First();
                paired.Add(from); paired.Add(target);
                result.Add(new(from, target));
            }
        }

        // FAT drives keep times in two-second steps, so a name match allows a small difference.
        Pair(m => (m.Length, Seconds: m.ModifiedTicks / (2 * TimeSpan.TicksPerSecond), Name: Path.GetFileName(m.RelativePath).ToUpperInvariant()));
        Pair(m => (m.Length, m.ModifiedTicks, Type: Path.GetExtension(m.RelativePath).ToUpperInvariant()));
        return result;
    }

    // Runs inside the scan's final transaction, before rows of missing files are removed.
    private static async Task<List<MovedMedia>> FollowMovedFilesAsync(SqliteConnection db, SqliteTransaction tx, string sourceId, CancellationToken ct)
    {
        async Task<List<CachedMedia>> Read(string sql)
        {
            await using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$id", sourceId);
            var list = new List<CachedMedia>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(new(sourceId, r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3), true));
            return list;
        }
        const string columns = "SELECT m.relative_path,m.length,m.modified_ticks,m.kind FROM ";
        var gone = await Read(columns + "media m WHERE m.source_id=$id AND " + AllowedMediaSql
            + " AND NOT EXISTS(SELECT 1 FROM scan_warnings WHERE source_id=$id)"
            + " AND NOT EXISTS(SELECT 1 FROM scan_media s WHERE s.source_id=$id AND s.relative_path=m.relative_path)");
        if (gone.Count == 0) return [];
        var added = await Read(columns + "scan_media m WHERE m.source_id=$id AND NOT EXISTS(SELECT 1 FROM media o WHERE o.source_id=$id AND o.relative_path=m.relative_path)");
        var moves = MatchMoves(gone, added);
        if (moves.Count > 0) await FollowAsync(db, tx, moves, ct);
        return moves;
    }

    private static async Task FollowAsync(SqliteConnection db, SqliteTransaction tx, IReadOnlyList<MovedMedia> moves, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = FollowSql;
        foreach (var name in new[] { "$id", "$path", "$newid", "$newpath", "$len", "$ticks", "$kind" }) cmd.Parameters.AddWithValue(name, "");
        foreach (var (from, to) in moves)
        {
            cmd.Parameters["$id"].Value = from.SourceId; cmd.Parameters["$path"].Value = from.RelativePath;
            cmd.Parameters["$newid"].Value = to.SourceId; cmd.Parameters["$newpath"].Value = to.RelativePath;
            cmd.Parameters["$len"].Value = to.Length; cmd.Parameters["$ticks"].Value = to.ModifiedTicks; cmd.Parameters["$kind"].Value = to.Kind;
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}
