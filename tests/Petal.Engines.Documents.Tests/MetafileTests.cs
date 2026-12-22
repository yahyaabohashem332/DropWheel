using System.Runtime.InteropServices;
using System.Text;
using Petal.Engines.Documents.IO;
using Petal.Engines.Documents.Model;
using Petal.Engines.Documents.Util;
using SkiaSharp;
using M = Petal.Engines.Documents.Model;

namespace Petal.Engines.Documents.Tests;

/// <summary>RTF's footnotes, and the WMF and EMF pictures of RTF and Word files, are kept.</summary>
public sealed class MetafileTests
{
    [Fact]
    public void Rtf_footnotes_are_marked_in_the_text_and_follow_it()
    {
        var doc = RtfReader.Parse(@"{\rtf1\ansi\deff0{\fonttbl{\f0 Arial;}{\f1\fcharset178 Arial;}}"
                                  + @"Word{\super\chftn}{\*\footnote\pard\plain{\super\chftn} The first note.\par} and "
                                  + @"more{\super\chftn}{\footnote\ftnalt\pard\plain\f1{\super\chftn} \'e3\'d1\'cd\'c8\'c7\par} after.\par"
                                  + @"{\v Hidden{\footnote Not a note.\par}}End.\par}");
        var paragraphs = doc.Blocks.OfType<M.Paragraph>().Select(p => p.Inlines.PlainText().Trim()).ToList();
        Assert.Equal("Word[1] and more[2] after.", paragraphs[0]);
        Assert.Equal("End.", paragraphs[1]);
        Assert.Single(doc.Blocks.OfType<HorizontalRule>());
        Assert.Equal("[1] The first note.", paragraphs[2]);
        Assert.Equal("[2] مرحبا", paragraphs[3]);
        Assert.Equal(4, paragraphs.Count);
    }

    [Fact]
    public void Rtf_footnote_with_binary_data_and_braces_ends_where_its_group_does()
    {
        var doc = RtfReader.Parse(@"{\rtf1\ansi A{\footnote\pard Brace \} and \{ inside {\i nested}.\par}B\par}");
        var paragraphs = doc.Blocks.OfType<M.Paragraph>().Select(p => p.Inlines.PlainText().Trim()).ToList();
        Assert.Equal(["A[1]B", "[1] Brace } and { inside nested."], paragraphs);
    }

    [Fact]
    public void Rtf_emf_picture_is_drawn()
    {
        var emf = Gdi.Emf();
        var doc = RtfReader.Parse(@"{\rtf1\ansi Before {\pict\emfblip\picwgoal1440\pichgoal720 " + Convert.ToHexString(emf) + @"} after\par}");
        var image = doc.Blocks.OfType<M.Paragraph>().Single().Inlines.OfType<InlineImage>().Single().Image;
        Assert.Equal("image/png", image.MediaType);
        Assert.Equal(72, image.WidthPt!.Value, 3);
        LeftRedRightWhite(image);
    }

    [Fact]
    public void Rtf_wmf_picture_is_drawn_at_its_goal_size()
    {
        var wmf = Gdi.Wmf();
        var doc = RtfReader.Parse(@"{\rtf1\ansi {\pict\wmetafile8\picw2540\pich1270\picwgoal1440\pichgoal720 " + Convert.ToHexString(wmf) + @"}\par}");
        // A paragraph holding only a picture is read as the picture.
        var image = doc.Blocks.OfType<ImageBlock>().Single().Image;
        // An inch by half an inch at 192 pixels an inch.
        Assert.Equal(192, image.PixelWidth);
        Assert.Equal(96, image.PixelHeight);
        LeftRedRightWhite(image);
    }

    [Fact]
    public void Wmf_without_a_goal_takes_picw_and_pich()
    {
        var doc = RtfReader.Parse(@"{\rtf1\ansi {\pict\wmetafile8\picw5080\pich2540 " + Convert.ToHexString(Gdi.Wmf()) + @"}\par}");
        var image = doc.Blocks.OfType<ImageBlock>().Single().Image;
        Assert.Equal(384, image.PixelWidth);
        Assert.Equal(192, image.PixelHeight);
    }

    [Fact]
    public void Word_files_emf_pictures_are_no_longer_dropped()
    {
        var normalized = ImageTools.Normalize(Gdi.Emf());
        Assert.NotNull(normalized);
        Assert.Equal("image/png", normalized.Value.MediaType);
        Assert.True(ImageTools.IsPng(normalized.Value.Bytes));
    }

    [Fact]
    public void A_metafile_that_draws_nothing_or_is_damaged_is_refused()
    {
        Assert.Null(ImageTools.Normalize(Gdi.Emf(draw: false)));
        var damaged = Gdi.Emf();
        Array.Clear(damaged, 88, damaged.Length - 88);
        Assert.Null(ImageTools.Normalize(damaged));
        Assert.Null(ImageTools.Normalize(Metafiles.Placeable(Encoding.ASCII.GetBytes("not a metafile at all"), 1440, 1440)));
    }

    [Fact]
    public void A_huge_size_is_held_to_the_longest_side()
    {
        var bytes = Metafiles.Placeable(Gdi.Wmf(), 1440 * 200, 1440 * 100);
        var normalized = ImageTools.Normalize(bytes);
        Assert.NotNull(normalized);
        Assert.Equal(2400, normalized.Value.Width);
        Assert.Equal(1200, normalized.Value.Height);
    }

