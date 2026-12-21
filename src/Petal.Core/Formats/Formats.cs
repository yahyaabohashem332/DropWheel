using System.Collections.Frozen;

namespace Petal.Core.Formats;

/// <summary>Every format Petal supports, plus lookup by file extension.</summary>
public static class Formats
{
    // Raster images
    public static readonly FileFormat Jpg = new("jpg", "JPG", FormatFamily.Image, ["jpg", "jpeg", "jfif", "jpe"]);
    public static readonly FileFormat Png = new("png", "PNG", FormatFamily.Image, ["png"]);
    public static readonly FileFormat Webp = new("webp", "WEBP", FormatFamily.Image, ["webp"]);
    public static readonly FileFormat Heic = new("heic", "HEIC", FormatFamily.Image, ["heic", "heif"]);
    public static readonly FileFormat Tiff = new("tiff", "TIFF", FormatFamily.Image, ["tiff", "tif"]);
    public static readonly FileFormat Avif = new("avif", "AVIF", FormatFamily.Image, ["avif"]);
    public static readonly FileFormat Bmp = new("bmp", "BMP", FormatFamily.Image, ["bmp", "dib"]);
    public static readonly FileFormat Ico = new("ico", "ICO", FormatFamily.Image, ["ico"]);
    public static readonly FileFormat Jxl = new("jxl", "JXL", FormatFamily.Image, ["jxl"]);
    // Written only from drawings (DXF, DWG): a picture is never made into an SVG.
    public static readonly FileFormat Svg = new("svg", "SVG", FormatFamily.Vector, ["svg"]);

    // Pictures for games, print and older programs: read, and written from PNG and TIFF. (EXR waits for a build of
    // ImageMagick with more than 8 bits a channel: its light can't be kept in 8.)
    public static readonly FileFormat Tga = new("tga", "TGA", FormatFamily.Image, ["tga", "icb", "vda", "vst"]);
    public static readonly FileFormat Dds = new("dds", "DDS", FormatFamily.Image, ["dds"]);
    public static readonly FileFormat Jp2 = new("jp2", "JP2", FormatFamily.Image, ["jp2", "j2k", "j2c", "jpf", "jpx"]);
    public static readonly FileFormat Qoi = new("qoi", "QOI", FormatFamily.Image, ["qoi"]);
    public static readonly FileFormat Pcx = new("pcx", "PCX", FormatFamily.Image, ["pcx"]);
    // GIMP's own files: their layers, as one picture; never written.
    public static readonly FileFormat Xcf = new("xcf", "XCF", FormatFamily.Vector, ["xcf"], CanWrite: false);

    // Design files and camera originals: read like pictures, never written.
    public static readonly FileFormat Psd = new("psd", "PSD", FormatFamily.Vector, ["psd"], CanWrite: false);
    public static readonly FileFormat Psb = new("psb", "PSB", FormatFamily.Vector, ["psb"], CanWrite: false);
    public static readonly FileFormat Raw = new("raw", "RAW", FormatFamily.Vector,
        ["dng", "cr2", "cr3", "crw", "nef", "nrw", "arw", "srf", "sr2", "raf", "orf", "rw2", "rwl", "pef", "srw", "3fr", "iiq", "erf", "kdc", "mrw", "mos", "x3f"], CanWrite: false);
    public static readonly FileFormat Ai = new("ai", "AI", FormatFamily.Vector, ["ai"], CanWrite: false);
    public static readonly FileFormat Eps = new("eps", "EPS", FormatFamily.Vector, ["eps", "epsf", "epsi"], CanWrite: false);

