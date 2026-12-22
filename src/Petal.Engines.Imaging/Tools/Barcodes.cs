using System.Globalization;
using System.Text;
using ImageMagick;
using ImageMagick.Drawing;
using ZXing;
using ZXing.Datamatrix;
using ZXing.Datamatrix.Encoder;
using ZXing.OneD;
using ZXing.PDF417;
using ZXing.PDF417.Internal;

namespace Petal.Engines.Imaging;

/// <summary>The kinds of code DropWheel makes: four square or stacked codes, then six made of bars.</summary>
public enum BarcodeKind
{
    Qr,
    DataMatrix,
    Aztec,
    Pdf417,
    Ean13,
    Ean8,
    UpcA,
    Code128,
    Code39,
    Itf14,
}

/// <summary>The thick bars around an ITF-14, which keep a scanner from reading half the code on a wrinkled box.</summary>
public enum BearerBars
{
    Frame,
    TopAndBottom,
    None,
}

/// <summary>How a code is made; each kind reads only the settings that are its own.</summary>
public sealed record BarcodeOptions
{
    /// <summary>QR (L, M, Q, H), Aztec (10, 23, 40, 60 % for repairs), PDF417 (a level below, at or above the standard's).</summary>
    public QrRedundancy Strength { get; init; } = QrRedundancy.Medium;
    /// <summary>Data Matrix: a rectangle instead of a square, for a narrow strip of label.</summary>
    public bool Rectangle { get; init; }
    /// <summary>PDF417: data columns, 0 to let the code choose (about three times as wide as tall).</summary>
    public int Columns { get; init; }
    /// <summary>Code 39: add the modulo 43 check character.</summary>
    public bool CheckCharacter { get; init; }
    public BearerBars Bearers { get; init; } = BearerBars.Frame;
    /// <summary>The digits or text printed under a code of bars.</summary>
    public bool ShowText { get; init; } = true;
    /// <summary>The bars' height as a share of the standard's.</summary>
    public double Height { get; init; } = 1;
}

/// <summary>A filled rectangle, in modules (the width of the narrowest bar, or one square of a 2D code).</summary>
public readonly record struct BarcodeRect(int X, int Y, int Width, int Height);

/// <summary>Text under the bars: centred at <see cref="X"/>, standing on <see cref="Baseline"/>, <see cref="Size"/> modules high (em).</summary>
public readonly record struct BarcodeLabel(string Text, double X, double Baseline, double Size);

/// <summary>Why a code can't be made, as a sentence with its parts apart, so it can be translated.</summary>
public sealed class BarcodeException(string template, params object[] args)
    : ArgumentException(string.Format(CultureInfo.InvariantCulture, template, args))
{
    public string Template { get; } = template;
    public object[] Args { get; } = args;
}

/// <summary>A code ready to draw: its bars and text in modules, with the quiet zone the standard asks for around it.</summary>
public sealed class Barcode
{
    internal Barcode(BarcodeKind kind, string data, string? check, int width, int height, IReadOnlyList<BarcodeRect> bars, IReadOnlyList<BarcodeLabel> labels, int columns, int rows, int level)
    {
        Kind = kind;
        Data = data;
        Check = check;
        Width = width;
        Height = height;
        Bars = bars;
        Labels = labels;
        Columns = columns;
        Rows = rows;
        Level = level;
    }

    public BarcodeKind Kind { get; }
    /// <summary>What a scanner reads.</summary>
    public string Data { get; }
    /// <summary>The check digit or character that was worked out, if the kind has one.</summary>
    public string? Check { get; }
    /// <summary>The whole picture, quiet zone included, in modules.</summary>
    public int Width { get; }
    public int Height { get; }
    public IReadOnlyList<BarcodeRect> Bars { get; }
    public IReadOnlyList<BarcodeLabel> Labels { get; }
    /// <summary>The symbol itself, without the quiet zone: modules across and down (rows of a PDF417).</summary>
    public int Columns { get; }
    public int Rows { get; }
    /// <summary>The error correction a PDF417 got (0–8), or −1.</summary>
    public int Level { get; }
}

/// <summary>
/// Makes the ten codes people need most, by their standards: QR (ISO/IEC 18004), Data Matrix ECC 200 (16022),
/// Aztec (24778), PDF417 (15438), EAN-13, EAN-8, UPC-A and ITF-14 (GS1 General Specifications), Code 128 (15417)
/// and Code 39 (16388). Check digits are worked out here, and a number typed with its own is checked against them.
/// </summary>
public static class Barcodes
{
    public static readonly IReadOnlyList<BarcodeKind> All = Enum.GetValues<BarcodeKind>();

