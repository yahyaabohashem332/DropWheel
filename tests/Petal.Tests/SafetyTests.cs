using Petal.App.Settings;
using Petal.App.Util;
using Petal.Core.Actions;
using Petal.Core.Jobs;
using Petal.Core.Util;

namespace Petal.Tests;

/// <summary>What keeps the user's files and settings safe whatever goes wrong around them.</summary>
[Collection("History")]
public class SafetyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-safety-").FullName;
    private readonly string _settings = SettingsStore.Directory;

    public SafetyTests() => SettingsStore.Directory = Path.Combine(_dir, "settings");

    public void Dispose()
    {
        SettingsStore.Directory = _settings;
        SettingsStore.Load();
        Directory.Delete(_dir, recursive: true);
    }

    private string Make(string name, string? text = null)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text ?? name);
        return path;
    }

    [Fact]
    public void Damaged_settings_are_kept_and_the_last_good_ones_used()
    {
        SettingsStore.Load();
        SettingsStore.Current.KeepHistory = !new AppSettings().KeepHistory;
        SettingsStore.Save();
        SettingsStore.Load();
        File.WriteAllText(SettingsStore.FilePath, "{ \"KeepHistory\": tru");

        Assert.NotEqual(new AppSettings().KeepHistory, SettingsStore.Load().KeepHistory);
        SettingsStore.Save();
        Assert.Equal("{ \"KeepHistory\": tru", File.ReadAllText(Path.Combine(SettingsStore.Directory, "settings.damaged.json")));
        Assert.NotEqual(new AppSettings().KeepHistory, SettingsStore.Load().KeepHistory);
    }

    [Fact]
    public void Settings_that_cant_be_read_are_never_written_over()
    {
        SettingsStore.Load();
        SettingsStore.Current.KeepHistory = !new AppSettings().KeepHistory;
        SettingsStore.Save();
        var before = File.ReadAllText(SettingsStore.FilePath);
        using (new FileStream(SettingsStore.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            SettingsStore.Load();
            SettingsStore.Save();
        }
        Assert.Equal(before, File.ReadAllText(SettingsStore.FilePath));
        // Once they can be read again, the next save takes them up instead of losing them.
        SettingsStore.Save();
        Assert.Equal(before, File.ReadAllText(SettingsStore.FilePath));
        Assert.NotEqual(new AppSettings().KeepHistory, SettingsStore.Current.KeepHistory);
    }

    [Fact]
    public void A_file_held_for_a_moment_is_waited_for()
    {
        var path = Make("held.json", "all of it");
        var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        _ = Task.Delay(150).ContinueWith(_ => hold.Dispose());
        Assert.Equal("all of it", SafeFile.ReadAllText(path));
        Assert.Null(SafeFile.ReadAllText(Path.Combine(_dir, "none.json")));
    }

    [Fact]
    public void Undoing_a_rename_is_not_stopped_by_one_file()
    {
        string a = Make("IMG 1.jpg"), b = Make("IMG 2.jpg"), c = Make("IMG 3.jpg");
        var done = BatchRename.Apply(BatchRename.Plan([a, b, c], new RenameRule { Pattern = "Trip {n}" }));
        Assert.Equal(3, done.Count);
        File.Delete(done[0].To);
        // Something else took the second one's old name meanwhile.
        File.WriteAllText(b, "another");

        var back = BatchRename.Undo(done);
        Assert.Equal([done[2].To], back.Select(x => x.From));
        Assert.Equal("another", File.ReadAllText(b));
        Assert.Equal("IMG 2.jpg", File.ReadAllText(done[1].To));
        Assert.Equal("IMG 3.jpg", File.ReadAllText(c));
        Assert.Empty(Directory.GetFileSystemEntries(_dir, ".petal-rename-*"));
    }

    [Fact]
    public async Task Two_runs_at_once_never_get_the_same_name()
    {
        var names = new List<string>();
        using var both = new Barrier(2);
        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            using var apart = OutputNaming.KeepApart();
            var name = OutputNaming.Unique(_dir, "photo", "webp");
            lock (names)
                names.Add(Path.GetFileName(name));
            both.SignalAndWait();
        })));
        Assert.Equal(["photo 2.webp", "photo.webp"], names.Order(StringComparer.Ordinal));
        // Nothing was made of them: the name is free again once the runs are over.
        Assert.Equal("photo.webp", Path.GetFileName(OutputNaming.Unique(_dir, "photo", "webp")));
    }

    [Theory]
    [InlineData("old phone.3gp", "mp4")]
    [InlineData("old phone.3g2", "mp4")]
    [InlineData("clip.flv", "mp4")]
    [InlineData("clip.wmv", "mp4")]
    [InlineData("song.wma", "m4a")]
    [InlineData("clip.mkv", "mkv")]
    public void Results_get_a_format_that_can_be_written(string file, string extension) =>
        Assert.Equal(extension, OutputNaming.WritableExtensionOf(file));

    [Fact]
    public void The_recycle_bin_takes_files_and_folders_and_gives_them_back()
    {
        var file = Make("صورة العائلة.txt");
        Make(Path.Combine("folder", "inside.txt"), "inside.txt");
        var folder = Path.Combine(_dir, "folder");
        RecycleBin.Send(file);
        RecycleBin.Send(folder);
        Assert.False(File.Exists(file) || Directory.Exists(folder));
        Assert.Equal(2, RecycleBin.Restore([file, folder]).Count);
        Assert.Equal("inside.txt", File.ReadAllText(Path.Combine(folder, "inside.txt")));
        Assert.Throws<FileNotFoundException>(() => RecycleBin.Send(Path.Combine(_dir, "nothing.txt")));
    }

    [Fact]
    public void A_file_another_program_holds_stays_where_it_is()
    {
        var file = Make("open.txt");
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => RecycleBin.Send(file));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task Closing_asks_about_a_recording_and_saves_it()
    {
        bool saved = false;
        var item = RunningWork.Begin("Meeting Notes", finish: () =>
        {
            saved = true;
            return Task.CompletedTask;
        });
        var asked = new List<string>();
        try
        {
            Ask.Answer = (question, _) =>
            {
                asked.Add(question);
                return System.Windows.MessageBoxResult.Cancel;
            };
            Assert.False(await RunningWork.MayCloseAsync());
            Assert.Contains("Meeting Notes", Assert.Single(asked));
            Assert.False(saved);
        }
        finally
        {
            Ask.Answer = null;
            item.Dispose();
        }
        Assert.DoesNotContain(RunningWork.Now, r => r.Name == "Meeting Notes");
    }
}
