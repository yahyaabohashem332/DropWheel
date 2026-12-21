namespace Petal.Engines.Files;

/// <summary>
/// Paths written inside a file another person made. Opening one on another computer makes Windows offer that computer
/// this user's sign-in, and a path to this PC's own files would put them in what is made from the file.
/// </summary>
internal static class LinkedPaths
{
    /// <summary>A path on another computer ("\\host\share", "//host/share"), or one of Windows' device paths.</summary>
    public static bool IsRemote(string path)
    {
        var p = path.TrimStart();
        if (p.Length < 2 || p[0] is not ('\\' or '/') || p[1] is not ('\\' or '/'))
            return false;
        // "\\?\C:\…" is a long path on this PC.
        return !(p.Length >= 6 && p[2] == '?' && p[3] is ('\\' or '/') && char.IsAsciiLetter(p[4]) && p[5] == ':');
    }

    /// <summary>The computer a remote path is on, or null for a path on this PC.</summary>
    public static string? Host(string path)
    {
        if (!IsRemote(path))
            return null;
        var parts = path.TrimStart().Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        // "\\?\UNC\host\share".
        if (parts.Length >= 3 && parts[0] == "?" && parts[1].Equals("UNC", StringComparison.OrdinalIgnoreCase))
            return parts[2];
        return parts.Length > 0 ? parts[0] : "";
    }

    /// <summary>
    /// A file named inside <paramref name="folder"/> by a relative path that stays in it, or null. A full path counts as
    /// its file name alone, in the folder.
    /// </summary>
    public static string? Inside(string folder, string written)
    {
        try
        {
            var relative = written.Trim().Replace('/', Path.DirectorySeparatorChar);
            if (relative.Length == 0)
                return null;
            if (IsRemote(relative) || Path.IsPathRooted(relative))
                relative = Path.GetFileName(relative);
            var root = Path.GetFullPath(folder);
            var full = Path.GetFullPath(Path.Combine(root, relative));
            var within = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            return relative.Length > 0 && full.StartsWith(within, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