    public static bool IsLinear(BarcodeKind kind) => kind >= BarcodeKind.Ean13;

    public static string Name(BarcodeKind kind) => kind switch
    {
        BarcodeKind.Qr => "QR Code",
        BarcodeKind.DataMatrix => "Data Matrix",
        BarcodeKind.Aztec => "Aztec",
        BarcodeKind.Pdf417 => "PDF417",
        BarcodeKind.Ean13 => "EAN-13",
        BarcodeKind.Ean8 => "EAN-8",
        BarcodeKind.UpcA => "UPC-A",
        BarcodeKind.Code128 => "Code 128",
        BarcodeKind.Code39 => "Code 39",
        _ => "ITF-14",
    };

    /// <summary>The digits a GTIN kind takes without its check digit (12 for EAN-13), or 0.</summary>
    public static int DigitsOf(BarcodeKind kind) => kind switch
    {
        BarcodeKind.Ean13 => 12,
        BarcodeKind.Ean8 => 7,
        BarcodeKind.UpcA => 11,
        BarcodeKind.Itf14 => 13,
        _ => 0,
    };

    /// <summary>
    /// The GS1 check digit of <paramref name="digits"/>: from the right, digits weighted 3, 1, 3…, and what brings
    /// their sum up to a multiple of ten.
    /// </summary>
    public static int CheckDigit(string digits)
    {
        int sum = 0;
        for (int i = digits.Length - 1, weight = 3; i >= 0; i--, weight = 4 - weight)
        {
            if (digits[i] is < '0' or > '9')
                throw new ArgumentException("Only digits have a check digit.", nameof(digits));
            sum += (digits[i] - '0') * weight;
        }
        return (10 - sum % 10) % 10;
    }

    /// <summary>The 43 characters of Code 39, in the order of their values for the check character.</summary>
    public const string Code39Characters = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ-. $/+%";

    /// <summary>Code 39's check character: the sum of the characters' values, modulo 43.</summary>
    public static char Code39Check(string data)
    {
        int sum = 0;
        foreach (var c in data)
        {
            int value = Code39Characters.IndexOf(c);
            if (value < 0)
                throw new ArgumentException("Code 39 has no such character.", nameof(data));
            sum += value;
        }
        return Code39Characters[sum % 43];
    }

    /// <summary>
    /// The error correction level ISO/IEC 15438 recommends for a PDF417 of this text: 2 up to 40 codewords of data,
    /// 3 to 160, 4 to 320, 5 beyond. The codewords are estimated from how PDF417 packs the text: about 2.9 digits,
    /// 2 letters or 1.2 bytes to a codeword.
    /// </summary>
    public static int Pdf417Level(string text)
    {
        double codewords;
        if (text.All(char.IsAsciiDigit))
            codewords = text.Length / 2.93;
        else if (text.All(c => c is >= ' ' and <= '~' or '\t' or '\r' or '\n'))
            codewords = text.Length / 1.8;
        else
            codewords = Encoding.UTF8.GetByteCount(text) * 1.2 + 1;
        return codewords <= 40 ? 2 : codewords <= 160 ? 3 : codewords <= 320 ? 4 : 5;
    }

    /// <summary>Makes the code, or says in a <see cref="BarcodeException"/> why it can't be made.</summary>
    public static Barcode Make(BarcodeKind kind, string text, BarcodeOptions? options = null)
    {
        options ??= new BarcodeOptions();
        if (string.IsNullOrEmpty(text) || IsLinear(kind) && text.Trim().Length == 0)
            throw new BarcodeException("Type something to put in the code.");
        return IsLinear(kind) ? Linear(kind, text, options) : Square(kind, text, options);
    }

    // ----------------------------------------------------------------------------------------------------------
    // Codes of bars

