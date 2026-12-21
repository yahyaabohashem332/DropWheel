using System.Text;

namespace Petal.Core.Util;

/// <summary>
/// Reading and writing the small files DropWheel keeps for the user (settings, notes, history, statistics) so that
/// none of them can be lost: a file another program holds for a moment is tried again, a damaged one is put aside
/// rather than written over, and a new version takes the old one's place only once it is wholly on the disk.
/// </summary>
public static class SafeFile
{
    /// <summary>How long a file that is held by another program is waited for.</summary>
    private const int Tries = 12, Pause = 50;

    /// <summary>
    /// The file's text, or null when there is no such file. A file that is held is tried again for about half a second.
    /// </summary>
    /// <exception cref="IOException">It is there and can't be read: the caller must not write over it.</exception>
    /// <exception cref="UnauthorizedAccessException">The same.</exception>
    public static string? ReadAllText(string path)
    {
        for (int n = 1; ; n++)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(file, Encoding.UTF8);
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && n < Tries)
            {
                Thread.Sleep(Pause);
            }
        }
    }

    /// <summary>
    /// Writes the whole text to a file beside it, sends it to the disk, and puts it in the old one's place; the old file
    /// stays as it was when anything goes wrong.
    /// </summary>
    public static void WriteAllText(string path, string text)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(folder);
        var temp = path + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(new UTF8Encoding(false).GetBytes(text));
            file.Flush(flushToDisk: true);
        }
        for (int n = 1; ; n++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && n < Tries)
            {
                Thread.Sleep(Pause);
            }
        }
    }

    /// <summary>
    /// Puts a file that doesn't read aside, beside itself ("settings.damaged.json", then "settings.damaged 2.json"),
    /// so a new one can be written without losing what it holds. The latest ten are kept.
    /// </summary>
    /// <returns>Where it is now, or null when it couldn't be put aside: then it must not be written over.</returns>
    public static string? PutAside(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
            string stem = Path.GetFileNameWithoutExtension(path), extension = Path.GetExtension(path);
            var kept = Enumerable.Range(1, 10).Select(n => Path.Combine(folder, $"{stem}.damaged{(n == 1 ? "" : " " + n)}{extension}")).ToList();
            var aside = kept.FirstOrDefault(p => !File.Exists(p)) ?? kept.OrderBy(File.GetLastWriteTimeUtc).First();
            File.Copy(path, aside, overwrite: true);
            File.SetLastWriteTimeUtc(aside, DateTime.UtcNow);
            return aside;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
