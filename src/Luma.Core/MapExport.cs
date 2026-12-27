using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Xml;

namespace Luma.Core;

public enum ExportFormat { Csv, GeoJson, Kml }

public sealed record ExportRow(
    string FileName,
    string Path,
    DateTimeOffset Date,
    bool DateFromFile,
    double Latitude,
    double Longitude,
    string PlaceName,
    bool PlaceIsNearestTown,
    bool PinnedByHand)
{
    public string DateText => Date.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
    public string DateSource => DateFromFile ? "file date" : "camera";
    public string PlaceSource => PlaceName.Length == 0 ? "" : PlaceIsNearestTown ? "nearest town" : "saved";
    public string LocationSource => PinnedByHand ? "pinned by hand" : "file";
}

/// <summary>Writes located items as CSV, GeoJSON or KML. Existing files are never replaced.</summary>
public static class MapExport
{
    private static readonly string[] Columns =
        ["file_name", "path", "date_taken", "date_source", "latitude", "longitude", "place_name", "place_source", "location_source"];

    /// <param name="roots">Where each source was last seen, so unplugged drives still get a full path.</param>
    public static ExportRow Row(MapItem item, IReadOnlyDictionary<string, string> roots, PlaceIndex places)
    {
        var path = roots.TryGetValue(item.SourceId, out var root) ? System.IO.Path.Combine(root, item.RelativePath) : item.RelativePath;
        var saved = item.LocationName?.Trim() ?? "";
        var place = saved.Length > 0 ? saved : places.Nearest(item.Latitude, item.Longitude)?.Label ?? "";
        return new(item.Name, path, new DateTimeOffset(LocalDates.Local(item.DateTicks)), item.DateFromFile,
            item.Latitude, item.Longitude, place, saved.Length == 0 && place.Length > 0, item.PinnedByHand);
    }

    public static string Extension(ExportFormat format) => format switch
    {
        ExportFormat.Csv => ".csv",
        ExportFormat.GeoJson => ".geojson",
        _ => ".kml"
    };

    /// <summary>One file per format in the folder. Returns the paths written.</summary>
    public static IReadOnlyList<string> Write(IReadOnlyList<ExportRow> rows, IEnumerable<ExportFormat> formats, string folder, string name, CancellationToken ct = default)
    {
        var written = new List<string>();
        foreach (var format in formats.Distinct())
        {
            var temporary = System.IO.Path.Combine(folder, $".luma-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    if (format == ExportFormat.Csv) WriteCsv(rows, output, ct);
                    else if (format == ExportFormat.GeoJson) WriteGeoJson(rows, output, ct);
                    else WriteKml(rows, output, ct);
                }
                var destination = FileTransfer.ResolveUniquePath(System.IO.Path.Combine(folder, name + Extension(format)));
                File.Move(temporary, destination, false);
                written.Add(destination);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        return written;
    }

    public static void WriteCsv(IEnumerable<ExportRow> rows, Stream output, CancellationToken ct = default)
    {
        // The byte order mark tells spreadsheets the file is UTF-8, so non-Latin names survive.
        using var writer = new StreamWriter(output, new UTF8Encoding(true), 65536, leaveOpen: true) { NewLine = "\r\n" };
        writer.WriteLine(string.Join(",", Columns));
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            writer.WriteLine(string.Join(",",
                Text(row.FileName), Text(row.Path), row.DateText, row.DateSource, Number(row.Latitude), Number(row.Longitude),
                Text(row.PlaceName), row.PlaceSource, row.LocationSource));
        }
    }

