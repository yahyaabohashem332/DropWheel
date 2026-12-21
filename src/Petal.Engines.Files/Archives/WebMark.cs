namespace Petal.Engines.Files.Archives;

/// <summary>
/// The mark Windows keeps beside a file that came from the internet (its Zone.Identifier stream), which makes Office open
/// it protected and SmartScreen check it. What comes out of a marked archive is marked too, as Explorer does.
/// </summary>
internal static class WebMark
{
    private const string Stream = ":Zone.Identifier";

    /// <summary>The file's mark, or null when it has none.</summary>
    public static byte[]? Of(string path)
    {
        try
        {
            return File.ReadAllBytes(path + Stream) is { Length: > 0 and < 65536 } mark ? mark : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    public static void Put(string path, byte[]? mark)
    {
        if (mark is null)
            return;
        try
        {
            File.WriteAllBytes(path + Stream, mark);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // The drive keeps no streams (FAT, exFAT).
        }
    }
}
