using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Petal.Engines.Documents.Util;

/// <summary>
/// Windows metafiles (EMF, and WMF with its placeable header) drawn to a picture by Windows' own GDI, as Word and
/// WordPad show them: Office and RTF files keep charts, equations and clip art this way. Drawn on white, since a
/// metafile has no transparency of its own. A file holding only EMF+ records (GDI+, no GDI copy) draws nothing
/// and is refused, as are metafiles that draw nothing at all.
/// </summary>
internal static class Metafiles
{
    private const uint PlaceableKey = 0x9AC6CDD7;

    /// <summary>Pixels for an inch of the picture: twice a screen's, so it stays sharp when printed.</summary>
    private const double Dpi = 192;

    private const int Longest = 2400;

    public static bool IsEmf(ReadOnlySpan<byte> b) =>
        b.Length >= 88 && BinaryPrimitives.ReadUInt32LittleEndian(b) == 1 && BinaryPrimitives.ReadUInt32LittleEndian(b[40..]) == 0x464D4520;

    public static bool IsPlaceableWmf(ReadOnlySpan<byte> b) =>
        b.Length > 22 + 18 && BinaryPrimitives.ReadUInt32LittleEndian(b) == PlaceableKey;

    /// <summary>
    /// A raw WMF (as RTF's \wmetafile holds it) with the placeable header that gives its size, here in twips
    /// (1440 an inch). Sizes past what the header's 16-bit numbers hold are given in coarser units.
    /// </summary>
    public static byte[] Placeable(ReadOnlySpan<byte> wmf, int widthTwips, int heightTwips)
    {
        int inch = 1440, w = Math.Max(1, widthTwips), h = Math.Max(1, heightTwips);
        while (w > short.MaxValue || h > short.MaxValue)
        {
            inch /= 2;
            w /= 2;
            h /= 2;
        }
        var bytes = new byte[22 + wmf.Length];
        var head = bytes.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(head, PlaceableKey);
        BinaryPrimitives.WriteInt16LittleEndian(head[10..], (short)Math.Max(1, w));
        BinaryPrimitives.WriteInt16LittleEndian(head[12..], (short)Math.Max(1, h));
        BinaryPrimitives.WriteUInt16LittleEndian(head[14..], (ushort)Math.Max(1, inch));
        ushort sum = 0;
        for (var i = 0; i < 20; i += 2)
            sum ^= BinaryPrimitives.ReadUInt16LittleEndian(head[i..]);
        BinaryPrimitives.WriteUInt16LittleEndian(head[20..], sum);
        wmf.CopyTo(head[22..]);
        return bytes;
    }

    /// <summary>The metafile drawn as a PNG, or null when it isn't one, or draws nothing.</summary>
    public static NormalizedImage? Render(byte[] bytes)
    {
        IntPtr emf;
        double widthMm, heightMm;
        if (IsEmf(bytes))
        {
            // rclFrame: the picture's size in hundredths of a millimetre.
            var frame = bytes.AsSpan(24);
            widthMm = (BinaryPrimitives.ReadInt32LittleEndian(frame[8..]) - BinaryPrimitives.ReadInt32LittleEndian(frame)) / 100.0;
            heightMm = (BinaryPrimitives.ReadInt32LittleEndian(frame[12..]) - BinaryPrimitives.ReadInt32LittleEndian(frame[4..])) / 100.0;
            emf = SetEnhMetaFileBits((uint)bytes.Length, bytes);
        }
        else if (IsPlaceableWmf(bytes))
        {
            var head = bytes.AsSpan();
            var inch = Math.Max(1, (int)BinaryPrimitives.ReadUInt16LittleEndian(head[14..]));
            widthMm = Math.Abs(BinaryPrimitives.ReadInt16LittleEndian(head[10..]) - BinaryPrimitives.ReadInt16LittleEndian(head[6..])) * 25.4 / inch;
            heightMm = Math.Abs(BinaryPrimitives.ReadInt16LittleEndian(head[12..]) - BinaryPrimitives.ReadInt16LittleEndian(head[8..])) * 25.4 / inch;
            var picture = new MetafilePicture { Mode = 8, Width = (int)(widthMm * 100), Height = (int)(heightMm * 100) };
            var body = bytes[22..];
            emf = SetWinMetaFileBits((uint)body.Length, body, IntPtr.Zero, ref picture);
        }
        else
            return null;
        if (emf == IntPtr.Zero)
            return null;
        try
        {
            if (!(widthMm > 0.1) || !(heightMm > 0.1) || widthMm > 10_000 || heightMm > 10_000)
                (widthMm, heightMm) = (100, 75);
            var scale = Math.Min(Dpi / 25.4, Longest / Math.Max(widthMm, heightMm));
            var width = Math.Clamp((int)Math.Round(widthMm * scale), 1, Longest);
            var height = Math.Clamp((int)Math.Round(heightMm * scale), 1, Longest);
            return Draw(emf, width, height);
        }
        finally
        {
            DeleteEnhMetaFile(emf);
        }
    }

    private static NormalizedImage? Draw(IntPtr emf, int width, int height)
    {
        var dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero)
            return null;
        var info = new BitmapInfoHeader
        {
            Size = Marshal.SizeOf<BitmapInfoHeader>(),
            Width = width,
            Height = -height, // top-down rows
            Planes = 1,
            BitCount = 32,
        };
        var dib = CreateDIBSection(dc, ref info, 0, out var bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero)
        {
            DeleteDC(dc);
            return null;
        }
        var old = SelectObject(dc, dib);
        try
        {
            PatBlt(dc, 0, 0, width, height, 0x00FF0062); // WHITENESS
            SetStretchBltMode(dc, 4); // HALFTONE: pictures inside the metafile are scaled smoothly
            var rect = new Rect { Right = width, Bottom = height };
            if (!PlayEnhMetaFile(dc, emf, ref rect))
                return null;
            GdiFlush();
            var pixels = new byte[width * height * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            var drew = false;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                drew |= pixels[i] != 255 || pixels[i + 1] != 255 || pixels[i + 2] != 255;
                pixels[i + 3] = 255; // GDI leaves the fourth byte as it found it
            }
            if (!drew)
                return null;
            using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
            Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
            return new NormalizedImage(ImageTools.EncodePng(bitmap), "image/png", width, height);
        }
        finally
        {
            SelectObject(dc, old);
            DeleteObject(dib);
            DeleteDC(dc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MetafilePicture
    {
        public int Mode, Width, Height;
        public IntPtr Handle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr SetEnhMetaFileBits(uint size, byte[] data);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SetWinMetaFileBits(uint size, byte[] data, IntPtr reference, ref MetafilePicture picture);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteEnhMetaFile(IntPtr emf);

    [DllImport("gdi32.dll")]
    private static extern bool PlayEnhMetaFile(IntPtr dc, IntPtr emf, ref Rect rect);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader info, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool PatBlt(IntPtr dc, int x, int y, int width, int height, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr dc, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();
}
