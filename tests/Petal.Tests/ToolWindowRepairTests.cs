using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Petal.App.Tools.Parts;
using Petal.App.Tools.Windows;

namespace Petal.Tests;

/// <summary>The tool windows' parts: trimming, collages, page grids, cropping, annotations and the names of files.</summary>
public sealed class ToolWindowRepairTests
{
    private static void OnSta(Action test)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception e) { failure = ExceptionDispatchInfo.Capture(e); }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    [Fact]
    public void A_range_past_the_end_of_a_short_recording_is_kept_inside_it()
    {
        OnSta(() =>
        {
            var timeline = new TrimTimeline(new Border()) { Duration = 4 };
            // A start typed beyond the end used to throw (Math.Clamp with its minimum above its maximum).
            timeline.SetRange(10, 10);
            Assert.InRange(timeline.Start, 0, 4);
            Assert.InRange(timeline.End, timeline.Start, 4);
            Assert.True(timeline.End > timeline.Start);
            timeline.SetRange(-3, 2);
            Assert.Equal(0, timeline.Start);
            Assert.Equal(2, timeline.End);
        });
    }

    [Theory]
    [InlineData(CollageLayout.Column)]
    [InlineData(CollageLayout.Row)]
    [InlineData(CollageLayout.Grid)]
    [InlineData(CollageLayout.Featured)]
    public void Wide_spacing_still_leaves_every_collage_cell_a_size(CollageLayout layout)
    {
        var options = new CollageOptions(layout, 3, 16 / 9.0, 1080, true, 120, 0, Colors.White);
        var cells = CollageComposer.Cells(30, options, new Size(1080, 608));
        Assert.Equal(30, cells.Count);
        Assert.All(cells, c => Assert.True(c.Width > 0 && c.Height > 0, $"{layout}: {c}"));
    }

    [Theory]
    [InlineData(0.8, "0.8 s")]
    [InlineData(2.0, "2 s")]
    [InlineData(0.004, "1/250 s")]
    [InlineData(0.0166667, "1/60 s")]
    public void Exposure_times_read_as_cameras_write_them(double seconds, string expected) =>
        Assert.Equal(expected, FileDetailsWindow.ExposureText(seconds).Replace(',', '.'));

    [Fact]
    public void Cropping_a_picture_smaller_than_the_handles_does_not_throw()
    {
        OnSta(() =>
        {
            var crop = new CropOverlay { SourceSize = new Size(5, 3) };
            crop.SetSize(100, 100);
            Assert.InRange(crop.Crop.Width, 0.1, 5);
            Assert.InRange(crop.Crop.Height, 0.1, 3);
            crop.SetSize(1, 1);
            Assert.True(crop.Crop.Width >= 1 && crop.Crop.Height >= 1);
        });
    }

    [Fact]
    public void Arabic_text_is_drawn_right_to_left_where_it_is_placed()
    {
        OnSta(() =>
        {
            Assert.Equal(FlowDirection.RightToLeft, TextAnnotation.DirectionOf("مرحبا بالعالم"));
            Assert.Equal(FlowDirection.LeftToRight, TextAnnotation.DirectionOf("Hello مرحبا"));
            Assert.Equal(FlowDirection.RightToLeft, TextAnnotation.DirectionOf("123 مرحبا"));
            var text = new TextAnnotation { Text = "مرحبا بالعالم", Position = new Point(100, 50), Weight = 4, Color = Colors.Red };
            var drawing = new DrawingGroup();
            using (var dc = drawing.Open())
                text.Draw(dc, BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4));
            var bounds = text.Bounds;
            bounds.Inflate(text.Weight * 2, text.Weight * 2);
            // Before, right-to-left text ran leftwards from its position: wholly outside its box.
            Assert.True(bounds.Contains(drawing.Bounds), $"{drawing.Bounds} outside {bounds}");
        });
    }

    [Theory]
    [InlineData(".jpe", true)]
    [InlineData(".DIB", true)]
    [InlineData(".png", true)]
    [InlineData(".jxl", false)]
    [InlineData(".tga", false)]
    public void Only_formats_written_as_themselves_keep_their_extension(string extension, bool writes) =>
        Assert.Equal(writes, ImageLoader.Writes(extension));
}

/// <summary>Parts that need the app's own look (its resources), so they share the one WPF application.</summary>
[Collection(PdfEditorWindowTests.OneApplication)]
public sealed class PageGridRepairTests
{
    [Fact]
    public void A_long_document_makes_one_card_and_one_thumbnail_for_each_page()
    {
        PdfEditorWindowTests.RunOnInterface(async () =>
        {
            int asked = 0;
            var grid = new PageGrid { ThumbnailLoader = _ => { Interlocked.Increment(ref asked); return Task.FromResult<ImageSource?>(null); } };
            grid.Load(200);
            Assert.Equal(200, grid.Pages.Count);
            Assert.Equal(200, grid.Children.Count);
            for (int i = 0; i < 50 && asked < 200; i++)
                await Task.Delay(20);
            // One render each: building the grid page by page used to ask again for every page before it.
            Assert.InRange(asked, 1, 200);
        });
    }
}
