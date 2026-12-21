using PdfSharp.Drawing;
using Petal.Engines.Documents.Ocr;
using Petal.Engines.Documents.Pdf;
using SkiaSharp;
using Xunit.Abstractions;

namespace Petal.Engines.Documents.Tests;

/// <summary>A page that is a photo with a word in it is still a photo once its words are read.</summary>
public sealed class PdfPhotoPageTests(ITestOutputHelper output)
{
    [Fact]
    public async Task A_photo_with_a_sign_in_it_keeps_its_picture()
    {
        if (!OcrService.IsAvailable)
        {
            output.WriteLine("Skipped: no Windows OCR language installed.");
            return;
        }
        // A street with a sign: colours all over and one word.
        using var bitmap = new SKBitmap(1200, 800);
        using (var canvas = new SKCanvas(bitmap))
        {
            using var sky = new SKPaint { Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, 800), [new SKColor(90, 140, 210), new SKColor(60, 120, 60)], SKShaderTileMode.Clamp) };
            canvas.DrawRect(0, 0, 1200, 800, sky);
            using var board = new SKPaint { Color = SKColors.White };
            canvas.DrawRect(420, 260, 360, 160, board);
            using var typeface = SKTypeface.FromFamilyName("Arial", SKFontStyle.Bold);
            using var font = new SKFont(typeface, 110);
            using var ink = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            canvas.DrawText("STOP", 600, 380, SKTextAlign.Center, font, ink);
        }
        using var image = SKImage.FromBitmap(bitmap);
        var png = image.Encode(SKEncodedImageFormat.Png, 100).ToArray();
        var path = Path.Combine(Fixtures.Instance.NewOutputDir("photo-page"), "photo.pdf");
        using (var document = new PdfSharp.Pdf.PdfDocument())
        {
            var page = document.AddPage();
            page.Width = XUnit.FromPoint(595);
            page.Height = XUnit.FromPoint(842);
            using (var gfx = XGraphics.FromPdfPage(page))
            using (var picture = XImage.FromStream(new MemoryStream(png)))
                gfx.DrawImage(picture, 40, 200, 515, 343);
            document.Save(path);
        }
        var (pages, _) = await PdfContent.ExtractAsync(path, new PdfContentOptions(), null, CancellationToken.None);
        output.WriteLine(string.Join(" ", pages[0].Words.Select(w => w.Text)));
        Assert.Single(pages[0].Pictures);
        Assert.False(pages[0].Scanned);
    }
}
