using System.IO;
using System.Text.Json;
using Petal.App.Util;
using Petal.Core.Actions;
using Petal.Core.Util;

namespace Petal.App.Jobs;

/// <param name="Title">What happened, as the progress card said it ("Converted to PNG").</param>
/// <param name="Renames">For a rename: each file's old and new path, so it can be put back.</param>
/// <param name="Recycled">
/// Files Petal moved to the Recycle Bin (duplicates, or the originals of a conversion), so they can be put back.
/// </param>
/// <param name="Marks">
/// What each result was when Petal made it, in the order of <paramref name="Outputs"/>: only a file that is still that
/// one is taken back. Null in entries from before 1.27.1.
/// </param>
public sealed record HistoryEntry(
    Guid Id,
    DateTime Time,
    string Title,
    IReadOnlyList<string> Inputs,
    IReadOnlyList<string> Outputs,
    IReadOnlyList<RenamedPath>? Renames = null,
    bool Undone = false,
    IReadOnlyList<string>? Recycled = null,
    IReadOnlyList<FileMark?>? Marks = null,
    IReadOnlyList<string>? Folders = null);

public sealed record RenamedPath(string From, string To);

/// <summary>A file's size and the time it was last written: enough to tell whether it is still the same one.</summary>
public sealed record FileMark(long Size, DateTime Written)
{
    /// <summary>Null for a folder, or a file that isn't there.</summary>
    public static FileMark? Of(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? new(file.Length, file.LastWriteTimeUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}

/// <summary>What came of undoing an entry.</summary>
/// <param name="Done">Items put back, or taken to the Recycle Bin.</param>
/// <param name="Left">Items that had to stay as they are: gone, held by another program, or changed since.</param>
/// <param name="Changed">Those of <paramref name="Left"/> that were changed, or are another file by now.</param>
/// <param name="NoBin">Those of <paramref name="Left"/> on a drive without a Recycle Bin.</param>
public sealed record UndoOutcome(int Done, int Left, int Changed = 0, int NoBin = 0);

/// <summary>
/// The last few hundred things Petal made, kept on this PC (%APPDATA%\Petal\history.json) so a
/// result can be found again or taken back. Undoing sends results to the Recycle Bin.
/// </summary>
public static class History
{
    private const int Limit = 300;
    private static readonly Lock Gate = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private static List<HistoryEntry>? _entries;

    /// <summary>Where the history lives (overridable for tests).</summary>
    public static string FilePath { get; set; } = Path.Combine(Settings.SettingsStore.Directory, "history.json");

    /// <summary>False when the user turned the history off in Settings.</summary>
    public static Func<bool> Enabled { get; set; } = () => true;

    public static event Action? Changed;

    /// <summary>Newest first.</summary>
    public static IReadOnlyList<HistoryEntry> Entries
    {
        get
        {
            lock (Gate)
                return [.. Load()];
        }
    }

    /// <param name="outputs">
    /// What was made. A file of <paramref name="inputs"/> among them (a tool that left it as it was) is shown as the
    /// result but never taken away by undoing.
    /// </param>
    /// <param name="recycled">Originals the settings had moved to the Recycle Bin; undoing puts them back.</param>
    /// <param name="folders">Folders the moves made; undoing them all takes away those left empty.</param>
    public static void Add(string title, IReadOnlyList<string> inputs, IReadOnlyList<string> outputs, IReadOnlyList<RenamedPath>? renames = null,
        IReadOnlyList<string>? recycled = null, IReadOnlyList<string>? folders = null)
    {
        if (!Enabled() || outputs.Count == 0 && renames is not { Count: > 0 })
            return;
        Insert(new HistoryEntry(Guid.NewGuid(), DateTime.Now, title, inputs, outputs, renames,
            Recycled: recycled is { Count: > 0 } ? recycled : null, Marks: outputs.Select(FileMark.Of).ToList(), Folders: folders is { Count: > 0 } ? folders : null));
    }

    private static void Insert(HistoryEntry entry)
    {
        lock (Gate)
        {
            var entries = Load();
            entries.Insert(0, entry);
            if (entries.Count > Limit)
                entries.RemoveRange(Limit, entries.Count - Limit);
            Save(entries);
        }
        Changed?.Invoke();
    }

    /// <summary>Files moved to the Recycle Bin; undoing puts them back.</summary>
    public static void AddRecycled(string title, IReadOnlyList<string> recycled)
    {
        if (Enabled() && recycled.Count > 0)
            Insert(new HistoryEntry(Guid.NewGuid(), DateTime.Now, title, recycled, [], Recycled: recycled));
    }

    public static void Clear()
    {
        lock (Gate)
        {
            _entries = [];
            Save(_entries);
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// Takes an entry back, all of it that can be: its results go to the Recycle Bin (so even this can be undone) and
    /// its originals come back from it, or a rename is reversed. A result changed since Petal made it, one that is
    /// another file by now, and one Windows has no bin for all stay. The entry counts as undone once nothing of it is
    /// left to undo; otherwise it keeps what is left, to try again.
    /// </summary>
    public static UndoOutcome Undo(Guid id)
    {
        HistoryEntry? entry;
        lock (Gate)
            entry = Load().FirstOrDefault(e => e.Id == id);
        if (entry is null || entry.Undone)
            return new(0, 0);

        HistoryEntry after;
        UndoOutcome outcome;
        if (entry.Renames is { Count: > 0 } renames)
        {
            // A watched folder's sorting mustn't take them away again as they come back.
            FolderWatcher.PuttingBack(renames.Select(r => r.From));
            var back = BatchRename.Undo(renames.Select(r => (r.From, r.To)).ToList()).Select(b => b.From).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var left = renames.Where(r => !back.Contains(r.To)).ToList();
            // The folders the moves made, once nothing is left in them: deepest first, and never one that holds anything.
            if (left.Count == 0)
                foreach (var folder in (entry.Folders ?? []).OrderByDescending(f => f.Length))
                    try
                    {
                        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                            Directory.Delete(folder);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
            after = entry with { Undone = left.Count == 0, Renames = left.Count == 0 ? renames : left };
            outcome = new(renames.Count - left.Count, left.Count);
        }
        else
        {
            var originals = entry.Recycled ?? [];
            var restored = originals.Count == 0 ? [] : RecycleBin.Restore(originals);
            int done = originals.Count == 0 || entry.Outputs.Count == 0 ? restored.Count : 0, left = 0, changed = 0, noBin = 0;
            // The results go only when the originals are back: never neither of the two.
            bool safe = entry.Outputs.Count > 0 && originals.All(o => File.Exists(o) || Directory.Exists(o));
            if (entry.Outputs.Count == 0)
                left = originals.Count(o => !File.Exists(o) && !Directory.Exists(o));
            else if (!safe)
                left = entry.Outputs.Count;
            for (int i = 0; safe && i < entry.Outputs.Count; i++)
            {
                var path = entry.Outputs[i];
                bool file = File.Exists(path);
                if (!file && !Directory.Exists(path))
                    continue;
                // The user's own file, that a tool had nothing to do to.
                if (entry.Inputs.Contains(path, StringComparer.OrdinalIgnoreCase))
                    continue;
                if (entry.Marks is { } marks && i < marks.Count && (file ? marks[i] is null || marks[i] != FileMark.Of(path) : marks[i] is not null))
                {
                    changed++;
                    left++;
                    continue;
                }
                try
                {
                    RecycleBin.Send(path);
                    done++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Error(ex, $"Undoing {path}");
                    left++;
                    if (ex is NoRecycleBinException)
                        noBin++;
                }
            }
            after = entry with { Undone = left == 0 };
            outcome = new(done, left, changed, noBin);
        }
        lock (Gate)
        {
            var entries = Load();
            int i = entries.FindIndex(e => e.Id == id);
            if (i >= 0)
            {
                entries[i] = after;
                Save(entries);
            }
        }
        Changed?.Invoke();
        return outcome;
    }

    /// <summary>The results of an entry that are still where Petal put them.</summary>
    public static IReadOnlyList<string> Existing(HistoryEntry entry) =>
        (entry.Renames is { Count: > 0 } r ? r.Select(x => x.To) : entry.Outputs).Where(p => File.Exists(p) || Directory.Exists(p)).ToList();

    /// <summary>Recycled files that are still gone from where they were, and so can be put back.</summary>
    public static IReadOnlyList<string> Restorable(HistoryEntry entry) =>
        (entry.Recycled ?? []).Where(p => !File.Exists(p) && !Directory.Exists(p)).ToList();

    private static List<HistoryEntry> Load()
    {
        if (_entries is not null)
            return _entries;
        try
        {
            _entries = SafeFile.ReadAllText(FilePath) is { Length: > 0 } text ? JsonSerializer.Deserialize<List<HistoryEntry>>(text, Json) ?? [] : [];
        }
        catch (JsonException ex)
        {
            Log.Error(ex, "Reading the history");
            _writable = SafeFile.PutAside(FilePath) is not null;
            _entries = [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It is there but can't be read now: what happens meanwhile isn't written over it.
            Log.Error(ex, "Reading the history");
            _writable = false;
            _entries = [];
        }
        return _entries;
    }

    /// <summary>False when the file couldn't be read, and so must not be written over.</summary>
    private static bool _writable = true;

    private static void Save(List<HistoryEntry> entries)
    {
        if (!_writable)
            return;
        try
        {
            SafeFile.WriteAllText(FilePath, JsonSerializer.Serialize(entries, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error(ex, "Saving the history");
        }
    }

    /// <summary>Forgets what was loaded, so the next read comes from disk (tests).</summary>
    public static void Reload()
    {
        lock (Gate)
        {
            _entries = null;
            _writable = true;
        }
    }
}
