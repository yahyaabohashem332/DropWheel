using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using ImageMagick;
using Petal.Core.Formats;
using F = Petal.Core.Formats.Formats;

namespace Petal.Engines.Imaging;

/// <summary>How the pictures lie on the sheet.</summary>
public enum SpriteLayout
{
    /// <summary>Cells of one size in rows: what an engine cuts by columns and rows (animations).</summary>
    Grid,
    /// <summary>Each picture cut to what it shows and fitted closely: the smallest sheet (an atlas).</summary>
    Packed,
}

/// <param name="Columns">For a grid: how many in a row; 0 chooses a near-square sheet.</param>
/// <param name="Padding">Empty pixels between pictures and around the sheet, so neighbours don't bleed in when the engine scales.</param>
/// <param name="Extrude">Packed only: each picture's edge pixels repeated once around it, which stops seams in tiles.</param>
/// <param name="PowerOfTwo">Both sides 32, 64, 128… as older engines and some phones need.</param>
/// <param name="EveryNth">From an animation: every frame (1), or every second, third… for a smaller sheet.</param>
public sealed record SpriteSheetOptions(
    SpriteLayout Layout = SpriteLayout.Grid,
    int Columns = 0,
    int Padding = 2,
    bool Extrude = false,
    bool PowerOfTwo = false,
    int MaxSize = 4096,
    int EveryNth = 1);

/// <summary>One picture on the sheet, as the atlas tells it.</summary>
/// <param name="Offset">Where the part kept sits in the original picture (packed pictures lose their empty edges).</param>
public sealed record SpriteFrame(string Name, int X, int Y, int Width, int Height, int SourceWidth, int SourceHeight, int OffsetX, int OffsetY, int? DurationMs)
{
    public bool Trimmed => Width != SourceWidth || Height != SourceHeight;
}

public sealed record SpriteSheetResult(string Image, string Atlas, int Width, int Height, IReadOnlyList<SpriteFrame> Frames, IReadOnlyDictionary<string, IReadOnlyList<string>> Animations);

/// <summary>The pictures don't fit on a sheet as large as allowed.</summary>
public sealed class SpritesDontFitException(int maxSize) : Exception($"The pictures don't fit on a {maxSize} × {maxSize} sheet.")
{
    public int MaxSize { get; } = maxSize;
}

/// <summary>
/// Pictures (or one animated GIF or WebP's frames) on one PNG sheet, with its atlas beside it: a JSON in TexturePacker's
/// "JSON Hash" form, which Phaser, PixiJS, Cocos, Defold and others read, with each frame's duration (as Aseprite writes
/// it) and animations for an animated picture and for names numbered in order (walk_01, walk_02…).
/// </summary>
public static partial class SpriteSheets
{
    public const int MostFrames = 1024;

    /// <summary>The pictures in order, or the frames of one animated picture; the PNG at <paramref name="output"/>, the JSON beside it.</summary>
    public static Task<SpriteSheetResult> MakeAsync(IReadOnlyList<string> files, string output, SpriteSheetOptions options, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => Make(files, output, options, progress, cancellationToken), cancellationToken);

    private static SpriteSheetResult Make(IReadOnlyList<string> files, string output, SpriteSheetOptions options, IProgress<double>? progress, CancellationToken ct)
    {
        var sprites = new List<Sprite>();
        var animations = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        try
        {
            if (files.Count == 1)
            {
                var frames = Frames(files[0], options, ct);
                sprites.AddRange(frames);
                if (frames.Count > 1)
                    animations[Base(files[0])] = frames.Select(f => f.Name).ToList();
            }
            else
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < files.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var image = ImageLoader.Load(files[i]);
                    image.Alpha(AlphaAction.Set);
                    sprites.Add(new Sprite(Unique(Base(files[i]), names), image, null));
                    progress?.Report(0.5 * (i + 1) / files.Count);
                }
                foreach (var (name, frames) in Numbered(sprites.Select(s => s.Name).ToList()))
                    animations[name] = frames;
            }
            if (sprites.Count == 0)
                throw new InvalidOperationException("There are no pictures to put on a sheet.");
            if (sprites.Count > MostFrames)
                throw new SpritesDontFitException(options.MaxSize);

