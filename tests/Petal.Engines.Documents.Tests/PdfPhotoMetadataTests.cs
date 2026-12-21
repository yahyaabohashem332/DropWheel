using System.Text;
using PdfSharp.Drawing;
using Petal.Engines.Documents.Pdf;
using SkiaSharp;
using PdfDocument = PdfSharp.Pdf.PdfDocument;

namespace Petal.Engines.Documents.Tests;

/// <summary>A photo another program put in a PDF as it was carries its camera and place; cleaning the PDF takes them out.</summary>
public sealed class PdfPhotoMetadataTests
{
    /// <summary>A real JPEG with an EXIF block naming a camera, and a maker's trailer after its end.</summary>
    private static byte[] PhoneJpeg()
    {
        using var bitmap = new SKBitmap(64, 48);
        using (var canvas = new SKCanvas(bitmap))
            canvas.Clear(new SKColor(200, 60, 40));
        using var image = SKImage.FromBitmap(bitmap);
        var plain = image.Encode(SKEncodedImageFormat.Jpeg, 90).ToArray();
        var exif = Encoding.ASCII.GetBytes("Exif\0\0PetalCam GPS 48.85 2.29");
        byte[] app1 = [0xFF, 0xE1, (byte)((exif.Length + 2) >> 8), (byte)(exif.Length + 2), .. exif];
        // After the JFIF header, where cameras put it.
        int at = plain[3] == 0xE0 ? 4 + ((plain[4] << 8) | plain[5]) : 2;
        return [.. plain[..at], .. app1, .. plain[at..], .. "MPF-TRAILER"u8];
    }

    [Fact]
    public void A_jpeg_keeps_its_picture_and_loses_the_rest()
    {
        var jpeg = PhoneJpeg();
        var clean = PdfMetadataEditor.JpegWithoutMetadata(jpeg)!;
        var text = Encoding.Latin1.GetString(clean);
        Assert.DoesNotContain("PetalCam", text);
        Assert.DoesNotContain("MPF-TRAILER", text);
        using var decoded = SKBitmap.Decode(clean);
        Assert.Equal((64, 48), (decoded.Width, decoded.Height));
        // Nothing to take out: left as it is.
        Assert.Null(PdfMetadataEditor.JpegWithoutMetadata(clean));
        Assert.Null(PdfMetadataEditor.JpegWithoutMetadata("not a jpeg"u8.ToArray()));
    }

    [Fact]
    public async Task Cleaning_a_pdf_cleans_the_photos_in_it()
    {
        var dir = Directory.CreateTempSubdirectory("petal-pdfphoto-").FullName;
        try
        {
            var input = Path.Combine(dir, "album.pdf");
            using (var document = new PdfDocument())
            {
                var page = document.AddPage();
                using var graphics = XGraphics.FromPdfPage(page);
                using var photo = XImage.FromStream(new MemoryStream(PhoneJpeg()));
                graphics.DrawImage(photo, 10, 10, 64, 48);
                graphics.Dispose();
                document.Save(input);
            }
            Assert.Contains("PetalCam", Encoding.Latin1.GetString(File.ReadAllBytes(input)));

            var output = Path.Combine(dir, "album clean.pdf");
            await PdfMetadataEditor.RemoveAllAsync(input, output);
            var text = Encoding.Latin1.GetString(File.ReadAllBytes(output));
            Assert.DoesNotContain("PetalCam", text);
            Assert.DoesNotContain("MPF-TRAILER", text);
            Assert.Contains("/DCTDecode", text);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
