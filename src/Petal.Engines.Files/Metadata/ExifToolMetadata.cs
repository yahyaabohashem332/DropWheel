using System.Globalization;
using System.Text;
using System.Text.Json;
using Petal.Core.Util;

namespace Petal.Engines.Files.Metadata;

/// <summary>One metadata field, e.g. group "ExifIFD", name "ISO", value "200".</summary>
public sealed record MetadataField(string Group, string Name, string Value, bool Editable, bool Removable)
{
    /// <summary>ExifTool's "Group:Tag" key used for writing.</summary>
    public string Key => $"{Group}:{Name}";
}

/// <summary>A change to apply when saving: a new value, or null to delete the field.</summary>
public sealed record MetadataEdit(string Group, string Name, string? Value);

/// <summary>
/// Reads, edits and strips metadata in images, video, audio and PDF through ExifTool.
/// Never touches the original: every write produces a new file.
/// </summary>
public static class ExifToolMetadata
{
    // Groups ExifTool can write for common files; everything else is shown read-only.
    private static readonly string[] WritableGroupPrefixes =
    [
        "IFD0", "IFD1", "ExifIFD", "GPS", "InteropIFD", "IPTC", "XMP", "Photoshop",
        "PDF", "QuickTime", "ItemList", "Keys", "UserData", "ID3", "Vorbis", "RIFF", "PNG", "Track", "Microsoft",
    ];

