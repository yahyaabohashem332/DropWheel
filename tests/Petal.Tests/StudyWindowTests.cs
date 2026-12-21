using System.IO;
using System.Windows;
using System.Windows.Input;
using Petal.App.Input;
using Petal.App.Jobs;
using Petal.App.Tools.Windows;
using Petal.App.Util;
using Petal.Core.Tools;
using Petal.Engines.Documents;
using Petal.Recipes.Study;

namespace Petal.Tests;

/// <summary>The windows of Study Notes and Study File: what was made or written in them isn't lost, and saving writes over nothing.</summary>
[Collection("Models")]
public sealed class StudyWindowTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Petal", "studywindow-test-" + Guid.NewGuid().ToString("N"));
    private static readonly ToolInfo Notes = ToolRegistry.Get(ToolId.StudyNotes);
    private static readonly StudyPack Pack = new("Cells are small.", [new StudyCard("What is a cell?", "The unit of life.", "Page 1")],
        [new StudyQuestion("Which is a cell?", ["One", "Two", "Three", "Four"], 0, "It says so.", "Page 1")]);

    public StudyWindowTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Ask.Answer = null;
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string Lecture()
    {
        var file = Path.Combine(_dir, "Lecture.txt");
        File.WriteAllText(file, "Cells are small.");
        return file;
    }

    /// <summary>A name is free only when its deck is too: a deck kept after its notes were moved away isn't written over.</summary>
    [Fact]
    public void Notes_are_named_past_an_earlier_deck()
    {
        var file = Lecture();
        var first = StudyNotesWindow.NotesFor(file, Notes);
        // Asked for display, a name is handed out to nobody.
        Assert.Equal(first, StudyNotesWindow.NotesFor(file, Notes));
        File.WriteAllText(StudyNotesWindow.DeckFor(first), "an earlier deck");
        var second = StudyNotesWindow.NotesFor(file, Notes);
        Assert.Equal(Path.GetFileNameWithoutExtension(first) + " 2.md", Path.GetFileName(second));
        File.WriteAllText(second, "earlier notes");
        File.WriteAllText(StudyNotesWindow.DeckFor(StudyNotesWindow.NotesFor(file, Notes)), "another");
        Assert.EndsWith(" 4.md", StudyNotesWindow.NotesFor(file, Notes));
    }

    [Fact]
    public void Notes_that_were_made_are_asked_about_before_closing_and_stay_until_they_are_saved() => PdfEditorWindowTests.RunOnInterface(async () =>
    {
        var file = Lecture();
        var window = new StudyNotesWindow(Notes, file, new JobRunner(null!), new ScreenPoint(300, 300)) { ShowActivated = false };
        window.Show();
        Assert.False(window.HasUnsavedWork);
        window.Made(Pack);
        Assert.True(window.HasUnsavedWork);
        int asked = 0;
        Ask.Answer = (_, _) => { asked++; return MessageBoxResult.Cancel; };
        window.Close();
        Assert.Equal(1, asked);
        Assert.True(window.IsVisible);

        // Saving that fails brings the window back, the notes still in it and not saved.
        Directory.Delete(_dir, true);
        await window.SaveAsync();
        Assert.True(window.IsVisible);
        Assert.True(window.HasUnsavedWork);

        Directory.CreateDirectory(_dir);
        File.WriteAllText(file, "Cells are small.");
        var expected = StudyNotesWindow.NotesFor(file, Notes);
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        await window.SaveAsync();
        Assert.True(closed);
        Assert.Equal(1, asked);
        Assert.True(File.Exists(expected));
        Assert.True(File.Exists(StudyNotesWindow.DeckFor(expected)));
    });

    [Fact]
    public void Esc_while_naming_a_template_puts_the_name_away_and_keeps_the_window() => PdfEditorWindowTests.RunOnInterface(() =>
    {
        var reading = new DocumentReading([StudyFileTests.Page(1, "Cells are small.")], null, null);
        var window = new StudyFileWindow(ToolRegistry.Get(ToolId.StudyFile), Lecture(), new JobRunner(null!), new ScreenPoint(300, 300), reading, null) { ShowActivated = false };
        window.Show();
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        void Esc() => window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        window.Ask("Explain it simply.");
        window.StartNaming(null);
        Esc();
        Assert.False(closed);
        Assert.False(window.StopNaming());
        Esc();
        Assert.True(closed);
        return Task.CompletedTask;
    });

    /// <summary>The parts of a file for another writer: the same choices, whatever was worth ticking at first.</summary>
    [Fact]
    public void The_choice_of_parts_stays_when_the_writer_changes()
    {
        static StudyPartPlan Part(int n, string chapter, string title, int from, int to, bool worth = true) =>
            new(n, chapter, title, [new StudyUnit("…", [StudyFileTests.Page(from, "…"), StudyFileTests.Page(to, "…")])], worth);
        var parts = new[] { Part(1, "", "", 1, 1, false), Part(2, "One", "Introduction", 2, 3), Part(3, "Two", "Introduction", 4, 5), Part(4, "Two", "Index", 6, 6, false) };
        var plan = new StudyPlan(parts, true, "en", null, false);
        Assert.Equal([2, 3], StudyFileWindow.Ticked(plan, null, new HashSet<int>()).Order());
        // One introduction left out leaves the other; what starts unticked stays ticked once it was; nothing chosen stays nothing.
        Assert.Equal([1, 3, 4], StudyFileWindow.Ticked(plan, plan, new HashSet<int> { 1, 3, 4 }).Order());
        Assert.Empty(StudyFileWindow.Ticked(plan, plan, new HashSet<int>()));

        // Cut a few pages at a time, longer for one writer than for another.
        var fine = new StudyPlan([Part(1, "", "", 1, 2), Part(2, "", "", 3, 4), Part(3, "", "", 5, 6), Part(4, "", "", 7, 8)], false, "en", null, false);
        var coarse = new StudyPlan([Part(1, "", "", 1, 4), Part(2, "", "", 5, 8)], false, "en", null, false);
        Assert.Equal([2], StudyFileWindow.Ticked(coarse, fine, new HashSet<int> { 4 }));
        Assert.Equal([1, 2], StudyFileWindow.Ticked(fine, coarse, new HashSet<int> { 1 }).Order());
    }
}