    private static Barcode Linear(BarcodeKind kind, string text, BarcodeOptions options)
    {
        string data;
        string? check = null;
        bool[] pattern;
        switch (kind)
        {
            case BarcodeKind.Ean13 or BarcodeKind.Ean8 or BarcodeKind.UpcA or BarcodeKind.Itf14:
            {
                var digits = Digits(kind, text);
                int length = DigitsOf(kind);
                int expected = CheckDigit(digits[..length]);
                if (digits.Length == length + 1 && digits[^1] - '0' != expected)
                    throw new BarcodeException("The check digit should be {0}, not {1}.", expected, digits[^1]);
                data = digits[..length] + expected;
                check = expected.ToString(CultureInfo.InvariantCulture);
                pattern = kind switch
                {
                    BarcodeKind.Ean13 => new EAN13Writer().encode(data),
                    BarcodeKind.Ean8 => new EAN8Writer().encode(data),
                    // UPC-A is an EAN-13 that starts with 0, bar for bar.
                    BarcodeKind.UpcA => new EAN13Writer().encode("0" + data),
                    _ => new ITFWriter().encode(data),
                };
                break;
            }
            case BarcodeKind.Code128:
                // Printable ASCII: what a keyboard types, and what every scanner passes on as typed.
                data = text;
                if (data.Any(c => c is < ' ' or > '~'))
                    throw new BarcodeException("Code 128 holds only English letters, digits and the signs on a keyboard.");
                if (data.Length > 80)
                    throw new BarcodeException("This is too much for a {0}.", Name(kind));
                pattern = new Code128Writer().encode(data);
                break;
            default:
                data = text.Trim().ToUpperInvariant();
                if (data.Any(c => !Code39Characters.Contains(c)))
                    throw new BarcodeException("Code 39 holds only capital letters, digits, spaces and - . $ / + %.");
                if (data.Length > 80)
                    throw new BarcodeException("This is too much for a {0}.", Name(kind));
                if (options.CheckCharacter)
                {
                    check = Code39Check(data).ToString();
                    data += check;
                }
                pattern = new Code39Writer().encode(data);
                break;
        }
        return LayOut(kind, data, check, pattern, options);
    }

    /// <summary>The digits typed, in any script's numerals, with spaces and dashes between groups left out.</summary>
    private static string Digits(BarcodeKind kind, string text)
    {
        var sb = new StringBuilder();
        foreach (var c in text)
        {
            if (char.IsDigit(c))
                sb.Append((char)('0' + (int)char.GetNumericValue(c)));
            else if (c is not (' ' or '-' or '\u00A0' or '\t'))
                throw new BarcodeException("{0} holds only digits.", Name(kind));
        }
        int length = DigitsOf(kind);
        if (sb.Length != length && sb.Length != length + 1)
            throw new BarcodeException("{0} takes {1} digits, or {2} with its check digit.", Name(kind), length, length + 1);
        return sb.ToString();
    }

    /// <summary>The standard's bar height for the kind, in modules.</summary>
    private static double StandardHeight(BarcodeKind kind, int symbolWidth) => kind switch
    {
        // GS1: 22.85 mm and 18.23 mm at the nominal 0.330 mm module.
        BarcodeKind.Ean13 or BarcodeKind.UpcA => 69,
        BarcodeKind.Ean8 => 55,
        // GS1: 31.75 mm at the nominal 1.016 mm module.
        BarcodeKind.Itf14 => 32,
        // ISO/IEC 15417 and 16388 ask for at least 15 % of the symbol's length, and 6.35 mm.
        _ => Math.Max(Math.Round(symbolWidth * 0.15), 40),
    };

