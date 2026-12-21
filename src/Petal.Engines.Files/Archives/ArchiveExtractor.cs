using Petal.Core.Formats;
using Petal.Core.Jobs;
using Petal.Engines.Files.Sharing;

namespace Petal.Engines.Files.Archives;

public static class ArchiveExtractor
{
    /// <summary>
    /// Unpacks an archive beside itself. When everything sits in one top-level folder, that folder
    /// is extracted directly (no "project/project" nesting); otherwise a folder named after the
    /// archive is created. Returns the folder (or single file) that was created.
    /// </summary>
    public static Task<string> ExtractAsync(string archivePath, IProgress<double>? progress, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            var format = Formats.FromPath(archivePath) ?? throw new NotSupportedException("Not an archive.");
            // Beside the archive, or in the copy of a dropped folder's tree.
            var parent = OutputNaming.DirectoryFor(archivePath);

            // First pass over the names decides the layout. Some formats list their files; a compressed tar, a 7Z and
            // a cabinet are unpacked to be listed, so that pass is a part of the work and moves the bar.
            var listing = format.Id is "tgz" or "tbz2" or "txz" or "cab" or "7z" ? 0.3 : 0;
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool anyNested = false;
            foreach (var e in ArchiveIO.Read(archivePath, format, listing > 0 ? f => progress?.Report(f * listing) : null, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parts = SafeParts(e.Path);
                if (parts.Length == 0) continue;
                roots.Add(parts[0]);
                anyNested |= parts.Length > 1 || e.IsDirectory;
            }

            bool singleFolder = roots.Count == 1 && anyNested;
            var destination = OutputNaming.Unique(parent, singleFolder ? roots.First() : Formats.BaseName(archivePath), null);

            var staging = destination + ".petal-tmp";
            while (Directory.Exists(staging)) // Left by a run that was cut off: its files aren't this archive's.
                staging += "~";
            Directory.CreateDirectory(staging);
            var places = new Places(Path.GetFullPath(staging));
            var mark = WebMark.Of(archivePath);
            try
            {
                foreach (var e in ArchiveIO.Read(archivePath, format, f => progress?.Report(listing + f * (0.99 - listing)), cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var parts = SafeParts(e.Path);
                    // The one folder everything is in is the destination itself.
                    if (singleFolder && (parts.Length > 1 || e.IsDirectory))
                        parts = parts.Length > 0 ? parts[1..] : parts;
                    if (parts.Length == 0)
                        continue;

                    if (e.IsDirectory)
                    {
                        places.Folder(parts);
                        continue;
                    }
                    var target = places.File(parts);
                    using (var source = e.Open())
                    using (var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        source.CopyTo(file);
                    WebMark.Put(target, mark);
                    if (e.Modified is { } modified)
                    {
                        try { File.SetLastWriteTime(target, modified.LocalDateTime); } catch { /* cosmetic */ }
                    }
                }
                Directory.Move(staging, destination);
                progress?.Report(1);
                return destination;
            }
            catch
            {
                try { Directory.Delete(staging, recursive: true); } catch { /* best effort */ }
                throw;
            }
        }, cancellationToken);

    /// <summary>
    /// An entry's path as names Windows accepts: no "." or "..", "_" for the characters it rejects (":" "*" "?" etc.),
    /// and no device names such as NUL. Nothing left of it can lead out of the folder it is joined to.
    /// </summary>
    internal static string[] SafeParts(string path)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return path.Split('/', '\\')
            .Where(p => p.Length > 0 && p != "." && p != "..")
            .Select(p => new string(p.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).TrimEnd(' ', '.'))
            .Select(p => p.Length == 0 || PetalDrop.IsDeviceName(p) ? "_" + p : p)
            .ToArray();
    }

    /// <summary>
    /// Where each entry goes. Names that are different in the archive but the same to Windows ("File" and "file", "a:b"
    /// and "a?b") each keep their file: the later one gets " 2", " 3" and so on.
    /// </summary>
    private sealed class Places(string root)
    {
        private readonly Dictionary<string, string> _folders = new(StringComparer.OrdinalIgnoreCase);

        public string Folder(ReadOnlySpan<string> parts)
        {
            var path = root;
            var key = "";
            foreach (var part in parts)
            {
                key += part + "/";
                if (!_folders.TryGetValue(key, out var known))
                {
                    known = Free(path, part, "");
                    Directory.CreateDirectory(known);
                    _folders[key] = known;
                }
                path = known;
            }
            return path;
        }

        public string File(string[] parts) =>
            Free(Folder(parts.AsSpan(0, parts.Length - 1)), Path.GetFileNameWithoutExtension(parts[^1]), Path.GetExtension(parts[^1]));

        private static string Free(string folder, string stem, string extension)
        {
            var path = Path.Combine(folder, stem + extension);
            for (var n = 2; System.IO.File.Exists(path) || Directory.Exists(path); n++)
                path = Path.Combine(folder, $"{stem} {n}{extension}");
            return path;
        }
    }
}
