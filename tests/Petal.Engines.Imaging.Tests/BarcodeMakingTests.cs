using ImageMagick;
using ZXing;

namespace Petal.Engines.Imaging.Tests;

public sealed class BarcodeMakingTests
{
    private static async Task<IReadOnlyList<BarcodeResult>> ReadBack(Barcode code, int scale)
    {
        var dir = Fixtures.NewDirectory();
        var png = Path.Combine(dir, "code.png");
        File.WriteAllBytes(png, Barcodes.ToPng(code, scale, MagickColors.Black, MagickColors.White));
        var found = await BarcodeScanner.ScanAsync(png);
        Directory.Delete(dir, true);
        return found;
    }

    [Theory]
    [InlineData(BarcodeKind.Qr, "https://example.com/menu", "QR_CODE")]
    [InlineData(BarcodeKind.Qr, "مرحبًا من DropWheel", "QR_CODE")]
    [InlineData(BarcodeKind.DataMatrix, "LOT 2026-12 / SN 004512", "DATA_MATRIX")]
    [InlineData(BarcodeKind.DataMatrix, "قطعة رقم ٤٥", "DATA_MATRIX")]
    [InlineData(BarcodeKind.Aztec, "M1DOE/JOHN EABC123 ISTLHRTK 0123 335Y012A0001 100", "AZTEC")]
    [InlineData(BarcodeKind.Aztec, "تذكرة القطار ٧", "AZTEC")]
    [InlineData(BarcodeKind.Pdf417, "Name: Sara Ali\nID: 123456789\nValid: 2030-01-31", "PDF_417")]
    [InlineData(BarcodeKind.Pdf417, "الاسم: سارة علي", "PDF_417")]
    [InlineData(BarcodeKind.Code128, "SHIP-0042/A? x=1", "CODE_128")]
    [InlineData(BarcodeKind.Code128, "123456789012", "CODE_128")]
    [InlineData(BarcodeKind.Code39, "PART-77 A.B", "CODE_39")]
    public async Task Every_kind_reads_back_as_written(BarcodeKind kind, string text, string format)
    {
        var code = Barcodes.Make(kind, text);
        var found = Assert.Single(await ReadBack(code, Barcodes.IsLinear(kind) ? 3 : 6));
        Assert.Equal(format, found.Format);
        Assert.Equal(code.Data, found.Text);
        Assert.Equal(text, code.Data);
    }

    // Published examples: GS1's 5901234123457 and 10012345678902, Wikipedia's 4006381333931, 036000291452 and 96385074.
    [Theory]
    [InlineData(BarcodeKind.Ean13, "590123412345", "5901234123457", "EAN_13")]
    [InlineData(BarcodeKind.Ean13, "400638133393", "4006381333931", "EAN_13")]
    [InlineData(BarcodeKind.Ean13, "978-0-306-40615", "9780306406157", "EAN_13")]
    [InlineData(BarcodeKind.UpcA, "03600029145", "036000291452", "UPC_A")]
    [InlineData(BarcodeKind.Ean8, "9638507", "96385074", "EAN_8")]
    [InlineData(BarcodeKind.Itf14, "1001234567890", "10012345678902", "ITF")]
    [InlineData(BarcodeKind.Ean13, "٦٢٨١٠٠٧٠٣٨٣٩", "6281007038393", "EAN_13")]
    public async Task Check_digits_are_worked_out_and_read_back(BarcodeKind kind, string typed, string expected, string format)
    {
        var code = Barcodes.Make(kind, typed);
        Assert.Equal(expected, code.Data);
        Assert.Equal(expected[^1..], code.Check);
        // Typed whole, with the right check digit, it gives the same code.
        Assert.Equal(expected, Barcodes.Make(kind, expected).Data);
        var found = Assert.Single(await ReadBack(code, 3));
        Assert.Equal(format, found.Format);
        Assert.Equal(expected, found.Text);
    }

    [Fact]
    public void Check_digit_follows_GS1()
    {
        // Weights 3, 1, 3… from the right; the digit that makes the sum a multiple of ten.
        Assert.Equal(7, Barcodes.CheckDigit("590123412345"));
        Assert.Equal(2, Barcodes.CheckDigit("1001234567890"));
        Assert.Equal(0, Barcodes.CheckDigit("000000000000"));
        for (int n = 0; n < 2000; n++)
        {
            var digits = (n * 7919L % 1_000_000_000_000L).ToString("D12");
            int sum = 0;
            for (int i = 0; i < 12; i++)
                sum += (digits[i] - '0') * (i % 2 == 0 ? 1 : 3);
            Assert.Equal((10 - sum % 10) % 10, Barcodes.CheckDigit(digits));
        }
    }