    private static Barcode LayOut(BarcodeKind kind, string data, string? check, bool[] pattern, BarcodeOptions options)
    {
        int width = pattern.Length;
        int bars = Math.Max(10, (int)Math.Round(StandardHeight(kind, width) * Math.Clamp(options.Height, 0.25, 4)));
        bool gtin = kind is BarcodeKind.Ean13 or BarcodeKind.Ean8 or BarcodeKind.UpcA;
        // Quiet zones: GS1 asks 11 and 7 modules either side of an EAN-13, 7 of an EAN-8, 9 of a UPC-A; ten modules
        // for the others (ISO/IEC 15417, 16388; GS1 for ITF-14).
        var (left, right) = kind switch
        {
            BarcodeKind.Ean13 => (11, 7),
            BarcodeKind.Ean8 => (7, 7),
            BarcodeKind.UpcA => (9, 9),
            _ => (10, 10),
        };
        const int top = 4;
        // Bearer bars: GS1 recommends 4.8 modules; 5 keeps them whole modules.
        int bearer = kind == BarcodeKind.Itf14 && options.Bearers != BearerBars.None ? 5 : 0;
        int side = kind == BarcodeKind.Itf14 && options.Bearers == BearerBars.Frame ? bearer : 0;
        int x0 = side + left, y0 = top + bearer;
        int total = side + left + width + right + side;

        // The bars that reach down between the digits of an EAN or UPC: the guards, and UPC-A's first and last digits.
        var guards = kind switch
        {
            BarcodeKind.Ean13 => new[] { (0, 2), (45, 49), (92, 94) },
            BarcodeKind.UpcA => new[] { (0, 9), (45, 49), (85, 94) },
            BarcodeKind.Ean8 => new[] { (0, 2), (31, 35), (64, 66) },
            _ => [],
        };
        bool Guard(int i) => guards.Any(g => i >= g.Item1 && i <= g.Item2);
        const int reach = 5;
        var rects = new List<BarcodeRect>();
        for (int i = 0; i < width;)
        {
            if (!pattern[i])
            {
                i++;
                continue;
            }
            int start = i;
            bool guard = Guard(i);
            while (i < width && pattern[i] && Guard(i) == guard)
                i++;
            rects.Add(new BarcodeRect(x0 + start, y0, i - start, bars + (guard ? reach : 0)));
        }
        if (bearer > 0)
        {
            rects.Add(new BarcodeRect(0, top, total, bearer));
            rects.Add(new BarcodeRect(0, y0 + bars, total, bearer));
            if (options.Bearers == BearerBars.Frame)
            {
                rects.Add(new BarcodeRect(0, y0, side, bars));
                rects.Add(new BarcodeRect(total - side, y0, side, bars));
            }
        }

        var labels = new List<BarcodeLabel>();
        int bottom = y0 + bars + bearer + (gtin ? reach : 0);
        if (options.ShowText)
        {
            if (gtin)
            {
                // The digits stand under the bars of their own characters, between the guards; the first digit of an
                // EAN-13 and the first and last of a UPC-A outside them, in the quiet zone.
                const double size = 9, small = 6.5;
                double baseline = y0 + bars + 8;
                double Under(int start, int index) => x0 + start + 7 * index + 3.5;
                switch (kind)
                {
                    case BarcodeKind.Ean13:
                        labels.Add(new BarcodeLabel(data[..1], x0 - 4, baseline, size));
                        for (int i = 0; i < 6; i++)
                        {
                            labels.Add(new BarcodeLabel(data[1 + i].ToString(), Under(3, i), baseline, size));
                            labels.Add(new BarcodeLabel(data[7 + i].ToString(), Under(50, i), baseline, size));
                        }
                        break;
                    case BarcodeKind.Ean8:
                        for (int i = 0; i < 4; i++)
                        {
                            labels.Add(new BarcodeLabel(data[i].ToString(), Under(3, i), baseline, size));
                            labels.Add(new BarcodeLabel(data[4 + i].ToString(), Under(36, i), baseline, size));
                        }
                        break;
                    default:
                        labels.Add(new BarcodeLabel(data[..1], x0 - 4.5, baseline, small));
                        for (int i = 1; i < 6; i++)
                        {
                            labels.Add(new BarcodeLabel(data[i].ToString(), Under(3, i), baseline, size));
                            labels.Add(new BarcodeLabel(data[5 + i].ToString(), Under(50, i - 1), baseline, size));
                        }
                        labels.Add(new BarcodeLabel(data[^1..], x0 + width + 4.5, baseline, small));
                        break;
                }
                bottom = (int)Math.Ceiling(baseline + 2.5);
            }
            else
            {
                double size = kind == BarcodeKind.Itf14 ? 7 : 8;
                double baseline = y0 + bars + bearer + 2 + size * 0.75;
                var shown = kind == BarcodeKind.Itf14
                    // GS1's grouping of a GTIN-14: indicator, company and item, check digit.
                    ? $"{data[..1]} {data[1..3]} {data[3..8]} {data[8..13]} {data[13..]}"
                    : new string(data.Select(c => c < ' ' ? ' ' : c).ToArray());
                labels.Add(new BarcodeLabel(shown, x0 + width / 2.0, baseline, size));
                bottom = (int)Math.Ceiling(baseline + size * 0.3);
            }
        }
        return new Barcode(kind, data, check, total, bottom + 3, rects, labels, width, 1, -1);
    }

    // ----------------------------------------------------------------------------------------------------------
    // Square and stacked codes

