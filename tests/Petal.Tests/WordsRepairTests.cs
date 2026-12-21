using System.IO;
using Petal.App.Words;
using Petal.Recipes.Cloud;

namespace Petal.Tests;

/// <summary>Meetings, dictation and text actions: what keeps the user's words and sound when something goes wrong.</summary>
public sealed class WordsRepairTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-words-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void A_meetings_sound_is_kept_in_the_meetings_folder_when_its_notes_fail()
    {
        var work = Directory.CreateDirectory(Path.Combine(_dir, "work")).FullName;
        var folder = Path.Combine(_dir, "Meetings");
        var system = Path.Combine(work, "system.wav");
        var mic = Path.Combine(work, "mic.wav");
        File.WriteAllBytes(system, [1, 2, 3]);
        File.WriteAllBytes(mic, [4, 5]);

        var kept = MeetingRecorder.Keep([system, mic], "2026-12-22 10.00", folder);

        Assert.Equal(Path.Combine(folder, "Meeting 2026-12-22 10.00 system.wav"), kept);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(kept!));
        Assert.Equal([4, 5], File.ReadAllBytes(Path.Combine(folder, "Meeting 2026-12-22 10.00 mic.wav")));
        Assert.False(File.Exists(system));
        Assert.False(File.Exists(mic));
    }

    [Fact]
    public void A_meetings_sound_that_cant_be_moved_stays_where_it_is()
    {
        var sound = Path.Combine(_dir, "system.wav");
        File.WriteAllBytes(sound, [1]);
        // A file where the folder should be: the folder can't be made.
        var blocked = Path.Combine(_dir, "blocked");
        File.WriteAllBytes(blocked, [0]);

        Assert.Null(MeetingRecorder.Keep([sound], "2026-12-22 10.00", blocked));
        Assert.True(File.Exists(sound));
    }

    [Fact]
    public async Task A_summary_that_fails_still_lets_the_transcript_be_written()
    {
        Assert.Null(await MeetingRecorder.SummaryAsync("[00:00] Hello", _ => throw new CloudException("No connection to the AI service.")));
        Assert.Null(await MeetingRecorder.SummaryAsync("[00:00] Hello", _ => throw new IOException("The disk is full.")));
        Assert.Equal("## Summary", await MeetingRecorder.SummaryAsync("[00:00] Hello", _ => Task.FromResult("## Summary")));
    }

    [Fact]
    public void A_meetings_two_sounds_keep_their_own_loudness()
    {
        var args = MeetingRecorder.Mix(["a.wav", "b.wav"], ["-y", "out.m4a"]);
        Assert.Contains(args, a => a.Contains("amix=inputs=2", StringComparison.Ordinal) && a.Contains("normalize=0", StringComparison.Ordinal));
        Assert.DoesNotContain(MeetingRecorder.Mix(["a.wav"], ["-y", "out.m4a"]), a => a.Contains("amix", StringComparison.Ordinal));
    }

    [Fact]
    public void Two_dictations_in_a_row_in_the_same_place_are_parted_by_a_space()
    {
        var window = new IntPtr(42);
        Assert.True(Dictation.Follows(window, window, movedSince: false, "Second sentence."));
        // The first dictation, another window, a key or click between, or words that start with a space or a mark.
        Assert.False(Dictation.Follows(IntPtr.Zero, window, movedSince: false, "Words."));
        Assert.False(Dictation.Follows(new IntPtr(7), window, movedSince: false, "Words."));
        Assert.False(Dictation.Follows(window, window, movedSince: true, "Words."));
        Assert.False(Dictation.Follows(window, window, movedSince: false, " Words."));
        Assert.False(Dictation.Follows(window, window, movedSince: false, ", and more"));
    }

    [Fact]
    public void Command_windows_are_never_sent_ctrl_c()
    {
        Assert.True(SelectedText.IsConsole("ConsoleWindowClass"));
        Assert.True(SelectedText.IsConsole("CASCADIA_HOSTING_WINDOW_CLASS"));
        Assert.False(SelectedText.IsConsole("Notepad"));
        Assert.False(SelectedText.IsConsole(""));
    }
}
