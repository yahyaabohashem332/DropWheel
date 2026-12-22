using System.Reflection;
using System.Windows.Threading;
using Petal.App.Shell;

namespace Petal.Tests;

[CollectionDefinition("Trial", DisableParallelization = true)]
public sealed class TrialCollection;

/// <summary>
/// Once the Store's trial is over, the shortcuts, the palette, the tray's tools and the wheels refuse and show the
/// window that says so; what stops work already running still answers. The licence is set by hand (it is the Store's
/// in a real package), alone, since everything in DropWheel reads it.
/// </summary>
[Collection("Trial")]
public sealed class TrialLockTests
{
    private const int WM_HOTKEY = 0x0312;

    [Fact]
    public Task A_shortcut_does_nothing_but_show_the_trial_window_once_the_trial_is_over() => OnSta(() =>
    {
        using var hotkey = new GlobalHotkey();
        var pressed = 0;
        hotkey.Pressed += () => pressed++;

        Press(hotkey);
        Assert.Equal(1, pressed);

        Packaged.Current = new Packaged.Licence(Active: true, Trial: true, TimeSpan.FromDays(3));
        Press(hotkey);
        Assert.Equal(2, pressed);
        Assert.Null(TrialWindow());

        Packaged.Current = new Packaged.Licence(Active: false, Trial: true, TimeSpan.Zero);
        Press(hotkey);
        Assert.Equal(2, pressed);
        var window = TrialWindow();
        Assert.NotNull(window);

        // Pressing again doesn't open a second one.
        Press(hotkey);
        Assert.Same(window, TrialWindow());
        window.Close();

        // Dictation that is listening can still be stopped with its shortcut.
        var listening = true;
        hotkey.Stops = () => listening;
        Press(hotkey);
        Assert.Equal(3, pressed);
        listening = false;
        Press(hotkey);
        Assert.Equal(3, pressed);
        TrialWindow()?.Close();
    });

    [Fact]
    public Task Bought_or_not_from_the_store_nothing_is_refused() => OnSta(() =>
    {
        Packaged.Current = null; // the copy from the website
        Assert.False(Packaged.Refuse());
        Packaged.Current = new Packaged.Licence(Active: true, Trial: false, TimeSpan.Zero);
        Assert.False(Packaged.Refuse());
        Assert.Null(TrialWindow());
        Packaged.Current = new Packaged.Licence(Active: false, Trial: false, TimeSpan.Zero);
        Assert.True(Packaged.Refuse());
        TrialWindow()?.Close();
    });

    [Fact]
    public Task The_palette_and_the_tools_refuse_once_the_trial_is_over() => OnSta(async () =>
    {
        Packaged.Current = new Packaged.Licence(Active: false, Trial: true, TimeSpan.Zero);
        await Petal.App.Commands.CommandPalette.ToggleAsync(IntPtr.Zero);
        Assert.Null(typeof(Petal.App.Commands.CommandPalette).GetField("_open", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null));
        Assert.NotNull(TrialWindow());

        var launcher = new Petal.App.Tools.ToolLauncher(new Petal.App.Jobs.JobRunner(new Petal.Core.Jobs.ConverterRegistry()));
        static List<System.Windows.Window> Shown() => System.Windows.PresentationSource.CurrentSources.OfType<System.Windows.Interop.HwndSource>()
            .Select(s => s.RootVisual).OfType<System.Windows.Window>().ToList();
        var before = Shown();
        foreach (var tool in Petal.Core.Tools.ToolRegistry.All.Take(5))
            await launcher.LaunchAsync(tool, [], new Petal.App.Input.ScreenPoint(0, 0));
        // No new window, no card: only the one that says the trial is over, which was already open.
        Assert.Empty(Shown().Except(before));
        Assert.NotNull(TrialWindow());
        TrialWindow()?.Close();
    });

    private static void Press(GlobalHotkey hotkey)
    {
        var hook = typeof(GlobalHotkey).GetMethod("Hook", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var id = (int)typeof(GlobalHotkey).GetField("Id", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        object[] args = [IntPtr.Zero, WM_HOTKEY, new IntPtr(id), IntPtr.Zero, false];
        hook.Invoke(hotkey, args);
        Assert.True((bool)args[4]);
    }

    private static TrialEndedWindow? TrialWindow() =>
        typeof(TrialEndedWindow).GetField("_open", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null) as TrialEndedWindow;

    private static Task OnSta(Action test) => OnSta(() => { test(); return Task.CompletedTask; });

    /// <summary>On the window tests' interface thread (one WPF Application a process), with the licence put back after.</summary>
    private static Task OnSta(Func<Task> test)
    {
        PdfEditorWindowTests.RunOnInterface(async () =>
        {
            try
            {
                await test();
            }
            finally
            {
                Packaged.Current = null;
                TrialWindow()?.Close();
            }
        });
        return Task.CompletedTask;
    }
}
