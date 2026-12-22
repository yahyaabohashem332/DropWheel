using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Petal.App.Settings;
using Petal.App.Tools.Parts;
using Petal.App.Wheels;

namespace Petal.Tests;

/// <summary>Beautify a Screenshot: a picture on a background, in a window's frame if asked.</summary>
public sealed class BeautifyTests
{
    private static readonly BackgroundFill White = BackgroundFill.Solid(Colors.White);

    [Fact]
    public void A_frame_adds_a_title_bar_in_proportion_to_the_picture()
    {
        var photo = new Size(400, 200);
        var plain = new BackgroundOptions(White, 20, 0, 0, BackgroundRatio.Auto);
        var framed = plain with { Frame = WindowFrame.Dark };
        Assert.Equal(0, BackgroundComposer.TitleBar(photo, plain));
        Assert.Equal(16, BackgroundComposer.TitleBar(photo, framed));
        Assert.Equal(new Size(440, 240), BackgroundComposer.CanvasSize(photo, plain));
        Assert.Equal(new Size(440, 256), BackgroundComposer.CanvasSize(photo, framed));
        // The ratio holds with the bar counted in.
        var square = BackgroundComposer.CanvasSize(photo, framed with { Ratio = BackgroundRatio.Square });
        Assert.Equal(square.Width, square.Height);
        Assert.Equal(440, square.Width);
    }

    [Theory]
    [InlineData(WindowFrame.Dark, 0x20)]
    [InlineData(WindowFrame.Light, 0xF3)]
    public void The_bar_sits_over_the_picture_and_the_picture_is_whole(WindowFrame frame, byte bar)
    {
        var (pixels, width, height) = OnSta(() =>
        {
            var photo = Solid(400, 200, Colors.Red);
            var image = BackgroundComposer.Render(photo, new BackgroundOptions(White, 20, 0, 0, BackgroundRatio.Auto, Frame: frame));
            return Read(image);
        });
        Assert.Equal((440, 256), (width, height));
        Color At(int x, int y)
        {
            int i = (y * width + x) * 4;
            return Color.FromArgb(pixels[i + 3], pixels[i + 2], pixels[i + 1], pixels[i]);
        }
        // Background, then the bar from y 20 to 36 (its left half has no buttons), then the picture to 236.
        Assert.Equal(Colors.White, At(5, 5));
        Assert.Equal(Color.FromRgb(bar, bar, bar), At(60, 26));
        Assert.Equal(Colors.Red, At(60, 40));
        Assert.Equal(Colors.Red, At(400, 234));
        Assert.Equal(Colors.White, At(220, 245));
        // Close, maximise and minimise are drawn in the ink of the bar's other shade, at its right end.
        Assert.Contains(Enumerable.Range(380, 40), x => At(x, 28) != Color.FromRgb(bar, bar, bar));
    }

    [Fact]
    public void Without_a_frame_the_picture_is_centred_as_before()
    {
        var (pixels, width, _) = OnSta(() => Read(BackgroundComposer.Render(Solid(100, 50, Colors.Blue),
            new BackgroundOptions(White, 10, 0, 0, BackgroundRatio.Auto))));
        Assert.Equal(120, width);
        int i = (10 * width + 10) * 4;
        Assert.Equal((byte)0xFF, pixels[i]);
        i = (9 * width + 10) * 4;
        Assert.Equal((byte)0xFF, pixels[i + 2]);
    }

    [Fact]
    public void A_remembered_fill_is_found_by_its_name()
    {
        Assert.Same(BackgroundFill.Gradients[3], BackgroundFill.Named(BackgroundFill.Gradients[3].Name));
        var solid = BackgroundFill.Named("#FF7A59");
        Assert.NotNull(solid);
        Assert.Equal("#FF7A59", solid!.Name);
        Assert.Null(BackgroundFill.Named(""));
        Assert.Null(BackgroundFill.Named("Image"));
        Assert.Null(BackgroundFill.Named("#nothing"));
    }

    [Fact]
    public void The_last_choices_are_kept_in_the_settings_file()
    {
        var settings = new AppSettings { Beautify = new BeautifySettings { Used = true, Fill = "Mint", Padding = 0.12, Frame = WindowFrame.Light, Ratio = BackgroundRatio.Widescreen, BlurPrivate = true } };
        var json = System.Text.Json.JsonSerializer.Serialize(settings, SettingsStore.Options);
        var back = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json, SettingsStore.Options)!;
        Assert.True(back.Beautify.Used);
        Assert.Equal("Mint", back.Beautify.Fill);
        Assert.Equal(0.12, back.Beautify.Padding);
        Assert.Equal(WindowFrame.Light, back.Beautify.Frame);
        Assert.Equal(BackgroundRatio.Widescreen, back.Beautify.Ratio);
        Assert.True(back.Beautify.BlurPrivate);
        Assert.Contains("\"Light\"", json);
        // Settings from before have none: the usual values.
        var old = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{}", SettingsStore.Options)!;
        Assert.False(old.Beautify.Used);
        Assert.Equal(WindowFrame.None, old.Beautify.Frame);
    }

    [Fact]
    public void The_screen_wheel_has_the_petal_and_older_ones_get_it_once()
    {
        Assert.Contains(WheelTemplates.Screen().Items, e => e.Action == "screen.beautify");
        var screen = WheelTemplates.Screen();
        screen.Items.RemoveAll(e => e.Action == "screen.beautify");
        var settings = new AppSettings { WheelsVersion = 4, Wheels = [WheelTemplates.Quick(), screen] };
        Assert.True(WheelTemplates.Upgrade(settings));
        int at = screen.Items.FindIndex(e => e.Action == "screen.private");
        Assert.Equal("screen.beautify", screen.Items[at + 1].Action);
        Assert.False(WheelTemplates.Upgrade(settings));
        Assert.Single(screen.Items, e => e.Action == "screen.beautify");
        Assert.NotNull(WheelActions.Get("screen.beautify"));
    }

    private static BitmapSource Solid(int width, int height, Color color)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
            (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (color.B, color.G, color.R, 255);
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static (byte[] Pixels, int Width, int Height) Read(BitmapSource image)
    {
        var bgra = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
        bgra.CopyPixels(pixels, bgra.PixelWidth * 4, 0);
        return (pixels, bgra.PixelWidth, bgra.PixelHeight);
    }

    private static T OnSta<T>(Func<T> work)
    {
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
            throw new Xunit.Sdk.XunitException("On the STA thread: " + error);
        return result;
    }
}
