using System.Globalization;
using System.Text;
using ImageMagick;
using Petal.Core.Jobs;
using Petal.Core.Models;
using Petal.Engines.Imaging.Metadata;
using F = Petal.Core.Formats.Formats;

namespace Petal.Engines.Imaging.Tests;

/// <summary>What a tool leaves in a picture it saves, the pages it keeps, and the colours and modes it reads.</summary>
public sealed class HygieneTests
{
    private static byte[] SmallJpeg(MagickImage photo)
    {
        using var thumb = (MagickImage)photo.Clone();
        thumb.Resize(80, 60);
        return thumb.ToByteArray(MagickFormat.Jpeg);
    }

    /// <summary>A phone photo, upright, with the camera in its EXIF, a thumbnail, and data after its end.</summary>
    private static string PhoneJpeg(string dir)
    {
        var path = Path.Combine(dir, "phone.jpg");
        using (var photo = Fixtures.Photo(320, 240))
        {
            photo.SetProfile(Fixtures.ExifWithThumbnail(SmallJpeg(photo), "PetalCam"));
            photo.Write(path, MagickFormat.Jpeg);
        }
        File.AppendAllText(path, "MPF-TRAILER-GAIN-MAP");
        return path;
    }

    [Fact]
    public async Task A_photo_put_in_a_pdf_takes_no_camera_or_trailer_along()
    {
        var dir = Fixtures.NewDirectory();
        var jpeg = PhoneJpeg(dir);
        var created = Path.Combine(dir, "created.pdf");
        await PdfCreator.CreateAsync([jpeg], created);
        var converted = Path.Combine(dir, "converted.pdf");
        await new ImageConverter().ConvertAsync(new ConversionJob(jpeg, F.Jpg, F.Pdf, converted, ConversionSettings.Default), null, CancellationToken.None);
        foreach (var pdf in new[] { created, converted })
        {
            var text = Encoding.Latin1.GetString(File.ReadAllBytes(pdf));
            Assert.DoesNotContain("PetalCam", text);
            Assert.DoesNotContain("MPF-TRAILER", text);
            var (pages, first) = await Fixtures.RenderPdfAsync(pdf);
            Assert.Equal(1u, pages);
            first.Dispose();
        }
    }

    [Fact]
    public async Task A_cropped_photo_keeps_no_thumbnail_of_what_was_cut_off()
    {
        var dir = Fixtures.NewDirectory();
        var input = Path.Combine(dir, "photoshop.jpg");
        using (var photo = Fixtures.Photo(320, 240))
        {
            var thumbnail = Encoding.ASCII.GetBytes("THUMB-OF-THE-WHOLE-PICTURE");
            photo.SetProfile(new ImageProfile("8bim", JpegFile.WriteResources([(1036, [], thumbnail), (1005, [], new byte[16])])));
            photo.SetProfile(new XmpProfile(Encoding.UTF8.GetBytes(
                "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
                "<rdf:Description xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmlns:xmpGImg=\"http://ns.adobe.com/xap/1.0/g/img/\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\">" +
                "<dc:format>KEEP-THIS-TITLE</dc:format><xmp:Thumbnails><rdf:Alt><rdf:li><xmpGImg:image>XMP-THUMB-DATA</xmpGImg:image></rdf:li></rdf:Alt></xmp:Thumbnails>" +
                "</rdf:Description></rdf:RDF></x:xmpmeta>")));
            photo.Write(input, MagickFormat.Jpeg);
        }
        Assert.Contains("THUMB-OF-THE-WHOLE-PICTURE", Encoding.Latin1.GetString(File.ReadAllBytes(input)));

        var output = Path.Combine(dir, "cropped.jpg");
        await ImageCropper.CropAsync(input, output, new PixelRect(0, 0, 100, 100));
        var text = Encoding.Latin1.GetString(File.ReadAllBytes(output));
        Assert.DoesNotContain("THUMB-OF-THE-WHOLE-PICTURE", text);
        Assert.DoesNotContain("XMP-THUMB-DATA", text);
        Assert.Contains("KEEP-THIS-TITLE", text);
    }

