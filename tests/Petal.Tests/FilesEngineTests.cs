using System.IO.Compression;
using Petal.Core.Formats;
using Petal.Core.Jobs;
using Petal.Engines.Files.Archives;
using Petal.Engines.Files.Subtitles;
using F = Petal.Core.Formats.Formats;

namespace Petal.Tests;

public class ArchiveTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-archive-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string MakeZip(string name, params (string Path, string Content)[] files)
    {
        var path = Path.Combine(_dir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (p, content) in files)
        {
            using var w = new StreamWriter(zip.CreateEntry(p).Open());
            w.Write(content);
        }
        return path;
    }

    [Fact]
    public async Task A_zip_never_writes_over_a_file_that_appeared_while_it_was_made()
    {
        var photo = Path.Combine(_dir, "photo.txt");
        File.WriteAllText(photo, "words");
        var output = Path.Combine(_dir, "Photos.zip");
        File.WriteAllText(output, "someone else's file");
        var made = await ZipCreator.CreateAsync([photo], output);
        Assert.Equal(Path.Combine(_dir, "Photos 2.zip"), made);
        Assert.Equal("someone else's file", File.ReadAllText(output));
        using var zip = ZipFile.OpenRead(made);
        Assert.Equal("photo.txt", Assert.Single(zip.Entries).FullName);
    }

    [Theory]
    [InlineData("tar")]
    [InlineData("tgz")]
    public async Task Zip_round_trips_through_other_formats(string targetId)
    {
        var zip = MakeZip("project.zip", ("readme.txt", "hello"), ("src/main.c", "int main(){}"), ("src/lib/util.h", "#pragma once"));
        var target = F.FromId(targetId)!;
        var converter = new ArchiveConverter();
        var packed = OutputNaming.ForConversion(zip, target);
        await converter.ConvertAsync(new ConversionJob(zip, F.Zip, target, packed, ConversionSettings.Default), null, default);
        Assert.True(File.Exists(packed));

        var back = Path.Combine(_dir, "back.zip");
        await converter.ConvertAsync(new ConversionJob(packed, target, F.Zip, back, ConversionSettings.Default), null, default);
        using var archive = ZipFile.OpenRead(back);
        var names = archive.Entries.Select(e => e.FullName).Where(n => !n.EndsWith('/')).Order().ToList();
        Assert.Equal(["readme.txt", "src/lib/util.h", "src/main.c"], names);
        using var reader = new StreamReader(archive.GetEntry("src/main.c")!.Open());
        Assert.Equal("int main(){}", reader.ReadToEnd());
    }

    [Fact]
    public async Task Extract_flattens_a_single_top_level_folder()
    {
        var zip = MakeZip("site.zip", ("site/index.html", "<h1>hi</h1>"), ("site/css/app.css", "body{}"));
        var result = await ArchiveExtractor.ExtractAsync(zip, null, default);
        Assert.Equal(Path.Combine(_dir, "site"), result);
        Assert.True(File.Exists(Path.Combine(result, "css", "app.css")));
    }

    [Fact]
    public async Task Extract_uses_the_archive_name_for_loose_files()
    {
        var zip = MakeZip("photos.zip", ("a.txt", "a"), ("b.txt", "b"));
        var result = await ArchiveExtractor.ExtractAsync(zip, null, default);
        Assert.Equal(Path.Combine(_dir, "photos"), result);
        Assert.Equal(2, Directory.GetFiles(result).Length);
    }

    /// <summary>Files with text and with every byte value, in a folder and at the top.</summary>
    private static readonly (string Name, byte[] Data)[] Packed =
    [
        ("docs/readme.txt", System.Text.Encoding.UTF8.GetBytes("Petal archive, مرحبا")),
        ("docs/binary.bin", [.. Enumerable.Range(0, 256).Select(i => (byte)i)]),
        ("notes.txt", System.Text.Encoding.UTF8.GetBytes("Loose file at the top.")),
    ];

    // RAR archives WinRAR makes by default are not solid, which SharpCompress won't read in one pass.
    [Theory]
    [InlineData("rar")]
    [InlineData("7z")]
    public async Task Rar_and_7z_become_zip_with_every_file_whole(string fromId)
    {
        var from = F.FromId(fromId)!;
        var path = Path.Combine(_dir, "packed." + fromId);
        File.WriteAllBytes(path, fromId == "rar" ? Petal.Engines.Documents.Tests.BookSamples.Rar4(Packed) : Petal.Engines.Documents.Tests.BookSamples.SevenZip(Packed));
        var zip = OutputNaming.ForConversion(path, F.Zip);
        await new ArchiveConverter().ConvertAsync(new ConversionJob(path, from, F.Zip, zip, ConversionSettings.Default), null, default);
        using var archive = ZipFile.OpenRead(zip);
        Assert.Equal(Packed.Select(p => p.Name).Order(), archive.Entries.Where(e => !e.FullName.EndsWith('/')).Select(e => e.FullName).Order());
        foreach (var (name, data) in Packed)
        {
            using var stream = archive.GetEntry(name)!.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            Assert.Equal(data, copy.ToArray());
        }
    }

    [Fact]
    public async Task A_rar_is_extracted_into_its_folder()
    {
        var path = Path.Combine(_dir, "backup.rar");
        File.WriteAllBytes(path, Petal.Engines.Documents.Tests.BookSamples.Rar4(Packed));
        var result = await ArchiveExtractor.ExtractAsync(path, null, default);
        Assert.Equal(Path.Combine(_dir, "backup"), result);
        foreach (var (name, data) in Packed)
            Assert.Equal(data, File.ReadAllBytes(Path.Combine(result, name.Replace('/', Path.DirectorySeparatorChar))));
    }

    /// <summary>Files in folders, with a name in Arabic, words and every byte value, and an empty file.</summary>
    private static readonly (string Name, byte[] Data)[] Mixed =
    [
        ("project/readme.txt", System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Petal archive line. ", 4000)))),
        ("project/data/binary.bin", [.. Enumerable.Range(0, 70000).Select(i => (byte)(i * 7 + i / 256))]),
        ("project/docs/مرحبا.txt", System.Text.Encoding.UTF8.GetBytes("مرحبا بالعالم")),
        ("project/empty.txt", []),
    ];

    private string MixedZip(string name, bool arabic = true)
    {
        var path = Path.Combine(_dir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entry, data) in Mixed.Where(m => arabic || m.Name.All(c => c < 128)))
        {
            using var s = zip.CreateEntry(entry).Open();
            s.Write(data);
        }
        zip.CreateEntry("project/nothing yet/");
        return path;
    }

    private static Dictionary<string, byte[]> Files(string zip)
    {
        using var archive = ZipFile.OpenRead(zip);
        return archive.Entries.Where(e => !e.FullName.EndsWith('/')).ToDictionary(e => e.FullName, e =>
        {
            using var s = e.Open();
            using var copy = new MemoryStream();
            s.CopyTo(copy);
            return copy.ToArray();
        });
    }

    // 1.24: 7Z, TAR.XZ and TAR.BZ2 written, and ISO and CAB made from a ZIP; each read back as written.
    [Theory]
    [InlineData("7z")]
    [InlineData("txz")]
    [InlineData("tbz2")]
    [InlineData("iso")]
    [InlineData("cab")]
    public async Task Zip_becomes_each_new_kind_and_back_byte_for_byte(string targetId)
    {
        var zip = MixedZip("mixed.zip");
        var target = F.FromId(targetId)!;
        var converter = new ArchiveConverter();
        Assert.True(ConversionMatrix.CanConvert(F.Zip, target));
        var packed = OutputNaming.ForConversion(zip, target);
        await converter.ConvertAsync(new ConversionJob(zip, F.Zip, target, packed, ConversionSettings.Default), null, default);
        Assert.Equal(target, F.FromPath(packed));

        var back = Path.Combine(_dir, "back-" + targetId + ".zip");
        await converter.ConvertAsync(new ConversionJob(packed, target, F.Zip, back, ConversionSettings.Default), null, default);
        var expected = Files(zip);
        var actual = Files(back);
        Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        foreach (var (name, data) in expected)
            Assert.Equal(data, actual[name]);
    }

    /// <summary>Windows' own tar (libarchive) reads what DropWheel writes, as any other program would.</summary>
    [Theory]
    [InlineData("7z")]
    [InlineData("txz")]
    [InlineData("tbz2")]
    [InlineData("iso")]
    [InlineData("cab")]
    public async Task Windows_tar_reads_what_is_written(string targetId)
    {
        var tar = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tar.exe");
        if (!File.Exists(tar))
            return;
        // Windows' tar.exe can't name files outside the system's code page, so this sample keeps to ASCII.
        var zip = MixedZip("ascii.zip", arabic: false);
        var target = F.FromId(targetId)!;
        var packed = OutputNaming.ForConversion(zip, target);
        await new ArchiveConverter().ConvertAsync(new ConversionJob(zip, F.Zip, target, packed, ConversionSettings.Default), null, default);
        var into = Directory.CreateDirectory(Path.Combine(_dir, "tar-" + targetId)).FullName;
        var result = await Petal.Core.Util.ProcessRunner.RunAsync(tar, ["-x", "-f", Path.GetFileName(packed), "-C", "tar-" + targetId], workingDirectory: _dir);
        // Windows 10's tar (bsdtar 3.8.9) is built without LZMA and says so for any 7z ("tar.exe: LZMA codec is
        // unsupported"): there it can't tell whether the archive is right, as when it isn't installed at all.
        // Windows 11's reads them. Any other refusal still fails.
        if (targetId == "7z" && result.ExitCode != 0 && result.StandardError.Contains("LZMA codec is unsupported", StringComparison.Ordinal))
            return;
        Assert.True(result.ExitCode == 0, result.StandardError);
        foreach (var (name, data) in Mixed.Where(m => m.Name.All(c => c < 128)))
            Assert.Equal(data, File.ReadAllBytes(Path.Combine(into, name.Replace('/', Path.DirectorySeparatorChar))));
    }

    [Fact]
    public async Task A_cabinet_Windows_made_with_LZX_is_read()
    {
        var makecab = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "makecab.exe");
        if (!File.Exists(makecab))
            return;
        var source = Directory.CreateDirectory(Path.Combine(_dir, "cabsource")).FullName;
        var words = string.Concat(Enumerable.Repeat("LZX keeps the history of the whole folder. ", 3000));
        File.WriteAllText(Path.Combine(source, "one.txt"), words);
        File.WriteAllBytes(Path.Combine(source, "two.bin"), [.. Enumerable.Range(0, 100000).Select(i => (byte)(i % 251))]);
        File.WriteAllLines(Path.Combine(_dir, "files.ddf"),
        [
            ".OPTION EXPLICIT", ".Set CabinetNameTemplate=windows.cab", $".Set DiskDirectoryTemplate=\"{_dir}\"", ".Set Cabinet=on",
            ".Set Compress=on", ".Set CompressionType=LZX", ".Set MaxDiskSize=0",
            $"\"{Path.Combine(source, "one.txt")}\" \"text\\one.txt\"", $"\"{Path.Combine(source, "two.bin")}\" \"two.bin\"",
        ]);
        var made = await Petal.Core.Util.ProcessRunner.RunAsync(makecab, ["/F", "files.ddf"], workingDirectory: _dir);
        Assert.Equal(0, made.ExitCode);
        var cab = Path.Combine(_dir, "windows.cab");
        var zip = Path.Combine(_dir, "from-cab.zip");
        await new ArchiveConverter().ConvertAsync(new ConversionJob(cab, F.Cab, F.Zip, zip, ConversionSettings.Default), null, default);
        var files = Files(zip);
        Assert.Equal(["text/one.txt", "two.bin"], files.Keys.Order());
        Assert.Equal(words, System.Text.Encoding.UTF8.GetString(files["text/one.txt"]));
        Assert.Equal(File.ReadAllBytes(Path.Combine(source, "two.bin")), files["two.bin"]);
    }

    [Fact]
    public async Task A_tar_xz_is_extracted_beside_itself()
    {
        var zip = MixedZip("site.zip");
        var txz = Path.Combine(_dir, "site.tar.xz");
        await new ArchiveConverter().ConvertAsync(new ConversionJob(zip, F.Zip, F.Txz, txz, ConversionSettings.Default), null, default);
        var result = await ArchiveExtractor.ExtractAsync(txz, null, default);
        Assert.Equal(Path.Combine(_dir, "project"), result);
        Assert.Equal("مرحبا بالعالم", File.ReadAllText(Path.Combine(result, "docs", "مرحبا.txt")));
        Assert.True(Directory.Exists(Path.Combine(result, "nothing yet")));
    }

    [Fact]
    public void Compressed_tar_names_keep_both_extensions()
    {
        Assert.Equal(F.Txz, F.FromPath(@"C:\a\linux.tar.xz"));
        Assert.Equal(F.Tbz2, F.FromPath(@"C:\a\linux.tar.bz2"));
        Assert.Equal("linux", F.BaseName(@"C:\a\linux.tar.bz2"));
        Assert.Equal("linux", F.BaseName(@"C:\a\linux.tar.xz"));
        Assert.Equal("tar.bz2", OutputNaming.ExtensionOf(@"C:\a\linux.tar.bz2"));
        Assert.EndsWith(".tar.xz", OutputNaming.ForConversion(Path.Combine(Path.GetTempPath(), "linux.zip"), F.Txz), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Extract_ignores_paths_that_escape_the_folder()
    {
        var zip = MakeZip("evil.zip", ("../../escaped.txt", "x"), ("ok.txt", "y"));
        var result = await ArchiveExtractor.ExtractAsync(zip, null, default);
        Assert.False(File.Exists(Path.Combine(_dir, "..", "escaped.txt")));
        Assert.True(File.Exists(Path.Combine(result, "ok.txt")));
    }

    private string MakeTar(string name, params (string Path, string Content)[] files)
    {
        var path = Path.Combine(_dir, name);
        using var tar = new System.Formats.Tar.TarWriter(File.Create(path), System.Formats.Tar.TarEntryFormat.Pax);
        foreach (var (p, content) in files)
        {
            var entry = new System.Formats.Tar.PaxTarEntry(p.EndsWith('/') ? System.Formats.Tar.TarEntryType.Directory : System.Formats.Tar.TarEntryType.RegularFile, p);
            if (!p.EndsWith('/'))
                entry.DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content));
            tar.WriteEntry(entry);
        }
        return path;
    }

    [Fact]
    public async Task Names_the_same_to_Windows_each_keep_their_file()
    {
        var tar = MakeTar("linux.tar", ("A.txt", "one"), ("a.txt", "two"), ("a:b.txt", "three"), ("a?b.txt", "four"), ("a.txt", "five"),
            ("Dir/x.txt", "six"), ("dir/X.txt", "seven"), ("thing", "eight"), ("thing/inner.txt", "nine"), ("aux.c", "ten"));
        var result = await ArchiveExtractor.ExtractAsync(tar, null, default);
        var found = Directory.GetFiles(result, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(result, f).Replace('\\', '/'), File.ReadAllText);
        Assert.Equal(["eight", "five", "four", "nine", "one", "seven", "six", "ten", "three", "two"], found.Values.Order());
        Assert.Equal(("one", "two", "five"), (found["A.txt"], found["a 2.txt"], found["a 3.txt"]));
        Assert.Equal(("three", "four"), (found["a_b.txt"], found["a_b 2.txt"]));
        Assert.Equal(("eight", "nine", "ten"), (found["thing"], found["thing 2/inner.txt"], found["_aux.c"]));
    }

    [Theory]
    [InlineData("./a.txt", "dots", "a.txt")]
    [InlineData("What?/a.txt", "What_", "a.txt")]
    [InlineData("C:evil/a.txt", "C_evil", "a.txt")]
    [InlineData("../up/a.txt", "up", "a.txt")]
    public async Task A_top_folder_Windows_refuses_is_renamed(string entry, string folder, string file)
    {
        var tar = entry.StartsWith("./", StringComparison.Ordinal) ? MakeTar("dots.tar", ("./", ""), (entry, "x"), ("./b.txt", "y")) : MakeTar("dots.tar", (entry, "x"));
        var result = await ArchiveExtractor.ExtractAsync(tar, null, default);
        Assert.Equal(Path.Combine(_dir, folder), result);
        Assert.Equal("x", File.ReadAllText(Path.Combine(result, file)));
    }

    [Fact]
    public async Task Old_zip_names_are_read_in_the_pcs_own_code_page()
    {
        // As an older program on an Arabic PC writes them: DOS code page 720, and no flag that says anything.
        var arabic = new ZipNames(720);
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var old = System.Text.Encoding.GetEncoding(720);
        Assert.Equal("تقرير.docx", arabic.GetString(old.GetBytes("تقرير.docx")));
        // The same names in UTF-8 without the flag, as macOS writes them.
        Assert.Equal("تقرير.docx", arabic.GetString(System.Text.Encoding.UTF8.GetBytes("تقرير.docx")));
        Assert.Equal("plain.txt", arabic.GetString("plain.txt"u8.ToArray()));

        // é and ç are where they are in 437, 720, 850 and 857 alike.
        var zip = Path.Combine(_dir, "old.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create, old))
        {
            foreach (var name in new[] { "é.txt", "ç.txt" })
            {
                using var w = new StreamWriter(archive.CreateEntry(name).Open());
                w.Write(name);
            }
        }
        var result = await ArchiveExtractor.ExtractAsync(zip, null, default);
        Assert.Equal(2, Directory.GetFiles(result).Length);
        Assert.DoesNotContain(Directory.GetFiles(result), f => f.Contains('\uFFFD'));
        Assert.Equal(["ç.txt", "é.txt"], Directory.GetFiles(result).Select(File.ReadAllText).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task An_encrypted_zip_says_so_and_leaves_nothing()
    {
        var photo = Path.Combine(_dir, "photo.jpg");
        File.WriteAllText(photo, "not really a picture");
        var aes = await ZipCreator.CreateAsync([photo], Path.Combine(_dir, "aes.zip"), new ZipOptions { Password = "test-only" });
        var old = Path.Combine(_dir, "zipcrypto.zip");
        using (var zip = new ICSharpCode.SharpZipLib.Zip.ZipOutputStream(File.Create(old)) { Password = "test-only" })
        {
            zip.PutNextEntry(new ICSharpCode.SharpZipLib.Zip.ZipEntry("photo.jpg") { CompressionMethod = ICSharpCode.SharpZipLib.Zip.CompressionMethod.Stored });
            zip.Write("not really a picture"u8);
            zip.CloseEntry();
        }
        foreach (var path in new[] { aes, old })
        {
            await Assert.ThrowsAsync<EncryptedArchiveException>(() => ArchiveExtractor.ExtractAsync(path, null, default));
            await Assert.ThrowsAsync<EncryptedArchiveException>(() => new ArchiveConverter().ConvertAsync(new ConversionJob(path, F.Zip, F.Tar, path + ".tar", ConversionSettings.Default), null, default));
        }
        Assert.Equal(["aes.zip", "photo.jpg", "zipcrypto.zip"], Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task Files_from_an_archive_of_the_internet_carry_its_mark()
    {
        var zip = MakeZip("download.zip", ("invoice.docm", "x"), ("b/setup.exe", "y"));
        const string mark = "[ZoneTransfer]\r\nZoneId=3\r\n";
        try
        {
            File.WriteAllText(zip + ":Zone.Identifier", mark);
        }
        catch (IOException)
        {
            return; // A temporary folder on a drive that keeps no marks.
        }
        var result = await ArchiveExtractor.ExtractAsync(zip, null, default);
        Assert.Equal(mark, File.ReadAllText(Path.Combine(result, "invoice.docm") + ":Zone.Identifier"));
        Assert.Equal(mark, File.ReadAllText(Path.Combine(result, "b", "setup.exe") + ":Zone.Identifier"));
        var tar = Path.Combine(_dir, "again.tar");
        await new ArchiveConverter().ConvertAsync(new ConversionJob(zip, F.Zip, F.Tar, tar, ConversionSettings.Default), null, default);
        Assert.Equal(mark, File.ReadAllText(tar + ":Zone.Identifier"));
    }

    [Fact]
    public async Task A_damaged_cabinet_is_an_error_and_not_a_crash()
    {
        var cab = Path.Combine(_dir, "a.cab");
        await new ArchiveConverter().ConvertAsync(new ConversionJob(MixedZip("m.zip"), F.Zip, F.Cab, cab, ConversionSettings.Default), null, default);
        var bytes = File.ReadAllBytes(cab);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(36), 0xFFFFFFF0);
        File.WriteAllBytes(cab, bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveExtractor.ExtractAsync(cab, null, default));
    }

    [Fact]
    public async Task A_cabinets_names_that_differ_in_capitals_are_both_kept()
    {
        var zip = MakeZip("caps.zip", ("File.txt", "one"), ("file.txt", "two"));
        var cab = Path.Combine(_dir, "caps.cab");
        await new ArchiveConverter().ConvertAsync(new ConversionJob(zip, F.Zip, F.Cab, cab, ConversionSettings.Default), null, default);
        var result = await ArchiveExtractor.ExtractAsync(cab, null, default);
        Assert.Equal(["one", "two"], Directory.GetFiles(result).Select(File.ReadAllText).Order());
        // A disc image can't hold both: it says so rather than keep one.
        var iso = Path.Combine(_dir, "caps.iso");
        try
        {
            await new ArchiveConverter().ConvertAsync(new ConversionJob(zip, F.Zip, F.Iso, iso, ConversionSettings.Default), null, default);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Assert.False(File.Exists(iso));
            return;
        }
        var disc = await ArchiveExtractor.ExtractAsync(iso, null, default);
        Assert.Equal(["one", "two"], Directory.GetFiles(disc).Select(File.ReadAllText).Order());
    }

    [Theory]
    [InlineData("zip")]
    [InlineData("tgz")]
    public async Task Cancelling_stops_in_the_middle_of_a_file(string id)
    {
        var zip = Path.Combine(_dir, "big.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        using (var s = archive.CreateEntry("big.bin", CompressionLevel.NoCompression).Open())
        {
            var noise = new byte[24 << 20];
            new Random(1).NextBytes(noise);
            s.Write(noise);
        }
        var path = zip;
        if (id == "tgz")
        {
            path = Path.Combine(_dir, "big.tar.gz");
            await new ArchiveConverter().ConvertAsync(new ConversionJob(zip, F.Zip, F.Tgz, path, ConversionSettings.Default), null, default);
        }
        using var stop = new CancellationTokenSource();
        var last = 0.0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ArchiveExtractor.ExtractAsync(path, new Direct(p =>
        {
            Assert.True(p >= last, "The bar went back.");
            last = p;
            if (p > 0.1)
                stop.Cancel();
        }), stop.Token));
        Assert.InRange(last, 0.1, 0.5);
        Assert.Empty(Directory.GetDirectories(_dir));
    }

    private sealed class Direct(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}

public class SubtitleTests
{
    private const string Srt = "1\r\n00:00:01,000 --> 00:00:04,200\r\nHello <i>world</i>\r\n\r\n2\r\n00:01:02,500 --> 00:01:05,000\r\nSecond line\r\ncontinues\r\n";

    [Fact]
    public void Srt_to_vtt_keeps_timing()
    {
        var cues = SubtitleConverter.Parse(Srt);
        Assert.Equal(2, cues.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(62_500), cues[1].Start);
        var vtt = SubtitleConverter.WriteVtt(cues);
        Assert.StartsWith("WEBVTT", vtt);
        Assert.Contains("00:01:02.500 --> 00:01:05.000", vtt);
        var again = SubtitleConverter.Parse(vtt);
        Assert.Equal(cues.Select(c => (c.Start, c.End)), again.Select(c => (c.Start, c.End)));
    }

    [Fact]
    public void Vtt_with_settings_and_notes_parses()
    {
        const string vtt = "WEBVTT - Title\n\nNOTE a comment\n\nSTYLE\n::cue { color: red }\n\nintro\n00:05.000 --> 00:07.500 align:start\n<v Anna>Hi there</v>\n";
        var cues = SubtitleConverter.Parse(vtt);
        Assert.Single(cues);
        Assert.Equal("align:start", cues[0].Settings);
        Assert.Equal("Hi there\r\n\r\n", SubtitleConverter.WriteSrt(cues)[(SubtitleConverter.WriteSrt(cues).IndexOf("Hi"))..]);
    }

    [Fact]
    public void Text_export_strips_markup()
    {
        var text = SubtitleConverter.WriteText(SubtitleConverter.Parse(Srt));
        Assert.Equal($"Hello world{Environment.NewLine}Second line continues{Environment.NewLine}", text);
    }
}