    [Fact]
    public void A_wrong_check_digit_or_length_is_explained()
    {
        var wrong = Assert.Throws<BarcodeException>(() => Barcodes.Make(BarcodeKind.Ean13, "5901234123458"));
        Assert.Equal("The check digit should be {0}, not {1}.", wrong.Template);
        Assert.Equal([7, '8'], wrong.Args);
        var length = Assert.Throws<BarcodeException>(() => Barcodes.Make(BarcodeKind.Ean8, "12345"));
        Assert.Equal("{0} takes {1} digits, or {2} with its check digit.", length.Template);
        Assert.Equal(["EAN-8", 7, 8], length.Args);
        Assert.Equal("{0} holds only digits.", Assert.Throws<BarcodeException>(() => Barcodes.Make(BarcodeKind.UpcA, "0360002914A")).Template);
        Assert.Throws<BarcodeException>(() => Barcodes.Make(BarcodeKind.Code128, "café"));
        Assert.Throws<BarcodeException>(() => Barcodes.Make(BarcodeKind.Code39, "A*B"));
        Assert.Throws<BarcodeException>(() => Barcodes.Make(BarcodeKind.Qr, ""));
        Assert.Throws<BarcodeException>(() => Barcodes.Make(BarcodeKind.Itf14, "   "));
        Assert.Equal("This is too much for a {0}.", Assert.Throws<BarcodeException>(() => Barcodes.Make(BarcodeKind.Aztec, new string('x', 4000))).Template);
        Assert.Equal("This is too much for a {0}.", Assert.Throws<BarcodeException>(() => Barcodes.Make(BarcodeKind.Code128, new string('7', 81))).Template);
    }

    [Fact]
    public async Task Code_39_check_character_is_the_one_scanners_check()
    {
        var code = Barcodes.Make(BarcodeKind.Code39, "code39", new BarcodeOptions { CheckCharacter = true });
        // Capitals only: Code 39 has no small letters.
        Assert.Equal("CODE39W", code.Data);
        Assert.Equal("W", code.Check);
        var dir = Fixtures.NewDirectory();
        var png = Path.Combine(dir, "code.png");
        File.WriteAllBytes(png, Barcodes.ToPng(code, 3, MagickColors.Black, MagickColors.White));
        using var image = new MagickImage(png);
        var bgra = ImagePreview.ToBgra(image);
        // A reader told to check the character takes it off once it is right.
        var reader = new BarcodeReaderGeneric
        {
            Options = new ZXing.Common.DecodingOptions { PossibleFormats = [BarcodeFormat.CODE_39], AssumeCode39CheckDigit = true, TryHarder = true },
        };
        var result = reader.Decode(new RGBLuminanceSource(bgra.Pixels, bgra.Width, bgra.Height, RGBLuminanceSource.BitmapFormat.BGRA32));
        Assert.Equal("CODE39", result?.Text);
        Directory.Delete(dir, true);
        // Every character's value, A = 10 … % = 42, summed modulo 43.
        Assert.Equal('R', Barcodes.Code39Check("CODE 39"));
        Assert.Equal('%', Barcodes.Code39Check("%"));
    }

    [Fact]
    public void Gtin_codes_are_laid_out_as_the_standard_draws_them()
    {
        var ean = Barcodes.Make(BarcodeKind.Ean13, "590123412345");
        // 95 modules of bars, 11 and 7 of quiet zone.
        Assert.Equal(95, ean.Columns);
        Assert.Equal(11 + 95 + 7, ean.Width);
        // The first digit in the left quiet zone, six under each half.
        Assert.Equal(13, ean.Labels.Count);
        Assert.True(ean.Labels[0].X < 11);
        Assert.Equal("5901234123457", string.Concat(ean.Labels.OrderBy(l => l.X).Select(l => l.Text)));
        // Guards reach 5 modules below the other bars.
        var heights = ean.Bars.Select(b => b.Height).Distinct().Order().ToList();
        Assert.Equal(2, heights.Count);
        Assert.Equal(5, heights[1] - heights[0]);
        Assert.Equal(69, heights[0]);

        var upc = Barcodes.Make(BarcodeKind.UpcA, "03600029145");
        Assert.Equal(9 + 95 + 9, upc.Width);
        Assert.Equal("036000291452", string.Concat(upc.Labels.OrderBy(l => l.X).Select(l => l.Text)));
        // UPC-A's first and last digits are printed smaller, outside the bars.
        Assert.True(upc.Labels[0].Size < upc.Labels[1].Size);

        var ean8 = Barcodes.Make(BarcodeKind.Ean8, "9638507");
        Assert.Equal(7 + 67 + 7, ean8.Width);

        var plain = Barcodes.Make(BarcodeKind.Ean13, "590123412345", new BarcodeOptions { ShowText = false, Height = 0.5 });
        Assert.Empty(plain.Labels);
        Assert.Equal(34, plain.Bars.Min(b => b.Height));
    }