    // Projects
    public static readonly FileFormat Indd = new("indd", "INDD", FormatFamily.Project, ["indd", "indt"], CanWrite: false);
    public static readonly FileFormat Idml = new("idml", "IDML", FormatFamily.Project, ["idml"], CanWrite: false);
    public static readonly FileFormat Xd = new("xd", "XD", FormatFamily.Project, ["xd"], CanWrite: false);
    public static readonly FileFormat Prproj = new("prproj", "PRPROJ", FormatFamily.Project, ["prproj"], CanWrite: false);
    public static readonly FileFormat Aep = new("aep", "AEP", FormatFamily.Project, ["aep"], CanWrite: false);

    // Colour swatches
    public static readonly FileFormat Ase = new("ase", "ASE", FormatFamily.Palette, ["ase"]);
    public static readonly FileFormat Aco = new("aco", "ACO", FormatFamily.Palette, ["aco"]);

    // Apple's documents, from an iPhone or a Mac: read, never written.
    public static readonly FileFormat Pages = new("pages", "PAGES", FormatFamily.Project, ["pages"], CanWrite: false);
    public static readonly FileFormat Numbers = new("numbers", "NUMBERS", FormatFamily.Project, ["numbers"], CanWrite: false);
    public static readonly FileFormat Keynote = new("key", "KEYNOTE", FormatFamily.Project, ["key"], CanWrite: false);

    // 3D models.
    public static readonly FileFormat Glb = new("glb", "GLB", FormatFamily.Model, ["glb"]);
    public static readonly FileFormat Gltf = new("gltf", "GLTF", FormatFamily.Model, ["gltf"]);
    public static readonly FileFormat Stl = new("stl", "STL", FormatFamily.Model, ["stl"]);
    public static readonly FileFormat Obj = new("obj", "OBJ", FormatFamily.Model, ["obj"]);
    public static readonly FileFormat ThreeMf = new("3mf", "3MF", FormatFamily.Model, ["3mf"]);
    public static readonly FileFormat Ply = new("ply", "PLY", FormatFamily.Model, ["ply"]);

    // CAD drawings.
    public static readonly FileFormat Dxf = new("dxf", "DXF", FormatFamily.Drawing, ["dxf"]);
    public static readonly FileFormat Dwg = new("dwg", "DWG", FormatFamily.Drawing, ["dwg"], CanWrite: false);

    public static readonly FileFormat Ttf = new("ttf", "TTF", FormatFamily.Font, ["ttf"]);
    public static readonly FileFormat Otf = new("otf", "OTF", FormatFamily.Font, ["otf"]);
    public static readonly FileFormat Woff = new("woff", "WOFF", FormatFamily.Font, ["woff"]);
    public static readonly FileFormat Woff2 = new("woff2", "WOFF2", FormatFamily.Font, ["woff2"]);

    // Audio
    public static readonly FileFormat Mp3 = new("mp3", "MP3", FormatFamily.Audio, ["mp3"]);
    public static readonly FileFormat M4a = new("m4a", "M4A", FormatFamily.Audio, ["m4a", "aac"]);
    public static readonly FileFormat Wav = new("wav", "WAV", FormatFamily.Audio, ["wav", "wave"]);
    public static readonly FileFormat Flac = new("flac", "FLAC", FormatFamily.Audio, ["flac"]);
    public static readonly FileFormat Ogg = new("ogg", "OGG", FormatFamily.Audio, ["ogg", "oga"]);
    public static readonly FileFormat Opus = new("opus", "OPUS", FormatFamily.Audio, ["opus"]);
    public static readonly FileFormat Aiff = new("aiff", "AIFF", FormatFamily.Audio, ["aiff", "aif", "aifc"]);
    // Read through Windows' own decoders; not written, as their encoders aren't free to ship.
    public static readonly FileFormat Wma = new("wma", "WMA", FormatFamily.Audio, ["wma"], CanWrite: false);
    // Audiobooks: AAC in an MP4 file, with its chapters.
    public static readonly FileFormat M4b = new("m4b", "M4B", FormatFamily.Audio, ["m4b"]);

