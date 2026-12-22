using System.Windows;
using System.Windows.Interop;
using Petal.App.Screen;
using Petal.App.Wheels;

namespace Petal.Tests;

/// <summary>Store and packaged apps in a workspace: known by the id Windows gives them, and started by it.</summary>
[Collection(PdfEditorWindowTests.OneApplication)]
public sealed class WorkspaceAppTests
{
    private const string Calculator = "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App";

    [Fact]
    public void A_Store_app_is_started_by_its_id_and_a_desktop_program_by_its_path()
    {
        string? Here(string exe) => exe;
        string? Gone(string exe) => null;
        // A Store app's window is Windows' frame: the frame isn't started, the app is.
        var store = new WorkspaceWindow { Program = "ApplicationFrameHost", ExePath = @"C:\Windows\System32\ApplicationFrameHost.exe", AppId = Calculator };
        Assert.Equal((Workspaces.StartWith.App, Calculator), Workspaces.HowToStart(store, Here));
        // A packaged program lives in WindowsApps, which only Windows may start from (and its version folder changes).
        var packaged = new WorkspaceWindow { Program = "WhatsApp", ExePath = @"C:\Program Files\WindowsApps\5319275A.WhatsAppDesktop_2.2450.6.0_x64__cv1g1gvanyjgm\WhatsApp.exe", AppId = "5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App" };
        Assert.Equal((Workspaces.StartWith.App, packaged.AppId), Workspaces.HowToStart(packaged, Here));
        // A desktop program by its path; its id only when the program isn't there any more.
        var desktop = new WorkspaceWindow { Program = "chrome", ExePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe", AppId = "Chrome" };
        Assert.Equal((Workspaces.StartWith.Program, desktop.ExePath), Workspaces.HowToStart(desktop, Here));
        Assert.Equal((Workspaces.StartWith.App, "Chrome"), Workspaces.HowToStart(desktop, Gone));
        // A workspace saved before ids were kept: a Store app can't be started, as before.
        Assert.Equal(Workspaces.StartWith.Nothing, Workspaces.HowToStart(new WorkspaceWindow { Program = "ApplicationFrameHost" }, Here).How);
        Assert.Equal(Workspaces.StartWith.Nothing, Workspaces.HowToStart(new WorkspaceWindow { Program = "gone", ExePath = @"C:\gone\gone.exe" }, Gone).How);
    }

    [Fact]
    public void An_id_that_could_reach_outside_the_apps_folder_is_refused()
    {
        Assert.True(AppIdentity.Plausible(Calculator));
        Assert.True(AppIdentity.Plausible("{6D809377-6AF0-444B-8957-A3773F02200E}!App"));
        foreach (var bad in new[] { "", "..\\..\\Windows\\notepad.exe", "a\" & calc", "C:\\x.exe", "http://x", "a\nb", new string('a', 600) })
            Assert.False(AppIdentity.Plausible(bad), bad);
        var place = new WorkspaceWindow { Program = "ApplicationFrameHost", AppId = "..\\evil" };
        Assert.Equal(Workspaces.StartWith.Nothing, Workspaces.HowToStart(place, e => e).How);
        Assert.False(AppIdentity.Launch("..\\evil"));
    }

    [Fact]
    public void A_windows_id_is_read_as_the_taskbar_reads_it()
    {
        PdfEditorWindowTests.RunOnInterface(async () =>
        {
            var window = new Window { Width = 200, Height = 100, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.ToolWindow, Left = -4000, Top = -4000 };
            window.Show();
            try
            {
                var handle = new WindowInteropHelper(window).Handle;
                // This test process isn't packaged: nothing to read.
                Assert.Null(AppIdentity.Of(handle));
                AppIdentity.Set(handle, Calculator);
                Assert.Equal(Calculator, AppIdentity.Of(handle));
            }
            finally
            {
                window.Close();
            }
            await Task.CompletedTask;
        });
        // Whatever windows are open, reading their ids never throws, and any id read is one that could be started.
        foreach (var w in RunningApps.List())
            if (AppIdentity.Of(w.Handle) is { } id)
                Assert.True(AppIdentity.Plausible(id), $"{w.Program}: {id}");
    }

    [Fact]
    public void A_workspace_saved_before_keeps_opening()
    {
        var old = System.Text.Json.JsonSerializer.Deserialize<WorkspaceWindow>("""{"Program":"notepad","ExePath":"C:\\Windows\\notepad.exe","Title":"x","Left":1,"Top":2,"Width":3,"Height":4}""")!;
        Assert.Null(old.AppId);
        Assert.Equal(Workspaces.StartWith.Program, Workspaces.HowToStart(old, e => e).How);
    }
}
