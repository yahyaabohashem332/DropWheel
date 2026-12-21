using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Petal.App.Input;
using Petal.App.Jobs;
using Petal.App.Tools.Parts;
using Petal.App.Tools.Windows;
using Petal.Core.Tools;
using Petal.Core.Util;

namespace Petal.Tests;

/// <summary>Parts of the video, picture and size windows that did something other than what was asked.</summary>
[Collection(PdfEditorWindowTests.OneApplication)]
public sealed class ToolWindowPartsTests
{
    [Fact]
    public void Each_redaction_box_keeps_its_lane() => PdfEditorWindowTests.RunOnInterface(() =>
    {
        // The window is never shown: nothing is read from the video, and the path needn't exist.
        var file = Path.Combine(Path.GetTempPath(), "no such video.mp4");
        var window = new RedactVideoWindow(ToolRegistry.Get(ToolId.RedactVideo), [file], new JobRunner(null!), new ScreenPoint(0, 0));
        var first = window.Canvas.Add(new Rect(10, 10, 40, 40));
        var second = window.Canvas.Add(new Rect(60, 10, 40, 40));
        Assert.Equal(2, window.Lanes.Children.Count);
        Assert.All(window.Lanes.Children.OfType<DockPanel>(), row => Assert.IsType<RangeLane>(row.Children.OfType<Border>().Single().Child));
        window.Canvas.Remove(first);
        Assert.Single(window.Lanes.Children);
        Assert.NotNull(second);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public void A_start_typed_past_the_end_keeps_a_range() => PdfEditorWindowTests.RunOnInterface(() =>
    {
        var timeline = new TrimTimeline(new Filmstrip()) { Duration = 10 };
        timeline.SetRange(99, 10);
        Assert.True(timeline.Start < timeline.End);
        Assert.Equal(10, timeline.End, 3);
        timeline.SetRange(2, 1);
        Assert.True(timeline.Start < timeline.End);
        return Task.CompletedTask;
    });

    [Fact]
    public void A_size_typed_for_a_crop_keeps_its_ratio() => PdfEditorWindowTests.RunOnInterface(() =>
    {
        var crop = new CropOverlay { SourceSize = new Size(1000, 500) };
        crop.Reset();
        crop.AspectRatio = 1;
        Assert.Equal(500, crop.Crop.Width, 1);
        // The width was typed: the height follows it.
        crop.SetSize(400, 500);
        Assert.Equal(new Size(400, 400), crop.Crop.Size);
        // The height was typed.
        crop.SetSize(400, 300);
        Assert.Equal(new Size(300, 300), crop.Crop.Size);
        return Task.CompletedTask;
    });

    [Fact]
    public void The_preview_turns_and_flips_as_the_saved_picture_does() => PdfEditorWindowTests.RunOnInterface(() =>
    {
        // The engine turns a quarter to the right first, then mirrors left to right: right goes down, down goes right.
        var matrix = ResizeImageWindow.PreviewTurn(90, true, false).Value;
        Assert.Equal(new Point(0, 1), Round(matrix.Transform(new Point(1, 0))));
        Assert.Equal(new Point(1, 0), Round(matrix.Transform(new Point(0, 1))));
        return Task.CompletedTask;
    });

    private static Point Round(Point p) => new(Math.Round(p.X, 6) + 0, Math.Round(p.Y, 6) + 0);

    [Fact]
    public void Digits_of_any_script_are_read_as_numbers()
    {
        Assert.Equal("1250", PlainNumbers.Digits("۱۲۵۰"));
        Assert.Equal("1250", PlainNumbers.Digits("١٢٥٠"));
        Assert.Equal("12a5", PlainNumbers.Digits("12a٥"));
    }
}
