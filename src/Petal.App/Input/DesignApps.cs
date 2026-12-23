using System.IO;
using Petal.App.Settings;
using static Petal.App.Interop.NativeMethods;

namespace Petal.App.Input;

/// <summary>
/// Apps that use Shift, Ctrl and Alt for themselves while something is dragged inside them: Photoshop's Shift keeps a
/// move straight, Alt copies, Ctrl snaps. A drag that starts in one of them opens the wheel only once the pointer has
/// left the app's window with a wheel's key down, so the wheel never comes between the designer and the design.
/// Programs are kept by their file's name without ".exe" ("Photoshop"); a name ending in * covers every program whose
/// name begins so ("gimp*": gimp-2.10, gimp-3.0).
/// </summary>
internal static class DesignApps
{
    /// <summary>The list DropWheel starts with: the user's removals and additions are kept beside it, so a program added here later reaches them too.</summary>
    public static readonly IReadOnlyList<string> Defaults =
    [
        "Photoshop", "Illustrator", "InDesign", "Adobe Premiere Pro", "AfterFX", "Animate", "Lightroom",
        "Figma", "blender", "Affinity", "Photo", "Designer", "Publisher", "CorelDRW", "CorelPP",
        "gimp*", "krita", "inkscape", "Resolve", "paintdotnet", "CLIPStudioPaint", "Canva", "SketchUp",
    ];

    /// <summary>What these programs call themselves, for the list in Settings while they aren't running to say.</summary>
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Photoshop"] = "Adobe Photoshop",
        ["Illustrator"] = "Adobe Illustrator",
        ["InDesign"] = "Adobe InDesign",
        ["Adobe Premiere Pro"] = "Adobe Premiere Pro",
        ["AfterFX"] = "Adobe After Effects",
        ["Animate"] = "Adobe Animate",
        ["Lightroom"] = "Adobe Lightroom",
        ["Figma"] = "Figma",
        ["blender"] = "Blender",
        ["Affinity"] = "Affinity",
        ["Photo"] = "Affinity Photo",
        ["Designer"] = "Affinity Designer",
        ["Publisher"] = "Affinity Publisher",
        ["CorelDRW"] = "CorelDRAW",
        ["CorelPP"] = "Corel PHOTO-PAINT",
        ["gimp*"] = "GIMP",
        ["krita"] = "Krita",
        ["inkscape"] = "Inkscape",
        ["Resolve"] = "DaVinci Resolve",
        ["paintdotnet"] = "Paint.NET",
        ["CLIPStudioPaint"] = "Clip Studio Paint",
        ["Canva"] = "Canva",
        ["SketchUp"] = "SketchUp",
    };

    /// <summary>The programs in the list now: the defaults the user kept, then the ones they added.</summary>
    public static IReadOnlyList<string> Of(AppSettings settings) =>
        Defaults.Where(d => !settings.DesignAppsRemoved.Contains(d, StringComparer.OrdinalIgnoreCase))
            .Concat(settings.DesignAppsAdded.Where(a => !Defaults.Contains(a, StringComparer.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Whether a program (its file's name without ".exe") is one of <paramref name="list"/>.</summary>
    public static bool Matches(IEnumerable<string> list, string program) =>
        program.Length > 0 && list.Any(entry => entry.EndsWith('*')
            ? entry.Length > 1 && program.StartsWith(entry[..^1], StringComparison.OrdinalIgnoreCase)
            : program.Equals(entry, StringComparison.OrdinalIgnoreCase));

    /// <summary>Adds a program to the list (a default the user had taken out comes back).</summary>
    public static void Add(AppSettings settings, string program)
    {
        if (settings.DesignAppsRemoved.RemoveAll(r => r.Equals(program, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            Refresh();
            return;
        }
        if (!Of(settings).Contains(program, StringComparer.OrdinalIgnoreCase))
            settings.DesignAppsAdded.Add(program);
        Refresh();
    }

    /// <summary>Takes a program out of the list.</summary>
    public static void Remove(AppSettings settings, string program)
    {
        settings.DesignAppsAdded.RemoveAll(a => a.Equals(program, StringComparison.OrdinalIgnoreCase));
        if (Defaults.Contains(program, StringComparer.OrdinalIgnoreCase) && !settings.DesignAppsRemoved.Contains(program, StringComparer.OrdinalIgnoreCase))
            settings.DesignAppsRemoved.Add(program);
        Refresh();
    }

    /// <summary>Back to the list DropWheel starts with.</summary>
    public static void Restore(AppSettings settings)
    {
        settings.DesignAppsAdded.Clear();
        settings.DesignAppsRemoved.Clear();
        Refresh();
    }

    /// <summary>The name shown in Settings: the program's own when it is running, else the one known here, else its file's name.</summary>
    public static string NameOf(string program, string? path = null) =>
        path is null && Names.TryGetValue(program, out var known) ? known : Wheels.AppNames.Of(program, path);

    // ---------- the list as the input hook reads it ----------

    // The hook reads a copy, made again whenever the list changes or the settings are replaced (a backup brought back).
    private sealed record Snapshot(AppSettings From, string[] List);

    private static volatile Snapshot? _snapshot;

    public static void Refresh() => _snapshot = null;

    private static string[] Current()
    {
        var settings = SettingsStore.Current;
        if (_snapshot is { } s && ReferenceEquals(s.From, settings))
            return s.List;
        var list = Of(settings).ToArray();
        _snapshot = new Snapshot(settings, list);
        return list;
    }

    // The last program asked about, so a run of clicks in the same app asks Windows once. Read and written by the hook's thread only.
    private static (int Pid, string Program) _last = (-1, "");

    /// <summary>
    /// The window of a design app under a point, with its bounds on screen, or null: the press that starts a drag
    /// there. Called from the input hook, so it asks Windows nothing that waits on another program.
    /// </summary>
    public static RECT? WindowAt(ScreenPoint p)
    {
        try
        {
            return Find(p);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            // The list changed in Settings while it was read: this press opens the wheel as everywhere else.
            Refresh();
            return null;
        }
    }

    private static RECT? Find(ScreenPoint p)
    {
        // WindowFromPoint sends a message only to windows of the calling thread, and GetAncestor and GetWindowRect
        // none: a busy app can't hold the hook up.
        var under = WindowFromPoint(new POINT(p.X, p.Y));
        if (under == IntPtr.Zero)
            return null;
        var root = GetAncestor(under, GA_ROOT);
        if (root == IntPtr.Zero)
            root = under;
        Wheels.KeySender.GetWindowThreadProcessId(root, out var pid);
        if (pid == 0 || pid == Environment.ProcessId)
            return null;
        string program;
        if (_last.Pid == pid)
        {
            program = _last.Program;
        }
        else
        {
            var path = Wheels.RunningApps.ProcessPath(pid);
            program = path is null ? "" : Path.GetFileNameWithoutExtension(path);
            _last = (pid, program);
        }
        if (!Matches(Current(), program) || !GetWindowRect(root, out var bounds))
            return null;
        return bounds;
    }

    /// <summary>Whether a point is inside a window's bounds (its right and bottom edges are outside).</summary>
    public static bool Inside(RECT bounds, ScreenPoint p) =>
        p.X >= bounds.Left && p.X < bounds.Right && p.Y >= bounds.Top && p.Y < bounds.Bottom;

    private const uint GA_ROOT = 2;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
}
