using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Petal.App.Screen;
using Petal.Core.Models;
using Xunit;
using Xunit.Abstractions;
using static Petal.App.Interop.NativeMethods;

namespace Petal.Tests;

/// <summary>
/// Live Translation running for real: a game's dialogue box in a window on the screen, read by Windows and translated by
/// the model on this PC as its lines change. Gated: PETAL_LIVETRANSLATE names a folder with the English → Arabic
/// translation model (opus-mt-en-ar-*).
/// </summary>
public class LiveTranslationRunTests(ITestOutputHelper output)
{
    [Fact]
    public void Each_line_of_a_game_is_translated_once_it_is_written_out()
    {
        var models = Environment.GetEnvironmentVariable("PETAL_LIVETRANSLATE");
        if (string.IsNullOrEmpty(models))
            return;
        string? failure = null;
        var log = new List<string>();
        var thread = new Thread(() =>
        {
            try
            {
                Run(models, log);
            }
            catch (Exception ex)
            {
                failure = ex.ToString();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        foreach (var line in log)
            output.WriteLine(line);
        Assert.Null(failure);
    }

    private static void Run(string models, List<string> log)
    {
        var before = ModelStore.Folder;
        ModelStore.Folder = models;
        Petal.App.Settings.SettingsStore.Current.TranslateInto = "ar";
        var laid = new List<(double At, IReadOnlyList<string> Lines, IReadOnlyList<string> Translated)>();
        var clock = Stopwatch.StartNew();
        void OnLaid(IReadOnlyList<string> lines, IReadOnlyList<string> translated) => laid.Add((clock.Elapsed.TotalSeconds, lines, translated));
        LiveTranslation.Laid += OnLaid;
        void OnSaid(string text) => log.Add($"{clock.Elapsed.TotalSeconds:0.0}s says: {text}");
        LiveTranslation.Said += OnSaid;
        var speaker = new TextBlock { FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xC9, 0x6B)), Text = "Old Mara" };
        var words = new TextBlock { FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        var game = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Topmost = true,
            ShowActivated = false,
            ShowInTaskbar = false,
            Left = 80,
            Top = 80,
            Width = 760,
            Height = 170,
            Background = new SolidColorBrush(Color.FromRgb(0x14, 0x12, 0x1C)),
            Content = new StackPanel { Margin = new Thickness(24, 18, 24, 18), Children = { speaker, words } },
        };
        var dispatcher = Dispatcher.CurrentDispatcher;
        var lines = new[]
        {
            "The bridge to the north fell in the storm.",
            "You must find another way across the river.",
            "The bridge to the north fell in the storm.",
        };
        async Task Script()
        {
            try
            {
                game.Show();
                await Task.Delay(300);
                GetWindowRect(new WindowInteropHelper(game).Handle, out var area);
                LiveTranslation.Start(area);
                foreach (var line in lines)
                {
                    // Written out a few letters at a time, as games do.
                    var start = clock.Elapsed.TotalSeconds;
                    for (int n = 4; n < line.Length; n += 4)
                    {
                        words.Text = line[..n];
                        await Task.Delay(60);
                    }
                    words.Text = line;
                    log.Add($"{start:0.0}s written out: {line}");
                    // Wait for its translation, then a moment on screen.
                    var waited = Stopwatch.StartNew();
                    while (!laid.Any(l => l.Lines.Any(x => x.Contains(line, StringComparison.Ordinal)) && l.At > start) && waited.Elapsed < TimeSpan.FromSeconds(20))
                        await Task.Delay(50);
                    await Task.Delay(1500);
                }
            }
            finally
            {
                LiveTranslation.Stop();
                game.Close();
                dispatcher.InvokeShutdown();
            }
        }
        dispatcher.BeginInvoke(() => _ = Script());
        Dispatcher.Run();
        LiveTranslation.Laid -= OnLaid;
        LiveTranslation.Said -= OnSaid;
        ModelStore.Folder = before;
        foreach (var (at, read, translated) in laid)
            log.Add($"{at:0.0}s laid: {string.Join(" | ", read)} => {string.Join(" | ", translated)}");

        // Each of the two different lines was laid once it was whole, never part way through.
        foreach (var line in lines.Distinct())
        {
            Assert.Contains(laid, l => l.Lines.Any(x => x.Contains(line, StringComparison.Ordinal)));
        }
        Assert.DoesNotContain(laid, l => l.Lines.Count > 0 && !l.Lines.Any(x => x == "Old Mara") );
        foreach (var (_, read, translated) in laid)
            for (int i = 0; i < read.Count; i++)
                if (read[i] != "Old Mara")
                {
                    Assert.Contains(lines, line => read[i] == line);
                    Assert.Contains(translated[i], c => c is >= '\u0600' and <= '\u06FF');
                }
    }
}
