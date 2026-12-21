using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows.Controls;
using System.Windows.Input;
using Petal.App.Screen;
using Petal.App.Screen.Studio;
using Petal.Core.Recording;

namespace Petal.Tests;

/// <summary>The studio's keys, undo and projects; the keys a cinematic recording keeps; step names; workspaces.</summary>
public sealed class StudioRepairTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "petal-studio-repair-" + Guid.NewGuid().ToString("N")[..8]);

    public StudioRepairTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static void OnSta(Action test)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception e) { failure = ExceptionDispatchInfo.Capture(e); }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    [Fact]
    public void A_recording_opened_from_its_project_folder_comes_back_as_its_project()
    {
        var folder = Path.Combine(_dir, "2026-01-01 10.00.00");
        var project = new StudioProject { Folder = folder, Video = "screen.mp4", Width = 1280, Height = 720, Duration = 5 };
        project.Save();
        var found = StudioLibrary.ForVideo(Path.Combine(folder, "screen.mp4"), _dir);
        Assert.NotNull(found);
        Assert.Equal(folder, found!.Folder);
        Assert.Null(StudioLibrary.ForVideo(Path.Combine(_dir, "other.mp4"), _dir));
    }

    [Fact]
    public void Edits_with_the_same_values_are_the_same_and_any_change_is_seen()
    {
        var a = new StudioEdit { TrimEnd = 5, Zooms = [new ZoomSegment(1, 2, 1.8)], Edits = [new EditSegment(3, 4, EditKind.Cut)] };
        var b = a with { Zooms = a.Zooms.ToList(), Edits = a.Edits.ToList() };
        Assert.True(StudioWindow.Same(a, b));
        Assert.False(StudioWindow.Same(a, b with { Edits = [new EditSegment(3, 5, EditKind.Cut)] }));
        Assert.False(StudioWindow.Same(a, b with { Look = b.Look with { Padding = 0.1 } }));
    }

    [Fact]
    public void Controls_keep_their_own_keys_and_the_timeline_has_the_rest()
    {
        OnSta(() =>
        {
            var slider = new Slider();
            var segment = new RadioButton();
            var button = new Button();
            var list = new ComboBox();
            var swatch = new PressBorder();
            Assert.True(StudioWindow.ControlTakes(slider, Key.Right, false));
            Assert.True(StudioWindow.ControlTakes(slider, Key.Home, false));
            Assert.False(StudioWindow.ControlTakes(slider, Key.Space, false));
            Assert.True(StudioWindow.ControlTakes(segment, Key.Left, false));
            Assert.True(StudioWindow.ControlTakes(button, Key.Space, false));
            Assert.False(StudioWindow.ControlTakes(button, Key.Left, false));
            Assert.True(StudioWindow.ControlTakes(swatch, Key.Space, false));
            Assert.True(StudioWindow.ControlTakes(list, Key.End, false));
            Assert.True(StudioWindow.ControlTakes(list, Key.C, false));
            Assert.False(StudioWindow.ControlTakes(list, Key.Z, true));
            Assert.False(StudioWindow.ControlTakes(null, Key.Space, false));
        });
    }

    /// <summary>A capture fed keys as the hook would give them, with the modifiers Windows reports down at each.</summary>
    private static StudioCapture Fed(params (int Key, int[] Down)[] keys)
    {
        var capture = new StudioCapture(default, Stopwatch.StartNew(), Path.GetTempPath());
        double t = 0;
        foreach (var (key, down) in keys)
            capture.Noted(t += 0.1, key, key > 0 ? StudioCapture.HeldNow(key, vk => down.Contains(vk)) : 0);
        capture.Stop();
        return capture;
    }

    [Fact]
    public void Letters_after_a_release_lost_to_the_lock_screen_are_typing_not_shortcuts()
    {
        // Win+L: Win's release went to the secure desktop, so the hook never heard it. Windows says Win is up again.
        var capture = Fed((0x5B, [0x5B]), (0x4C, [0x5B, 0x4C]), (-0x4C, []), (0x50, [0x50]), (-0x50, []), (0x41, [0x41]), (-0x41, []));
        Assert.Equal(["Win + L"], capture.Keys.Select(k => k.Keys));
        Assert.Equal(2, capture.Typing.Count);
    }

    [Fact]
    public void A_character_typed_with_AltGr_is_typing()
    {
        // Windows reports AltGr as Left Ctrl with Right Alt: "@" on a Turkish keyboard is AltGr+Q.
        var capture = Fed((0xA2, [0xA2]), (0xA5, [0xA2, 0xA5]), (0x51, [0xA2, 0xA5, 0x51]), (-0x51, [0xA2, 0xA5]));
        Assert.Empty(capture.Keys);
        Assert.Single(capture.Typing);
        // A real shortcut is still one.
        capture = Fed((0xA2, [0xA2]), (0x43, [0xA2, 0x43]));
        Assert.Equal(["Ctrl + C"], capture.Keys.Select(k => k.Keys));
    }

    [Fact]
    public void A_key_held_down_is_kept_once_but_pressed_again_counts_even_when_its_release_was_lost()
    {
        // Ctrl+S held: auto-repeat while Windows says S is already down.
        var capture = Fed((0xA2, [0xA2]), (0x53, [0xA2]), (0x53, [0xA2, 0x53]), (0x53, [0xA2, 0x53]));
        Assert.Single(capture.Keys);
        // S's release was lost; pressed again it isn't taken for a repeat.
        capture = Fed((0xA2, [0xA2]), (0x53, [0xA2]), (0x53, [0xA2]));
        Assert.Equal(2, capture.Keys.Count);
    }

    [Fact]
    public void Keys_without_a_name_of_their_own_are_named_not_numbered()
    {
        Assert.Equal("/", StepRecorder.KeyName(0xBF));
        Assert.Equal("`", StepRecorder.KeyName(0xC0));
        Assert.DoesNotContain("0x", StepRecorder.KeyName(0x60));
        Assert.Equal("Tab", StepRecorder.KeyName(0x09));
    }

    [Fact]
    public void A_program_updated_into_a_folder_with_a_new_version_is_still_found()
    {
        var old = Path.Combine(_dir, "Discord", "app-1.0.9001", "Discord.exe");
        var now = Path.Combine(_dir, "Discord", "app-1.0.9020", "Discord.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(now)!);
        File.WriteAllText(now, "");
        Assert.Equal(now, Workspaces.Installed(old));
        Assert.Equal(now, Workspaces.Installed(now));
        Assert.Null(Workspaces.Installed(Path.Combine(_dir, "Gone", "Gone.exe")));
        Assert.True(Workspaces.IsFrameHost(new WorkspaceWindow { Program = "ApplicationFrameHost.exe" }));
        Assert.False(Workspaces.IsFrameHost(new WorkspaceWindow { Program = "notepad.exe" }));
    }
}