    // Video (GIF behaves like a video: it converts to and from video formats)
    public static readonly FileFormat Mp4 = new("mp4", "MP4", FormatFamily.Video, ["mp4", "m4v"]);
    public static readonly FileFormat Mov = new("mov", "MOV", FormatFamily.Video, ["mov", "qt"]);
    public static readonly FileFormat Mkv = new("mkv", "MKV", FormatFamily.Video, ["mkv"]);
    public static readonly FileFormat Webm = new("webm", "WEBM", FormatFamily.Video, ["webm"]);
    public static readonly FileFormat Avi = new("avi", "AVI", FormatFamily.Video, ["avi"]);
    public static readonly FileFormat Wmv = new("wmv", "WMV", FormatFamily.Video, ["wmv"], CanWrite: false);
    public static readonly FileFormat Gif = new("gif", "GIF", FormatFamily.Video, ["gif"]);
    // Television, camcorders (AVCHD's .mts) and screen recorders. A ".ts" that isn't a transport stream (TypeScript
    // source code) is no video: FromPath looks at its first bytes.
    public static readonly FileFormat Ts = new("ts", "TS", FormatFamily.Video, ["ts", "m2ts", "mts"]);
    // Older phones' and Flash's videos: read, no longer made.
    public static readonly FileFormat ThreeGp = new("3gp", "3GP", FormatFamily.Video, ["3gp", "3g2"], CanWrite: false);
    public static readonly FileFormat Flv = new("flv", "FLV", FormatFamily.Video, ["flv"], CanWrite: false);

    // Documents
    public static readonly FileFormat Pdf = new("pdf", "PDF", FormatFamily.Pdf, ["pdf"]);

    // A PDF as pictures in two more ways: every page one under another in one long picture, or the first page
    // alone. They write PNG or JPG files but are targets of their own on the wheel; with no extensions of their
    // own a file on disk is always PNG or JPG, never one of these.
    public static readonly FileFormat PdfLongPng = new("pdflongpng", "PNG (long)", FormatFamily.Image, [], CanRead: false, Writes: "png");
    public static readonly FileFormat PdfFirstPng = new("pdffirstpng", "PNG (first page)", FormatFamily.Image, [], CanRead: false, Writes: "png");
    public static readonly FileFormat PdfLongJpg = new("pdflongjpg", "JPG (long)", FormatFamily.Image, [], CanRead: false, Writes: "jpg");
    public static readonly FileFormat PdfFirstJpg = new("pdffirstjpg", "JPG (first page)", FormatFamily.Image, [], CanRead: false, Writes: "jpg");

    public static readonly FileFormat Docx = new("docx", "DOCX", FormatFamily.Document, ["docx"]);
    public static readonly FileFormat Odt = new("odt", "ODT", FormatFamily.Document, ["odt"]);
    public static readonly FileFormat Rtf = new("rtf", "RTF", FormatFamily.Document, ["rtf"]);
    public static readonly FileFormat Md = new("md", "MD", FormatFamily.Document, ["md", "markdown"]);
    public static readonly FileFormat Html = new("html", "HTML", FormatFamily.Document, ["html", "htm", "xhtml"]);
    public static readonly FileFormat Txt = new("txt", "TXT", FormatFamily.Text, ["txt", "text", "log"]);
    public static readonly FileFormat Epub = new("epub", "EPUB", FormatFamily.Ebook, ["epub"]);
    // Word's other files: older binary documents (read through Word or LibreOffice, else their text), documents
    // with macros (read without them, never run) and templates.
    public static readonly FileFormat Doc = new("doc", "DOC", FormatFamily.Document, ["doc", "dot"], CanWrite: false);
    public static readonly FileFormat Docm = new("docm", "DOCM", FormatFamily.Document, ["docm", "dotm"], CanWrite: false);
    public static readonly FileFormat Dotx = new("dotx", "DOTX", FormatFamily.Document, ["dotx"]);
    // A web page saved as one file (Chrome, Edge, Word), its pictures inside.
    public static readonly FileFormat Mhtml = new("mhtml", "MHTML", FormatFamily.Document, ["mhtml", "mht"], CanWrite: false);
    // reStructuredText, Python's documentation format.
    public static readonly FileFormat Rst = new("rst", "RST", FormatFamily.Document, ["rst", "rest"]);
    // Kindle books without DRM, read: Mobipocket (and older .azw, .prc) and KF8.
    public static readonly FileFormat Mobi = new("mobi", "MOBI", FormatFamily.Ebook, ["mobi", "prc", "azw"], CanWrite: false);
    public static readonly FileFormat Azw3 = new("azw3", "AZW3", FormatFamily.Ebook, ["azw3"], CanWrite: false);
    // Kobo's EPUB, "name.kepub.epub": each sentence marked for its reader's page counts and highlights.
    public static readonly FileFormat Kepub = new("kepub", "KEPUB", FormatFamily.Ebook, ["kepub.epub", "kepub"]);
    // Comic books: their pages as pictures in a ZIP, a RAR or a 7z (the last two read only).
    public static readonly FileFormat Cbz = new("cbz", "CBZ", FormatFamily.Ebook, ["cbz"]);
    public static readonly FileFormat Cbr = new("cbr", "CBR", FormatFamily.Ebook, ["cbr"], CanWrite: false);
    public static readonly FileFormat Cb7 = new("cb7", "CB7", FormatFamily.Ebook, ["cb7"], CanWrite: false);

