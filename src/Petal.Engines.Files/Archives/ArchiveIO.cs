using System.Formats.Tar;
using System.IO.Compression;
using Petal.Core.Formats;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Readers;
using SharpCompress.Writers.SevenZip;
using F = Petal.Core.Formats.Formats;

namespace Petal.Engines.Files.Archives;

/// <summary>One entry read sequentially from an archive. <see cref="Open"/> is only valid until the next entry.</summary>
public sealed record ArchiveEntry(string Path, bool IsDirectory, DateTimeOffset? Modified, long? Size, Func<Stream> Open);

public sealed class EncryptedArchiveException() : Exception("Password-protected archives aren't supported yet.");

/// <summary>
/// Streams entries in and out of archives: ZIP, TAR and TAR.GZ (.NET), TAR.BZ2 and 7Z (SharpCompress), TAR.XZ
/// (read by SharpCompress, written by liblzma), RAR (read only), CAB (Windows' Cabinet API in, our own writer out)
/// and ISO (DiscUtils: UDF and ISO 9660 in, ISO 9660 with Joliet out).
/// </summary>
public static class ArchiveIO
{
    /// <summary>
    /// Reads entries one by one; <paramref name="onProgress"/> reports how far through the archive file we are. Once
    /// cancelled, the next read throws, in the middle of a file too.
    /// </summary>
    public static IEnumerable<ArchiveEntry> Read(string path, FileFormat format, Action<double>? onProgress = null, CancellationToken cancellationToken = default)
    {
        using var file = new ProgressStream(File.OpenRead(path), format == F.Zip ? null : onProgress, cancellationToken);
        switch (format.Id)
        {
            case "zip":
            {
                using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true, ZipNames.ForThisPc());
                var entries = zip.Entries;
                if (entries.Any(e => e.IsEncrypted))
                    throw new EncryptedArchiveException();
                // The list of names is at the file's end: how far along we are counts from here.
                file.Report(onProgress);
                foreach (var e in entries)
                {
                    bool dir = e.FullName.EndsWith('/') || e.FullName.EndsWith('\\');
                    yield return new ArchiveEntry(Normalize(e.FullName), dir, e.LastWriteTime, dir ? null : e.Length, e.Open);
                }
                break;
            }
            case "tar":
            case "tgz":
            {
                Stream source = format == F.Tgz ? new GZipStream(file, CompressionMode.Decompress) : file;
                using var reader = new TarReader(source, leaveOpen: false);
                while (reader.GetNextEntry(copyData: false) is { } e)
                {
                    if (e.EntryType is TarEntryType.Directory)
                        yield return new ArchiveEntry(Normalize(e.Name), true, e.ModificationTime, null, () => Stream.Null);
                    else if (e.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile)
                        yield return new ArchiveEntry(Normalize(e.Name), false, e.ModificationTime, e.Length, () => e.DataStream ?? Stream.Null);
                    // Links, devices and global headers are skipped.
                }
                break;
            }
            case "tbz2":
            case "txz":
            {
                // A compressed tar, read as it streams.
                using var reader = ReaderFactory.OpenReader(file, new ReaderOptions { LeaveStreamOpen = true });
                while (reader.MoveToNextEntry())
                {
                    var e = reader.Entry;
                    var r = reader;
                    yield return new ArchiveEntry(Normalize(e.Key ?? ""), e.IsDirectory, e.LastModifiedTime, e.IsDirectory ? null : e.Size, () => r.OpenEntryStream());
                }
                break;
            }
            case "cab":
            {
                // Windows' Cabinet API extracts into a folder of its own, which goes when reading ends.
                var folder = Path.Combine(Path.GetTempPath(), "petal-cab-" + Guid.NewGuid().ToString("N"));
                try
                {
                    var files = Cabinet.Extract(path, folder, cancellationToken);
                    for (var i = 0; i < files.Count; i++)
                    {
                        var f = files[i];
                        yield return new ArchiveEntry(f.Path, false, f.Modified, new FileInfo(f.FullPath).Length, () => Cancellable(File.OpenRead(f.FullPath)));
                        onProgress?.Invoke((i + 1.0) / files.Count);
                    }
                }
                finally
                {
                    try { Directory.Delete(folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
                break;
            }
            case "iso":
            {
                foreach (var e in DiscImage.Read(file))
                    yield return e;
                break;
            }
            default:
            {
                using var archive = ArchiveFactory.OpenArchive(new FileInfo(path), new ReaderOptions());
                if (archive.IsEncrypted || archive.Entries.Any(e => e.IsEncrypted))
                    throw new EncryptedArchiveException();
                long total = Math.Max(1, archive.TotalUncompressedSize);
                long done = 0;
                // A solid archive (and any 7z) is read from start to end in one pass; SharpCompress refuses that for
                // the others (most RARs: WinRAR doesn't make them solid unless asked), which open entry by entry.
                if (archive.IsSolid || archive.Type == SharpCompress.Common.ArchiveType.SevenZip)
                {
                    using var reader = archive.ExtractAllEntries();
                    while (reader.MoveToNextEntry())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var e = reader.Entry;
                        var r = reader;
                        yield return new ArchiveEntry(Normalize(e.Key ?? ""), e.IsDirectory, e.LastModifiedTime, e.IsDirectory ? null : e.Size, () => Cancellable(r.OpenEntryStream()));
                        done += e.Size;
                        onProgress?.Invoke(Math.Min(1, (double)done / total));
                    }
                }
                else
                {
                    foreach (var e in archive.Entries)
                    {
                        var entry = e;
                        yield return new ArchiveEntry(Normalize(e.Key ?? ""), e.IsDirectory, e.LastModifiedTime, e.IsDirectory ? null : e.Size, () => Cancellable(entry.OpenEntryStream()));
                        done += e.Size;
                        onProgress?.Invoke(Math.Min(1, (double)done / total));
                    }
                }
                break;
            }
        }

        Stream Cancellable(Stream stream) => new ProgressStream(stream, null, cancellationToken);
    }

    /// <summary>Writes entries to a new ZIP, TAR or TAR.GZ file.</summary>
    public static void Write(string path, FileFormat format, IEnumerable<ArchiveEntry> entries, CancellationToken cancellationToken)
    {
        using var output = File.Create(path);
        switch (format.Id)
        {
            case "zip":
            {
                using var zip = new ZipArchive(output, ZipArchiveMode.Create);
                foreach (var e in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = e.Path.Replace('\\', '/');
                    if (e.IsDirectory)
                    {
                        zip.CreateEntry(name.TrimEnd('/') + "/");
                        continue;
                    }
                    var entry = zip.CreateEntry(name, AlreadyCompressed(name) ? CompressionLevel.NoCompression : CompressionLevel.Optimal);
                    if (e.Modified is { Year: >= 1980 and <= 2107 } m)
                        entry.LastWriteTime = m;
                    using var source = e.Open();
                    using var target = entry.Open();
                    source.CopyTo(target);
                }
                break;
            }
            case "7z":
            {
                // LZMA, one solid block, as 7-Zip makes them by default.
                using var writer = new SevenZipWriter(output, new SevenZipWriterOptions(CompressionType.LZMA) { LeaveStreamOpen = true });
                foreach (var e in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = e.Path.Replace('\\', '/');
                    if (e.IsDirectory)
                    {
                        writer.WriteDirectory(name.TrimEnd('/'), e.Modified?.UtcDateTime);
                        continue;
                    }
                    using var source = e.Open();
                    writer.Write(name, source, (e.Modified ?? DateTimeOffset.Now).UtcDateTime);
                }
                break;
            }
            case "cab":
                Cabinet.Write(output, entries, cancellationToken);
                break;
            case "iso":
                DiscImage.Write(output, entries, F.BaseName(path.EndsWith(".petal-tmp", StringComparison.Ordinal) ? path[..^10] : path), cancellationToken);
                break;
            case "tar":
            case "tgz":
            case "tbz2":
            case "txz":
            {
                Stream sink = format.Id switch
                {
                    "tgz" => new GZipStream(output, CompressionLevel.Optimal),
                    "tbz2" => BZip2Stream.Create(output, SharpCompress.Compressors.CompressionMode.Compress, false, leaveOpen: true, false),
                    "txz" => Xz.Compressing(output),
                    _ => output,
                };
                using (sink)
                using (var writer = new TarWriter(sink, TarEntryFormat.Pax, leaveOpen: true))
                {
                    foreach (var e in entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var name = e.Path.Replace('\\', '/');
                        if (e.IsDirectory)
                        {
                            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, name.TrimEnd('/') + "/") { ModificationTime = e.Modified ?? DateTimeOffset.Now });
                            continue;
                        }
                        using var data = Seekable(e.Open());
                        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
                        {
                            DataStream = data,
                            ModificationTime = e.Modified ?? DateTimeOffset.Now,
                        });
                    }
                }
                break;
            }
            default:
                throw new NotSupportedException($"DropWheel can't create {format.Label} archives.");
        }
    }

    /// <summary>Archive paths always use forward slashes and never start with one.</summary>
    public static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');

    internal static bool AlreadyCompressed(string name) => Path.GetExtension(name).ToLowerInvariant() is
        ".zip" or ".gz" or ".7z" or ".rar" or ".jpg" or ".jpeg" or ".png" or ".webp" or ".heic" or ".avif" or
        ".mp3" or ".m4a" or ".aac" or ".ogg" or ".opus" or ".mp4" or ".mov" or ".mkv" or ".webm";

    /// <summary>TarWriter needs to know an entry's length up front, so buffer non-seekable streams.</summary>
    private static Stream Seekable(Stream source)
    {
        if (source.CanSeek)
            return source;
        var temp = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        using (source)
            source.CopyTo(temp);
        temp.Position = 0;
        return temp;
    }

    private sealed class ProgressStream(Stream inner, Action<double>? onProgress, CancellationToken cancellationToken) : Stream
    {
        private readonly long _length = inner.CanSeek ? Math.Max(1, inner.Length) : 1;
        private Action<double>? _onProgress = onProgress;
        private long _lastReport;

        /// <summary>Reports to <paramref name="progress"/> from now on.</summary>
        public void Report(Action<double>? progress) => _onProgress = progress;

        public override bool CanRead => true;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int n = inner.Read(buffer, offset, count);
            Report();
            return n;
        }

        public override int Read(Span<byte> buffer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int n = inner.Read(buffer);
            Report();
            return n;
        }

        private void Report()
        {
            if (_onProgress is null || !inner.CanSeek) return;
            var pos = inner.Position;
            if (pos - _lastReport < 256 * 1024 && pos < _length) return;
            _lastReport = pos;
            _onProgress(Math.Min(1, (double)pos / _length));
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