    private static Barcode Square(BarcodeKind kind, string text, BarcodeOptions options)
    {
        bool wide = text.Any(c => c > 127);
        bool[,] modules;
        int level = -1, quiet;
        try
        {
            switch (kind)
            {
                case BarcodeKind.Qr:
                    // ISO/IEC 18004: four modules all round.
                    modules = QrGenerator.Encode(text, options.Strength);
                    quiet = 4;
                    break;
                case BarcodeKind.DataMatrix:
                {
                    var hints = new Dictionary<EncodeHintType, object>
                    {
                        [EncodeHintType.DATA_MATRIX_SHAPE] = options.Rectangle ? SymbolShapeHint.FORCE_RECTANGLE : SymbolShapeHint.FORCE_SQUARE,
                        [EncodeHintType.MARGIN] = 0,
                    };
                    if (wide)
                        hints[EncodeHintType.CHARACTER_SET] = "UTF-8";
                    modules = Crop(new DataMatrixWriter().encode(text, BarcodeFormat.DATA_MATRIX, 0, 0, hints));
                    // ISO/IEC 16022 asks one module; two are kinder to printers.
                    quiet = 2;
                    break;
                }
                case BarcodeKind.Aztec:
                {
                    int percent = options.Strength switch
                    {
                        QrRedundancy.Low => 10,
                        QrRedundancy.Quartile => 40,
                        QrRedundancy.High => 60,
                        _ => ZXing.Aztec.Internal.Encoder.DEFAULT_EC_PERCENT,
                    };
                    var code = ZXing.Aztec.Internal.Encoder.encode(text, percent, 0, wide ? Encoding.UTF8 : null, false);
                    modules = Grid(code.Matrix);
                    // Aztec needs no quiet zone, its finder is in the middle; two modules keep it clear of the edge.
                    quiet = 2;
                    break;
                }
                default:
                {
                    int standard = Pdf417Level(text);
                    level = Math.Clamp(standard + options.Strength switch
                    {
                        QrRedundancy.Low => -1,
                        QrRedundancy.Quartile => 1,
                        QrRedundancy.High => 2,
                        _ => 0,
                    }, 1, 8);
                    var hints = new Dictionary<EncodeHintType, object>
                    {
                        [EncodeHintType.ERROR_CORRECTION] = (PDF417ErrorCorrectionLevel)level,
                        [EncodeHintType.MARGIN] = 0,
                        // Rows three modules high, as ISO/IEC 15438 recommends.
                        [EncodeHintType.PDF417_ASPECT_RATIO] = PDF417AspectRatio.A3,
                        [EncodeHintType.PDF417_COMPACTION] = Compaction.AUTO,
                    };
                    if (wide)
                        hints[EncodeHintType.CHARACTER_SET] = "UTF-8";
                    if (options.Columns > 0)
                        hints[EncodeHintType.PDF417_DIMENSIONS] = new Dimensions(options.Columns, options.Columns, 3, 90);
                    modules = Upright(Crop(new PDF417Writer().encode(text, BarcodeFormat.PDF_417, 1, 1, hints)));
                    // ISO/IEC 15438: two modules all round.
                    quiet = 2;
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is WriterException or ArgumentException and not BarcodeException or InvalidOperationException)
        {
            throw new BarcodeException("This is too much for a {0}.", Name(kind));
        }

        int w = modules.GetLength(0), h = modules.GetLength(1);
        var rects = new List<BarcodeRect>();
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (!modules[x, y])
                    continue;
                int run = 1;
                while (x + run < w && modules[x + run, y])
                    run++;
                rects.Add(new BarcodeRect(x + quiet, y + quiet, run, 1));
                x += run - 1;
            }
        int rows = kind == BarcodeKind.Pdf417 ? h / 3 : h;
        return new Barcode(kind, text, null, w + quiet * 2, h + quiet * 2, rects, [], w, rows, level);
    }

    private static bool[,] Grid(ZXing.Common.BitMatrix matrix)
    {
        var grid = new bool[matrix.Width, matrix.Height];
        for (int y = 0; y < matrix.Height; y++)
            for (int x = 0; x < matrix.Width; x++)
                grid[x, y] = matrix[x, y];
        return grid;
    }

    /// <summary>The matrix without any light border: Data Matrix and PDF417 have dark modules on every edge.</summary>
    private static bool[,] Crop(ZXing.Common.BitMatrix matrix)
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (int y = 0; y < matrix.Height; y++)
            for (int x = 0; x < matrix.Width; x++)
                if (matrix[x, y])
                {
                    minX = Math.Min(minX, x);
                    minY = Math.Min(minY, y);
                    maxX = Math.Max(maxX, x);
                    maxY = Math.Max(maxY, y);
                }
        if (maxX < 0)
            throw new InvalidOperationException("The code came out empty.");
        var grid = new bool[maxX - minX + 1, maxY - minY + 1];
        for (int y = minY; y <= maxY; y++)
            for (int x = minX; x <= maxX; x++)
                grid[x - minX, y - minY] = matrix[x, y];
        return grid;
    }

