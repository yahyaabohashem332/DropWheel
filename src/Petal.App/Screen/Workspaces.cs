using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Petal.App.Localization;
using Petal.App.Settings;
using Petal.App.Tools;
using Petal.App.Tools.Windows;
using Petal.App.Wheels;
using static Petal.App.Interop.NativeMethods;

namespace Petal.App.Screen;

/// <summary>One app's place in a workspace: which program, where its window sat, and whether it filled the screen.</summary>
public sealed class WorkspaceWindow
{
    public string Program { get; set; } = "";
    public string? ExePath { get; set; }

    /// <summary>The app as Windows names it, to start a Store or packaged app that can't be started by its program's path.</summary>
    public string? AppId { get; set; }

    public string Title { get; set; } = "";
    public int Left { get; set; }
    public int Top { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Maximized { get; set; }
}

/// <summary>A named set of apps and where they go: "Work", "Study", "Editing".</summary>
public sealed class Workspace
{
    public string Id { get; set; } = WheelEntry.NewId();
    public string Name { get; set; } = "";
    public List<WorkspaceWindow> Windows { get; set; } = [];
}

/// <summary>
/// Workspaces: the apps you have open and where their windows sit, saved under a name; one petal opens
/// what isn't running and puts every window back in its place, maximised ones maximised.
/// </summary>
internal static class Workspaces
{
    /// <summary>The app windows open now, as a workspace would keep them.</summary>
    public static List<(RunningWindow Window, WorkspaceWindow Place)> Current()
    {
        var list = new List<(RunningWindow, WorkspaceWindow)>();
        foreach (var w in RunningApps.List())
        {
            if (!WindowArranger.CanArrange(w.Handle) || ScreenNative.IsIconic(w.Handle))
                continue;
            if (ScreenNative.DwmGetWindowAttribute(w.Handle, ScreenNative.DWMWA_EXTENDED_FRAME_BOUNDS, out var rect, Marshal.SizeOf<RECT>()) != 0)
                GetWindowRect(w.Handle, out rect);
            list.Add((w, new WorkspaceWindow
            {
                Program = w.Program,
                ExePath = w.ExePath,
                AppId = AppIdentity.Of(w.Handle),
                Title = w.Title,
                Left = rect.Left,
                Top = rect.Top,
                Width = rect.Width,
                Height = rect.Height,
                Maximized = ScreenNative.IsZoomed(w.Handle),
            }));
        }
        return list;
    }