    [Fact]
    public async Task An_erased_or_watermarked_photo_keeps_no_thumbnail_of_the_original()
    {
        var dir = Fixtures.NewDirectory();
        var input = PhoneJpeg(dir);
        using (var image = ObjectEraser.Load(input))
        {
            var erased = Path.Combine(dir, "erased.jpg");
            await ObjectEraser.SaveAsync(image, erased);
            using var saved = new MagickImage(erased);
            Assert.Equal(0u, saved.GetExifProfile()?.ThumbnailLength ?? 0u);
            Assert.Equal("PetalCam", saved.GetExifProfile()?.GetValue(ExifTag.Make)?.Value);
        }
        var stamped = Path.Combine(dir, "stamped.jpg");
        await ImageOverlay.CompositeAsync(input, stamped, (w, h) =>
        {
            using var layer = new MagickImage(MagickColors.Transparent, (uint)w, (uint)h);
            return layer.ToByteArray(MagickFormat.Png);
        });
        using var result = new MagickImage(stamped);
        Assert.Equal(0u, result.GetExifProfile()?.ThumbnailLength ?? 0u);
    }

    /// <summary>A three-page TIFF, each page its own colour and size, as a scan or a fax comes.</summary>
    private static string ThreePages(string dir)
    {
        var path = Path.Combine(dir, "scan.tiff");
        using var pages = new MagickImageCollection();
        pages.Add(new MagickImage(new MagickColor(200, 30, 30), 120, 80));
        pages.Add(new MagickImage(new MagickColor(30, 200, 30), 100, 90));
        pages.Add(new MagickImage(new MagickColor(30, 30, 200), 80, 120));
        pages.Write(path, MagickFormat.Tiff);
        return path;
    }

    private static int Frames(string tiff) => MagickImageInfo.ReadCollection(tiff).Count();

    [Fact]
    public async Task Every_page_of_a_tiff_comes_through()
    {
        var dir = Fixtures.NewDirectory();
        var tiff = ThreePages(dir);
        Assert.Equal([0, 1, 2], ImageLoader.Pages(tiff, F.Tiff));

        var created = Path.Combine(dir, "created.pdf");
        Assert.Equal(3, await PdfCreator.CreateAsync([tiff], created));
        Assert.Equal(3, Fixtures.CountPdfPages(created));
        var converted = Path.Combine(dir, "converted.pdf");
        await new ImageConverter().ConvertAsync(new ConversionJob(tiff, F.Tiff, F.Pdf, converted, ConversionSettings.Default), null, CancellationToken.None);
        Assert.Equal(3, Fixtures.CountPdfPages(converted));

        var pngs = await new ImageConverter().ConvertAsync(new ConversionJob(tiff, F.Tiff, F.Png, Path.Combine(dir, "scan.png"), ConversionSettings.Default), null, CancellationToken.None);
        Assert.Equal(["scan 1.png", "scan 2.png", "scan 3.png"], pngs.OutputPaths.Select(Path.GetFileName));
        using (var third = new MagickImage(pngs.OutputPaths[2]))
            Assert.Equal((80u, 120u), (third.Width, third.Height));

        var small = Path.Combine(dir, "small.tiff");
        await ImageTransformer.TransformAsync(tiff, small, new ImageTransform { Mode = ResizeMode.Percent, Percent = 50 });
        using (var pages = new MagickImageCollection(small))
        {
            Assert.Equal([(60u, 40u), (50u, 45u), (40u, 60u)], pages.Select(p => (p.Width, p.Height)));
            Fixtures.AssertColor(new MagickColor(30, 30, 200), Fixtures.PixelAt((MagickImage)pages[2], 20, 30), 4, "third page");
        }
        var compressed = await ImageCompressor.CompressAsync(tiff, Path.Combine(dir, "compressed.tiff"), new ImageCompressOptions { Preset = CompressionPreset.Strong });
        Assert.Equal(3, Frames(compressed.OutputPath));
        var cropped = Path.Combine(dir, "cropped.tiff");
        await ImageCropper.CropAsync(tiff, cropped, new CropSpec.AspectRatio(1, 1));
        Assert.Equal(3, Frames(cropped));
        var stamped = Path.Combine(dir, "stamped.tiff");
        await ImageOverlay.CompositeAsync(tiff, stamped, (w, h) =>
        {
            using var layer = new MagickImage(MagickColors.Transparent, (uint)w, (uint)h);
            return layer.ToByteArray(MagickFormat.Png);
        });
        Assert.Equal(3, Frames(stamped));

        // Pages that can't all be kept are not dropped unseen.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ImageCropper.CropAsync(tiff, Path.Combine(dir, "one.jpg"), new CropSpec.AspectRatio(1, 1)));
        Assert.Equal(ToolSupport.PagesMessage, error.Message);
        Assert.False(File.Exists(Path.Combine(dir, "one.jpg")));
    }

