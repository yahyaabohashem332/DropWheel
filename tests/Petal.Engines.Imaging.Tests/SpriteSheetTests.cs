using System.Text.Json;
using ImageMagick;
using F = Petal.Core.Formats.Formats;

namespace Petal.Engines.Imaging.Tests;

/// <summary>Sprite Sheet: pictures on one PNG with an atlas that says where each one is, read back here as an engine would.</summary>
public class SpriteSheetTests
{
    private static readonly MagickColor[] Colours =
    [
        new(220, 40, 40), new(40, 180, 60), new(40, 70, 200), new(230, 200, 30), new(150, 40, 190), new(20, 190, 200),
    ];

    private static string Picture(string dir, string name, int w, int h, MagickColor colour, (int X, int Y, int W, int H)? only = null)
    {
        using var image = new MagickImage(MagickColors.Transparent, (uint)w, (uint)h);
        image.Alpha(AlphaAction.Set);
        var (x, y, rw, rh) = only ?? (0, 0, w, h);
        Fixtures.Fill(image, x, y, rw, rh, colour);
        var path = Path.Combine(dir, name + ".png");
        image.Write(path, MagickFormat.Png32);
        return path;
    }

    private static (JsonElement Root, MagickImage Sheet) Read(SpriteSheetResult result)
    {
        var root = JsonDocument.Parse(File.ReadAllText(result.Atlas)).RootElement;
        var sheet = new MagickImage(result.Image);
        Assert.Equal(Path.GetFileName(result.Image), root.GetProperty("meta").GetProperty("image").GetString());
        Assert.Equal((int)sheet.Width, root.GetProperty("meta").GetProperty("size").GetProperty("w").GetInt32());
        Assert.Equal((int)sheet.Height, root.GetProperty("meta").GetProperty("size").GetProperty("h").GetInt32());
        return (root, sheet);
    }

    private static (int X, int Y, int W, int H) Box(JsonElement frame, string name)
    {
        var b = frame.GetProperty(name);
        return (b.GetProperty("x").GetInt32(), b.GetProperty("y").GetInt32(), b.GetProperty("w").GetInt32(), b.GetProperty("h").GetInt32());
    }

    [Fact]
    public async Task A_grid_puts_each_picture_in_a_cell_of_one_size()
    {
        var dir = Fixtures.NewDirectory();
        var files = Enumerable.Range(0, 5).Select(i => Picture(dir, $"tile {i}", 20, 30, Colours[i])).ToList();
        var output = Path.Combine(dir, "tile 0 Sprites.png");
        var result = await SpriteSheets.MakeAsync(files, output, new SpriteSheetOptions(SpriteLayout.Grid, Padding: 2));
        var (root, sheet) = Read(result);
        using (sheet)
        {
            var frames = root.GetProperty("frames");
            Assert.Equal(5, frames.EnumerateObject().Count());
            for (int i = 0; i < 5; i++)
            {
                var f = frames.GetProperty($"tile {i}");
                var (x, y, w, h) = Box(f, "frame");
                Assert.Equal((20, 30), (w, h));
                Assert.False(f.GetProperty("trimmed").GetBoolean());
                Fixtures.AssertColor(Colours[i], Fixtures.PixelAt(sheet, x, y), 0, $"tile {i} top left");
                Fixtures.AssertColor(Colours[i], Fixtures.PixelAt(sheet, x + w - 1, y + h - 1), 0, $"tile {i} bottom right");
                // The padding around stays clear.
                Assert.Equal(0, Fixtures.PixelAt(sheet, x - 1, y).A);
            }
            // Five 20 × 30 cells: three across and two down is nearest a square.
            Assert.Equal(2 + 3 * 22, (int)sheet.Width);
            Assert.Equal(2 + 2 * 32, (int)sheet.Height);
        }
        Assert.False(File.Exists(output + ".part"));
    }

