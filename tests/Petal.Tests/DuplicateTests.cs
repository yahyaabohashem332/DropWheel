using System.Diagnostics;
using ImageMagick;
using Petal.App.Util;
using Petal.Recipes;
using Xunit.Abstractions;

namespace Petal.Tests;

public sealed class DuplicateTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-duplicates-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Photo(string name, string seed, uint width = 1600, uint height = 1200, string? format = null)
    {
        var path = Path.Combine(_dir, name);
        using var image = new MagickImage($"plasma:{seed}", width, height);
        image.Settings.SetDefine("plasma:seed", "1");
        image.Write(path, format is null ? MagickFormat.Unknown : Enum.Parse<MagickFormat>(format, true));
        return path;
    }

    private string Video(string name, string size, int crf)
    {
        var path = Path.Combine(_dir, name);
        var ffmpeg = Petal.Core.Util.ToolLocator.Ffmpeg ?? throw new InvalidOperationException("ffmpeg");
        using var process = Process.Start(new ProcessStartInfo(ffmpeg, ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=duration=4:size=640x360:rate=25",
            "-vf", $"scale={size}", "-c:v", "h264_mf", "-rate_control", "quality", "-quality", Math.Clamp(100 - 2 * crf, 1, 100).ToString(), "-pix_fmt", "nv12", "-y", path]) { CreateNoWindow = true })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return path;
    }

    [Fact]
    public async Task Identical_files_and_near_copies_are_grouped()
    {
        var original = Photo("beach.jpg", "red-blue");
        File.Copy(original, Path.Combine(_dir, "beach copy.jpg"));
        using (var small = new MagickImage(original))
        {
            small.Resize(800, 600);
            small.Quality = 70;
            small.Write(Path.Combine(_dir, "beach small.jpg"));
            small.Write(Path.Combine(_dir, "beach.png"));
        }
        Photo("forest.jpg", "green-yellow");
        Directory.CreateDirectory(Path.Combine(_dir, "notes"));
        File.WriteAllText(Path.Combine(_dir, "notes", "list.txt"), "Apples, bread and milk.");
        File.WriteAllText(Path.Combine(_dir, "list.txt"), "Apples, bread and milk.");
        File.WriteAllText(Path.Combine(_dir, "other.txt"), "Something else entirely.");
        Video("clip.mp4", "640:360", 20);
        Video("clip small.mp4", "320:180", 32);

        var groups = await DuplicateFinder.FindAsync([_dir]);
        foreach (var g in groups)
            output.WriteLine($"{g.Kind}: {string.Join(", ", g.Files.Select(f => Path.GetFileName(f.Path)))}");

        string Names(DuplicateGroup g) => string.Join("|", g.Files.Select(f => Path.GetFileName(f.Path)).Order());
        Assert.Equal("list.txt|list.txt", Assert.Single(groups.Where(g => g.Kind == DuplicateKind.Identical).Select(Names)));
        // Both of two identical photos are in the one set of near copies: a file in two sets could be kept in one and
        // removed by the other.
        var photos = Assert.Single(groups, g => g.Kind == DuplicateKind.SimilarPhotos);
        Assert.Equal(4, photos.Files.Count);
        Assert.All(groups.SelectMany(g => g.Files).GroupBy(f => f.Path), g => Assert.Single(g));
        Assert.Contains(photos.Files, f => f.Path.EndsWith("beach small.jpg"));
        Assert.Contains(photos.Files, f => f.Path.EndsWith("beach.png"));
        Assert.DoesNotContain(groups.SelectMany(g => g.Files), f => f.Path.EndsWith("forest.jpg") || f.Path.EndsWith("other.txt"));
        // The full-size photo is the one to keep.
        Assert.Equal((1600, 1200), (DuplicateFinder.Keeper(photos).Width, DuplicateFinder.Keeper(photos).Height));
        var videos = Assert.Single(groups, g => g.Kind == DuplicateKind.SimilarVideos);
        Assert.Equal("clip small.mp4|clip.mp4", Names(videos));
        Assert.EndsWith("clip.mp4", DuplicateFinder.Keeper(videos).Path);

        // Without the near-copy searches only identical files remain.
        var exact = await DuplicateFinder.FindAsync([_dir], new DuplicateOptions { SimilarPhotos = false, SimilarVideos = false });
        Assert.All(exact, g => Assert.Equal(DuplicateKind.Identical, g.Kind));
        Assert.Equal(2, exact.Count);
    }

    [Fact]
    public async Task Plain_pictures_and_white_icons_arent_near_copies()
    {
        foreach (var (name, colour) in new[] { ("red.png", "#D03020"), ("blue.png", "#2040D0"), ("white.png", "#FFFFFF"), ("page.png", "#FEFEFE") })
        {
            using var image = new MagickImage(new MagickColor(colour), 400, 300);
            image.Write(Path.Combine(_dir, name));
        }
        // Three different icons, white on nothing.
        var shapes = new ImageMagick.Drawing.IDrawable[]
        {
            new ImageMagick.Drawing.DrawableCircle(100, 100, 100, 30), new ImageMagick.Drawing.DrawableRectangle(20, 80, 180, 120), new ImageMagick.Drawing.DrawableRectangle(85, 10, 115, 190),
        };
        for (int i = 0; i < shapes.Length; i++)
        {
            using var icon = new MagickImage(MagickColors.Transparent, 200, 200);
            icon.Draw(new ImageMagick.Drawing.DrawableFillColor(MagickColors.White), shapes[i]);
            icon.Write(Path.Combine(_dir, $"icon {i}.png"));
            // And a smaller copy of the first, which is one.
            if (i == 0)
            {
                icon.Resize(120, 120);
                icon.Write(Path.Combine(_dir, "icon 0 small.png"));
            }
        }
        var groups = await DuplicateFinder.FindAsync([_dir]);
        foreach (var g in groups)
            output.WriteLine($"{g.Kind}: {string.Join(", ", g.Files.Select(f => Path.GetFileName(f.Path)))}");
        Assert.Equal(["icon 0 small.png", "icon 0.png"], Assert.Single(groups).Files.Select(f => Path.GetFileName(f.Path)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Each_near_copy_is_like_the_one_that_is_kept()
    {
        // 0 is like 1 and 1 like 2, but 0 isn't like 2: removing 2 for 0 would lose it.
        Assert.Equal([0, 1], Assert.Single(DuplicateFinder.Sets([(0, 1), (1, 2)], i => (10 - i, 0))));
        Assert.Equal([1, 0, 2], Assert.Single(DuplicateFinder.Sets([(0, 1), (1, 2)], i => (i == 1 ? 5 : 1, 0))));
    }

    [Fact]
    public async Task Files_only_in_the_cloud_are_left_out()
    {
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "The same words.");
        File.WriteAllText(Path.Combine(_dir, "b.txt"), "The same words.");
        // One of the marks of a file that isn't here, and the one any program may set.
        File.SetAttributes(Path.Combine(_dir, "b.txt"), FileAttributes.Offline);
        Assert.Empty(await DuplicateFinder.FindAsync([_dir]));
        File.SetAttributes(Path.Combine(_dir, "b.txt"), FileAttributes.Normal);
        Assert.Single(await DuplicateFinder.FindAsync([_dir]));
    }

    [Fact]
    public void Recycled_files_come_back_from_the_recycle_bin()
    {
        var path = Path.Combine(_dir, $"recycle me {Guid.NewGuid():N}.txt");
        File.WriteAllText(path, "Kept safe in the Recycle Bin.");

        RecycleBin.Send(path);
        Assert.False(File.Exists(path));

        var restored = RecycleBin.Restore([path]);
        Assert.Equal([path], restored);
        Assert.Equal("Kept safe in the Recycle Bin.", File.ReadAllText(path));
        // Nothing left to restore the second time.
        Assert.Empty(RecycleBin.Restore([path]));
    }
}
