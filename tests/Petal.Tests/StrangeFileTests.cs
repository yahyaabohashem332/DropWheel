using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Petal.Engines.Files;
using Petal.Engines.Files.Design;
using Petal.Engines.Files.Metadata;
using Petal.Engines.Files.Models;

namespace Petal.Tests;

/// <summary>Files made by other programs, or by someone meaning harm: read as far as they can be, refused when they can't, and never reaching out.</summary>
public sealed class StrangeFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-strange-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void A_path_to_another_computer_or_outside_the_folder_is_not_followed()
    {
        Assert.True(LinkedPaths.IsRemote(@"\\203.0.113.5\x\a.png"));
        Assert.True(LinkedPaths.IsRemote("//203.0.113.5/x/a.png"));
        Assert.True(LinkedPaths.IsRemote(@"\\?\UNC\host\share\a.png"));
        Assert.False(LinkedPaths.IsRemote(@"\\?\C:\work\a.png"));
        Assert.False(LinkedPaths.IsRemote(@"C:\work\a.png"));
        Assert.Equal("host", LinkedPaths.Host(@"\\?\UNC\host\share\a.png"));
        Assert.Null(LinkedPaths.Host(@"C:\work\a.png"));

        Assert.Equal(Path.Combine(_dir, "maps", "wood.png"), LinkedPaths.Inside(_dir, "maps/wood.png"));
        Assert.Equal(Path.Combine(_dir, "a.png"), LinkedPaths.Inside(_dir, @"\\203.0.113.5\x\a.png"));
        Assert.Equal(Path.Combine(_dir, "private.png"), LinkedPaths.Inside(_dir, @"C:\Users\someone\private.png"));
        Assert.Null(LinkedPaths.Inside(_dir, @"..\..\private.png"));
    }

    [Fact]
    public void An_obj_takes_no_picture_from_elsewhere_on_the_pc_and_joins_long_lines()
    {
        // A picture beside the folder, named by its full path: it must not go into what is made from the model.
        var outside = Directory.CreateDirectory(Path.Combine(_dir, "elsewhere")).FullName;
        var secret = Path.Combine(outside, "private.png");
        File.WriteAllBytes(secret, [0x89, (byte)'P', (byte)'N', (byte)'G']);
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "model")).FullName;
        File.WriteAllText(Path.Combine(folder, "box.mtl"), $"newmtl skin\nKd 1 0 0\nmap_Kd {secret}\n");
        var obj = Path.Combine(folder, "box.obj");
        File.WriteAllText(obj, "mtllib box.mtl\nmtllib ../elsewhere/other.mtl\nv 0 0 0\nv 1 0 0\nv 1 1 0\nv 0 1 0\nusemtl skin\nf 1 2 \\\n 3 4\n");
        var model = Obj.Read(obj);
        Assert.Equal(2, model.Triangles.Count);
        Assert.Contains(model.Materials, m => m.Name == "skin");
        Assert.All(model.Materials, m => Assert.Null(m.Texture));
    }

    [Fact]
    public void A_binary_stl_with_a_few_bytes_after_it_is_read()
    {
        var bytes = new byte[84 + 50 + 7];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80), 1);
        void Corner(int k, float x, float y)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(84 + 12 + 12 * k), x);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(84 + 12 + 12 * k + 4), y);
        }
        Corner(0, 0, 0);
        Corner(1, 10, 0);
        Corner(2, 0, 10);
        "a note"u8.CopyTo(bytes.AsSpan(134));
        var path = Path.Combine(_dir, "padded.stl");
        File.WriteAllBytes(path, bytes);
        Assert.Single(Stl.Read(path).Triangles);
    }

    [Fact]
    public void A_ply_that_claims_billions_is_refused_without_taking_the_memory()
    {
        var huge = Path.Combine(_dir, "huge.ply");
        File.WriteAllText(huge, "ply\nformat binary_little_endian 1.0\nelement vertex 2000000000\nproperty float x\nproperty float y\nproperty float z\nproperty float nx\nproperty float ny\nproperty float nz\nend_header\n");
        Assert.Throws<InvalidDataException>(() => Ply.Read(huge));

        var list = Path.Combine(_dir, "list.ply");
        File.WriteAllBytes(list, [.. "ply\nformat binary_little_endian 1.0\nelement vertex 3\nproperty float x\nproperty float y\nproperty float z\nelement face 1\nproperty list int int vertex_indices\nend_header\n"u8, .. new byte[36], 0xFF, 0xFF, 0xFF, 0x7F]);
        Assert.Throws<InvalidDataException>(() => Ply.Read(list));

        var negative = Path.Combine(_dir, "negative.ply");
        File.WriteAllText(negative, "ply\nformat ascii 1.0\nelement vertex -5\nproperty float x\nend_header\n");
        Assert.Throws<InvalidDataException>(() => Ply.Read(negative));
    }

    [Fact]
    public void A_3mf_whose_components_double_at_each_level_is_refused()
    {
        var objects = new StringBuilder("""<object id="1" type="model"><mesh><vertices><vertex x="0" y="0" z="0"/><vertex x="1" y="0" z="0"/><vertex x="0" y="1" z="0"/></vertices><triangles><triangle v1="0" v2="1" v3="2"/></triangles></mesh></object>""");
        for (var id = 2; id <= 30; id++)
            objects.Append($"""<object id="{id}" type="model"><components><component objectid="{id - 1}"/><component objectid="{id - 1}"/></components></object>""");
        var path = Path.Combine(_dir, "bomb.3mf");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            void Text(string name, string content)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open());
                w.Write(content);
            }
            Text("_rels/.rels", """<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Target="/3D/3dmodel.model" Id="rel-1" Type="http://schemas.microsoft.com/3dmanufacturing/2013/01/3dmodel"/></Relationships>""");
            Text("3D/3dmodel.model", $"""<?xml version="1.0" encoding="UTF-8"?><model unit="millimeter" xmlns="http://schemas.microsoft.com/3dmanufacturing/core/2015/02"><resources>{objects}</resources><build><item objectid="30"/></build></model>""");
        }
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Assert.Throws<InvalidDataException>(() => ThreeMf.Read(path, cancel.Token));
    }

    [Fact]
    public void Lists_nested_without_end_are_refused_not_followed()
    {
        const int Levels = 20_000;
        var data = new byte[12 * Levels];
        for (var level = 0; level < Levels; level++)
        {
            var at = 12 * level;
            Encoding.ASCII.GetBytes(level == 0 ? "RIFX" : "LIST").CopyTo(data, at);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(at + 4), (uint)(data.Length - at - 8));
            Encoding.ASCII.GetBytes("Egg!").CopyTo(data, at + 8);
        }
        Assert.Throws<InvalidDataException>(() => Rifx.Parse(data));
    }

    [Fact]
    public void A_checksum_list_gives_the_line_of_the_file_itself()
    {
        var mine = new string('a', 64);
        var theirs = new string('b', 64);
        var list = $"{theirs}  mysetup.exe\n{theirs}  setup.exe.sig\n{mine}  setup.exe\n";
        Assert.Equal(mine, FileChecksum.Find(list, "setup.exe")?.Hex);
        Assert.Equal(mine, FileChecksum.Find($"SHA256 (setup.exe) = {mine}", "setup.exe")?.Hex);
        Assert.Equal(mine, FileChecksum.Find($"{mine} *dist/setup.exe", "setup.exe")?.Hex);
        Assert.Null(FileChecksum.Find($"{theirs}  mysetup.exe\n{theirs}  other.zip", "setup.exe"));
    }

    [Fact]
    public void A_collected_premiere_project_keeps_dollar_signs_in_its_paths()
    {
        var project = Path.Combine(_dir, "edit.prproj");
        File.WriteAllText(project, @"<Project><Media><FilePath>C:\old\$0 budget.mp4</FilePath><RelativePath>..\old\$0 budget.mp4</RelativePath></Media></Project>");
        var collected = Directory.CreateDirectory(Path.Combine(_dir, "collected")).FullName;
        var target = Path.Combine(collected, "Media", "$0 budget.mp4");
        var output = Path.Combine(collected, "edit.prproj");
        Assert.True(ProjectCollector.RelinkPremiere(project, output, new Dictionary<string, string> { [@"C:\old\$0 budget.mp4"] = target }));
        var xml = DesignDocuments.PremiereXml(output);
        Assert.Contains(@"<RelativePath>Media\$0 budget.mp4</RelativePath>", xml);
        Assert.Contains($"<FilePath>{target}</FilePath>", xml);
    }

    [Fact]
    public void A_project_on_this_pc_does_not_open_media_on_another_computer()
    {
        // Nothing answers at this address (it is kept for examples); the point is that no attempt is made, so it returns at once.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(ProjectCollector.Resolve(@"\\203.0.113.5\share\clip.mp4", _dir));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{watch.Elapsed}");
        File.WriteAllText(Path.Combine(_dir, "clip.mp4"), "");
        Assert.Equal(Path.Combine(_dir, "clip.mp4"), ProjectCollector.Resolve(@"\\203.0.113.5\share\clip.mp4", _dir));
    }

    [Fact]
    public void A_long_xmp_packet_is_read_whole()
    {
        var path = Path.Combine(_dir, "layout.indd");
        var packet = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
                     "<rdf:Description xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\"><xmp:CreatorTool>Layout Tool 9</xmp:CreatorTool></rdf:Description>" +
                     "</rdf:RDF>" + new string(' ', 200_000) + "</x:xmpmeta>";
        File.WriteAllBytes(path, [.. new byte[1000], .. Encoding.UTF8.GetBytes(packet), .. new byte[1000]]);
        Assert.Equal("Layout Tool 9", XmpPacket.Read(path)?.CreatorTool);
    }
}
