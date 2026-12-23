using System.Windows.Threading;
using Petal.App.Input;
using Petal.App.Overlay;
using Petal.App.Settings;
using static Petal.App.Interop.NativeMethods;

namespace Petal.Tests;

/// <summary>
/// Design apps keep Shift, Ctrl and Alt while a drag stays in their window (Photoshop's Shift keeps a move straight),
/// and the wheel opens once the drag is out with a wheel's key down.
/// </summary>
[Collection("History")]
public sealed class DesignAppsTests : IDisposable
{
    private readonly AppSettings _saved = SettingsStore.Current;

    public DesignAppsTests()
    {
        SettingsStore.Replace(new AppSettings());
        DesignApps.Refresh();
    }

    public void Dispose()
    {
        SettingsStore.Replace(_saved);
        DesignApps.Refresh();
    }

    // A design app's window from (0, 0) to (1000, 800).
    private static readonly RECT Window = new() { Left = 0, Top = 0, Right = 1000, Bottom = 800 };

    [Fact]
    public void The_list_starts_with_the_design_apps_and_keeps_what_the_user_changes()
    {
        var s = new AppSettings();
        var list = DesignApps.Of(s);
        foreach (var app in new[] { "Photoshop", "Illustrator", "InDesign", "Adobe Premiere Pro", "AfterFX", "Figma", "blender", "Affinity", "CorelDRW", "gimp*", "krita" })
            Assert.Contains(app, list);
        Assert.Equal(list.Count, list.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // Taken out, then added back: a default comes back without being added twice.
        DesignApps.Remove(s, "photoshop");
        Assert.DoesNotContain("Photoshop", DesignApps.Of(s), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(["Photoshop"], s.DesignAppsRemoved, StringComparer.OrdinalIgnoreCase);
        DesignApps.Add(s, "Photoshop");
        Assert.Contains("Photoshop", DesignApps.Of(s));
        Assert.Empty(s.DesignAppsRemoved);
        Assert.Empty(s.DesignAppsAdded);

        // A program of the user's own, added once however often it is added, and taken out again.
        DesignApps.Add(s, "Rhino");
        DesignApps.Add(s, "rhino");
        Assert.Equal(["Rhino"], s.DesignAppsAdded);
        Assert.Equal("Rhino", DesignApps.Of(s)[^1]);
        DesignApps.Remove(s, "RHINO");
        Assert.Empty(s.DesignAppsAdded);
        Assert.Empty(s.DesignAppsRemoved);

        // Back to the list DropWheel starts with.
        DesignApps.Remove(s, "Figma");
        DesignApps.Add(s, "Rhino");
        DesignApps.Restore(s);
        Assert.Equal(DesignApps.Defaults, DesignApps.Of(s));
    }

    [Fact]
    public void A_program_matches_by_its_name_or_the_beginning_of_it()
    {
        string[] list = ["Photoshop", "gimp*", "*"];
        Assert.True(DesignApps.Matches(list, "Photoshop"));
        Assert.True(DesignApps.Matches(list, "PHOTOSHOP"));
        Assert.False(DesignApps.Matches(list, "Photoshop Elements"));
        Assert.True(DesignApps.Matches(list, "gimp-2.10"));
        Assert.True(DesignApps.Matches(list, "gimp-3.0"));
        Assert.False(DesignApps.Matches(list, "explorer"));
        // A lone * is no program, and a window whose program Windows won't name is none either.
        Assert.False(DesignApps.Matches(list, ""));
        Assert.False(DesignApps.Matches(["*"], "explorer"));
    }

    [Fact]
    public void Inside_counts_the_left_and_top_edges_but_not_the_right_and_bottom()
    {
        Assert.True(DesignApps.Inside(Window, new ScreenPoint(0, 0)));
        Assert.True(DesignApps.Inside(Window, new ScreenPoint(999, 799)));
        Assert.False(DesignApps.Inside(Window, new ScreenPoint(1000, 400)));
        Assert.False(DesignApps.Inside(Window, new ScreenPoint(500, 800)));
        Assert.False(DesignApps.Inside(Window, new ScreenPoint(-1, 400)));
    }

    /// <summary>A gesture controller over a design app's window, with the keys the test holds and the wheels it asks for.</summary>
    private static (GestureController Gestures, HashSet<ModifierKey> Down, List<WheelMode> Opened) Over(RECT? design)
    {
        var down = new HashSet<ModifierKey>();
        var gestures = new GestureController(null!, Dispatcher.CurrentDispatcher, down.Contains) { DesignWindowAt = _ => design };
        var opened = new List<WheelMode>();
        gestures.OpenRequested += opened.Add;
        return (gestures, down, opened);
    }

    private static void Press(GestureController g, HashSet<ModifierKey> down, ModifierKey key)
    {
        down.Add(key);
        g.OnModifierDown(key);
    }

    private static void Release(GestureController g, HashSet<ModifierKey> down, ModifierKey key)
    {
        down.Remove(key);
        g.OnModifierUp(key);
    }

    [Fact]
    public void In_Photoshop_Shift_held_for_a_straight_move_never_opens_the_wheel_inside_its_window()
    {
        var (g, down, opened) = Over(Window);
        using (g)
        {
            // Shift held first, then the layer is dragged straight down, all inside the window.
            Press(g, down, ModifierKey.Shift);
            g.OnDown(new ScreenPoint(400, 200));
            g.OnMove(new ScreenPoint(400, 260));
            g.OnMove(new ScreenPoint(400, 700));
            // Alt tapped to copy, Ctrl, Shift again (the auto-repeat of a held key): still the app's.
            Press(g, down, ModifierKey.Alt);
            Release(g, down, ModifierKey.Alt);
            g.OnMove(new ScreenPoint(410, 790));
            g.OnUp(new ScreenPoint(410, 790));
            Release(g, down, ModifierKey.Shift);
            Assert.Empty(opened);

            // Shift tapped in the middle of a drag inside the window, too.
            g.OnDown(new ScreenPoint(100, 100));
            g.OnMove(new ScreenPoint(300, 100));
            Press(g, down, ModifierKey.Shift);
            g.OnMove(new ScreenPoint(600, 100));
            Release(g, down, ModifierKey.Shift);
            g.OnUp(new ScreenPoint(600, 100));
            Assert.Empty(opened);
        }
    }

    [Fact]
    public void Out_of_the_design_apps_window_a_key_held_down_opens_its_wheel_once()
    {
        var (g, down, opened) = Over(Window);
        using (g)
        {
            Press(g, down, ModifierKey.Shift);
            g.OnDown(new ScreenPoint(400, 200));
            g.OnMove(new ScreenPoint(700, 200));
            Assert.Empty(opened);
            // Out past the right edge with Shift still down: the conversions wheel, once.
            g.OnMove(new ScreenPoint(1000, 200));
            g.OnMove(new ScreenPoint(1100, 220));
            Assert.Equal([WheelMode.Conversions], opened);
            // Out there the keys are the wheel's: Ctrl switches to the tools.
            Release(g, down, ModifierKey.Shift);
            Press(g, down, ModifierKey.Control);
            Assert.Equal([WheelMode.Conversions, WheelMode.Tools], opened);
            Release(g, down, ModifierKey.Control);
            g.OnUp(new ScreenPoint(1100, 220));
        }
    }

    [Fact]
    public void A_key_let_go_inside_doesnt_follow_the_drag_out_but_one_tapped_outside_does()
    {
        var (g, down, opened) = Over(Window);
        using (g)
        {
            g.OnDown(new ScreenPoint(400, 200));
            g.OnMove(new ScreenPoint(500, 200));
            Press(g, down, ModifierKey.Shift);
            Release(g, down, ModifierKey.Shift);
            // Below the window with no key down: nothing.
            g.OnMove(new ScreenPoint(500, 900));
            Assert.Empty(opened);
            // Ctrl tapped out there: the tools wheel, as for a drag anywhere else.
            Press(g, down, ModifierKey.Control);
            Assert.Equal([WheelMode.Tools], opened);
            Release(g, down, ModifierKey.Control);
            g.OnUp(new ScreenPoint(500, 900));

            // Two keys held as the drag leaves (Shift+Alt): no wheel, as anywhere.
            opened.Clear();
            g.OnDown(new ScreenPoint(400, 200));
            Press(g, down, ModifierKey.Shift);
            Press(g, down, ModifierKey.Alt);
            g.OnMove(new ScreenPoint(500, 200));
            g.OnMove(new ScreenPoint(1200, 200));
            Assert.Empty(opened);
            Release(g, down, ModifierKey.Alt);
            Release(g, down, ModifierKey.Shift);
            g.OnUp(new ScreenPoint(1200, 200));
        }
    }

    [Fact]
    public void Everywhere_else_the_wheel_opens_as_it_always_did()
    {
        var (g, down, opened) = Over(null);
        using (g)
        {
            // Shift held before the press counts once the drag begins.
            Press(g, down, ModifierKey.Shift);
            g.OnDown(new ScreenPoint(400, 200));
            g.OnMove(new ScreenPoint(401, 200));
            Assert.Empty(opened);
            g.OnMove(new ScreenPoint(450, 200));
            Assert.Equal([WheelMode.Conversions], opened);
            Release(g, down, ModifierKey.Shift);
            g.OnUp(new ScreenPoint(450, 200));

            // Tapped during the drag.
            opened.Clear();
            g.OnDown(new ScreenPoint(400, 200));
            g.OnMove(new ScreenPoint(450, 200));
            Press(g, down, ModifierKey.Alt);
            Assert.Equal([WheelMode.Actions], opened);
            Release(g, down, ModifierKey.Alt);
            g.OnUp(new ScreenPoint(450, 200));
        }
    }

    [Fact]
    public void Paused_DropWheel_doesnt_open_when_a_drag_leaves_a_design_app()
    {
        var (g, down, opened) = Over(Window);
        using (g)
        {
            SettingsStore.Current.Paused = true;
            Press(g, down, ModifierKey.Shift);
            g.OnDown(new ScreenPoint(400, 200));
            g.OnMove(new ScreenPoint(500, 200));
            g.OnMove(new ScreenPoint(1200, 200));
            Assert.Empty(opened);
            Release(g, down, ModifierKey.Shift);
            g.OnUp(new ScreenPoint(1200, 200));
        }
    }
}