    [Fact]
    public void A_tiff_picture_reaches_windows_decoder_instead_of_being_dropped()
    {
        // Before, Skia threw on TIFF before Windows was asked, so a Word or RTF file's TIFF pictures were lost.
        var normalized = ImageTools.Normalize(Tiff(40, 20));
        Assert.NotNull(normalized);
        Assert.Equal("image/png", normalized.Value.MediaType);
        Assert.Equal((40, 20), (normalized.Value.Width, normalized.Value.Height));
    }

    private static byte[] Tiff(int width, int height)
    {
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.TiffEncoderId, stream)
            .AsTask().GetAwaiter().GetResult();
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
            (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (0, 0, 255, 255);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
            (uint)width, (uint)height, 96, 96, pixels);
        encoder.FlushAsync().AsTask().GetAwaiter().GetResult();
        var bytes = new byte[stream.Size];
        using var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
        reader.LoadAsync((uint)stream.Size).AsTask().GetAwaiter().GetResult();
        reader.ReadBytes(bytes);
        return bytes;
    }

    private static void LeftRedRightWhite(ImageData image)
    {
        using var bitmap = SKBitmap.Decode(image.Bytes);
        var left = bitmap.GetPixel(bitmap.Width / 4, bitmap.Height / 2);
        var right = bitmap.GetPixel(bitmap.Width * 3 / 4, bitmap.Height / 2);
        Assert.True(left.Red > 200 && left.Green < 60 && left.Blue < 60, $"left {left}");
        Assert.True(right.Red > 240 && right.Green > 240 && right.Blue > 240, $"right {right}");
        Assert.Equal(255, left.Alpha);
    }

    /// <summary>Metafiles made by Windows itself: a red rectangle over the left half of a 100 × 50 picture.</summary>
    private static class Gdi
    {
        public static byte[] Emf(bool draw = true)
        {
            // An inch by half an inch, in hundredths of a millimetre.
            var frame = new Rect { Right = 2540, Bottom = 1270 };
            var dc = CreateEnhMetaFileW(IntPtr.Zero, null, ref frame, null);
            Assert.NotEqual(IntPtr.Zero, dc);
            SetMapMode(dc, 8);
            SetWindowExtEx(dc, 100, 50, IntPtr.Zero);
            // The viewport is the frame in the reference screen's pixels (HORZRES per HORZSIZE millimetres).
            SetViewportExtEx(dc, 254 * GetDeviceCaps(dc, 8) / (GetDeviceCaps(dc, 4) * 10), 127 * GetDeviceCaps(dc, 10) / (GetDeviceCaps(dc, 6) * 10), IntPtr.Zero);
            if (draw)
                Fill(dc);
            var emf = CloseEnhMetaFile(dc);
            try
            {
                var size = GetEnhMetaFileBits(emf, 0, null);
                var bytes = new byte[size];
                GetEnhMetaFileBits(emf, size, bytes);
                return bytes;
            }
            finally
            {
                DeleteEnhMetaFile(emf);
            }
        }

        /// <summary>A raw WMF, as RTF's \wmetafile holds it (no placeable header).</summary>
        public static byte[] Wmf()
        {
            var dc = CreateMetaFileW(null);
            Assert.NotEqual(IntPtr.Zero, dc);
            SetWindowOrgEx(dc, 0, 0, IntPtr.Zero);
            SetWindowExtEx(dc, 100, 50, IntPtr.Zero);
            Fill(dc);
            var wmf = CloseMetaFile(dc);
            try
            {
                var size = GetMetaFileBitsEx(wmf, 0, null);
                var bytes = new byte[size];
                GetMetaFileBitsEx(wmf, size, bytes);
                return bytes;
            }
            finally
            {
                DeleteMetaFile(wmf);
            }
        }

        private static void Fill(IntPtr dc)
        {
            var brush = CreateSolidBrush(0x0000FF); // COLORREF is 0x00BBGGRR
            var pen = GetStockObject(8); // NULL_PEN
            var oldBrush = SelectObject(dc, brush);
            var oldPen = SelectObject(dc, pen);
            Rectangle(dc, 0, 0, 51, 51);
            SelectObject(dc, oldBrush);
            SelectObject(dc, oldPen);
            DeleteObject(brush);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateEnhMetaFileW(IntPtr reference, string? file, ref Rect frame, string? description);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CloseEnhMetaFile(IntPtr dc);

        [DllImport("gdi32.dll")]
        private static extern uint GetEnhMetaFileBits(IntPtr emf, uint size, byte[]? data);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteEnhMetaFile(IntPtr emf);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateMetaFileW(string? file);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CloseMetaFile(IntPtr dc);

        [DllImport("gdi32.dll")]
        private static extern uint GetMetaFileBitsEx(IntPtr wmf, uint size, byte[]? data);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteMetaFile(IntPtr wmf);

        [DllImport("gdi32.dll")]
        private static extern int SetMapMode(IntPtr dc, int mode);

        [DllImport("gdi32.dll")]
        private static extern bool SetWindowExtEx(IntPtr dc, int x, int y, IntPtr old);

        [DllImport("gdi32.dll")]
        private static extern bool SetWindowOrgEx(IntPtr dc, int x, int y, IntPtr old);

        [DllImport("gdi32.dll")]
        private static extern bool SetViewportExtEx(IntPtr dc, int x, int y, IntPtr old);

        [DllImport("gdi32.dll")]
        private static extern int GetDeviceCaps(IntPtr dc, int index);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(uint color);

        [DllImport("gdi32.dll")]
        private static extern IntPtr GetStockObject(int index);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr obj);

        [DllImport("gdi32.dll")]
        private static extern bool Rectangle(IntPtr dc, int left, int top, int right, int bottom);
    }
}
