using System.IO;
using ImageMagick;
using Petal.Core.Formats;
using Petal.Core.Jobs;
using Petal.Core.Util;
using Petal.Engines.Documents;
using Petal.Engines.Imaging;
using Petal.Engines.Media;

namespace Petal.Recipes.Search;

/// <summary>
/// Fills a <see cref="SearchIndex"/>: finds the files in the chosen folders, then reads them one at
/// a time — the words in documents, what pictures and videos show (and the text in screenshots
/// and photos of pages). The caller decides when: Petal does it while the PC is idle.
/// </summary>
public sealed class SearchIndexer(SearchIndex index, ConverterRegistry converters, ConversionSettings settings)
{
    private const int MaxFiles = 300_000;
    private const long MaxDocumentBytes = 60L * 1024 * 1024;
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", ".svn", "$RECYCLE.BIN", "System Volume Information", "AppData", ".vs", ".idea", "__pycache__",
    };
    private float[]? _textLike, _photoLike;

    /// <summary>
    /// The folders' files (no hidden or system ones, nor program folders), and records them in the index. What it holds from
    /// folders that are no longer among <paramref name="roots"/> is forgotten; one that isn't connected now is still among them.
    /// </summary>
    public int Scan(IReadOnlyList<string> roots, CancellationToken cancellationToken)
    {
        var existing = roots.Where(Directory.Exists).ToList();
        var files = new List<FileInfo>();
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.Temporary,
        };
        var folders = new Stack<DirectoryInfo>(existing.Select(r => new DirectoryInfo(r)));
        while (folders.Count > 0 && files.Count < MaxFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = folders.Pop();
            try
            {
                foreach (var file in folder.EnumerateFiles("*", options))
                {
                    if (file.Length > 0 && !file.Name.EndsWith(".petal-tmp", StringComparison.OrdinalIgnoreCase) && !file.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                        && !OnThisPc.IsLink(file.FullName, file.Attributes))
                        files.Add(file);
                }
                foreach (var sub in folder.EnumerateDirectories("*", options))
                {
                    if (!SkippedFolders.Contains(sub.Name) && !OnThisPc.IsFolderElsewhere(sub.Attributes) && !OnThisPc.IsLink(sub.FullName, sub.Attributes))
                        folders.Push(sub);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        index.Update(files, existing);
        index.Keep(roots);
        return files.Count;
    }

    /// <summary>Reads the next waiting file. False when nothing is waiting.</summary>
    public async Task<bool> ReadNextAsync(CancellationToken cancellationToken)
    {
        var next = index.Waiting(1);
        if (next.Count == 0)
            return false;
        var (id, path, kind) = next[0];
        string? body = null;
        float[]? vector = null;
        var outcome = ReadOutcome.Read;
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || OnThisPc.IsElsewhere(file.Attributes))
            {
                // On a drive that is gone for now, or only in the cloud: reading must not download it. Found by its name
                // until it is here.
                outcome = ReadOutcome.NotHere;
            }
            else
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                (body, vector) = kind switch
                {
                    IndexedKind.Picture => await PictureAsync(path, timeout.Token),
                    IndexedKind.Video => (Sidecar(path), await VideoAsync(path, timeout.Token)),
                    IndexedKind.Document => (await DocumentAsync(path, timeout.Token), null),
                    IndexedKind.Audio => (Sidecar(path), null),
                    _ => (null, null),
                };
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An unreadable file is still found by its name. One that Word has open, or that took too long on a busy PC,
            // may be read another time.
            outcome = ex is OperationCanceledException ? ReadOutcome.TooSlow : !File.Exists(path) ? ReadOutcome.NotHere : IsHeld(path) ? ReadOutcome.Held : ReadOutcome.Failed;
        }
        try
        {
            index.Store(id, path, body, vector, outcome);
        }
        catch (ArgumentException)
        {
            // Words that can't be kept: left waiting, this file would hold up all those after it.
            index.Store(id, path, null, vector, ReadOutcome.Failed);
        }
        return true;
    }

    /// <summary>Whether another program has the file open, so that it can't be read now.</summary>
    private static bool IsHeld(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (IOException ex)
        {
            // A sharing violation, or a part of it locked.
            return (ex.HResult & 0xFFFF) is 32 or 33;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<(string?, float[]?)> PictureAsync(string path, CancellationToken ct)
    {
        float[]? vector = null;
        if (Meaning.IsReady)
            vector = await Task.Run(() => Meaning.EmbedImage(path), ct);
        string? text = null;
        // Photoshop and Illustrator files carry their words; other pictures are read when they look like text.
        if (Formats.FromPath(path) is { Family: FormatFamily.Vector } design && design != Formats.Svg && design != Formats.Raw && design != Formats.Eps)
            text = await DocumentText.ReadAsync(path, converters, settings, null, ct);
        else if (DocumentEngine.IsOcrAvailable && LooksLikeText(path, vector))
            text = await ImageRedactor.ReadTextAsync(path, ct);
        return (text, vector);
    }

    /// <summary>
    /// Worth reading with OCR: screenshots and scans (PNG, TIFF…), and pictures whose look is
    /// closer to a page of text than to a photo.
    /// </summary>
    private bool LooksLikeText(string path, float[]? vector)
    {
        var format = Formats.FromPath(path);
        if (format == Formats.Png || format == Formats.Tiff || format == Formats.Bmp)
            return true;
        if (vector is null)
            return Path.GetFileName(path).Contains("scan", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(path).Contains("screenshot", StringComparison.OrdinalIgnoreCase);
        _textLike ??= Meaning.EmbedText("a screenshot or a scanned page of a document with text");
        _photoLike ??= Meaning.EmbedText("a photo of people, places, animals or things");
        return Meaning.Similarity(vector, _textLike) > Meaning.Similarity(vector, _photoLike);
    }

    /// <summary>What a third of the way into the video shows.</summary>
    private static async Task<float[]?> VideoAsync(string path, CancellationToken ct)
    {
        if (!Meaning.IsReady)
            return null;
        var info = await MediaProbe.ProbeAsync(path, ct);
        if (!info.HasVideo)
            return null;
        var png = await MediaPreview.ExtractFrameAsync(path, TimeSpan.FromSeconds(info.DurationSeconds / 3), 448, ct);
        using var frame = new MagickImage(png);
        return Meaning.EmbedImage(frame);
    }

    private async Task<string?> DocumentAsync(string path, CancellationToken ct)
    {
        if (new FileInfo(path).Length > MaxDocumentBytes || Formats.FromPath(path) is not { } format || !DocumentText.CanRead(format, converters))
            return null;
        return await DocumentText.ReadAsync(path, converters, settings, null, ct);
    }

    /// <summary>Subtitles or a transcript saved next to a video or recording ("talk.srt" beside "talk.mp4").</summary>
    private static string? Sidecar(string path)
    {
        var stem = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path));
        foreach (var extension in new[] { ".srt", ".vtt", ".txt" })
        {
            if (new FileInfo(stem + extension) is { Exists: true } beside && !OnThisPc.IsElsewhere(beside.Attributes))
                return DocumentEngine.ReadTextFile(stem + extension);
        }
        return null;
    }
}
