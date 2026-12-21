using System.Text.Json;
using Petal.App.Clips;
using Petal.App.Input;
using Petal.App.Jobs;
using Petal.App.Stats;
using Petal.App.Wheels;
using Petal.Core.Jobs;
using Petal.App.Overlay;
using Petal.App.Settings;
using Petal.Core.Util;

namespace Petal.Tests;

/// <summary>The wheel's keys, its memory and the words of a suspicious link's warning.</summary>
[Collection("History")]
public sealed class WheelRepairTests : IDisposable
{
    private readonly AppSettings _saved = SettingsStore.Current;
    private readonly string _memory = WheelMemory.FilePath;
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-wheel-repair-").FullName;

    public void Dispose()
    {
        SettingsStore.Replace(_saved);
        WheelMemory.FilePath = _memory;
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void A_key_let_go_where_the_hook_couldnt_see_it_doesnt_stop_the_wheel()
    {
        var down = new HashSet<ModifierKey>();
        var held = new HeldModifiers(down.Contains);
        // Win+L: Win went down, its release went to the lock screen.
        held.Press(ModifierKey.Windows);
        Assert.Equal(1, held.Count);
        // Back on the desktop, Shift tapped during a drag: one key, so its wheel opens.
        Assert.True(held.Press(ModifierKey.Shift));
        Assert.Equal(1, held.Count);
        // Held before the press: still counted when it really is down.
        down.Add(ModifierKey.Shift);
        Assert.Equal(ModifierKey.Shift, held.Only());
        // Two really held: no wheel.
        down.Add(ModifierKey.Control);
        held.Press(ModifierKey.Control);
        Assert.Equal(2, held.Count);
        Assert.Null(held.Only());
        // Auto-repeat isn't a new press.
        Assert.False(held.Press(ModifierKey.Control));
    }

    [Fact]
    public void A_new_habit_can_take_the_place_of_old_ones()
    {
        SettingsStore.Replace(new AppSettings { RememberLastPetal = true });
        WheelMemory.FilePath = Path.Combine(_dir, "memory.json");
        for (int k = 0; k < 12; k++)
            for (int n = 0; n < 2; n++)
                WheelMemory.CountChoice("jpg", "files:Conversions", "old" + k);
        for (int n = 0; n < 4; n++)
            WheelMemory.CountChoice("jpg", "files:Conversions", "new");
        Assert.Equal("new", WheelMemory.UsualFor("jpg", "files:Conversions"));
    }

    [Fact]
    public void Turned_off_remembering_keeps_no_usual_petal()
    {
        SettingsStore.Replace(new AppSettings { RememberLastPetal = false });
        WheelMemory.FilePath = Path.Combine(_dir, "memory.json");
        for (int n = 0; n < 5; n++)
            WheelMemory.CountChoice("png", "files:Tools", "compress");
        WheelMemory.LastFileMode = WheelMode.Tools;
        SettingsStore.Replace(new AppSettings { RememberLastPetal = true });
        Assert.Null(WheelMemory.UsualFor("png", "files:Tools"));
        Assert.Null(WheelMemory.LastFileMode);
    }

    [Fact]
    public void A_suspicious_link_names_its_most_serious_warning()
    {
        var result = FakeLinkDetector.Analyze("http://bit.ly/abc");
        Assert.Equal(FakeLinkDetector.WarningType.UrlShortener, FakeLinkDetector.MostSerious(result)?.Type);
        Assert.Null(FakeLinkDetector.MostSerious(FakeLinkDetector.Analyze("https://example.com/")));
    }

    [Fact]
    public void Statistics_never_read_or_not_counted_arent_written_over()
    {
        var path = Statistics.FilePath;
        var enabled = Statistics.Enabled;
        try
        {
            Statistics.FilePath = Path.Combine(_dir, "statistics.json");
            File.WriteAllText(Statistics.FilePath, "{\"Uses\":5}");
            Statistics.Reload();
            // Quit before anything was counted: the file stays.
            Statistics.Save();
            Assert.Contains("\"Uses\":5", File.ReadAllText(Statistics.FilePath));
            // Counting off: a finished job writes nothing.
            Statistics.Enabled = () => false;
            Statistics.RecordWork(3, 100, 50, 1);
            Statistics.Save();
            Assert.Contains("\"Uses\":5", File.ReadAllText(Statistics.FilePath));
            // Damaged: kept beside itself before counting starts again.
            File.WriteAllText(Statistics.FilePath, "{ cut sh");
            Statistics.Reload();
            Assert.Equal(0, Statistics.Snapshot().Uses);
            Assert.Equal("{ cut sh", File.ReadAllText(Path.Combine(_dir, "statistics.damaged.json")));
        }
        finally
        {
            Statistics.Enabled = enabled;
            Statistics.FilePath = path;
            Statistics.Reload();
        }
    }

    [Fact]
    public void Pinned_clips_survive_a_damaged_file_and_pictures_no_longer_kept_leave_the_disk()
    {
        var directory = SettingsStore.Directory;
        try
        {
            SettingsStore.Directory = _dir;
            SettingsStore.Replace(new AppSettings { RememberClipboardHistory = false });
            var folder = ClipboardHistory.FolderForTest;
            Directory.CreateDirectory(folder);
            var history = Path.Combine(folder, "history.json");
            File.WriteAllText(history, "[{\"Kind\": ");
            ClipboardHistory.Load();
            Assert.Equal("[{\"Kind\": ", File.ReadAllText(Path.Combine(folder, "history.damaged.json")));

            // A pinned picture stays; one that was only remembered, and a file nothing names, go.
            var pinned = Path.Combine(folder, "pinned.png");
            File.WriteAllBytes(pinned, [1, 2, 3]);
            var remembered = Path.Combine(folder, "remembered.png");
            File.WriteAllBytes(remembered, [4, 5, 6]);
            File.WriteAllBytes(Path.Combine(folder, "stray.png"), [7]);
            var clips = new List<ClipItem>
            {
                new() { Kind = ClipKind.Picture, PngFile = pinned, Pinned = true, Width = 1, Height = 1 },
                new() { Kind = ClipKind.Picture, PngFile = remembered, Width = 1, Height = 1 },
            };
            File.WriteAllText(history, JsonSerializer.Serialize(clips, SettingsStore.Options));
            SettingsStore.Replace(new AppSettings { RememberClipboardHistory = true });
            ClipboardHistory.Load();
            SettingsStore.Replace(new AppSettings { RememberClipboardHistory = false });
            ClipboardHistory.Save();
            Assert.Equal(["pinned.png"], Directory.GetFiles(folder, "*.png").Select(Path.GetFileName));
            // The one no longer kept is still there to paste in this session.
            Assert.Equal([4, 5, 6], ClipboardHistory.All.Single(c => !c.Pinned).Png);
        }
        finally
        {
            ClipboardHistory.ForgetAllForTest();
            SettingsStore.Directory = directory;
        }
    }

    [Fact]
    public void A_number_isnt_taken_for_a_key()
    {
        Assert.Null(KeySender.Parse("Ctrl+12"));
        Assert.NotNull(KeySender.Parse("Ctrl+F12"));
        Assert.NotNull(KeySender.Parse("Ctrl+1"));
    }

    [Fact]
    public void Two_drops_of_one_folder_keep_to_their_own_copies()
    {
        var trip = Directory.CreateDirectory(Path.Combine(_dir, "Trip")).FullName;
        var photo = Path.Combine(trip, "a.jpg");
        File.WriteAllBytes(photo, [0xFF, 0xD8, 0xFF]);
        var contents = FolderContents.Read([trip]);
        var first = FolderLease.Place(contents, _ => true, "WEBP");
        var second = (FolderLease?)null;
        using (FolderLease.HoldFor([photo]))
        {
            // While the first runs, the folder is dropped on another petal.
            second = FolderLease.Place(contents, _ => true, "PNG");
            Assert.Equal(Path.Combine(_dir, "Trip (WEBP)"), FolderLease.DirectoryFor(photo));
        }
        Assert.Equal(Path.Combine(_dir, "Trip (PNG)"), FolderLease.DirectoryFor(photo));
        first.Release();
        second.Release();
        Assert.Null(FolderLease.DirectoryFor(photo));
    }

    [Fact]
    public void A_folder_dropped_with_a_closing_backslash_keeps_its_name()
    {
        var trip = Directory.CreateDirectory(Path.Combine(_dir, "Trip")).FullName;
        File.WriteAllBytes(Path.Combine(trip, "a.jpg"), [0xFF, 0xD8, 0xFF]);
        var lease = FolderLease.Place(FolderContents.Read([trip + Path.DirectorySeparatorChar]), _ => true, "WEBP");
        try
        {
            Assert.Equal([Path.Combine(_dir, "Trip (WEBP)")], lease.Copies);
        }
        finally
        {
            lease.Release();
        }
    }

    [Fact]
    public void A_favourite_that_leaves_out_the_details_does_so_in_a_chain_too()
    {
        var favourite = new Favourite { Name = "E-mail", Format = "jpg", LongestSide = 1600, RemoveMetadata = true };
        var steps = Chains.StepsFor(new Petal.App.Overlay.WheelItem("E-MAIL", "E-mail", null, favourite))!;
        Assert.Equal([Petal.Recipes.RecipeStepKind.Convert, Petal.Recipes.RecipeStepKind.Clean], steps.Select(s => s.Kind));
        favourite.RemoveMetadata = false;
        Assert.Single(Chains.StepsFor(new Petal.App.Overlay.WheelItem("E-MAIL", "E-mail", null, favourite))!);
        // Pages drawn as pictures in a chain are drawn at the favourite's resolution.
        var pages = new Favourite { Name = "Print", Format = "png", Dpi = 600 };
        Assert.Equal(600, Chains.StepsFor(new Petal.App.Overlay.WheelItem("PRINT", "Print", null, pages))![0].Dpi);
    }

    [Fact]
    public void Files_an_undo_puts_back_arent_sorted_again()
    {
        var file = Path.Combine(_dir, "Downloads", "invoice.pdf");
        Assert.False(FolderWatcher.IsReturning(file));
        FolderWatcher.PuttingBack([file]);
        Assert.True(FolderWatcher.IsReturning(file));
    }

    [Fact]
    public void A_damaged_day_of_time_is_kept_aside_before_it_starts_again()
    {
        var log = new Petal.Core.Time.TimeLog(_dir);
        var day = new DateOnly(2026, 1, 1);
        File.WriteAllText(Path.Combine(_dir, "2026-01-01.json"), "{\"Apps\":{\"x\":");
        log.Add(day, "Word", 60);
        log.Save();
        Assert.Equal("{\"Apps\":{\"x\":", File.ReadAllText(Path.Combine(_dir, "2026-01-01.damaged.json")));
        Assert.Contains("Word", File.ReadAllText(Path.Combine(_dir, "2026-01-01.json")));
    }

    [Fact]
    public void A_long_PowerShell_script_runs()
    {
        var entry = new WheelEntry { Kind = EntryKind.Script, Shell = ScriptShell.PowerShell, Script = "# " + new string('x', 40_000) + "\nWrite-Output ('long ' + 'ok')" };
        var (code, output, _) = ScriptRunner.Run(entry, "", []);
        Assert.Equal(0, code);
        Assert.Contains("long ok", output);
    }
}
