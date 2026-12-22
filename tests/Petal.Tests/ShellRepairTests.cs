using System.Drawing;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Text;
using Petal.Shell;

namespace Petal.Tests;

/// <summary>
/// Damaged or hostile files can't hang or crash File Explorer's thumbnail and preview processes, and the preview pane
/// shows pages sharp and in order.
/// </summary>
public sealed class ShellRepairTests
{
    /// <summary>What a reader gives, which it must give quickly: a file that loops it for ever fails the test instead of hanging it.</summary>
    private static T Quick<T>(Func<T> read)
    {
        var task = Task.Run(read);
        Assert.True(task.Wait(TimeSpan.FromSeconds(10)), "The reader didn't finish");
        return task.Result;
    }

    private static byte[] Glb(string json, byte[]? bin = null, int? binLength = null)
    {
        var jsonBytes = Encoding.UTF8.GetBytes(json).ToList();
        while (jsonBytes.Count % 4 != 0)
            jsonBytes.Add((byte)' ');
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        bin ??= [];
        w.Write(0x46546C67u); w.Write(2u); w.Write((uint)(12 + 8 + jsonBytes.Count + 8 + bin.Length));
        w.Write((uint)jsonBytes.Count); w.Write(0x4E4F534Au); w.Write(jsonBytes.ToArray());
        w.Write(binLength ?? bin.Length); w.Write(0x004E4942u); w.Write(bin);
        return stream.ToArray();
    }