    /// <summary>Opens what isn't running and arranges every window of the workspace.</summary>
    public static async Task OpenAsync(Workspace workspace)
    {
        var used = new HashSet<IntPtr>();
        int missing = 0;
        foreach (var place in workspace.Windows)
        {
            var window = Find(place, used);
            if (window == IntPtr.Zero && HowToStart(place, Installed) is { How: not StartWith.Nothing } start)
            {
                if (start.How == StartWith.App)
                {
                    AppIdentity.Launch(start.What);
                }
                else
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(start.What) { UseShellExecute = true });
                    }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                    {
                        Log.Error(ex, $"Opening {place.Program} for a workspace");
                        if (AppIdentity.Plausible(place.AppId))
                            AppIdentity.Launch(place.AppId!);
                    }
                }
                // Wait for its window.
                for (int i = 0; i < 40 && window == IntPtr.Zero; i++)
                {
                    await Task.Delay(250);
                    window = Find(place, used);
                }
            }
            if (window == IntPtr.Zero)
            {
                missing++;
                continue;
            }
            used.Add(window);
            WindowArranger.MoveTo(window, new RECT { Left = place.Left, Top = place.Top, Right = place.Left + place.Width, Bottom = place.Top + place.Height });
            if (place.Maximized)
                ScreenNative.ShowWindow(window, ScreenNative.SW_MAXIMIZE);
        }
        if (missing > 0)
            Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), "", "").Succeed(L.F("{0} is ready", workspace.Name), L.P(missing, "{0} app couldn't be opened", "{0} apps couldn't be opened"), null);
    }

    internal enum StartWith { Nothing, Program, App }

    /// <summary>
    /// How an app that isn't running is started: by its program where it is installed now, or, for a Store app, a
    /// program only Windows may start (in WindowsApps) or one no longer there, by its app id as the Start menu does.
    /// </summary>
    internal static (StartWith How, string What) HowToStart(WorkspaceWindow place, Func<string, string?> installed)
    {
        bool windowsOnly = IsFrameHost(place) || AppIdentity.StartedByWindowsOnly(place.ExePath);
        if (!windowsOnly && place.ExePath is { } saved && installed(saved) is { } exe)
            return (StartWith.Program, exe);
        if (AppIdentity.Plausible(place.AppId))
            return (StartWith.App, place.AppId!);
        return (StartWith.Nothing, "");
    }

    /// <summary>
    /// A window of Windows' frame for Store apps (Calculator, Settings…): every such app shows as this one program, so
    /// its window is found by its title only, and the frame itself isn't started (it shows nothing on its own).
    /// </summary>
    internal static bool IsFrameHost(WorkspaceWindow place) => string.Equals(place.Program, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Path.GetFileName(place.ExePath ?? ""), "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The program as it is installed now: where it was saved, or, for a program that puts its version in its
    /// folder's name ("app-1.0.9", "Name_1.2.3_x64__…") and has been updated since, the same file in a sibling
    /// folder of the same kind (the newest). Null when there is none.
    /// </summary>
    internal static string? Installed(string exe)
    {
        if (File.Exists(exe))
            return exe;
        try
        {
            var folder = Path.GetDirectoryName(exe);
            var parent = folder is null ? null : Path.GetDirectoryName(folder);
            if (folder is null || parent is null || !Directory.Exists(parent))
                return null;
            var name = Path.GetFileName(folder);
            // What comes before the first digit is the kind of folder: "app-", "Name_".
            int digit = name.IndexOfAny("0123456789".ToCharArray());
            if (digit <= 0)
                return null;
            var kind = name[..digit];
            return Directory.EnumerateDirectories(parent, kind + "*")
                .Select(d => Path.Combine(d, Path.GetFileName(exe)))
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>A window of the same program not used yet: the one with the same title first.</summary>
    private static IntPtr Find(WorkspaceWindow place, HashSet<IntPtr> used)
    {
        var candidates = RunningApps.List().Where(w => !used.Contains(w.Handle) &&
            (place.ExePath is not null && string.Equals(w.ExePath, place.ExePath, StringComparison.OrdinalIgnoreCase) || string.Equals(w.Program, place.Program, StringComparison.OrdinalIgnoreCase))).ToList();
        // Store apps all share the frame's name: another one's window would be taken, so the app's own id decides,
        // and without one (a workspace saved before ids were kept), the title.
        if (IsFrameHost(place))
        {
            if (AppIdentity.Plausible(place.AppId))
            {
                var same = candidates.Where(w => string.Equals(AppIdentity.Of(w.Handle), place.AppId, StringComparison.OrdinalIgnoreCase)).ToList();
                return (same.FirstOrDefault(w => w.Title == place.Title) ?? same.FirstOrDefault())?.Handle ?? IntPtr.Zero;
            }
            return candidates.FirstOrDefault(w => w.Title == place.Title)?.Handle ?? IntPtr.Zero;
        }
        return (candidates.FirstOrDefault(w => w.Title == place.Title) ?? candidates.FirstOrDefault())?.Handle ?? IntPtr.Zero;
    }

    /// <summary>The petal that opens a workspace, for a wheel.</summary>
    public static WheelEntry Entry(Workspace workspace) => new() { Kind = EntryKind.Workspace, Path = workspace.Id, Name = workspace.Name };
}

/// <summary>Saves the windows open now as a workspace, with a name, and puts its petal on the Arrange wheel.</summary>
internal sealed class SaveWorkspaceWindow : ToolWindow
{
    private readonly TextBox _name = new();
    private readonly StackPanel _windows = new();
    private readonly List<(CheckBox Box, WorkspaceWindow Place)> _found = [];

    public static void ShowSingle()
    {
        var window = new SaveWorkspaceWindow(Workspaces.Current().Select(w => w.Place).ToList()) { WindowStartupLocation = WindowStartupLocation.CenterScreen };
        window.Show();
        window.Activate();
    }

    /// <summary>With made-up windows, so a snapshot never shows what the user has open.</summary>
    internal static SaveWorkspaceWindow ForSnapshot(IReadOnlyList<WorkspaceWindow> windows) => new(windows);

    private SaveWorkspaceWindow(IReadOnlyList<WorkspaceWindow> windows) : base("Save Workspace", 460)
    {
        Body.Children.Add(Text("The apps open now and where their windows are. Open the workspace later and DropWheel opens what isn't running and puts every window back.", "Petal.Body"));
        _name.Text = L.F("Workspace {0}", SettingsStore.Current.Workspaces.Count + 1);
        Body.Children.Add(Row("Name", _name, 90, 14));
        foreach (var place in windows)
        {
            // Window titles read in their own direction, whatever the language of Petal.
            var app = AppNames.Of(place.Program, place.ExePath);
            var line = app + " — " + Short(WithoutApp(place.Title, app));
            var box = new CheckBox
            {
                // Beside its box (Left is the box's side in either direction), not across the window from it.
                Content = new TextBlock { Text = line, FlowDirection = Petal.Core.Text.KeyboardLayout.LooksArabic(place.Title) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight, TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Left },
                IsChecked = true,
                Margin = new Thickness(0, 6, 0, 0),
            };
            _found.Add((box, place));
            _windows.Children.Add(box);
        }
        if (_found.Count == 0)
            _windows.Children.Add(Text("No app windows are open.", "Petal.Caption"));
        Body.Children.Add(new ScrollViewer { Content = _windows, MaxHeight = 240, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 10, 0, 0) });
        Body.Children.Add(Text("It appears under Workspaces on the Work wheel, and in the command palette.", "Petal.Caption").WithMarginT(10));
        PrimaryButton.Content = L.T("Save");
        PrimaryButton.IsEnabled = _found.Count > 0;
        PrimaryButton.Click += (_, _) => Save();
        Loaded += (_, _) =>
        {
            _name.Focus();
            _name.SelectAll();
        };
    }

    private static string Short(string title) => title.Length > 50 ? title[..50] + "…" : title;

    /// <summary>A window's title without the program's name it ends with ("Notes — Visual Studio Code"), shown once already.</summary>
    internal static string WithoutApp(string title, string app)
    {
        foreach (var dash in new[] { " — ", " – ", " - " })
            if (title.EndsWith(dash + app, StringComparison.OrdinalIgnoreCase) && title.Length > dash.Length + app.Length)
                return title[..^(dash.Length + app.Length)];
        return title;
    }

    private void Save()
    {
        var places = _found.Where(f => f.Box.IsChecked == true).Select(f => f.Place).ToList();
        if (places.Count == 0 || _name.Text.Trim().Length == 0)
            return;
        var settings = SettingsStore.Current;
        var workspace = new Workspace { Name = _name.Text.Trim(), Windows = places };
        settings.Workspaces.Add(workspace);
        SettingsStore.Save();
        Close();
        Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), "", "").Succeed(L.F("{0} saved", workspace.Name), L.P(places.Count, "{0} window", "{0} windows"), null);
    }
}