    private static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>A file name must never run as a spreadsheet formula.</summary>
    private static string Text(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r') value = "'" + value;
        return value.IndexOfAny([',', '"', '\r', '\n']) < 0 ? value : "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    public static void WriteGeoJson(IEnumerable<ExportRow> rows, Stream output, CancellationToken ct = default)
    {
        using var json = new Utf8JsonWriter(output, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Indented = true });
        json.WriteStartObject();
        json.WriteString("type", "FeatureCollection");
        json.WriteStartArray("features");
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            json.WriteStartObject();
            json.WriteString("type", "Feature");
            json.WriteStartObject("geometry");
            json.WriteString("type", "Point");
            json.WriteStartArray("coordinates"); // GeoJSON puts longitude first.
            json.WriteNumberValue(Math.Round(row.Longitude, 6));
            json.WriteNumberValue(Math.Round(row.Latitude, 6));
            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteStartObject("properties");
            json.WriteString("file_name", row.FileName);
            json.WriteString("path", row.Path);
            json.WriteString("date_taken", row.DateText);
            json.WriteString("date_source", row.DateSource);
            json.WriteString("place_name", row.PlaceName);
            json.WriteString("place_source", row.PlaceSource);
            json.WriteString("location_source", row.LocationSource);
            json.WriteEndObject();
            json.WriteEndObject();
            if (json.BytesPending > 65536) json.Flush();
        }
        json.WriteEndArray();
        json.WriteEndObject();
    }

    public static void WriteKml(IEnumerable<ExportRow> rows, Stream output, CancellationToken ct = default)
    {
        const string space = "http://www.opengis.net/kml/2.2";
        using var xml = XmlWriter.Create(output, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true });
        xml.WriteStartDocument();
        xml.WriteStartElement("kml", space);
        xml.WriteStartElement("Document", space);
        xml.WriteElementString("name", space, "Luma export");
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            xml.WriteStartElement("Placemark", space);
            xml.WriteElementString("name", space, Clean(row.FileName));
            xml.WriteStartElement("TimeStamp", space);
            xml.WriteElementString("when", space, row.DateText);
            xml.WriteEndElement();
            xml.WriteStartElement("ExtendedData", space);
            foreach (var (key, value) in new[]
            {
                ("path", row.Path), ("date_source", row.DateSource), ("place_name", row.PlaceName),
                ("place_source", row.PlaceSource), ("location_source", row.LocationSource)
            })
            {
                xml.WriteStartElement("Data", space);
                xml.WriteAttributeString("name", key);
                xml.WriteElementString("value", space, Clean(value));
                xml.WriteEndElement();
            }
            xml.WriteEndElement();
            xml.WriteStartElement("Point", space);
            xml.WriteElementString("coordinates", space, Number(row.Longitude) + "," + Number(row.Latitude));
            xml.WriteEndElement();
            xml.WriteEndElement();
        }
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndDocument();
    }

    /// <summary>Some characters are legal in a file name but not in XML.</summary>
    private static string Clean(string value)
    {
        var clean = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (XmlConvert.IsXmlChar(value[i])) clean.Append(value[i]);
            else if (i + 1 < value.Length && XmlConvert.IsXmlSurrogatePair(value[i + 1], value[i])) clean.Append(value[i]).Append(value[++i]);
            else clean.Append('\uFFFD');
        }
        return clean.ToString();
    }
}

public sealed record MapCopyReport(int Copied, IReadOnlyList<string> Unplugged, IReadOnlyList<string> Failed, bool Cancelled);

/// <summary>Copies matching files into one folder. Originals are only read.</summary>
public static class MapCopy
{
    public static async Task<MapCopyReport> RunAsync(IReadOnlyList<MapItem> items, ISourceResolver sources,
        IReadOnlyDictionary<string, string> lastRoots, string destination, IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
    {
        var roots = items.Select(i => i.SourceId).Distinct().ToDictionary(id => id, sources.ResolveRoot, StringComparer.Ordinal);
        RequireSpace(destination, items.Where(i => roots[i.SourceId] is not null).Sum(i => i.Length));

        var unplugged = new List<string>();
        var failed = new List<string>();
        var copied = 0;
        string LastPath(MapItem item) => lastRoots.TryGetValue(item.SourceId, out var last) ? Path.Combine(last, item.RelativePath) : item.RelativePath;

        for (var index = 0; index < items.Count; index++)
        {
            if (ct.IsCancellationRequested) return new(copied, unplugged, failed, true);
            var item = items[index];
            if (roots[item.SourceId] is not { } root) { unplugged.Add(LastPath(item)); }
            else
            {
                string? problem = null;
                try
                {
                    var source = SourcePaths.Combine(root, item.RelativePath);
                    bool Unchanged()
                    {
                        var file = new FileInfo(source);
                        return file.Exists && file.Length == item.Length && file.LastWriteTimeUtc.Ticks == item.ModifiedTicks;
                    }
                    var result = await FileTransfer.RunAsync(source, Path.Combine(destination, item.Name), false, Unchanged, ct, TransferConflictMode.Rename);
                    if (result.Copied) copied++;
                    else if (ct.IsCancellationRequested) return new(copied, unplugged, failed, true);
                    else problem = result.Error;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { problem = ex.Message; }

                if (problem is not null)
                {
                    // The drive may have been pulled out while copying.
                    if (sources.ResolveRoot(item.SourceId) is null) { roots[item.SourceId] = null; unplugged.Add(LastPath(item)); }
                    else failed.Add($"{LastPath(item)}: {problem}");
                }
            }
            progress?.Report((index + 1, items.Count));
        }
        return new(copied, unplugged, failed, false);
    }

    private static void RequireSpace(string destination, long needed)
    {
        long free;
        try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(destination))!).AvailableFreeSpace; }
        // A network folder does not report free space; each copy still fails safely if it fills up.
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return; }
        if (needed > free)
            throw new IOException($"Not enough space there. These files need {needed / 1e9:0.0} GB and {free / 1e9:0.0} GB is free.");
    }
}
