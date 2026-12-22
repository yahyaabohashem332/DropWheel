using NAudio.CoreAudioApi;
using NAudio.Wave;
using Petal.App.Settings;
using Petal.App.Wheels;

namespace Petal.Tests;

/// <summary>The Game wheel, and the switches it brings: Windows' do not disturb and one app's sound.</summary>
public sealed class GameWheelTests
{
    [Fact]
    public void The_game_wheel_has_what_a_game_wants_and_every_petal_is_known()
    {
        var game = WheelTemplates.Game();
        Assert.Equal("game", game.Template);
        foreach (var action in new[] { "screen.quickshot", "screen.record", "screen.replay", "screen.replaysave", "system.gamemode", "screen.fps", "system.quiet", "system.discord", "system.mic", "screen.translate" })
            Assert.Contains(game.Items, e => e.Action == action);
        Assert.All(game.Items, e => Assert.NotNull(WheelActions.Get(e.Action!)));
        Assert.True(game.Items.Count <= 12);
        Assert.Contains(WheelTemplates.All(), w => w.Template == "game");
        Assert.Equal("game", WheelTemplates.Fresh("game")!.Template);
    }

    [Fact]
    public void Older_settings_get_the_game_wheel_once_after_the_ready_made_wheels()
    {
        var mine = WheelTemplates.Custom("Mine");
        var settings = new AppSettings { WheelsVersion = 5, Wheels = [WheelTemplates.Quick(), WheelTemplates.Work(), WheelTemplates.Apps()[0], mine] };
        Assert.True(WheelTemplates.Upgrade(settings));
        Assert.Equal(["quick", "work", "game", "browser", null], settings.Wheels.Select(w => w.Template));
        Assert.False(WheelTemplates.Upgrade(settings));
        Assert.Single(settings.Wheels, w => w.Template == "game");
    }

    [Fact]
    public void A_new_user_gets_the_game_wheel_too()
    {
        var settings = new AppSettings();
        WheelTemplates.Upgrade(settings);
        Assert.Single(settings.Wheels, w => w.Template == "game");
    }

    [Fact]
    public void Windows_says_whether_do_not_disturb_is_on_where_it_can()
    {
        // Only read: the PC's own notifications are left as they are.
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
        {
            Assert.False(SystemToggles.CanQuiet);
            Assert.Null(SystemToggles.IsQuiet);
            return;
        }
        Assert.True(SystemToggles.CanQuiet);
        Assert.NotNull(SystemToggles.IsQuiet);
    }

    [Fact]
    public void One_app_is_muted_and_unmuted_without_the_rest()
    {
        using var devices = new MMDeviceEnumerator();
        if (!devices.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
            return;
        // This test's own process makes a sound (silence), so it has its own switch in Windows' volume mixer.
        var me = System.Diagnostics.Process.GetCurrentProcess().ProcessName;
        using var output = new WasapiOut(AudioClientShareMode.Shared, 50);
        output.Init(new SilenceProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2)));
        output.Play();
        try
        {
            Thread.Sleep(200);
            Assert.Null(SystemToggles.IsAppMuted(["no-such-app-here"]));
            Assert.False(SystemToggles.SetAppMuted(["no-such-app-here"], true));
            Assert.False(SystemToggles.IsAppMuted([me]));
            bool? speakers = SystemToggles.IsMuted;
            Assert.True(SystemToggles.SetAppMuted([me], true));
            Assert.True(SystemToggles.IsAppMuted([me]));
            // The PC's own sound is as it was.
            Assert.Equal(speakers, SystemToggles.IsMuted);
            Assert.True(SystemToggles.SetAppMuted([me], false));
            Assert.False(SystemToggles.IsAppMuted([me]));
        }
        finally
        {
            SystemToggles.SetAppMuted([me], false);
            output.Stop();
        }
    }
}