    // Slides
    public static readonly FileFormat Pptx = new("pptx", "PPTX", FormatFamily.Slides, ["pptx"]);
    public static readonly FileFormat Ppt = new("ppt", "PPT", FormatFamily.Slides, ["ppt"], CanWrite: false);
    // A presentation that opens as a show, a template, and presentations with macros (read without them).
    public static readonly FileFormat Ppsx = new("ppsx", "PPSX", FormatFamily.Slides, ["ppsx"]);
    public static readonly FileFormat Potx = new("potx", "POTX", FormatFamily.Slides, ["potx"]);
    public static readonly FileFormat Pptm = new("pptm", "PPTM", FormatFamily.Slides, ["pptm", "ppsm", "potm"], CanWrite: false);

    // Spreadsheets
    public static readonly FileFormat Xlsx = new("xlsx", "XLSX", FormatFamily.Spreadsheet, ["xlsx"]);
    // Workbooks with macros (read without them, never run) and templates.
    public static readonly FileFormat Xlsm = new("xlsm", "XLSM", FormatFamily.Spreadsheet, ["xlsm", "xltm"], CanWrite: false);
    public static readonly FileFormat Xltx = new("xltx", "XLTX", FormatFamily.Spreadsheet, ["xltx"]);
    public static readonly FileFormat Xls = new("xls", "XLS", FormatFamily.Spreadsheet, ["xls"], CanWrite: false);
    public static readonly FileFormat Ods = new("ods", "ODS", FormatFamily.Spreadsheet, ["ods"]);
    public static readonly FileFormat Csv = new("csv", "CSV", FormatFamily.Spreadsheet, ["csv"]);
    public static readonly FileFormat Tsv = new("tsv", "TSV", FormatFamily.Spreadsheet, ["tsv", "tab"]);

    // Data: converted to each other through one tree of values, and to and from tables.
    public static readonly FileFormat Json = new("json", "JSON", FormatFamily.Data, ["json"]);
    public static readonly FileFormat Jsonl = new("jsonl", "JSONL", FormatFamily.Data, ["jsonl", "ndjson"]);
    public static readonly FileFormat Yaml = new("yaml", "YAML", FormatFamily.Data, ["yaml", "yml"]);
    public static readonly FileFormat Toml = new("toml", "TOML", FormatFamily.Data, ["toml"]);
    public static readonly FileFormat Xml = new("xml", "XML", FormatFamily.Data, ["xml"]);
    // Contacts from a phone or an address book: read, and made into tables and JSON.
    public static readonly FileFormat Vcf = new("vcf", "VCF", FormatFamily.Data, ["vcf", "vcard"], CanWrite: false);

