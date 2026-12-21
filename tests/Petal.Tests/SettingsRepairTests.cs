using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Petal.App.Onboarding;
using Petal.App.Settings;

namespace Petal.Tests;

/// <summary>Settings that keep what the user made: files edited by hand, imports, snippets and the wheel editor.</summary>
[Collection("History")]
public sealed class SettingsRepairTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-settings-").FullName;
    private readonly string _settings = SettingsStore.Directory;
    private readonly AppSettings _saved = SettingsStore.Current;

    public void Dispose()
    {
        SettingsStore.Directory = _settings;
        SettingsStore.Replace(_saved);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Practice_lasts_until_the_last_window_practising_stops()
    {
        Assert.False(Practice.IsOn);
        Practice.Start();
        Practice.Start();
        Practice.Stop();
        Assert.True(Practice.IsOn);
        Practice.Stop();
        Assert.False(Practice.IsOn);
        // One stop too many doesn't leave it owing.
        Practice.Stop();
        Practice.Start();
        Assert.True(Practice.IsOn);
        Practice.Stop();
        Assert.False(Practice.IsOn);
    }

    [Fact]
    public void Settings_that_say_null_where_a_value_belongs_still_load()
    {
        SettingsStore.Directory = Path.Combine(_dir, "settings");
        Directory.CreateDirectory(SettingsStore.Directory);
        File.WriteAllText(SettingsStore.FilePath, """{ "Wheels": null, "Favourites": [ null ], "Snippets": null, "KeepHistory": false }""");
        var loaded = SettingsStore.Load();
        Assert.NotNull(loaded.Wheels);
        Assert.Empty(loaded.Favourites);
        Assert.NotNull(loaded.Snippets);
        Assert.False(loaded.KeepHistory);
        // Nothing that may be null by design is filled in.
        Assert.Null(loaded.ActionsOnWheel);
    }

    [Fact]
    public void Settings_that_couldnt_be_saved_are_said_so_until_they_are()
    {
        var blocker = Path.Combine(_dir, "a file, not a folder");
        File.WriteAllText(blocker, "");
        SettingsStore.Directory = Path.Combine(_dir, "settings");
        Directory.CreateDirectory(SettingsStore.Directory);
        SettingsStore.Load();
        SettingsStore.Directory = Path.Combine(blocker, "settings");
        SettingsStore.Save();
        Assert.NotNull(SettingsStore.SaveFailure);
        SettingsStore.Directory = Path.Combine(_dir, "settings");
        SettingsStore.Save();
        Assert.Null(SettingsStore.SaveFailure);
    }

    [Fact]
    public void A_damaged_settings_file_is_said_to_be_damaged()
    {
        var file = Path.Combine(_dir, "hand made.petal");
        foreach (var text in new[]
                 {
                     """{ "format": 5, "settings": {} }""",
                     """{ "format": "petal-settings", "exported": "yesterday", "settings": {} }""",
                     """{ "format": "petal-settings", "settings": {}, "petals": [ { "file": 3, "content": "x" } ] }""",
                 })
        {
            File.WriteAllText(file, text);
            Assert.Throws<InvalidDataException>(() => SettingsTransfer.Read(file));
        }
        File.WriteAllText(file, """{ "format": "petal-settings", "settings": { "Wheels": null } }""");
        var (read, _, summary) = SettingsTransfer.Read(file);
        Assert.NotNull(read.Wheels);
        Assert.Equal(0, summary.Wheels);
    }

    [Fact]
    public void An_imported_favourites_folder_on_another_PC_is_taken_as_missing()
    {
        var file = Path.Combine(_dir, "shared.petal");
        File.WriteAllText(file, $$"""
            { "format": "petal-settings", "settings": { "Favourites": [
              { "Format": "webp", "Folder": "\\\\nobody-here\\share\\out" },
              { "Format": "png", "Folder": "//nobody-here/share" },
              { "Format": "jpg", "Folder": {{System.Text.Json.JsonSerializer.Serialize(_dir)}} } ] } }
            """);
        var (read, _, _) = SettingsTransfer.Read(file);
        Assert.Null(read.Favourites[0].Folder);
        Assert.Null(read.Favourites[1].Folder);
        Assert.Equal(_dir, read.Favourites[2].Folder);
    }

    [Fact]
    public void An_import_keeps_the_settings_it_replaces()
    {
        SettingsStore.Directory = Path.Combine(_dir, "settings");
        Directory.CreateDirectory(SettingsStore.Directory);
        SettingsStore.Load();
        SettingsStore.Current.Snippets = [new Petal.Core.Text.Snippet { Abbreviation = ";mine", Text = "My own words" }];
        SettingsStore.Save();

        var kept = SettingsTransfer.Apply(new AppSettings(), []);

        Assert.StartsWith(SettingsTransfer.BackupFolder, kept);
        var (before, _, _) = SettingsTransfer.Read(kept);
        Assert.Equal("My own words", Assert.Single(before.Snippets).Text);
        Assert.DoesNotContain(SettingsStore.Current.Snippets, s => s.Abbreviation == ";mine");
    }

    [Theory]
    [InlineData("Adobe Premiere Pro", new[] { "Adobe Premiere Pro" })]
    [InlineData("chrome, msedge.exe; Code.EXE", new[] { "chrome", "msedge", "Code" })]
    [InlineData("فوتوشop، notepad؛ , ,", new[] { "فوتوشop", "notepad" })]
    [InlineData("chrome, Chrome", new[] { "chrome" })]
    public void A_wheels_program_names_keep_their_spaces(string typed, string[] names) =>
        Assert.Equal(names, WheelEditorWindow.AppNames(typed));
}

/// <summary>The app's own look for menus and boxes, in this process and on no screen.</summary>
[Collection(PdfEditorWindowTests.OneApplication)]
public sealed class ControlStyleTests
{
    private static Window Offscreen(UIElement content) => new()
    {
        Content = content,
        Width = 320,
        Height = 120,
        Left = -20000,
        Top = -20000,
        ShowActivated = false,
        ShowInTaskbar = false,
        WindowStyle = WindowStyle.None,
        WindowStartupLocation = WindowStartupLocation.Manual,
    };

    [Fact]
    public void An_editable_box_shows_its_text_and_takes_what_is_typed() => PdfEditorWindowTests.RunOnInterface(async () =>
    {
        var box = new ComboBox { IsEditable = true, ItemsSource = new[] { "one", "two" } };
        var window = Offscreen(box);
        window.Show();
        try
        {
            box.Text = "claude-model";
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            var editor = Assert.IsType<TextBox>(box.Template.FindName("PART_EditableTextBox", box));
            Assert.True(editor.IsVisible);
            Assert.Equal("claude-model", editor.Text);
            editor.Text = "typed";
            Assert.Equal("typed", box.Text);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void A_menu_item_with_items_opens_its_own_menu() => PdfEditorWindowTests.RunOnInterface(async () =>
    {
        var child = new MenuItem { Header = "Focus" };
        var parent = new MenuItem { Header = "Work", Items = { child } };
        var window = Offscreen(new Menu { Items = { parent } });
        window.Show();
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            Assert.IsType<Popup>(parent.Template.FindName("PART_Popup", parent));
            parent.IsSubmenuOpen = true;
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.True(child.IsVisible);
            Assert.True(child.ActualHeight > 0);
        }
        finally
        {
            parent.IsSubmenuOpen = false;
            window.Close();
        }
    });
}