    [Fact]
    public async Task Packed_pictures_lose_their_clear_edges_and_say_where_they_were()
    {
        var dir = Fixtures.NewDirectory();
        var files = new List<string>();
        for (int i = 0; i < 6; i++)
            files.Add(Picture(dir, $"coin_{i + 1:00}", 40, 40, Colours[i], (5 + i, 20 - i, 10 + i, 6 + i)));
        var result = await SpriteSheets.MakeAsync(files, Path.Combine(dir, "coins.png"), new SpriteSheetOptions(SpriteLayout.Packed, Padding: 2));
        var (root, sheet) = Read(result);
        using (sheet)
        {
            var frames = root.GetProperty("frames");
            var boxes = new List<(int X, int Y, int W, int H)>();
            for (int i = 0; i < 6; i++)
            {
                var f = frames.GetProperty($"coin_{i + 1:00}");
                var frame = Box(f, "frame");
                Assert.Equal((10 + i, 6 + i), (frame.W, frame.H));
                Assert.True(f.GetProperty("trimmed").GetBoolean());
                Assert.Equal((5 + i, 20 - i, 10 + i, 6 + i), Box(f, "spriteSourceSize"));
                Assert.Equal(40, f.GetProperty("sourceSize").GetProperty("w").GetInt32());
                Fixtures.AssertColor(Colours[i], Fixtures.PixelAt(sheet, frame.X, frame.Y), 0, $"coin {i}");
                Fixtures.AssertColor(Colours[i], Fixtures.PixelAt(sheet, frame.X + frame.W - 1, frame.Y + frame.H - 1), 0, $"coin {i}");
                boxes.Add(frame);
            }
            NoOverlaps(boxes, 2, (int)sheet.Width, (int)sheet.Height);
            // Numbered names make an animation, in their order.
            var coin = root.GetProperty("animations").GetProperty("coin").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Equal(Enumerable.Range(1, 6).Select(i => $"coin_{i:00}"), coin);
            // Far smaller than six 40 × 40 pictures.
            Assert.True(sheet.Width * sheet.Height < 6 * 40 * 40 / 2, $"{sheet.Width} × {sheet.Height}");
        }
    }

    [Fact]
    public async Task Many_sizes_pack_closely_without_overlapping()
    {
        var dir = Fixtures.NewDirectory();
        var random = new Random(7);
        var files = new List<string>();
        long area = 0;
        for (int i = 0; i < 60; i++)
        {
            int w = random.Next(4, 60), h = random.Next(4, 60);
            area += (long)w * h;
            files.Add(Picture(dir, $"p{i}", w, h, Colours[i % Colours.Length]));
        }
        var result = await SpriteSheets.MakeAsync(files, Path.Combine(dir, "atlas.png"), new SpriteSheetOptions(SpriteLayout.Packed, Padding: 1));
        NoOverlaps(result.Frames.Select(f => (f.X, f.Y, f.Width, f.Height)).ToList(), 1, result.Width, result.Height);
        double filled = (double)area / (result.Width * result.Height);
        Assert.True(filled > 0.7, $"filled {filled:P0} of {result.Width} × {result.Height}");
    }

    [Fact]
    public async Task Power_of_two_sides_and_a_sheet_too_small_are_both_honoured()
    {
        var dir = Fixtures.NewDirectory();
        var files = Enumerable.Range(0, 3).Select(i => Picture(dir, $"t{i}", 50, 20, Colours[i])).ToList();
        var result = await SpriteSheets.MakeAsync(files, Path.Combine(dir, "pot.png"), new SpriteSheetOptions(SpriteLayout.Packed, PowerOfTwo: true));
        Assert.Equal(result.Width, SpriteSheets.NextPowerOfTwo(result.Width));
        Assert.Equal(result.Height, SpriteSheets.NextPowerOfTwo(result.Height));
        await Assert.ThrowsAsync<SpritesDontFitException>(() => SpriteSheets.MakeAsync(files, Path.Combine(dir, "small.png"), new SpriteSheetOptions(SpriteLayout.Grid, MaxSize: 64)));
        Assert.False(File.Exists(Path.Combine(dir, "small.png")));
    }

