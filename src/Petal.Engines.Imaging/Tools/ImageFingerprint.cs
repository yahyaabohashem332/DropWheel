using System.Numerics;
using ImageMagick;
using Petal.Core.Formats;

namespace Petal.Engines.Imaging;

/// <param name="Hash">64-bit difference hash of the upright picture.</param>
public sealed record ImagePrint(ulong Hash, int Width, int Height)
{
    public double Aspect => Height == 0 ? 0 : (double)Width / Height;

    /// <summary>The picture at 16 × 16, with its colours and what shows through it (red, green, blue, alpha).</summary>
    public byte[] Look { get; init; } = [];

    /// <summary>
    /// Whether two pictures whose hashes are alike are the same picture. The hash only knows where the picture gets darker
    /// from left to right: every plain background, blank page and white icon on a transparent ground has the same one. So
    /// their colours are compared, on white and on black, and may differ by no more than saving again makes them, and by
    /// less the plainer they are; one with nothing in it to tell it by is like no other.
    /// </summary>
    public bool SamePicture(ImagePrint other)
    {
        if (Look.Length == 0 || Look.Length != other.Look.Length || Contrast < 2)
            return false;
        double most = Math.Min(8, Contrast * 0.25) * (Look.Length / 4 * 3);
        foreach (int ground in (int[])[255, 0])
        {
            double apart = 0;
            for (int i = 0; i < Look.Length; i += 4)
            {
                for (int c = 0; c < 3; c++)
                    apart += Math.Abs(On(ground, Look, i, c) - On(ground, other.Look, i, c));
                if (apart > most)
                    return false;
            }
        }
        return true;
    }

    private double? _contrast;

    private double Contrast => _contrast ??= Math.Max(Spread(255), Spread(0));

    /// <summary>How much the picture's cells differ from each other in brightness, on a ground.</summary>
    private double Spread(int ground)
    {
        var light = new double[Look.Length / 4];
        for (int i = 0; i < light.Length; i++)
            light[i] = On(ground, Look, i * 4, 0) * 0.3 + On(ground, Look, i * 4, 1) * 0.59 + On(ground, Look, i * 4, 2) * 0.11;
        double mean = light.Average();
        return Math.Sqrt(light.Average(v => (v - mean) * (v - mean)));
    }

    private static double On(int ground, byte[] look, int pixel, int channel) =>
        ground + (look[pixel + channel] - ground) * look[pixel + 3] / 255.0;
}

/// <summary>
/// A short fingerprint of what a picture looks like (a difference hash): the same photo resized,
/// re-saved as another format or lightly edited keeps nearly the same 64 bits.
/// </summary>
public static class ImageFingerprint
{
    /// <summary>The picture's fingerprint, or null when it can't be read.</summary>
    public static ImagePrint? Compute(string path)
    {
        try
        {
            var format = ImageFormats.Detect(path);
            MagickImage image;
            if (format == Formats.Jpg)
            {
                // JPEGs decode at an eighth of their size or less: plenty for 9 × 8 pixels.
                var settings = new MagickReadSettings();
                settings.SetDefine(MagickFormat.Jpeg, "size", "128x128");
                image = new MagickImage(path, settings);
                var info = new MagickImageInfo(path);
                using (image)
                {
                    image.AutoOrient();
                    // The reduced decode keeps the proportions: turned upright, the long side shows which way.
                    bool turned = image.Width > image.Height != info.Width > info.Height;
                    return Of(image, (int)(turned ? info.Height : info.Width), (int)(turned ? info.Width : info.Height));
                }
            }
            using (image = ImageLoader.Load(path, format))
            {
                image.AutoOrient();
                return Of(image, (int)image.Width, (int)image.Height);
            }
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    private static ImagePrint Of(MagickImage image, int width, int height)
    {
        byte[] look;
        using (var small = image.Clone())
        {
            if (small.ColorSpace != ColorSpace.sRGB)
                small.ColorSpace = ColorSpace.sRGB;
            small.FilterType = FilterType.Box;
            small.Resize(new MagickGeometry(16, 16) { IgnoreAspectRatio = true });
            using var pixels = small.GetPixels();
            look = pixels.ToByteArray(PixelMapping.RGBA) ?? [];
        }
        ImageWriter.FlattenOnWhite(image);
        image.ColorType = ColorType.Grayscale;
        image.FilterType = FilterType.Box;
        image.Resize(new MagickGeometry(9, 8) { IgnoreAspectRatio = true });
        var gray = image.GetPixels().ToByteArray(PixelMapping.RGB) ?? [];
        ulong hash = 0;
        int bit = 0;
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                int left = gray[(y * 9 + x) * 3], right = gray[(y * 9 + x + 1) * 3];
                if (left > right)
                    hash |= 1UL << bit;
                bit++;
            }
        }
        return new ImagePrint(hash, width, height) { Look = look };
    }

    /// <summary>How many of the 64 bits differ: 0 is the same picture, up to about 8 a near copy.</summary>
    public static int Distance(ulong a, ulong b) => BitOperations.PopCount(a ^ b);
}
