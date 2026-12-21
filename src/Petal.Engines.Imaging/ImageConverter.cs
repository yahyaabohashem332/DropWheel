using ImageMagick;
using Petal.Core.Formats;
using Petal.Core.Jobs;
using F = Petal.Core.Formats.Formats;

namespace Petal.Engines.Imaging;

/// <summary>
/// Raster and SVG conversions to any raster format or PDF. Decoding and most encoders are
/// ImageMagick; HEIC is read by Windows and encoded with Windows' HEVC encoder into a built-in HEIF muxer, and PDFs are
/// written directly (JPEGs are embedded without re-compression).
/// </summary>
public sealed class ImageConverter : IConverter, IResaver
{
    public string Name => "ImageMagick";

    public bool CanResave(FileFormat format) =>
        format.Family == FormatFamily.Image && format.CanWrite && (format != F.Heic || HeifWriter.IsAvailable);

    public bool CanConvert(FileFormat from, FileFormat to) =>
        from.Family is FormatFamily.Image or FormatFamily.Vector &&
        (to.Family == FormatFamily.Image || to == F.Pdf) &&
        to.CanWrite &&
        (to != F.Heic || HeifWriter.IsAvailable) &&
        // Illustrator and EPS become vector PDFs elsewhere, not pictures in a PDF.
        !(to == F.Pdf && (from == F.Ai || from == F.Eps));

    public Task<JobResult> ConvertAsync(ConversionJob job, IProgress<double>? progress, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(0.02);

            // Trust the bytes over the extension: a ".jpg" that is really a PNG still converts.
            var actual = ImageFormats.Detect(job.InputPath) ?? job.From;
            var load = new LoadOptions
            {
                SvgDensity = Math.Max(96, job.Settings.RenderDpi / 2.0),
                SvgMinLongEdge = job.To == F.Ico ? 256 : 0,
                DrawingDpi = Math.Clamp(job.Settings.RenderDpi, 72, 1200),
            };
            var pages = ImageLoader.Pages(job.InputPath, actual);
            if (pages.Count > 1 && job.To == F.Pdf)
                return JobResult.Single(await PdfPagesAsync(job, actual, load, pages, progress, cancellationToken));
            if (pages.Count > 1 && job.To != F.Tiff)
                return new JobResult(await EachPageAsync(job, actual, load, pages, progress, cancellationToken));

            using var image = ImageLoader.Load(job.InputPath, actual, load);
            cancellationToken.ThrowIfCancellationRequested();
            bool shrunk = Shrink(image, job.Settings.MaxLongEdge);
            using var more = pages.Count > 1 ? ToolSupport.MorePages(job.InputPath, actual, job.To, page =>
            {
                Shrink(page, job.Settings.MaxLongEdge);
                return page;
            }) : new PageSet([]);
            progress?.Report(0.45);

            var options = new ImageWriteOptions
            {
                Quality = Math.Clamp(job.Settings.ImageQuality, 1, 100),
                PdfJpegSource = actual == F.Jpg && !shrunk ? job.InputPath : null,
                PdfPreferJpeg = ImageFormats.IsLossy(actual),
                KeepMetadata = job.Settings.KeepMetadata,
                MorePages = more.Pages,
            };
            await ImageWriter.WriteAsync(image, job.OutputPath, job.To, options, cancellationToken);
            // The RAW decoder keeps no metadata: copy the camera's (date, camera, lens, exposure, place).
            if (actual == F.Raw && job.Settings.KeepMetadata && job.To != F.Pdf && job.To != F.Ico && job.To != F.Bmp)
                await RawMetadata.CopyAsync(job.InputPath, job.OutputPath, cancellationToken);
            progress?.Report(1);
            return JobResult.Single(job.OutputPath);
        }, cancellationToken);

    /// <summary>A TIFF of several pages as a PDF of as many, read one page at a time.</summary>
    private static async Task<string> PdfPagesAsync(ConversionJob job, FileFormat format, LoadOptions load, IReadOnlyList<int> pages,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        using var file = AtomicFile.Create(job.OutputPath);
        await using (var fs = new FileStream(file.TempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
        {
            var pdf = new PdfDocumentWriter(fs);
            for (int i = 0; i < pages.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var image = ImageLoader.Load(job.InputPath, format, load with { Page = pages[i] });
                Shrink(image, job.Settings.MaxLongEdge);
                pdf.AddFittedPage(PdfImage.FromMagick(image, image.Compression == CompressionMethod.JPEG, Math.Clamp(job.Settings.ImageQuality, 1, 100), keepIcc: true));
                progress?.Report(0.05 + 0.9 * (i + 1) / pages.Count);
            }
            pdf.Finish();
        }
        cancellationToken.ThrowIfCancellationRequested();
        file.Commit();
        progress?.Report(1);
        return job.OutputPath;
    }

    /// <summary>A TIFF of several pages as a picture a page, in a folder named after it, as a PDF's pages are.</summary>
    private static async Task<IReadOnlyList<string>> EachPageAsync(ConversionJob job, FileFormat format, LoadOptions load, IReadOnlyList<int> pages,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(job.OutputPath))!;
        var stem = Petal.Core.Formats.Formats.BaseName(job.InputPath);
        var folder = OutputNaming.Unique(dir, stem, null);
        var staging = folder + ".petal-tmp";
        Directory.CreateDirectory(staging);
        try
        {
            var written = new List<string>();
            for (int i = 0; i < pages.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var image = ImageLoader.Load(job.InputPath, format, load with { Page = pages[i] });
                Shrink(image, job.Settings.MaxLongEdge);
                var name = $"{stem} {i + 1}.{job.To.WriteExtension}";
                await ImageWriter.WriteAsync(image, Path.Combine(staging, name), job.To, new ImageWriteOptions
                {
                    Quality = Math.Clamp(job.Settings.ImageQuality, 1, 100),
                    KeepMetadata = job.Settings.KeepMetadata,
                }, cancellationToken);
                written.Add(name);
                progress?.Report(0.05 + 0.9 * (i + 1) / pages.Count);
            }
            Directory.Move(staging, folder);
            progress?.Report(1);
            return written.Select(n => Path.Combine(folder, n)).ToList();
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Scales the image down so its longest side is at most <paramref name="maxLongEdge"/>; 0 does nothing.</summary>
    internal static bool Shrink(MagickImage image, int maxLongEdge)
    {
        if (maxLongEdge <= 0 || Math.Max(image.Width, image.Height) <= maxLongEdge)
            return false;
        var (w, h) = ImageTransformer.TargetSize((int)image.Width, (int)image.Height,
            new ImageTransform { Mode = ResizeMode.Fit, Width = maxLongEdge, Height = maxLongEdge });
        image.FilterType = FilterType.Lanczos;
        image.Resize(new MagickGeometry((uint)w, (uint)h) { IgnoreAspectRatio = true });
        image.ResetPage();
        MetadataHygiene.AfterGeometryChange(image);
        return true;
    }
}
