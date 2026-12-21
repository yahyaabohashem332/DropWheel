using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;

namespace Petal.App.Wheels;

/// <summary>What a program calls itself ("Google Chrome"), for a list people read; settings keep its file's name ("chrome").</summary>
internal static class AppNames
{
    /// <summary>Those whose file name says little, for when the program isn't there to ask.</summary>
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "Google Chrome",
        ["msedge"] = "Microsoft Edge",
        ["firefox"] = "Firefox",
        ["winword"] = "Microsoft Word",
        ["excel"] = "Microsoft Excel",
        ["powerpnt"] = "Microsoft PowerPoint",
        ["outlook"] = "Microsoft Outlook",
        ["olk"] = "Microsoft Outlook",
        ["code"] = "Visual Studio Code",
        ["devenv"] = "Visual Studio",
        ["explorer"] = "File Explorer",
        ["ms-teams"] = "Microsoft Teams",
        ["whatsapp.root"] = "WhatsApp",
    };

    private static readonly ConcurrentDictionary<string, string> Asked = new(StringComparer.OrdinalIgnoreCase);

    public static string Of(string program, string? path = null)
    {
        if (Known.TryGetValue(program, out var known))
            return Localization.L.T(known);
        if (Asked.TryGetValue(program, out var asked))
            return asked;
        if (path is null)
            return program;
        string? description = null;
        try
        {
            description = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A program that can't be read keeps its file's name.
        }
        return Asked[program] = string.IsNullOrEmpty(description) ? program : description;
    }
}
