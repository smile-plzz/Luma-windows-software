namespace Luma.Core;

/// <summary>Reads and edits the stored tag list. Tags are separated by commas or semicolons; spaces belong to the tag.</summary>
public static class TagText
{
    private static readonly char[] Separators = [',', ';'];

    public static string[] Split(string? tags) => (tags ?? "")
        .Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public static string Edit(string? tags, IEnumerable<string> add, IEnumerable<string> remove)
    {
        var gone = remove.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return string.Join(", ", Split(tags).Where(t => !gone.Contains(t)).Concat(add).Distinct(StringComparer.OrdinalIgnoreCase));
    }
}