    // Subtitles
    public static readonly FileFormat Srt = new("srt", "SRT", FormatFamily.Subtitle, ["srt"]);
    public static readonly FileFormat Vtt = new("vtt", "VTT", FormatFamily.Subtitle, ["vtt"]);
    public static readonly FileFormat Ass = new("ass", "ASS", FormatFamily.Subtitle, ["ass"]);
    public static readonly FileFormat Ssa = new("ssa", "SSA", FormatFamily.Subtitle, ["ssa"]);
    public static readonly FileFormat Ttml = new("ttml", "TTML", FormatFamily.Subtitle, ["ttml", "dfxp"]);
    public static readonly FileFormat Sami = new("smi", "SAMI", FormatFamily.Subtitle, ["smi", "sami"]);
    // MicroDVD's text subtitles. A VobSub .sub (pictures, with an .idx) is told apart when it is read, and refused.
    public static readonly FileFormat MicroDvd = new("sub", "SUB", FormatFamily.Subtitle, ["sub"]);
    // Timed lyrics.
    public static readonly FileFormat Lrc = new("lrc", "LRC", FormatFamily.Subtitle, ["lrc"]);

    // Archives (".tar.gz" and ".tgz" are both the TGZ format)
    public static readonly FileFormat Zip = new("zip", "ZIP", FormatFamily.Archive, ["zip"]);
    public static readonly FileFormat Tar = new("tar", "TAR", FormatFamily.Archive, ["tar"]);
    public static readonly FileFormat Tgz = new("tgz", "TAR.GZ", FormatFamily.Archive, ["tar.gz", "tgz", "gz"]);
    public static readonly FileFormat Rar = new("rar", "RAR", FormatFamily.Archive, ["rar"], CanWrite: false);
    public static readonly FileFormat SevenZip = new("7z", "7Z", FormatFamily.Archive, ["7z"]);
    // Linux's other compressed tar files, Windows' cabinets and disc images (ISO 9660 and UDF).
    public static readonly FileFormat Tbz2 = new("tbz2", "TAR.BZ2", FormatFamily.Archive, ["tar.bz2", "tbz2", "tbz"]);
    public static readonly FileFormat Txz = new("txz", "TAR.XZ", FormatFamily.Archive, ["tar.xz", "txz"]);
    public static readonly FileFormat Cab = new("cab", "CAB", FormatFamily.Archive, ["cab"]);
    public static readonly FileFormat Iso = new("iso", "ISO", FormatFamily.Archive, ["iso"]);

    public static readonly IReadOnlyList<FileFormat> All =
    [
        Jpg, Png, Webp, Heic, Tiff, Avif, Bmp, Ico, Jxl, Svg,
        Tga, Dds, Jp2, Qoi, Pcx,
        Psd, Psb, Raw, Ai, Eps, Xcf,
        Indd, Idml, Xd, Prproj, Aep,
        Pages, Numbers, Keynote,
        Ase, Aco,
        Ttf, Otf, Woff, Woff2,
        Glb, Gltf, Stl, Obj, ThreeMf, Ply,
        Dxf, Dwg,
        Mp3, M4a, Wav, Flac, Ogg, Opus, Aiff, Wma, M4b,
        Mp4, Mov, Mkv, Webm, Avi, Wmv, Gif, Ts, ThreeGp, Flv,
        Pdf, PdfLongPng, PdfFirstPng, PdfLongJpg, PdfFirstJpg,
        Docx, Odt, Rtf, Md, Html, Txt, Epub, Doc, Docm, Dotx, Mhtml, Rst,
        Mobi, Azw3, Kepub, Cbz, Cbr, Cb7,
        Pptx, Ppt, Ppsx, Potx, Pptm,
        Xlsx, Xls, Ods, Csv, Tsv, Xlsm, Xltx,
        Json, Jsonl, Yaml, Toml, Xml, Vcf,
        Srt, Vtt, Ass, Ssa, Ttml, Sami, MicroDvd, Lrc,
        Zip, Tar, Tgz, Rar, SevenZip, Tbz2, Txz, Cab, Iso,
    ];

