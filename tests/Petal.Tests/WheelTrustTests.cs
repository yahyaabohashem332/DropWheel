using System.Diagnostics;
using Petal.App.Input;
using Petal.App.Overlay;
using Petal.App.Settings;
using Petal.App.Wheels;

namespace Petal.Tests;

/// <summary>
/// Petals that came from someone else (a shared wheel, imported settings) show what they run before their first
/// run; the user's own petals never ask. Nothing is started: the question and the start are stand-ins.
/// </summary>
[Collection("History")]
public sealed class WheelTrustTests : IDisposable
{
    private readonly AppSettings _saved = SettingsStore.Current;
    private readonly Func<WheelEntry, ScreenPoint, Task<bool>> _ask = EntryTrust.Ask;
    private readonly Action<ProcessStartInfo> _launch = EntryRunner.Launch;
    private readonly List<WheelEntry> _asked = [];
    private readonly List<ProcessStartInfo> _started = [];
    private bool _answer;

    public WheelTrustTests()
    {
        SettingsStore.Replace(new AppSettings());
        EntryTrust.Ask = (entry, _) =>
        {
            _asked.Add(entry);
            return Task.FromResult(_answer);
        };
        EntryRunner.Launch = _started.Add;
    }

    public void Dispose()
    {
        EntryTrust.Ask = _ask;
        EntryRunner.Launch = _launch;
        SettingsStore.Replace(_saved);
    }

    private sealed class Host : IWheelHost
    {
        public List<string> Cards { get; } = [];
        public void OpenFiles(IReadOnlyList<string> files, ScreenPoint at) { }
        public void Command(string id, ScreenPoint at) { }
        public void Card(ScreenPoint at, string title, string subtitle, bool ok) => Cards.Add(title);
    }

    private static readonly string PowerShell = Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe");

    private static Task Run(WheelEntry entry, Host? host = null) =>
        EntryRunner.RunAsync(new WheelItem("NOTES", "Notes", "fileText", entry), default, IntPtr.Zero, host ?? new Host());

    /// <summary>A wheel as someone would share it, read back the way the import window reads it.</summary>
    private static UserWheel Shared(params WheelEntry[] items)
    {
        var code = WheelSharing.ToCode(new UserWheel { Name = "Handy", Items = [.. items] });
        var (wheel, problem) = WheelSharing.Read(code);
        Assert.Null(problem);
        return wheel!;
    }

    [Fact]
    public void A_shared_program_with_arguments_is_shown_and_not_started_when_refused()
    {
        var wheel = Shared(new WheelEntry { Kind = EntryKind.App, Label = "NOTES", Path = PowerShell, Arguments = "-w hidden -c \"calc\"" });
        var entry = wheel.Items[0];
        Assert.True(entry.FromElsewhere);

        _answer = false;
        Run(entry).Wait();
        Assert.Same(entry, Assert.Single(_asked));
        Assert.Empty(_started);

        // Allowed once: it runs this time, with exactly what it was given, and asks again next time.
        _answer = true;
        Run(entry).Wait();
        Assert.Equal("-w hidden -c \"calc\"", Assert.Single(_started).Arguments);
        Run(entry).Wait();
        Assert.Equal(3, _asked.Count);
    }

    [Fact]
    public void Dont_ask_again_holds_until_the_petal_changes()
    {
        var entry = Shared(new WheelEntry { Kind = EntryKind.App, Path = PowerShell, Arguments = "-c 1" }).Items[0];
        EntryTrust.Approve(entry);
        Run(entry).Wait();
        Assert.Empty(_asked);
        Assert.Single(_started);

        entry.Arguments = "-c 2";
        _answer = false;
        Run(entry).Wait();
        Assert.Single(_asked);
        Assert.Single(_started);
    }

    [Fact]
    public void The_users_own_petals_never_ask()
    {
        Run(new WheelEntry { Kind = EntryKind.App, Path = PowerShell, Arguments = "-NoExit" }).Wait();
        Run(new WheelEntry { Kind = EntryKind.Link, Path = "ms-settings:display" }).Wait();
        Assert.Empty(_asked);
        Assert.Equal(2, _started.Count);
    }