            var placed = options.Layout == SpriteLayout.Grid ? Grid(sprites, options) : Pack(sprites, options);
            progress?.Report(0.7);
            ct.ThrowIfCancellationRequested();
            using var sheet = new MagickImage(MagickColors.Transparent, (uint)placed.Width, (uint)placed.Height);
            foreach (var p in placed.Items)
            {
                using var part = p.Sprite.Image.Clone() as MagickImage ?? throw new InvalidOperationException();
                if (p.Crop is { } crop)
                    part.Crop(new MagickGeometry(crop.X, crop.Y, (uint)crop.Width, (uint)crop.Height));
                part.ResetPage();
                // Extruded: the picture laid one pixel off each way first, so its edge pixels repeat around it.
                if (options.Extrude && options.Layout == SpriteLayout.Packed)
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                            if (dx != 0 || dy != 0)
                                sheet.Composite(part, p.X + dx, p.Y + dy, CompositeOperator.Copy);
                sheet.Composite(part, p.X, p.Y, CompositeOperator.Copy);
            }
            ct.ThrowIfCancellationRequested();
            var frames2 = placed.Items.Select(p => p.Frame).ToList();
            var atlas = Path.ChangeExtension(output, ".json");
            sheet.Settings.SetDefine(MagickFormat.Png, "compression-level", "9");
            var tempImage = output + ".part";
            var tempAtlas = atlas + ".part";
            try
            {
                sheet.Write(tempImage, MagickFormat.Png32);
                File.WriteAllText(tempAtlas, AtlasJson(Path.GetFileName(output), placed.Width, placed.Height, frames2, animations));
                File.Move(tempImage, output, true);
                File.Move(tempAtlas, atlas, true);
            }
            finally
            {
                File.Delete(tempImage);
                File.Delete(tempAtlas);
            }
            progress?.Report(1);
            return new SpriteSheetResult(output, atlas, placed.Width, placed.Height, frames2, animations);
        }
        finally
        {
            foreach (var s in sprites)
                s.Image.Dispose();
        }
    }

    /// <summary>How many frames an animated picture has (1 for a still one), for the window to say.</summary>
    public static int FrameCount(string path)
    {
        var format = ImageFormats.Detect(path);
        if (format != F.Gif && format != F.Webp)
            return 1;
        try
        {
            return Math.Max(1, MagickImageInfo.ReadCollection(path).Count());
        }
        catch (MagickException)
        {
            return 1;
        }
    }

    private sealed record Sprite(string Name, MagickImage Image, int? DurationMs);

    /// <summary>An animated picture's frames, each whole (as shown, not as stored), with how long it shows.</summary>
    private static List<Sprite> Frames(string path, SpriteSheetOptions options, CancellationToken ct)
    {
        var format = ImageFormats.Detect(path);
        var name = Base(path);
        if (format != F.Gif && format != F.Webp)
        {
            var still = ImageLoader.Load(path, format);
            still.Alpha(AlphaAction.Set);
            return [new Sprite(name, still, null)];
        }
        using var stream = File.OpenRead(path);
        using var all = new MagickImageCollection(stream, new MagickReadSettings { Format = ImageFormats.ToMagick(format) });
        if (all.Count <= 1)
        {
            var still = ImageLoader.Load(path, format);
            still.Alpha(AlphaAction.Set);
            return [new Sprite(name, still, null)];
        }
        all.Coalesce();
        int step = Math.Max(1, options.EveryNth);
        var frames = new List<Sprite>();
        int kept = 0;
        for (int i = 0; i < all.Count; i += step)
        {
            ct.ThrowIfCancellationRequested();
            // Skipped frames' time goes to the one kept, so the animation keeps its speed.
            int ms = 0;
            for (int j = i; j < Math.Min(all.Count, i + step); j++)
                ms += Delay(all[j]);
            var frame = (MagickImage)all[i].Clone();
            frame.ResetPage();
            frame.Alpha(AlphaAction.Set);
            if (frame.ColorSpace != ColorSpace.sRGB)
                frame.ColorSpace = ColorSpace.sRGB;
            frames.Add(new Sprite($"{name}_{kept++:000}", frame, ms));
            if (frames.Count > MostFrames)
                break;
        }
        return frames;
    }

    /// <summary>A frame's time in milliseconds; as browsers do, a GIF's 0 or 1 hundredth shows for a tenth of a second.</summary>
    internal static int Delay(IMagickImage<byte> frame)
    {
        double ticks = frame.AnimationTicksPerSecond > 0 ? frame.AnimationTicksPerSecond : 100;
        double ms = frame.AnimationDelay * 1000.0 / ticks;
        return ms < 20 ? 100 : (int)Math.Round(ms);
    }

    internal sealed record Rect(int X, int Y, int Width, int Height);

    private sealed record Placed(Sprite Sprite, int X, int Y, Rect? Crop, SpriteFrame Frame);

    private sealed record Sheet(int Width, int Height, IReadOnlyList<Placed> Items);

    /// <summary>Cells the size of the largest picture, in rows; a smaller picture sits in the middle of its cell.</summary>
    private static Sheet Grid(IReadOnlyList<Sprite> sprites, SpriteSheetOptions o)
    {
        int cellW = sprites.Max(s => (int)s.Image.Width), cellH = sprites.Max(s => (int)s.Image.Height);
        int pad = Math.Max(0, o.Padding);
        int columns = o.Columns > 0 ? Math.Min(o.Columns, sprites.Count) : Columns(sprites.Count, cellW, cellH);
        int rows = (sprites.Count + columns - 1) / columns;
        int width = pad + columns * (cellW + pad), height = pad + rows * (cellH + pad);
        if (o.PowerOfTwo)
            (width, height) = (NextPowerOfTwo(width), NextPowerOfTwo(height));
        if (width > o.MaxSize || height > o.MaxSize)
            throw new SpritesDontFitException(o.MaxSize);
        var items = new List<Placed>();
        for (int i = 0; i < sprites.Count; i++)
        {
            var s = sprites[i];
            int cx = pad + i % columns * (cellW + pad), cy = pad + i / columns * (cellH + pad);
            int x = cx + (cellW - (int)s.Image.Width) / 2, y = cy + (cellH - (int)s.Image.Height) / 2;
            items.Add(new Placed(s, x, y, null, new SpriteFrame(s.Name, cx, cy, cellW, cellH, cellW, cellH, 0, 0, s.DurationMs)));
        }
        return new Sheet(width, height, items);
    }

    /// <summary>The columns that make the sheet nearest a square.</summary>
    internal static int Columns(int count, int cellW, int cellH)
    {
        int best = 1;
        double bestScore = double.MaxValue;
        for (int c = 1; c <= count; c++)
        {
            int r = (count + c - 1) / c;
            double w = c * (double)cellW, h = r * (double)cellH;
            double score = Math.Max(w, h) / Math.Min(w, h) + (c * r - count) * 0.01;
            if (score < bestScore)
                (best, bestScore) = (c, score);
        }
        return best;
    }

    /// <summary>Each picture cut to what isn't clear and fitted closely (MaxRects, best short side), the sheet grown until all fit.</summary>
    private static Sheet Pack(IReadOnlyList<Sprite> sprites, SpriteSheetOptions o)
    {
        int pad = Math.Max(o.Extrude ? 2 : 0, o.Padding);
        var crops = sprites.Select(s => Visible(s.Image)).ToList();
        // Biggest first: they are the hardest to place.
        var order = Enumerable.Range(0, sprites.Count).OrderByDescending(i => Math.Max(crops[i].Width, crops[i].Height)).ThenByDescending(i => crops[i].Width * crops[i].Height).ToList();
        long area = crops.Sum(c => (long)(c.Width + pad) * (c.Height + pad));
        int widest = crops.Max(c => c.Width) + 2 * pad, tallest = crops.Max(c => c.Height) + 2 * pad;
        int side = Math.Max((int)Math.Ceiling(Math.Sqrt(area)), Math.Max(widest, tallest));
        if (o.PowerOfTwo)
            side = NextPowerOfTwo(side);
        int w = Math.Max(side, widest), h = Math.Max(side, tallest);
        for (int attempt = 0; attempt < 64; attempt++)
        {
            if (w > o.MaxSize || h > o.MaxSize)
            {
                (w, h) = (Math.Min(w, o.MaxSize), Math.Min(h, o.MaxSize));
                if (TryPack(crops, order, w, h, pad) is not { } last)
                    throw new SpritesDontFitException(o.MaxSize);
                return Finish(sprites, crops, last, pad, o);
            }
            if (TryPack(crops, order, w, h, pad) is { } spots)
                return Finish(sprites, crops, spots, pad, o);
            // Grow the shorter side.
            if (o.PowerOfTwo)
            {
                if (w <= h) w *= 2; else h *= 2;
            }
            else if (w <= h) w = (int)Math.Ceiling(w * 1.08) + 1;
            else h = (int)Math.Ceiling(h * 1.08) + 1;
        }
        throw new SpritesDontFitException(o.MaxSize);
    }

    private static Sheet Finish(IReadOnlyList<Sprite> sprites, IReadOnlyList<Rect> crops, (int X, int Y)[] spots, int pad, SpriteSheetOptions o)
    {
        var items = new List<Placed>();
        int right = 0, bottom = 0;
        for (int i = 0; i < sprites.Count; i++)
        {
            var s = sprites[i];
            var c = crops[i];
            int x = spots[i].X + pad, y = spots[i].Y + pad;
            right = Math.Max(right, x + c.Width);
            bottom = Math.Max(bottom, y + c.Height);
            var crop = c.Width == s.Image.Width && c.Height == s.Image.Height ? null : c;
            items.Add(new Placed(s, x, y, crop, new SpriteFrame(s.Name, x, y, c.Width, c.Height, (int)s.Image.Width, (int)s.Image.Height, c.X, c.Y, s.DurationMs)));
        }
        int width = right + pad, height = bottom + pad;
        if (o.PowerOfTwo)
            (width, height) = (NextPowerOfTwo(width), NextPowerOfTwo(height));
        return new Sheet(width, height, items);
    }

    /// <summary>MaxRects: free rectangles kept whole and overlapping; each picture goes where its shorter leftover side is least.</summary>
    internal static (int X, int Y)[]? TryPack(IReadOnlyList<Rect> sizes, IReadOnlyList<int> order, int width, int height, int pad)
    {
        // Each picture takes its size and the padding after it; the sheet's own edge padding comes off its size.
        var free = new List<Rect> { new(0, 0, width - pad, height - pad) };
        var spots = new (int X, int Y)[sizes.Count];
        foreach (int i in order)
        {
            int w = sizes[i].Width + pad, h = sizes[i].Height + pad;
            int bestShort = int.MaxValue, bestLong = int.MaxValue;
            Rect? best = null;
            foreach (var f in free)
            {
                if (w > f.Width || h > f.Height)
                    continue;
                int leftW = f.Width - w, leftH = f.Height - h;
                int shortSide = Math.Min(leftW, leftH), longSide = Math.Max(leftW, leftH);
                if (shortSide < bestShort || shortSide == bestShort && longSide < bestLong)
                    (best, bestShort, bestLong) = (new Rect(f.X, f.Y, w, h), shortSide, longSide);
            }
            if (best is null)
                return null;
            spots[i] = (best.X, best.Y);
            var next = new List<Rect>();
            foreach (var f in free)
                next.AddRange(Split(f, best));
            free = Prune(next);
        }
        return spots;
    }

    private static IEnumerable<Rect> Split(Rect f, Rect used)
    {
        if (used.X >= f.X + f.Width || used.X + used.Width <= f.X || used.Y >= f.Y + f.Height || used.Y + used.Height <= f.Y)
        {
            yield return f;
            yield break;
        }
        if (used.X > f.X)
            yield return new Rect(f.X, f.Y, used.X - f.X, f.Height);
        if (used.X + used.Width < f.X + f.Width)
            yield return new Rect(used.X + used.Width, f.Y, f.X + f.Width - used.X - used.Width, f.Height);
        if (used.Y > f.Y)
            yield return new Rect(f.X, f.Y, f.Width, used.Y - f.Y);
        if (used.Y + used.Height < f.Y + f.Height)
            yield return new Rect(f.X, used.Y + used.Height, f.Width, f.Y + f.Height - used.Y - used.Height);
    }

    /// <summary>Free rectangles inside another are dropped.</summary>
    private static List<Rect> Prune(List<Rect> free)
    {
        var kept = new List<Rect>();
        for (int i = 0; i < free.Count; i++)
        {
            var a = free[i];
            if (a.Width <= 0 || a.Height <= 0)
                continue;
            bool inside = false;
            for (int j = 0; j < free.Count && !inside; j++)
            {
                if (i == j)
                    continue;
                var b = free[j];
                bool contained = a.X >= b.X && a.Y >= b.Y && a.X + a.Width <= b.X + b.Width && a.Y + a.Height <= b.Y + b.Height;
                // Of two equal ones, the first is kept.
                inside = contained && (a != b || j < i);
            }
            if (!inside)
                kept.Add(a);
        }
        return kept;
    }

    /// <summary>The part of a picture that isn't clear; all of it when nothing is clear (or nothing shows: then one pixel).</summary>
    internal static Rect Visible(MagickImage image)
    {
        int w = (int)image.Width, h = (int)image.Height;
        if (!image.HasAlpha)
            return new Rect(0, 0, w, h);
        using var pixels = image.GetPixelsUnsafe();
        var rgba = pixels.ToByteArray(PixelMapping.RGBA) ?? throw new InvalidOperationException();
        int left = w, top = h, right = -1, bottom = -1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                if (rgba[row + x * 4 + 3] == 0)
                    continue;
                if (x < left) left = x;
                if (x > right) right = x;
                if (y < top) top = y;
                if (y > bottom) bottom = y;
            }
        }
        return right < 0 ? new Rect(0, 0, 1, 1) : new Rect(left, top, right - left + 1, bottom - top + 1);
    }

    internal static int NextPowerOfTwo(int n)
    {
        int p = 1;
        while (p < n)
            p <<= 1;
        return p;
    }

    private static string Base(string path) => Path.GetFileNameWithoutExtension(path).Trim() is { Length: > 0 } name ? name : "sprite";

    private static string Unique(string name, HashSet<string> taken)
    {
        var candidate = name;
        for (int n = 2; !taken.Add(candidate); n++)
            candidate = $"{name} {n}";
        return candidate;
    }

    /// <summary>Names numbered in order (walk_01, walk_02…, or "jump 1", "jump 2"): an animation for each run of two or more.</summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> Numbered(IReadOnlyList<string> names)
    {
        var groups = new Dictionary<string, List<(long Number, string Name)>>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var m = NumberedName().Match(name);
            if (!m.Success || m.Groups[1].Value.Length == 0 || !long.TryParse(m.Groups[2].Value, out var number))
                continue;
            var key = m.Groups[1].Value;
            if (!groups.TryGetValue(key, out var list))
                groups[key] = list = [];
            list.Add((number, name));
        }
        return groups.Where(g => g.Value.Count >= 2)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Value.OrderBy(v => v.Number).Select(v => v.Name).ToList(), StringComparer.Ordinal);
    }

    [GeneratedRegex(@"^(.*?)[ _\-.]?(\d+)$")]
    private static partial Regex NumberedName();

    /// <summary>TexturePacker's "JSON Hash", with Aseprite's per-frame duration and PixiJS' animations.</summary>
    internal static string AtlasJson(string image, int width, int height, IReadOnlyList<SpriteFrame> frames, IReadOnlyDictionary<string, IReadOnlyList<string>> animations)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            json.WriteStartObject("frames");
            foreach (var f in frames)
            {
                json.WriteStartObject(f.Name);
                Box(json, "frame", f.X, f.Y, f.Width, f.Height);
                json.WriteBoolean("rotated", false);
                json.WriteBoolean("trimmed", f.Trimmed);
                Box(json, "spriteSourceSize", f.OffsetX, f.OffsetY, f.Width, f.Height);
                json.WriteStartObject("sourceSize");
                json.WriteNumber("w", f.SourceWidth);
                json.WriteNumber("h", f.SourceHeight);
                json.WriteEndObject();
                if (f.DurationMs is { } ms)
                    json.WriteNumber("duration", ms);
                json.WriteEndObject();
            }
            json.WriteEndObject();
            if (animations.Count > 0)
            {
                json.WriteStartObject("animations");
                foreach (var (name, list) in animations)
                {
                    json.WriteStartArray(name);
                    foreach (var frame in list)
                        json.WriteStringValue(frame);
                    json.WriteEndArray();
                }
                json.WriteEndObject();
            }
            json.WriteStartObject("meta");
            json.WriteString("app", "DropWheel");
            json.WriteString("version", "1.0");
            json.WriteString("image", image);
            json.WriteString("format", "RGBA8888");
            json.WriteStartObject("size");
            json.WriteNumber("w", width);
            json.WriteNumber("h", height);
            json.WriteEndObject();
            json.WriteString("scale", "1");
            json.WriteEndObject();
            json.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray()) + "\n";
    }

    private static void Box(Utf8JsonWriter json, string name, int x, int y, int w, int h)
    {
        json.WriteStartObject(name);
        json.WriteNumber("x", x);
        json.WriteNumber("y", y);
        json.WriteNumber("w", w);
        json.WriteNumber("h", h);
        json.WriteEndObject();
    }
}