    [Fact]
    public async Task Itf_14_bearer_bars_frame_the_code_and_it_still_reads()
    {
        var framed = Barcodes.Make(BarcodeKind.Itf14, "1001234567890");
        var open = Barcodes.Make(BarcodeKind.Itf14, "1001234567890", new BarcodeOptions { Bearers = BearerBars.None });
        var strips = Barcodes.Make(BarcodeKind.Itf14, "1001234567890", new BarcodeOptions { Bearers = BearerBars.TopAndBottom });
        Assert.Equal(open.Width + 10, framed.Width);
        Assert.Equal(open.Width, strips.Width);
        Assert.Equal(open.Bars.Count + 4, framed.Bars.Count);
        Assert.Equal(open.Bars.Count + 2, strips.Bars.Count);
        Assert.Equal("1 00 12345 67890 2", Assert.Single(framed.Labels).Text);
        foreach (var code in new[] { framed, strips })
            Assert.Equal("10012345678902", Assert.Single(await ReadBack(code, 3)).Text);
    }

    [Fact]
    public async Task Settings_of_square_codes_change_what_is_made()
    {
        var square = Barcodes.Make(BarcodeKind.DataMatrix, "LOT 2026-12");
        var strip = Barcodes.Make(BarcodeKind.DataMatrix, "LOT 2026-12", new BarcodeOptions { Rectangle = true });
        Assert.Equal(square.Columns, square.Rows);
        Assert.True(strip.Columns > strip.Rows);
        Assert.Equal("LOT 2026-12", Assert.Single(await ReadBack(strip, 6)).Text);

        var light = Barcodes.Make(BarcodeKind.Aztec, "Platform 4, coach C, seat 21", new BarcodeOptions { Strength = QrRedundancy.Low });
        var strong = Barcodes.Make(BarcodeKind.Aztec, "Platform 4, coach C, seat 21", new BarcodeOptions { Strength = QrRedundancy.High });
        Assert.True(strong.Columns > light.Columns);

        var text = "Sara Ali, 1990-04-12, Istanbul";
        Assert.Equal(2, Barcodes.Pdf417Level(text));
        var standard = Barcodes.Make(BarcodeKind.Pdf417, text);
        Assert.Equal(2, standard.Level);
        Assert.Equal(4, Barcodes.Make(BarcodeKind.Pdf417, text, new BarcodeOptions { Strength = QrRedundancy.High }).Level);
        // Narrow: fewer columns, more rows, still the right way up.
        var narrow = Barcodes.Make(BarcodeKind.Pdf417, text, new BarcodeOptions { Columns = 2 });
        Assert.True(narrow.Rows > standard.Rows);
        Assert.True(narrow.Columns < standard.Columns);
        Assert.Equal(text, Assert.Single(await ReadBack(narrow, 4)).Text);

        Assert.Equal(3, Barcodes.Pdf417Level(new string('a', 100)));
        Assert.Equal(4, Barcodes.Pdf417Level(new string('a', 500)));
        Assert.Equal(5, Barcodes.Pdf417Level(new string('a', 900)));
        Assert.Equal(2, Barcodes.Pdf417Level(new string('7', 110)));
    }

    [Fact]
    public void Svg_holds_the_bars_and_the_digits()
    {
        var svg = Barcodes.ToSvg(Barcodes.Make(BarcodeKind.Ean8, "9638507"), "#000000", "#ffffff");
        Assert.StartsWith("<svg", svg);
        Assert.Equal(8, svg.Split("<text").Length - 1);
        Assert.Contains("viewBox=\"0 0 81 ", svg);
        var qr = Barcodes.ToSvg(Barcodes.Make(BarcodeKind.Qr, "Petal"), "#000", "#fff");
        Assert.DoesNotContain("<text", qr);
    }

    /// <summary>Saves one of each kind to look at by eye: set PETAL_BARCODES to an empty folder.</summary>
    [Fact]
    public void Samples_to_look_at()
    {
        if (Environment.GetEnvironmentVariable("PETAL_BARCODES") is not { Length: > 0 } dir)
            return;
        var samples = new (BarcodeKind Kind, string Text, BarcodeOptions Options)[]
        {
            (BarcodeKind.Qr, "https://example.com/menu", new()),
            (BarcodeKind.DataMatrix, "LOT 2026-12", new() { Rectangle = true }),
            (BarcodeKind.Aztec, "M1DOE/JOHN EABC123 ISTLHRTK 0123", new()),
            (BarcodeKind.Pdf417, "Name: Sara Ali\nID: 123456789", new()),
            (BarcodeKind.Ean13, "590123412345", new()),
            (BarcodeKind.Ean8, "9638507", new()),
            (BarcodeKind.UpcA, "03600029145", new()),
            (BarcodeKind.Code128, "SHIP-0042/A", new()),
            (BarcodeKind.Code39, "PART-77", new() { CheckCharacter = true }),
            (BarcodeKind.Itf14, "1001234567890", new()),
        };
        foreach (var (kind, text, options) in samples)
        {
            var code = Barcodes.Make(kind, text, options);
            File.WriteAllBytes(Path.Combine(dir, kind + ".png"), Barcodes.ToPng(code, Barcodes.IsLinear(kind) ? 4 : 10, MagickColors.Black, MagickColors.White));
            File.WriteAllText(Path.Combine(dir, kind + ".svg"), Barcodes.ToSvg(code, "#000000", "#ffffff"));
        }
    }
}
