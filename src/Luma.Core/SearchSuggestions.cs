using System.Globalization;

namespace Luma.Core;

/// <summary>Names from the library that search can complete.</summary>
public sealed record SearchVocabulary(IReadOnlyList<string> Tags, IReadOnlyList<string> Places, IReadOnlyList<string> Folders)
{
    public static readonly SearchVocabulary Empty = new([], [], []);
}

/// <param name="Label">What the person sees, for example "beach".</param>
/// <param name="Kind">Plain-language type: Tag, Place, Folder, Filter, Year or File type.</param>
/// <param name="Search">The whole search text after choosing it.</param>
public sealed record SearchSuggestion(string Label, string Kind, string Search)
{
    public override string ToString() => $"{Kind}: {Label}";
}

/// <summary>Turns ordinary words into search filters, so nobody has to learn the operators.</summary>
public static class SearchSuggestions
{
    private static readonly (string Words, string Label, string Term)[] Filters =
    [
        ("favorites starred", "Favorites", "is:fav"),
        ("untagged no tags", "Without tags", "is:untagged"),
        ("location gps map places", "Has a location", "has:gps"),
        ("portrait vertical tall", "Portrait", "is:portrait"),
        ("landscape horizontal wide", "Landscape", "is:landscape"),
        ("square", "Square", "is:square"),
        ("4k high resolution", "4K or larger", "is:4k"),
        ("large big files", "Larger than 25 MB", "size:>25mb"),
    ];
    private static readonly string[] FileTypes = ["jpg", "jpeg", "png", "heic", "gif", "webp", "tiff", "bmp", "dng", "cr2", "cr3", "nef", "arw", "mp4", "mov", "mkv", "avi"];

    public static IReadOnlyList<SearchSuggestion> For(string text, SearchVocabulary vocabulary, int limit = 8)
    {
        if (string.IsNullOrWhiteSpace(text) || char.IsWhiteSpace(text[^1])) return [];
        var start = LastTerm(text);
        // "new yo" should find "New York", so try everything typed before falling back to the last word.
        var found = Match("", text.Trim(), vocabulary);
        if (start > 0) found = found.Concat(Match(text[..start], text[start..], vocabulary));
        return found.DistinctBy(s => (s.Kind, s.Label.ToUpperInvariant())).Take(limit).ToArray();
    }

    private static int LastTerm(string text)
    {
        var quoted = false;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '"') quoted = !quoted;
            else if (!quoted && char.IsWhiteSpace(text[i])) start = i + 1;
        }
        return start;
    }

    private static IEnumerable<SearchSuggestion> Match(string before, string typed, SearchVocabulary vocabulary)
    {
        string? only = null;
        foreach (var name in new[] { "tag:", "location:", "folder:" })
            if (typed.StartsWith(name, StringComparison.OrdinalIgnoreCase)) { only = name; typed = typed[name.Length..]; }
        typed = typed.Trim('"');
        if (typed.Length == 0 && only is null || only is null && typed.Contains(':')) return [];

        SearchSuggestion Make(string label, string kind, string term) => new(label, kind, before + term + " ");
        IEnumerable<SearchSuggestion> Names(IEnumerable<string> names, string kind, string name) => only is not null && only != name ? [] :
            names.Where(n => n.Contains(typed, StringComparison.CurrentCultureIgnoreCase))
                .OrderBy(n => n.StartsWith(typed, StringComparison.CurrentCultureIgnoreCase) ? 0 : 1).ThenBy(n => n.Length)
                .Take(4).Select(n => Make(n, kind, name + Quote(n)));

        var result = Names(vocabulary.Tags, "Tag", "tag:")
            .Concat(Names(vocabulary.Places, "Place", "location:"))
            .Concat(Names(vocabulary.Folders, "Folder", "folder:"));
        if (only is not null) return result;

        if (typed.Length == 4 && int.TryParse(typed, NumberStyles.None, CultureInfo.InvariantCulture, out var year) && year is >= 1900 and <= 2100)
            result = result.Prepend(Make(typed, "Year", "year:" + typed));
        if (typed.Length >= 2)
        {
            result = result.Concat(Filters
                .Where(f => f.Words.Split(' ').Any(w => w.StartsWith(typed, StringComparison.OrdinalIgnoreCase)))
                .Select(f => Make(f.Label, "Filter", f.Term)));
            result = result.Concat(FileTypes
                .Where(t => t.StartsWith(typed.TrimStart('.'), StringComparison.OrdinalIgnoreCase)).Take(2)
                .Select(t => Make(t.ToUpperInvariant(), "File type", "ext:" + t)));
        }
        return result;
    }

    private static string Quote(string value) => value.Any(char.IsWhiteSpace) ? $"\"{value}\"" : value;
}

/// <summary>Ranks command palette entries. Lower is better; null means no match.</summary>
public static class PaletteSearch
{
    public static int? Score(string title, string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var score = 0;
        foreach (var word in words)
        {
            var at = title.IndexOf(word, StringComparison.CurrentCultureIgnoreCase);
            if (at < 0) return null;
            var startsWord = title.Split(' ').Any(t => t.StartsWith(word, StringComparison.CurrentCultureIgnoreCase));
            score += at == 0 ? 0 : startsWord ? 1 : 3;
        }
        return score;
    }
}

public sealed partial class MediaCache
{
    /// <summary>Place names saved with photos, most used first.</summary>
    public async Task<IReadOnlyList<string>> PlaceNamesAsync(int limit = 500, CancellationToken ct = default)
    {
        await using var db = await OpenConfiguredConnectionAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT trim(location_name) FROM metadata WHERE location_name IS NOT NULL AND trim(location_name)<>'' GROUP BY 1 ORDER BY COUNT(*) DESC LIMIT $limit";
        cmd.Parameters.AddWithValue("$limit", limit);
        var names = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) names.Add(reader.GetString(0));
        return names;
    }

    public static bool IsSupportedFile(string path) => Extensions.Contains(Path.GetExtension(path));
}