    // Fields that describe the file rather than live inside it.
    private static readonly HashSet<string> SystemGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        "ExifTool", "System", "File", "Composite",
    };

    public static bool IsAvailable => ToolLocator.ExifTool is not null;

    public static async Task<IReadOnlyList<MetadataField>> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        var json = await RunAsync(["-j", "-G1", "-a", "-s", "-n", "-api", "LargeFileSupport=1", path], cancellationToken);
        var fields = new List<MetadataField>();
        using var doc = JsonDocument.Parse(json);
        foreach (var obj in doc.RootElement.EnumerateArray())
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (prop.Name == "SourceFile")
                    continue;
                var colon = prop.Name.IndexOf(':');
                var group = colon > 0 ? prop.Name[..colon] : "Other";
                var name = colon > 0 ? prop.Name[(colon + 1)..] : prop.Name;
                var value = ToText(prop.Value);
                bool system = SystemGroups.Contains(group);
                bool writable = !system && WritableGroupPrefixes.Any(p => group.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                bool binary = value.StartsWith("(Binary data", StringComparison.Ordinal) || value.StartsWith("base64:", StringComparison.Ordinal);
                fields.Add(new MetadataField(group, Prettify(name), binary ? "(binary data)" : value, writable && !binary, writable));
            }
        }
        return fields;
    }

    /// <summary>Writes the edits into a copy at <paramref name="outputPath"/>.</summary>
    public static async Task SaveEditsAsync(string path, string outputPath, IReadOnlyList<MetadataEdit> edits, CancellationToken cancellationToken = default)
    {
        // Values are written as the window shows them: numbers as numbers (-n), as they were read. The argument file holds
        // one argument a line, so line breaks in a value travel as C escapes (-ec).
        var args = new List<string> { "-m", "-n", "-ec" };
        foreach (var edit in edits)
            args.Add(edit.Value is null ? $"-{edit.Group}:{Compact(edit.Name)}=" : $"-{edit.Group}:{Compact(edit.Name)}={Escaped(edit.Value)}");
        await WriteCopyAsync(args, path, outputPath, cancellationToken, editing: true);
    }

    private static string Escaped(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\r\n", "\\n", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\n", StringComparison.Ordinal);

    /// <summary>
    /// Runs ExifTool to write a copy, and makes sure the copy is there. ExifTool reads %d, %f, %e and %c in an output name,
    /// so it writes to a plain name in the output's folder, which is then given the real one. An edit ExifTool refused
    /// (a value it couldn't take) leaves the copy unchanged, which it says only by a warning and "copied", not "created".
    /// </summary>
    private static async Task WriteCopyAsync(List<string> args, string path, string outputPath, CancellationToken cancellationToken, bool editing = false)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(outputPath))!;
        var plain = $"petal-{Guid.NewGuid():N}{Path.GetExtension(outputPath)}";
        var temp = Path.Combine(folder, plain);
        try
        {
            var result = await RunAsync([.. args, "-o", plain, Path.GetFullPath(path)], folder, cancellationToken);

            bool refused = editing && result.StandardOutput.Contains("files copied", StringComparison.OrdinalIgnoreCase)
                && result.StandardError.Contains("Warning", StringComparison.OrdinalIgnoreCase);
            if (!File.Exists(temp) || refused)
                throw new ExternalToolException("ExifTool", result);
            File.Move(temp, outputPath);
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Removes all metadata, including hidden camera and processing data, into a copy. The colour
    /// profile and orientation are kept so the picture looks the same.
    /// </summary>
    public static async Task RemoveAllAsync(string path, string outputPath, CancellationToken cancellationToken = default)
    {
        await WriteCopyAsync(["-m", "-all=", "-tagsfromfile", "@", "-ICC_Profile", "-ColorSpaceTags", "-Orientation"], path, outputPath, cancellationToken);
    }

    /// <summary>A short summary for the window header: camera, date taken, location.</summary>
    public static IReadOnlyList<(string Label, string Value)> Summary(IReadOnlyList<MetadataField> fields)
    {
        string? Find(params string[] names) => fields.FirstOrDefault(f => names.Contains(f.Name.Replace(" ", ""), StringComparer.OrdinalIgnoreCase))?.Value;
        var result = new List<(string, string)>();
        var make = Find("Make");
        var model = Find("Model");
        if (model is not null)
            result.Add(("Camera", make is not null && !model.StartsWith(make, StringComparison.OrdinalIgnoreCase) ? $"{make} {model}" : model));
        if (Find("DateTimeOriginal", "CreateDate", "CreationDate") is { } date)
            result.Add(("Taken", date));
        var lat = Find("GPSLatitude");
        var lon = Find("GPSLongitude");
        if (lat is not null && lon is not null)
            result.Add(("Location", $"{lat}, {lon}"));
        if (Find("Artist", "Author", "Creator") is { } author)
            result.Add(("Author", author));
        return result;
    }

    private static async Task<string> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken) =>
        (await RunAsync(args, null, cancellationToken)).StandardOutput;

    private static async Task<ProcessResult> RunAsync(IReadOnlyList<string> args, string? folder, CancellationToken cancellationToken)
    {
        var exe = ToolLocator.ExifTool ?? throw new InvalidOperationException("ExifTool isn't installed.");
        // Pass arguments through a UTF-8 file so non-English file names survive.
        var argFile = Path.Combine(Path.GetTempPath(), $"petal-exiftool-{Guid.NewGuid():N}.args");
        await File.WriteAllLinesAsync(argFile, args, new UTF8Encoding(false), cancellationToken);
        try
        {
            var result = await ProcessRunner.RunAsync(exe, ["-charset", "filename=utf8", "-charset", "utf8", "-@", argFile], workingDirectory: folder, cancellationToken: cancellationToken);
            // Exit code 1 with "files weren't updated" is fine for no-op edits; real errors mention "Error:".
            if (!result.Succeeded && result.StandardError.Contains("Error", StringComparison.OrdinalIgnoreCase))
                throw new ExternalToolException("ExifTool", result);
            return result;
        }
        finally
        {
            try { File.Delete(argFile); } catch { /* temp file */ }
        }
    }

    private static string ToText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Number => value.TryGetInt64(out var l) ? l.ToString(CultureInfo.InvariantCulture) : value.GetDouble().ToString("0.########", CultureInfo.InvariantCulture),
        JsonValueKind.True => "Yes",
        JsonValueKind.False => "No",
        JsonValueKind.Array => string.Join(", ", value.EnumerateArray().Select(ToText)),
        JsonValueKind.Object => value.GetRawText(),
        _ => "",
    };

    /// <summary>"ExifImageWidth" → "Exif Image Width" for display.</summary>
    private static string Prettify(string name)
    {
        var sb = new StringBuilder(name.Length + 8);
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (i > 0 && char.IsUpper(c) && (char.IsLower(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]) && char.IsUpper(name[i - 1]))))
                sb.Append(' ');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string Compact(string prettyName) => prettyName.Replace(" ", "");
}