    /// <summary>
    /// A PDF417 the right way up: the writer turns a code taller than wide on its side. Every row starts with the
    /// start pattern, eight dark modules then a light one.
    /// </summary>
    private static bool[,] Upright(bool[,] grid)
    {
        int w = grid.GetLength(0), h = grid.GetLength(1);
        bool Starts(bool[,] g) => g.GetLength(0) > 8 && Enumerable.Range(0, 8).All(x => g[x, 0]) && !g[8, 0];
        if (Starts(grid))
            return grid;
        // Turned a quarter clockwise or anticlockwise: try both.
        var a = new bool[h, w];
        var b = new bool[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                a[y, w - 1 - x] = grid[x, y];
                b[h - 1 - y, x] = grid[x, y];
            }
        return Starts(a) ? a : Starts(b) ? b : grid;
    }

    // ----------------------------------------------------------------------------------------------------------
    // Pictures

    /// <summary>A font for the digits: OCR-B is the standard's, which Windows lacks; Consolas' digits are close.</summary>
    private static string? FontFile()
    {
        var fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        foreach (var name in new[] { "consola.ttf", "cour.ttf", "arial.ttf" })
        {
            var path = Path.Combine(fonts, name);
            if (File.Exists(path))
                return path;
        }
        return null;
    }

    /// <summary>A PNG, <paramref name="pixelsPerModule"/> pixels to a module, marked 300 dpi.</summary>
    public static byte[] ToPng(Barcode code, int pixelsPerModule, MagickColor dark, MagickColor light)
    {
        int s = Math.Max(1, pixelsPerModule), width = code.Width * s, height = code.Height * s;
        var pixels = new byte[width * height * 4];
        byte[] d = [dark.R, dark.G, dark.B, dark.A], l = [light.R, light.G, light.B, light.A];
        for (int i = 0; i < pixels.Length; i += 4)
            Buffer.BlockCopy(l, 0, pixels, i, 4);
        foreach (var r in code.Bars)
            for (int y = r.Y * s; y < (r.Y + r.Height) * s; y++)
                for (int x = r.X * s; x < (r.X + r.Width) * s; x++)
                    Buffer.BlockCopy(d, 0, pixels, (y * width + x) * 4, 4);
        using var image = new MagickImage(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.RGBA));
        if (code.Labels.Count > 0 && FontFile() is { } font)
        {
            // Points are pixels at 72 dpi.
            image.Density = new Density(72, DensityUnit.PixelsPerInch);
            foreach (var label in code.Labels)
                new Drawables()
                    .Font(font)
                    .FontPointSize(label.Size * s)
                    .FillColor(dark)
                    .TextAlignment(TextAlignment.Center)
                    .Text(label.X * s, label.Baseline * s, label.Text)
                    .Draw(image);
        }
        image.Density = new Density(300, DensityUnit.PixelsPerInch);
        using var stream = new MemoryStream();
        image.Write(stream, MagickFormat.Png32);
        return stream.ToArray();
    }

    /// <summary>A crisp, scalable SVG, one module to a unit.</summary>
    public static string ToSvg(Barcode code, string darkHex, string lightHex)
    {
        var path = new StringBuilder();
        foreach (var r in code.Bars)
            path.Append(CultureInfo.InvariantCulture, $"M{r.X},{r.Y}h{r.Width}v{r.Height}h-{r.Width}z");
        var svg = new StringBuilder();
        svg.Append(CultureInfo.InvariantCulture, $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {code.Width} {code.Height}\" shape-rendering=\"crispEdges\">");
        svg.Append(CultureInfo.InvariantCulture, $"<rect width=\"{code.Width}\" height=\"{code.Height}\" fill=\"{lightHex}\"/><path fill=\"{darkHex}\" d=\"{path}\"/>");
        foreach (var label in code.Labels)
            svg.Append(CultureInfo.InvariantCulture,
                $"<text x=\"{label.X:0.##}\" y=\"{label.Baseline:0.##}\" font-size=\"{label.Size:0.##}\" font-family=\"OCR-B, Consolas, 'Courier New', monospace\" text-anchor=\"middle\" fill=\"{darkHex}\" shape-rendering=\"auto\">{System.Security.SecurityElement.Escape(label.Text)}</text>");
        return svg.Append("</svg>").ToString();
    }
}