    [Fact]
    public async Task A_moving_webp_is_not_made_still_by_a_tool()
    {
        var dir = Fixtures.NewDirectory();
        var webp = Path.Combine(dir, "moving.webp");
        using (var frames = new MagickImageCollection())
        {
            frames.Add(new MagickImage(MagickColors.Red, 40, 40) { AnimationDelay = 20 });
            frames.Add(new MagickImage(MagickColors.Blue, 40, 40) { AnimationDelay = 20 });
            frames.Write(webp, MagickFormat.WebP);
        }
        Assert.True(ImageFormats.IsAnimatedWebp(webp));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ImageTransformer.TransformAsync(webp, Path.Combine(dir, "small.webp"), new ImageTransform { Mode = ResizeMode.Percent, Percent = 50 }));
        Assert.Equal(ToolSupport.AnimatedMessage, error.Message);
        using var still = Fixtures.Photo(40, 40);
        Assert.False(ImageFormats.IsAnimatedWebp(Fixtures.Save(still, dir, F.Webp)));
    }

    [Fact]
    public async Task Ai_enlargement_keeps_the_colour_profile_and_the_metadata()
    {
        if (!AiUpscaler.IsReady)
            return;
        var dir = Fixtures.NewDirectory();
        var input = Path.Combine(dir, "wide.png");
        using (var image = Fixtures.Quadrants(64, 48))
        {
            image.SetProfile(ColorProfiles.AdobeRGB1998);
            image.SetProfile(Fixtures.ExifWithThumbnail(SmallJpeg(image), "PetalCam"));
            image.Write(input, MagickFormat.Png);
        }
        var output = Path.Combine(dir, "big.png");
        await ImageTransformer.TransformAsync(input, output, new ImageTransform { Mode = ResizeMode.Percent, Percent = 400, Enlarge = true, AiEnlarge = true });
        using var result = new MagickImage(output);
        Assert.Equal(256u, result.Width);
        Assert.Equal(ColorProfiles.AdobeRGB1998.Description, result.GetColorProfile()?.Description);
        Assert.Equal("PetalCam", result.GetExifProfile()?.GetValue(ExifTag.Make)?.Value);
    }

    [Fact]
    public void Colours_of_a_wide_gamut_picture_are_read_as_srgb()
    {
        using var image = new MagickImage(new MagickColor(200, 100, 50), 40, 40);
        image.SetProfile(ColorProfiles.AdobeRGB1998);
        using var expected = (MagickImage)image.Clone();
        expected.TransformColorSpace(ColorProfiles.SRGB);
        var want = Fixtures.PixelAt(expected, 5, 5);
        Assert.True(Math.Abs(want.R - 200) + Math.Abs(want.G - 100) + Math.Abs(want.B - 50) > 15, "the profile should matter here");

        var swatch = Swatches.Extract(image, 1)[0].Rgb;
        Fixtures.AssertColor(want, new MagickColor(swatch.R, swatch.G, swatch.B), 2, "swatch");
        var svg = ImageTracer.Trace(image, new TraceOptions(1)).Svg;
        Assert.Contains($"#{want.R:x2}{want.G:x2}{want.B:x2}", svg);
    }

    [Fact]
    public async Task Gimp_and_photoshop_blend_modes_are_drawn()
    {
        var dir = Fixtures.NewDirectory();
        var xcf = Path.Combine(dir, "shadow.xcf");
        File.WriteAllBytes(xcf, XcfWriter.Write(40, 40,
        [
            new XcfLayer("Shadow", 0, 0, 40, 40, (_, _) => (128, 128, 128, 255), Mode: 30),
            new XcfLayer("Old glow", 0, 0, 20, 40, (_, _) => (0, 0, 0, 255), Mode: 4),
            new XcfLayer("Red", 0, 0, 40, 40, (_, _) => (255, 0, 0, 255)),
        ]));
        var png = Path.Combine(dir, "shadow.png");
        await new ImageConverter().ConvertAsync(new ConversionJob(xcf, F.Xcf, F.Png, png, ConversionSettings.Default), null, CancellationToken.None);
        using (var image = new MagickImage(png))
        {
            // Multiply: grey over red darkens it, not covers it; a black Screen changes nothing.
            Fixtures.AssertColor(new MagickColor(128, 0, 0), Fixtures.PixelAt(image, 30, 20), 3, "multiplied");
            Fixtures.AssertColor(new MagickColor(128, 0, 0), Fixtures.PixelAt(image, 10, 20), 3, "screened then multiplied");
        }

        var psd = Path.Combine(dir, "shadow.psd");
        File.WriteAllBytes(psd, PsdWriter.Write(40, 40,
        [
            new TestLayer("Red", 0, 0, 40, 40, (255, 0, 0)),
            new TestLayer("Shadow", 0, 0, 40, 40, (128, 128, 128), Blend: "mul "),
        ], null));
        using var flat = ImageLoader.Load(psd);
        Fixtures.AssertColor(new MagickColor(128, 0, 0), Fixtures.PixelAt(flat, 20, 20), 3, "photoshop multiplied");
    }

    [Fact]
    public async Task Cleaning_a_webp_takes_its_content_credentials_away()
    {
        var dir = Fixtures.NewDirectory();
        string input;
        using (var image = Fixtures.Photo(60, 40))
            input = Fixtures.Save(image, dir, F.Webp);
        var file = WebpFile.Parse(File.ReadAllBytes(input));
        file.Chunks.Add(new WebpFile.Chunk("C2PA", Encoding.ASCII.GetBytes("MADE-BY-SOMEONE")));
        var tagged = Path.Combine(dir, "credentials.webp");
        File.WriteAllBytes(tagged, file.Build(null, null, null, 60, 40));
        Assert.Contains("MADE-BY-SOMEONE", Encoding.Latin1.GetString(File.ReadAllBytes(tagged)));

        var clean = Path.Combine(dir, "clean.webp");
        await ImageMetadata.RemoveAllAsync(tagged, clean);
        Assert.DoesNotContain("MADE-BY-SOMEONE", Encoding.Latin1.GetString(File.ReadAllBytes(clean)));
        using var back = new MagickImage(clean);
        Assert.Equal(60u, back.Width);
    }

    [Fact]
    public void A_logo_already_on_transparency_keeps_its_colour_when_the_background_is_dropped()
    {
        using var image = new MagickImage(MagickColors.Transparent, 200, 200);
        new ImageMagick.Drawing.Drawables().FillColor(MagickColors.Black).Circle(100, 100, 200, 100).Draw(image);
        var result = ImageTracer.Trace(image, new TraceOptions(1, DropBackground: true));
        Assert.Equal(1, result.Colours);
        Assert.Contains("fill=\"#000000\"", result.Svg);
    }

    [Fact]
    public async Task A_pdf_made_where_the_calendar_is_another_has_a_gregorian_date()
    {
        var dir = Fixtures.NewDirectory();
        using var image = Fixtures.Quadrants();
        var png = Fixtures.Save(image, dir, F.Png);
        var saved = CultureInfo.CurrentCulture;
        var hijri = new CultureInfo("ar-SA");
        hijri.DateTimeFormat.Calendar = new UmAlQuraCalendar();
        CultureInfo.CurrentCulture = hijri;
        try
        {
            var pdf = Path.Combine(dir, "dated.pdf");
            await PdfCreator.CreateAsync([png], pdf);
            Assert.Contains($"/CreationDate (D:{DateTime.Now.Year}", Encoding.Latin1.GetString(File.ReadAllBytes(pdf)));
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    [Fact]
    public async Task A_name_as_long_as_windows_allows_can_be_written()
    {
        var dir = Fixtures.NewDirectory();
        using var image = Fixtures.Quadrants();
        var png = Fixtures.Save(image, dir, F.Png);
        var output = Path.Combine(dir, new string('x', 240) + ".jpg");
        await new ImageConverter().ConvertAsync(new ConversionJob(png, F.Png, F.Jpg, output, ConversionSettings.Default), null, CancellationToken.None);
        Assert.True(File.Exists(output));
        Assert.Equal(["sample.png", Path.GetFileName(output)], Directory.GetFiles(dir).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void A_model_that_failed_to_load_is_tried_again()
    {
        if (ModelStore.Find(ModelCatalog.Upscaler) is not { } real)
            return;
        var dir = Fixtures.NewDirectory();
        var path = Path.Combine(dir, Path.GetFileName(real));
        File.WriteAllText(path, "not a model");
        Assert.ThrowsAny<Exception>(() => OnnxModel.Get(path, allowGpu: false));
        // The model and the weights it keeps beside it.
        foreach (var part in Directory.GetFiles(Path.GetDirectoryName(real)!, Path.GetFileNameWithoutExtension(real) + ".*"))
            File.Copy(part, Path.Combine(dir, Path.GetFileName(part)), overwrite: true);
        Assert.NotNull(OnnxModel.Get(path, allowGpu: false));
    }
}