    /// <summary>A sound model of many triangles, as text: slow to read on purpose.</summary>
    private static byte[] BigObj(int triangles)
    {
        var sb = new StringBuilder("# many triangles\n");
        for (int i = 0; i < triangles; i++)
            sb.Append(FormattableString.Invariant($"v {i} 0 0\nv {i} 1 0\nv {i} 0 1\nf {3 * i + 1} {3 * i + 2} {3 * i + 3}\n"));
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    [Fact]
    public void A_file_slower_than_the_time_given_stops_and_gives_its_icon()
    {
        var model = BigObj(20_000);
        // Without a time limit (DropWheel's own previews) it is read whole.
        Assert.Equal(20_000, Quick(() => Mesh.Read(model))!.TriangleCount);
        // Past the time Explorer's thumbnail is given, the reading stops at once.
        Assert.Throws<TimeoutException>(() =>
        {
            using var _ = Budget.Start(TimeSpan.Zero);
            Mesh.Read(model);
        });
        // The limit ends with its scope; a longer one inside a shorter one doesn't lengthen it.
        Assert.NotNull(Mesh.Read(model));
        Assert.Throws<TimeoutException>(() =>
        {
            using var outer = Budget.Start(TimeSpan.Zero);
            using var inner = Budget.Start(TimeSpan.FromMinutes(1));
            Mesh.Read(model);
        });
        Assert.NotNull(Mesh.Read(model));
    }

    [Fact]
    public void The_preview_pane_shows_nothing_for_a_file_slower_than_its_time()
    {
        var handler = new PreviewHandler();
        handler.InitializeWith(BigObj(20_000));
        using (var drawn = handler.Snapshot(200, 150))
            Assert.True(Coloured(drawn) > 0, "The model is drawn in time");
        var slow = new PreviewHandler();
        slow.InitializeWith(BigObj(20_000));
        using (Budget.Start(TimeSpan.Zero))
        using (var nothing = slow.Snapshot(200, 150))
            Assert.Equal(0, Coloured(nothing));
    }

    /// <summary>How many pixels are neither white nor grey: the model's shading.</summary>
    private static int Coloured(Bitmap picture)
    {
        int n = 0;
        for (int y = 0; y < picture.Height; y += 2)
            for (int x = 0; x < picture.Width; x += 2)
            {
                var c = picture.GetPixel(x, y);
                if (Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B)) > 24)
                    n++;
            }
        return n;
    }

    [Fact]
    public void A_GLB_chunk_of_negative_length_ends_the_reading()
    {
        Assert.Null(Quick(() => Mesh.Read(Glb("{}", binLength: -8))));
    }

    [Fact]
    public void A_GLB_whose_nodes_repeat_their_children_is_read_quickly()
    {
        var nodes = string.Join(",", Enumerable.Range(0, 64).Select(i => i < 63 ? $"{{\"children\":[{i + 1},{i + 1}]}}" : "{}"));
        var json = $"{{\"scene\":0,\"scenes\":[{{\"nodes\":[0]}}],\"nodes\":[{nodes}],\"meshes\":[]}}";
        Assert.Null(Quick(() => Mesh.Read(Glb(json, new byte[4]))));
    }

    [Fact]
    public void A_GLB_of_endlessly_nested_lists_gives_nothing_instead_of_ending_the_process()
    {
        Assert.Null(Quick(() => Mesh.Read(Glb(new string('[', 200_000), new byte[4]))));
    }

    [Fact]
    public void A_GLB_with_compressed_or_quantized_corners_gives_no_picture_rather_than_a_wrong_one()
    {
        // Draco: the positions' accessor has no view of its own.
        var json = "{\"meshes\":[{\"primitives\":[{\"attributes\":{\"POSITION\":0}}]}],\"accessors\":[{\"componentType\":5126,\"count\":3,\"type\":\"VEC3\"}],"
            + "\"bufferViews\":[{\"buffer\":0,\"byteOffset\":0,\"byteLength\":36}]}";
        Assert.Null(Quick(() => Mesh.Read(Glb(json, new byte[36]))));
        var quantized = json.Replace("{\"componentType\":5126", "{\"bufferView\":0,\"componentType\":5123");
        Assert.Null(Quick(() => Mesh.Read(Glb(quantized, new byte[36]))));
    }

    [Fact]
    public void A_PLY_of_huge_empty_elements_is_refused_at_once()
    {
        var header = new StringBuilder("ply\nformat ascii 1.0\n");
        for (int i = 0; i < 2000; i++)
            header.Append("element x").Append(i).Append(" 2147483647\n");
        header.Append("end_header\n");
        Assert.Null(Quick(() => Mesh.Read(Encoding.ASCII.GetBytes(header.ToString()))));
        // A list that says it is longer than the file.
        var lying = "ply\nformat binary_little_endian 1.0\nelement face 1\nproperty list int int vertex_indices\nend_header\n";
        Assert.Null(Quick(() => Mesh.Read([.. Encoding.ASCII.GetBytes(lying), 0xFF, 0xFF, 0xFF, 0x7F])));
    }

    [Fact]
    public void A_PLY_with_texture_places_on_its_faces_is_drawn()
    {
        var ply = "ply\nformat ascii 1.0\nelement vertex 4\nproperty float x\nproperty float y\nproperty float z\n"
            + "element face 2\nproperty list uchar int vertex_indices\nproperty list uchar float texcoord\nend_header\n"
            + "0 0 0\n1 0 0\n1 1 0\n0 1 1\n"
            + "3 0 1 2 6 0.1 0.2 0.53 0.4 0.5 0.6\n3 0 2 3 6 0.1 0.2 0.3 0.4 0.5 0.6\n";
        var mesh = Mesh.Read(Encoding.ASCII.GetBytes(ply));
        Assert.NotNull(mesh);
        Assert.Equal(2, mesh!.TriangleCount);
    }

    [Fact]
    public void A_large_document_whose_block_length_points_back_doesnt_loop()
    {
        using var stream = new MemoryStream();
        void Big16(int v) { stream.WriteByte((byte)(v >> 8)); stream.WriteByte((byte)v); }
        void Big32(long v) { for (int k = 24; k >= 0; k -= 8) stream.WriteByte((byte)(v >> k)); }
        void Big64(long v) { Big32(v >> 32); Big32(v & 0xFFFFFFFF); }
        stream.Write("8BPS"u8);
        Big16(2);
        stream.Write(new byte[20]);
        Big32(0); // colour mode data
        Big32(0); // image resources
        Big64(1000); // layer and mask information
        Big64(900); // layer information
        Big16(1); // one layer
        stream.Write(new byte[16]); // its rectangle
        Big16(0); // no channels
        stream.Write("8BIMnorm"u8);
        stream.Write(new byte[4]); // opacity, clipping, flags, filler
        Big32(100); // extra data
        Big32(0); // mask data
        Big32(0); // blending ranges
        stream.Write(new byte[4]); // an empty name, padded
        stream.Write("8BIMLMsk"u8);
        Big64(-16); // back to its own start
        stream.Write(new byte[200]);
        var layers = Quick(() => PsdLayers.Read(new MemoryStream(stream.ToArray())));
        Assert.Single(layers);
    }

    private static byte[] Zip(params (string Name, byte[] Bytes)[] entries)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, bytes) in entries)
            {
                using var e = zip.CreateEntry(name).Open();
                e.Write(bytes);
            }
        return stream.ToArray();
    }

    private static byte[] Png(int w, int h)
    {
        using var bitmap = new Bitmap(w, h);
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    [Fact]
    public void A_comics_chapters_come_in_order_and_arabic_numbers_are_read()
    {
        var page = Png(10, 15);
        var bytes = Zip(("ch2/01.png", page), ("ch1/02.png", page), ("ch1/01.png", page), ("ch2/02.png", page), ("ch1/10.png", page));
        Assert.Equal(["ch1/01.png", "ch1/02.png", "ch1/10.png", "ch2/01.png", "ch2/02.png"], PreviewSurface.Comic(bytes));
        var arabic = Zip(("٢.png", page), ("١.png", page), ("١٠.png", page));
        Assert.Equal(["١.png", "٢.png", "١٠.png"], PreviewSurface.Comic(arabic));
    }

    [Fact]
    public void A_picture_that_unpacks_past_its_limit_is_not_read()
    {
        var bytes = new byte[5000];
        Assert.Null(Previews.ReadAtMost(new MemoryStream(bytes), 4999));
        Assert.Equal(5000, Previews.ReadAtMost(new MemoryStream(bytes), 5000)!.Length);
    }

    [Fact]
    public async Task Quick_Look_reads_a_text_in_its_own_encoding()
    {
        var path = Path.Combine(Path.GetTempPath(), "petal-quicklook-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            // UTF-16 without a byte order mark, as some Windows tools save.
            File.WriteAllBytes(path, Encoding.Unicode.GetBytes("مرحبا بالعالم\nHello world, a line long enough to tell."));
            Assert.StartsWith("مرحبا بالعالم", await Petal.App.Shell.QuickLookWindow.ReadTextAsync(path, CancellationToken.None));
            // UTF-8 cut in the middle of a letter at the quarter megabyte is still UTF-8.
            var arabic = "x" + string.Concat(Enumerable.Repeat("ب", 200_000));
            File.WriteAllBytes(path, Encoding.UTF8.GetBytes(arabic));
            var text = await Petal.App.Shell.QuickLookWindow.ReadTextAsync(path, CancellationToken.None);
            Assert.StartsWith("xببب", text);
            Assert.DoesNotContain('\uFFFD', text);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_pdf_page_in_the_preview_pane_is_drawn_as_wide_as_the_pane()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "testdata")))
            dir = dir.Parent;
        var bytes = File.ReadAllBytes(Path.Combine(dir!.FullName, "testdata", "album.pdf"));
        using var page = PdfPages.RenderWide(bytes, 0, 600);
        Assert.NotNull(page);
        Assert.Equal(600, page!.Width);
        using var tall = new Bitmap(100, 5000);
        using var fitted = EmbeddedPreview.FitWidth(new Bitmap(tall), 50);
        Assert.Equal(50, fitted.Width);
        Assert.Equal(2500, fitted.Height);
    }
}