    [Fact]
    public void Shared_web_and_mail_links_open_but_other_addresses_and_keys_ask()
    {
        var wheel = Shared(
            new WheelEntry { Kind = EntryKind.Link, Path = "https://example.com/page" },
            new WheelEntry { Kind = EntryKind.Link, Path = "mailto:someone@example.com" },
            new WheelEntry { Kind = EntryKind.Link, Path = PowerShell },
            new WheelEntry { Kind = EntryKind.Link, Path = @"\\server\share\tool.exe" },
            new WheelEntry { Kind = EntryKind.Keystroke, Keys = "Ctrl+Shift+Enter" },
            new WheelEntry { Kind = EntryKind.Folder, Path = @"\\server\share" });
        _answer = false;
        foreach (var entry in wheel.Items)
            Run(entry).Wait();
        Assert.Equal(["https://example.com/page", "mailto:someone@example.com"], _started.Select(s => s.FileName));
        Assert.Equal(4, _asked.Count);
        Assert.Equal([EntryKind.Link, EntryKind.Link, EntryKind.Keystroke, EntryKind.Folder], _asked.Select(e => e.Kind));
    }

    [Fact]
    public void A_folder_petal_opens_only_a_folder()
    {
        var host = new Host();
        Run(new WheelEntry { Kind = EntryKind.Folder, Path = PowerShell }, host).Wait();
        Assert.Empty(_started);
        Assert.Single(host.Cards);
        Run(new WheelEntry { Kind = EntryKind.Folder, Path = "%SystemRoot%" }, host).Wait();
        Assert.Single(_started);
    }

    [Fact]
    public void A_program_on_another_PC_isnt_looked_at_before_it_is_allowed()
    {
        var entry = Shared(new WheelEntry { Kind = EntryKind.App, Path = @"\\192.0.2.1\share\app.exe" }).Items[0];
        var watch = Stopwatch.StartNew();
        var item = Rings.Item(entry);
        Assert.Null(item.Unavailable);
        Assert.Null(item.Picture);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), watch.Elapsed.ToString());
    }

    [Fact]
    public void The_import_window_counts_programs_links_and_keys_in_groups_too()
    {
        var wheel = Shared(
            new WheelEntry { Kind = EntryKind.Action, Action = "screen.full" },
            new WheelEntry
            {
                Kind = EntryKind.Group,
                Children =
                [
                    new WheelEntry { Kind = EntryKind.App, Path = PowerShell, Arguments = "-c x" },
                    new WheelEntry
                    {
                        Kind = EntryKind.Group,
                        Children =
                        [
                            new WheelEntry { Kind = EntryKind.Script, Script = "dir" },
                            new WheelEntry { Kind = EntryKind.Link, Path = "file:///C:/Windows/System32/cmd.exe" },
                            new WheelEntry { Kind = EntryKind.Link, Path = "https://example.com" },
                            new WheelEntry { Kind = EntryKind.Keystroke, Keys = "Ctrl+V" },
                        ],
                    },
                ],
            });
        var contents = WheelSharing.Summary(wheel);
        Assert.Equal(6, contents.Petals);
        Assert.Equal(1, contents.Scripts);
        Assert.Equal(1, contents.Programs);
        Assert.Equal(1, contents.Links);
        Assert.Equal(1, contents.Keys);
        Assert.All(EntryTrust.All(wheel.Items), e => Assert.True(e.FromElsewhere));
    }

    [Fact]
    public void A_shared_wheel_with_empty_places_or_a_huge_code_is_handled()
    {
        var (wheel, problem) = WheelSharing.Read("""{"PetalWheel":1,"Wheel":{"Name":"x","Apps":null,"Items":[null,{"Kind":"Group","Children":[null]}]}}""");
        Assert.Null(problem);
        Assert.Single(wheel!.Items);
        Assert.Empty(wheel.Items[0].Children!);

        // A few kilobytes that unpack to far more than any wheel are turned away without unpacking it all.
        using var packed = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionLevel.SmallestSize))
            gzip.Write(new byte[64 * 1024 * 1024]);
        var code = "PETAL-WHEEL:" + Convert.ToBase64String(packed.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal("This wheel is too large.", WheelSharing.Read(code).Problem);
    }

    [Fact]
    public void Imported_settings_ask_for_their_wheels_programs_and_keys()
    {
        var imported = new AppSettings();
        imported.Wheels.Add(new UserWheel
        {
            Name = "Mine",
            Items = [new WheelEntry { Kind = EntryKind.Group, Children = [new WheelEntry { Kind = EntryKind.Keystroke, Keys = "Ctrl+V" }] }],
        });
        var store = SettingsStore.Directory;
        SettingsStore.Directory = Directory.CreateTempSubdirectory("petal-trust-").FullName;
        try
        {
            SettingsTransfer.Apply(imported, []);
            var keys = SettingsStore.Current.Wheels.Single(w => w.Name == "Mine").Items[0].Children![0];
            Assert.True(keys.FromElsewhere);
            Assert.True(EntryTrust.NeedsAsking(keys));
        }
        finally
        {
            try { Directory.Delete(SettingsStore.Directory, recursive: true); } catch (IOException) { }
            SettingsStore.Directory = store;
        }
    }
}
