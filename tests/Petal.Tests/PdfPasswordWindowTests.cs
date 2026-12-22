using System.IO;
using System.Reflection;
using System.Windows.Controls;
using Petal.App.Tools.Windows;
using Petal.Core.Tools;

namespace Petal.Tests;

/// <summary>The password window with a PDF it can't read: left out and said, never an empty window.</summary>
[Collection(PdfEditorWindowTests.OneApplication)]
public sealed class PdfPasswordWindowTests
{
    [Fact]
    public void A_damaged_pdf_is_left_out_and_said() => PdfEditorWindowTests.RunOnInterface(async () =>
    {
        var dir = Path.Combine(Path.GetTempPath(), "petal-password-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var good = Path.Combine(dir, "form.pdf");
        Petal.Engines.Documents.Pdf.PdfSampleForm.Write(good);
        var damaged = Path.Combine(dir, "damaged.pdf");
        File.WriteAllText(damaged, "%PDF-1.7\ncut short");
        try
        {
            var both = await Opened([damaged, good]);
            Assert.Equal([good], Field<IReadOnlyList<string>>(both, "_targets"));
            Assert.Equal("Protect with a password", Field<TextBlock>(both, "_heading").Text);
            Assert.Contains("1 file couldn't be read and is skipped.", Words(both));
            both.Close();

            var alone = await Opened([damaged]);
            Assert.Equal("This PDF couldn't be read", Field<TextBlock>(alone, "_heading").Text);
            Assert.Empty(Field<IReadOnlyList<string>>(alone, "_targets"));
            var button = Base<System.Windows.Controls.Button>(alone, "PrimaryButton");
            Assert.Equal("Close", button.Content);
            Assert.True(button.IsEnabled);
            // Its one button closes the window and does nothing else.
            button.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Task.Delay(50);
            Assert.False(alone.IsVisible);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    });

    private static async Task<PdfPasswordWindow> Opened(IReadOnlyList<string> files)
    {
        var window = new PdfPasswordWindow(ToolRegistry.Get(ToolId.ProtectPdf), files, new Petal.App.Jobs.JobRunner(null!), new Petal.App.Input.ScreenPoint(-20000, -20000))
        {
            ShowActivated = false,
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
        };
        window.Show();
        var heading = Field<TextBlock>(window, "_heading");
        for (int i = 0; i < 100 && heading.Text == "Checking…"; i++)
            await Task.Delay(50);
        return window;
    }

    private static T Field<T>(object window, string name) =>
        (T)window.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;

    private static T Base<T>(object window, string name) =>
        (T)typeof(Petal.App.Tools.ToolWindow).GetProperty(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!.GetValue(window)!;

    private static string Words(PdfPasswordWindow window) =>
        string.Join("\n", Field<StackPanel>(window, "_form").Children.OfType<TextBlock>().Select(t => t.Text));
}
