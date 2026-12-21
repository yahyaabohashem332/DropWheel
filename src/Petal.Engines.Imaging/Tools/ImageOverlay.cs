using ImageMagick;

namespace Petal.Engines.Imaging;

/// <summary>
/// Lays a transparent PNG over a picture, for watermarks. The caller draws the overlay at the
/// image's own size, so text can be laid out with the app's typography (including Arabic).
/// </summary>
public static class ImageOverlay
{
    /// <param name="overlay">Given the upright width and height, returns a PNG of exactly that size.</param>
    public static Task CompositeAsync(string inputPath, string outputPath, Func<int, int, byte[]> overlay, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            var format = ImageFormats.Detect(inputPath);
            using var image = ImageLoader.Load(inputPath, format);
            progress?.Report(0.35);
            void Stamp(MagickImage picture)
            {
                using var layer = new MagickImage(overlay((int)picture.Width, (int)picture.Height));
                cancellationToken.ThrowIfCancellationRequested();
                if (layer.Width != picture.Width || layer.Height != picture.Height)
                    layer.Resize(new MagickGeometry(picture.Width, picture.Height) { IgnoreAspectRatio = true });
                picture.Composite(layer, CompositeOperator.Over, Channels.All);
                // The embedded thumbnail would show the picture without its watermark.
                MetadataHygiene.AfterGeometryChange(picture);
            }
            Stamp(image);
            var target = ToolSupport.OutputFormat(outputPath, format);
            using var more = ToolSupport.MorePages(inputPath, format, target, page =>
            {
                Stamp(page);
                return page;
            });
            progress?.Report(0.6);
            await ImageWriter.WriteAsync(image, outputPath, target, ToolSupport.WriteOptions(image, format, target) with { MorePages = more.Pages }, cancellationToken);
            progress?.Report(1);
        }, cancellationToken);
}
