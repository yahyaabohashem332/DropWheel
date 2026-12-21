using System.Collections.Concurrent;
using System.IO;
using Petal.Core.Jobs;

namespace Petal.App.Jobs;

/// <summary>
/// Results of the files inside a dropped folder go to a copy of its tree beside it ("Trip" gives
/// "Trip (WEBP)\Day 1\photo.webp"), never into the folder itself. A lease holds that placement while a
/// tool's window is open and while the jobs it started run; when the last of them ends the placement
/// goes, with every folder of the copy that stayed empty.
/// </summary>
public sealed class FolderLease
{
    private static readonly ConcurrentDictionary<string, (FolderLease Lease, string Directory)> Placed = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<string> _copies = [];
    private readonly List<string> _inputs = [];
    // Where this lease puts each file's results: a second drop of the same folder takes over Placed, not this.
    private readonly Dictionary<string, string> _where = new(StringComparer.OrdinalIgnoreCase);
    private int _holds = 1;

    /// <summary>The leases of the job running on this flow of work: its files' results go where they say.</summary>
    private static readonly AsyncLocal<IReadOnlyList<FolderLease>?> Running = new();

    private FolderLease(IReadOnlyList<string> files) => Files = files;

    /// <summary>The files to work on, in order: those dropped themselves, then each folder's.</summary>
    public IReadOnlyList<string> Files { get; }

    /// <summary>The copies of the dropped folders, one per folder.</summary>
    public IReadOnlyList<string> Copies => _copies;

    /// <summary>Makes <see cref="OutputNaming"/> place results; called once at start.</summary>
    public static void Install() => OutputNaming.PlacedIn = DirectoryFor;

    /// <summary>
    /// Places the files of <paramref name="contents"/> that <paramref name="include"/> takes. Each dropped
    /// folder gets its copy, "name (<paramref name="label"/>)", beside it or in <paramref name="outputFolder"/>.
    /// The lease starts held once, by the caller.
    /// </summary>
    public static FolderLease Place(FolderContents contents, Func<FolderFile, bool> include, string label, Func<string, string?>? outputFolder = null)
    {
        var chosen = contents.Files.Where(include).ToList();
        var lease = new FolderLease(chosen.Select(f => f.Path).ToList());
        var copies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var file in chosen)
            {
                if (file.Root is not { } root)
                    continue;
                if (!copies.TryGetValue(root, out var copy))
                {
                    // A whole drive has nothing beside it: its copy goes on the drive itself, named by its label.
                    var parent = outputFolder?.Invoke(root) ?? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(root)) ?? root;
                    copy = OutputNaming.Unique(parent, $"{FolderContents.NameOf(root)} ({label})", null);
                    // Made now, so a second lease for the same folder picks another name.
                    Directory.CreateDirectory(copy);
                    copies[root] = copy;
                    lease._copies.Add(copy);
                }
                var directory = Path.Combine(copy, file.RelativeDirectory);
                Placed[file.Path] = (lease, directory);
                lease._where[file.Path] = directory;
                lease._inputs.Add(file.Path);
            }
        }
        catch
        {
            // Nowhere to make the copy (a read-only share, a disc): nothing stays placed by a lease nobody holds.
            lease.Release();
            throw;
        }
        return lease;
    }

    /// <summary>Whether a file came from a dropped folder (its results go to the folder's copy). Makes nothing.</summary>
    public static bool IsPlaced(string input) => Placed.ContainsKey(Path.GetFullPath(input));

    /// <summary>Where a placed file's results go (the folder is made when first asked for), or null.</summary>
    public static string? DirectoryFor(string input)
    {
        var path = Path.GetFullPath(input);
        string? directory = null;
        // The running job's own lease first: two drops of one folder each keep to their copy.
        if (Running.Value is { } running)
            foreach (var lease in running)
                if (lease._where.TryGetValue(path, out var own))
                {
                    directory = own;
                    break;
                }
        if (directory is null)
        {
            if (!Placed.TryGetValue(path, out var placed))
                return null;
            directory = placed.Directory;
        }
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>Holds every lease these inputs are placed by until the returned scope ends: a running job.</summary>
    public static IDisposable HoldFor(IEnumerable<string> inputs)
    {
        var leases = inputs.Select(i => Placed.TryGetValue(Path.GetFullPath(i), out var p) ? p.Lease : null).OfType<FolderLease>().Distinct().ToList();
        foreach (var lease in leases)
            lease.Hold();
        // The job that holds them asks them first (its awaits carry this along).
        var before = Running.Value;
        if (leases.Count > 0)
            Running.Value = before is null ? leases : [.. leases, .. before];
        return new Scope(() =>
        {
            Running.Value = before;
            leases.ForEach(l => l.Release());
        });
    }

    public void Hold() => Interlocked.Increment(ref _holds);

    public void Release()
    {
        if (Interlocked.Decrement(ref _holds) != 0)
            return;
        foreach (var input in _inputs)
            if (Placed.TryGetValue(input, out var placed) && placed.Lease == this)
                Placed.TryRemove(input, out _);
        foreach (var copy in _copies)
            RemoveEmpty(copy);
    }

    /// <summary>Deletes the folders under <paramref name="directory"/>, and it, that hold nothing.</summary>
    private static void RemoveEmpty(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
                return;
            foreach (var sub in Directory.GetDirectories(directory))
                RemoveEmpty(sub);
            if (!Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left as it is: something else is using it.
        }
    }

    private sealed class Scope(Action end) : IDisposable
    {
        private int _ended;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
                end();
        }
    }
}