    public static readonly IReadOnlyList<FileFormat> RasterImages = [Jpg, Png, Webp, Heic, Tiff, Avif, Bmp, Ico, Jxl];

    /// <summary>Pictures for particular uses (games, print, older programs): written only from PNG and TIFF.</summary>
    public static readonly IReadOnlyList<FileFormat> SpecialImages = [Tga, Dds, Jp2, Qoi, Pcx];
    public static readonly IReadOnlyList<FileFormat> AudioFormats = [Mp3, M4a, Wav, Flac, Ogg, Opus, Aiff, Wma, M4b];
    public static readonly IReadOnlyList<FileFormat> VideoFormats = [Mp4, Mov, Mkv, Webm, Avi, Wmv, Ts, ThreeGp, Flv];

    private static readonly FrozenDictionary<string, FileFormat> ById = All.ToFrozenDictionary(f => f.Id, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, FileFormat> ByExtension = All
        .SelectMany(f => f.Extensions.Select(e => (e, f)))
        .ToFrozenDictionary(p => p.e, p => p.f, StringComparer.OrdinalIgnoreCase);

    public static FileFormat? FromId(string id) => ById.GetValueOrDefault(id);

    /// <summary>The format of the file a target writes: PNG for "PNG (long)", the target itself otherwise.</summary>
    public static FileFormat Written(FileFormat target) =>
        target.Writes is { } extension ? ByExtension.GetValueOrDefault(extension) ?? target : target;

    /// <summary>Detects the format from a path, understanding double extensions like ".tar.gz".</summary>
    public static FileFormat? FromPath(string path)
    {
        if (Directory.Exists(path))
            return null;
        var name = Path.GetFileName(path);
        if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            return Tgz;
        if (name.EndsWith(".tar.bz2", StringComparison.OrdinalIgnoreCase))
            return Tbz2;
        if (name.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase))
            return Txz;
        if (name.EndsWith(".kepub.epub", StringComparison.OrdinalIgnoreCase))
            return Kepub;
        var ext = Path.GetExtension(name);
        var format = ext.Length > 1 ? ByExtension.GetValueOrDefault(ext[1..]) : null;
        if (format == Ts && (ext.Equals(".ts", StringComparison.OrdinalIgnoreCase) || ext.Equals(".mts", StringComparison.OrdinalIgnoreCase)) && !LooksLikeTransportStream(path))
            return null;
        return format;
    }

    /// <summary>
    /// A ".ts" or ".mts" file is a video when it starts with a transport stream's packets: 0x47 every 188 bytes, or after a
    /// four-byte time in each packet of 192 as camcorders write them. TypeScript source code doesn't. A file that isn't there
    /// yet (a name for a result) is taken as video.
    /// </summary>
    private static bool LooksLikeTransportStream(string path)
    {
        try
        {
            if (!File.Exists(path))
                return true;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[197];
            int read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            return (read >= 1 && head[0] == 0x47 && (read < 189 || head[188] == 0x47))
                || (read >= 5 && head[4] == 0x47 && (read < 197 || head[196] == 0x47));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>The file name without its format extension (handles ".tar.gz").</summary>
    public static string BaseName(string path)
    {
        var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase))
            return name[..^7];
        if (name.EndsWith(".tar.bz2", StringComparison.OrdinalIgnoreCase))
            return name[..^8];
        if (name.EndsWith(".kepub.epub", StringComparison.OrdinalIgnoreCase))
            return name[..^11];
        return Path.GetFileNameWithoutExtension(name);
    }
}