    [Fact]
    public async Task Extruded_edges_repeat_the_pictures_own_edge()
    {
        var dir = Fixtures.NewDirectory();
        var files = new[] { Picture(dir, "a", 12, 12, Colours[0]), Picture(dir, "b", 12, 12, Colours[2]) };
        var result = await SpriteSheets.MakeAsync(files, Path.Combine(dir, "ex.png"), new SpriteSheetOptions(SpriteLayout.Packed, Padding: 2, Extrude: true));
        using var sheet = new MagickImage(result.Image);
        foreach (var (f, colour) in result.Frames.Zip(new[] { Colours[0], Colours[2] }))
        {
            Fixtures.AssertColor(colour, Fixtures.PixelAt(sheet, f.X - 1, f.Y - 1), 0, "corner outside");
            Fixtures.AssertColor(colour, Fixtures.PixelAt(sheet, f.X + f.Width, f.Y + 3), 0, "right outside");
            Assert.Equal(255, Fixtures.PixelAt(sheet, f.X + f.Width, f.Y + 3).A);
        }
        NoOverlaps(result.Frames.Select(f => (f.X - 1, f.Y - 1, f.Width + 2, f.Height + 2)).ToList(), 0, result.Width, result.Height);
    }

    [Fact]
    public async Task An_animated_gif_gives_its_frames_with_their_times()
    {
        var dir = Fixtures.NewDirectory();
        var path = Path.Combine(dir, "run.gif");
        using (var gif = new MagickImageCollection())
        {
            uint[] delays = [10, 20, 0, 5];
            for (int i = 0; i < 4; i++)
            {
                var frame = new MagickImage(Colours[i], 16, 16) { AnimationDelay = delays[i] };
                gif.Add(frame);
            }
            gif.Write(path, MagickFormat.Gif);
        }
        Assert.Equal(4, SpriteSheets.FrameCount(path));
        var result = await SpriteSheets.MakeAsync([path], Path.Combine(dir, "run Sprites.png"), new SpriteSheetOptions());
        Assert.Equal(["run_000", "run_001", "run_002", "run_003"], result.Frames.Select(f => f.Name));
        Assert.Equal([100, 200, 100, 50], result.Frames.Select(f => f.DurationMs ?? -1));
        Assert.Equal(result.Frames.Select(f => f.Name), result.Animations["run"]);
        var (root, sheet) = Read(result);
        using (sheet)
        {
            Assert.Equal(200, root.GetProperty("frames").GetProperty("run_001").GetProperty("duration").GetInt32());
            for (int i = 0; i < 4; i++)
                Fixtures.AssertColor(Colours[i], Fixtures.PixelAt(sheet, result.Frames[i].X + 8, result.Frames[i].Y + 8), 2, $"frame {i}");
        }

        // Every second frame: the time of the one left out goes to the one kept.
        var half = await SpriteSheets.MakeAsync([path], Path.Combine(dir, "half.png"), new SpriteSheetOptions(EveryNth: 2));
        Assert.Equal([300, 150], half.Frames.Select(f => f.DurationMs ?? -1));
    }

    [Fact]
    public void Numbered_names_become_animations()
    {
        var animations = SpriteSheets.Numbered(["walk_02", "walk_01", "walk_10", "jump 1", "idle", "hit-3", "hit-4", "7"]);
        Assert.Equal(["walk_01", "walk_02", "walk_10"], animations["walk"]);
        Assert.Equal(["hit-3", "hit-4"], animations["hit"]);
        Assert.False(animations.ContainsKey("jump"));
        Assert.Equal(2, animations.Count);
    }

    [Fact]
    public void A_grid_is_nearest_a_square()
    {
        Assert.Equal(3, SpriteSheets.Columns(9, 10, 10));
        Assert.Equal(8, SpriteSheets.Columns(8, 10, 80));
        Assert.Equal(1, SpriteSheets.Columns(1, 10, 10));
    }

    private static void NoOverlaps(IReadOnlyList<(int X, int Y, int W, int H)> boxes, int pad, int width, int height)
    {
        foreach (var b in boxes)
            Assert.True(b.X >= pad && b.Y >= pad && b.X + b.W <= width - pad && b.Y + b.H <= height - pad, $"{b} outside {width} × {height}");
        for (int i = 0; i < boxes.Count; i++)
            for (int j = i + 1; j < boxes.Count; j++)
            {
                var (a, b) = (boxes[i], boxes[j]);
                bool apart = a.X + a.W + pad <= b.X || b.X + b.W + pad <= a.X || a.Y + a.H + pad <= b.Y || b.Y + b.H + pad <= a.Y;
                Assert.True(apart, $"{a} and {b} closer than {pad}");
            }
    }
}
