using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Petal.App.Input;
using Petal.App.Localization;

namespace Petal.App.Settings;

/// <summary>Settings for the screen and text tools, and for work and sharing.</summary>
public sealed partial class SettingsWindow
{
    private UIElement ScreenTextSection()
    {
        var panel = new StackPanel();

        panel.Children.Add(Text("Circle Anything", "Petal.Label"));
        panel.Children.Add(Text("Press the shortcut, then circle anything on the screen (a sentence, a number, a picture, a QR code): the wheel opens with what can be done with it. Everything happens on this PC.", "Petal.Caption").WithMargin(0, 4, 0, 0));
        panel.Children.Add(ShortcutRow(() => _s.CircleShortcut, v => _s.CircleShortcut = v, Screen.CircleWindow.RegisterShortcut, "Ctrl+Win+C"));

        panel.Children.Add(Text("Live Translation", "Petal.Label").WithMargin(0, 18, 0, 0));
        panel.Children.Add(Text("Press the shortcut and drag over the text of a game (its dialogue, subtitles or menus): the translation is laid over it, on this PC, each time the text changes. Press it again to stop.", "Petal.Caption").WithMargin(0, 4, 0, 0));
        panel.Children.Add(ShortcutRow(() => _s.LiveTranslateShortcut, v => _s.LiveTranslateShortcut = v, Screen.LiveTranslation.RegisterShortcut, "Ctrl+Win+T"));

        panel.Children.Add(Text("Dictation", "Petal.Label").WithMargin(0, 18, 0, 0));
        panel.Children.Add(ShortcutRow(() => _s.DictationShortcut, v => _s.DictationShortcut = v, Words.Dictation.RegisterShortcut, "Ctrl+Win+J"));
        var accuracy = Segments([("Fast", "Fast"), ("Balanced", "Balanced"), ("Accurate", "Accurate")], _s.DictationAccuracy);
        accuracy.Changed += v =>
        {
            _s.DictationAccuracy = v;
            Save();
        };
        panel.Children.Add(Row("Accuracy", accuracy, 120, 8));
        var language = Choice(Languages(), _s.DictationLanguage);
        language.SelectionChanged += (_, _) =>
        {
            _s.DictationLanguage = ValueOf<string>(language);
            Save();
        };
        panel.Children.Add(Row("Language", language, 120, 8));
        var setup = new Button { Content = L.T("Speech model…"), HorizontalAlignment = HorizontalAlignment.Left };
        setup.Click += (_, _) => Words.DictationSetupWindow.ShowSingle();
        panel.Children.Add(Row("", setup, 120, 8));

        panel.Children.Add(Text("Live captions", "Petal.Label").WithMargin(0, 18, 0, 0));
        Words.LiveCaptions.Settle(_s);
        var show = Segments([("both", "Both"), ("translated", "Translation"), ("original", "As spoken")], _s.CaptionsShow);
        show.Changed += v =>
        {
            _s.CaptionsShow = v;
            Save();
        };
        panel.Children.Add(Row("Show", show, 120, 6));
        var captionsInto = new Tools.Parts.LanguageChoice(_s.CaptionsInto.Length > 0 ? _s.CaptionsInto : Tools.Parts.LanguageChoice.Interface);
        var captionsWay = new Tools.Parts.ModelPanel(Words.LiveCaptions.ModelsToOffer(_s.CaptionsLanguage, captionsInto.Value));
        var anyLanguage = Text(Petal.Recipes.Translation.GemmaTranslation.HasCard
            ? "One model translates from any language into any other."
            : "Without a graphics card, a small model made for the two languages translates. It is offered here once the language spoken is chosen, or the first time that language is heard.",
            "Petal.Caption").WithMargin(120, 4, 0, 0);
        void ShowWay()
        {
            captionsWay.PointAt(Words.LiveCaptions.ModelsToOffer(_s.CaptionsLanguage, captionsInto.Value));
        }
        captionsInto.Changed += code =>
        {
            _s.CaptionsInto = Tools.Parts.LanguageChoice.Remembered(code);
            Save();
            ShowWay();
        };
        panel.Children.Add(Row("Translate into", captionsInto, 120, 6));
        var spoken = Choice(Languages(), _s.CaptionsLanguage);
        spoken.SelectionChanged += (_, _) =>
        {
            _s.CaptionsLanguage = ValueOf<string>(spoken);
            Save();
            ShowWay();
        };
        panel.Children.Add(Row("Spoken in", spoken, 120, 8));
        panel.Children.Add(Text("From the PC's sound or the microphone (a button on the captions switches). A translation model downloads the first time it is needed.", "Petal.Caption").WithMargin(120, 4, 0, 0));
        panel.Children.Add(anyLanguage);
        panel.Children.Add(captionsWay);
        ShowWay();

        panel.Children.Add(Text("Showing clicks and keys", "Petal.Label").WithMargin(0, 18, 0, 0));
        panel.Children.Add(Switch("Show every key", "Typing shows too, not only shortcuts. Leave it off when typing passwords on screen.", _s.ShowEveryKey, v => _s.ShowEveryKey = v, top: 6));

        panel.Children.Add(Text("Screen recording", "Petal.Label").WithMargin(0, 18, 0, 0));
        panel.Children.Add(Switch("Record the PC's sound", "What plays through the speakers goes into the video.", _s.RecordSystemSound, v => _s.RecordSystemSound = v, top: 6));
        panel.Children.Add(Switch("Record the microphone", "Your voice goes into the video, mixed with the PC's sound.", _s.RecordMicrophone, v => _s.RecordMicrophone = v));
        panel.Children.Add(Switch("Show me from the camera", "Your webcam in a round bubble over the recording. Drag the bubble anywhere and scroll on it to resize it; the camera's picture never leaves this PC.", _s.RecordCamera, v => _s.RecordCamera = v));
        panel.Children.Add(Switch("Cinematic recordings", "When you stop, the recording opens in the studio: the view goes in where you click and type, the pointer glides, and the video sits on a background. Change any of it, then save.", _s.RecordPolish, v => _s.RecordPolish = v));
        var backgrounds = new WrapPanel();
        foreach (var (key, name, from, to) in Screen.Studio.StudioBackgrounds.Gradients.Append(("none", "None", SkiaSharp.SKColors.Black, SkiaSharp.SKColors.Black)))
        {
            var swatch = new Border
            {
                Width = 30,
                Height = 22,
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(0, 0, 6, 0),
                Cursor = Cursors.Hand,
                ToolTip = L.T(name),
                BorderThickness = new Thickness(key == _s.PolishBackground ? 2.5 : 1),
                Background = key == "none" ? Brushes.Black : new LinearGradientBrush(Color.FromRgb(from.Red, from.Green, from.Blue), Color.FromRgb(to.Red, to.Green, to.Blue), 45),
            };
            swatch.SetResourceReference(Border.BorderBrushProperty, key == _s.PolishBackground ? "Petal.Accent" : "Petal.ControlBorder");
            var chosen = key;
            swatch.MouseLeftButtonUp += (_, _) =>
            {
                _s.PolishBackground = chosen;
                Screen.Studio.StudioSettings.FromSettings();
                Save();
                foreach (var other in backgrounds.Children.OfType<Border>())
                {
                    bool on = (string)other.Tag == chosen;
                    other.BorderThickness = new Thickness(on ? 2.5 : 1);
                    other.SetResourceReference(Border.BorderBrushProperty, on ? "Petal.Accent" : "Petal.ControlBorder");
                }
            };
            swatch.Tag = key;
            backgrounds.Children.Add(swatch);
        }
        var ownBackground = new Border
        {
            Width = 30,
            Height = 22,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.Hand,
            ToolTip = L.T("Any colour…"),
            Tag = _s.PolishBackground.StartsWith('#') ? _s.PolishBackground : "",
            BorderThickness = new Thickness(_s.PolishBackground.StartsWith('#') ? 2.5 : 1),
            Background = Tools.Parts.ColourMath.TryParseHex(_s.PolishBackground, out var ownColour) ? Visuals.Palette.Brush(ownColour) : Tools.Parts.CustomColourChip.Rainbow(),
        };
        ownBackground.SetResourceReference(Border.BorderBrushProperty, _s.PolishBackground.StartsWith('#') ? "Petal.Accent" : "Petal.ControlBorder");
        ownBackground.MouseLeftButtonUp += (_, _) => Tools.Parts.ColourWindow.Pick(Tools.Parts.ColourMath.TryParseHex(_s.PolishBackground, out var from) ? from : Colors.White, c =>
        {
            var hex = Tools.Parts.ColourMath.Hex(c);
            _s.PolishBackground = hex;
            ownBackground.Tag = hex;
            ownBackground.Background = Visuals.Palette.Brush(c);
            Screen.Studio.StudioSettings.FromSettings();
            Save();
            foreach (var other in backgrounds.Children.OfType<Border>())
            {
                bool on = (string)other.Tag == hex;
                other.BorderThickness = new Thickness(on ? 2.5 : 1);
                other.SetResourceReference(Border.BorderBrushProperty, on ? "Petal.Accent" : "Petal.ControlBorder");
            }
        }, owner: this);
        backgrounds.Children.Add(ownBackground);
        panel.Children.Add(Row("Background", backgrounds, 150, 10));
        var zoom = Segments([(1.0, "Off"), (1.5, "Gentle"), (1.8, "Medium"), (2.3, "Strong")], _s.PolishZoom switch { <= 1.01 => 1.0, < 1.7 => 1.5, < 2.1 => 1.8, _ => 2.3 });
        zoom.Changed += v =>
        {
            _s.PolishZoom = v;
            Save();
        };
        panel.Children.Add(Row("Zoom on clicks and typing", zoom, 150, 8));
        panel.Children.Add(Switch("A larger pointer", "Easier to follow in the video.", _s.PolishLargeCursor, v =>
        {
            _s.PolishLargeCursor = v;
            Screen.Studio.StudioSettings.FromSettings();
        }));
        panel.Children.Add(Switch("Rings at clicks", "A ring shows where each click was.", _s.PolishClickRings, v =>
        {
            _s.PolishClickRings = v;
            Screen.Studio.StudioSettings.FromSettings();
        }));
        panel.Children.Add(Switch("Show clicks and shortcuts in recordings", "Rings where you click and the keys you press appear in the video.", _s.RecordShowsClicks, v => _s.RecordShowsClicks = v));
        var folder = new Button { Content = L.T("Open the recordings folder"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0) };
        folder.Click += (_, _) =>
        {
            Directory.CreateDirectory(Screen.ScreenRecorder.Folder);
            Process.Start(new ProcessStartInfo(Screen.ScreenRecorder.Folder) { UseShellExecute = true });
        };
        panel.Children.Add(folder);

        InstantReplaySettings(panel);
        GameSettings(panel);

        panel.Children.Add(Text("Clipboard history", "Petal.Label").WithMargin(0, 18, 0, 0));
        panel.Children.Add(Switch("Keep a clipboard history", "What you copy (text, pictures and files) can be pasted again from the Clipboard wheel. Passwords that apps mark as private are never kept.", _s.KeepClipboardHistory, v => _s.KeepClipboardHistory = v, top: 6));
        panel.Children.Add(Switch("Remember it after DropWheel closes", "Kept on this PC beside the settings. Pinned clips are always remembered.", _s.RememberClipboardHistory, v => _s.RememberClipboardHistory = v));
        var clear = new Button { Content = L.T("Clear the history"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0) };
        clear.Click += (_, _) =>
        {
            Clips.ClipboardHistory.Clear(keepPinned: false);
            clear.Content = L.T("Cleared");
        };
        panel.Children.Add(clear);
        return panel;
    }

    private UIElement WorkSection()
    {
        var panel = new StackPanel();
        panel.Children.Add(Text("Command palette", "Petal.Label"));
        panel.Children.Add(ShortcutRow(() => _s.PaletteShortcut, v => _s.PaletteShortcut = v, Commands.CommandPalette.RegisterShortcut, "Ctrl+Win+K"));
        panel.Children.Add(Text("Voice commands", "Petal.Label").WithMargin(0, 18, 0, 0));
        panel.Children.Add(Text("Press the shortcut and say what you want (\"record the screen\", \"focus for 25 minutes\"); the command palette opens with it, ready for Enter. Heard on this PC by the dictation model.", "Petal.Caption").WithMargin(0, 4, 0, 0));
        panel.Children.Add(ShortcutRow(() => _s.VoiceShortcut, v => _s.VoiceShortcut = v, Words.VoiceCommand.RegisterShortcut, "Ctrl+Win+M"));

        panel.Children.Add(Text("Snippets", "Petal.Label").WithMargin(0, 18, 0, 0));
        panel.Children.Add(Switch("Expand snippets as I type", "An abbreviation such as ;addr becomes its text in any app. DropWheel holds only the last few letters typed, in memory, to spot one; nothing is kept or sent.", _s.SnippetsOn, v => _s.SnippetsOn = v, top: 6));
        var snippets = new Button { Content = L.T("Edit Snippets…"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        snippets.Click += (_, _) => new SnippetsWindow { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
        panel.Children.Add(snippets);

        panel.Children.Add(Text("Workspaces", "Petal.Label").WithMargin(0, 18, 0, 0));
        var workspaces = new StackPanel();
        void FillWorkspaces()
        {
            workspaces.Children.Clear();
            if (_s.Workspaces.Count == 0)
                workspaces.Children.Add(Text("None yet. Arrange your apps, then choose Save Workspace on the Work wheel.", "Petal.Caption"));
            foreach (var workspace in _s.Workspaces.ToList())
            {
                var item = workspace;
                var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
                var remove = IconButton("trash", "Delete", 14);
                remove.Click += (_, _) =>
                {
                    _s.Workspaces.Remove(item);
                    Save();
                    FillWorkspaces();
                };
                var open = IconButton("play", "Open", 14);
                open.Click += async (_, _) => await Screen.Workspaces.OpenAsync(item);
                DockPanel.SetDock(remove, Dock.Right);
                DockPanel.SetDock(open, Dock.Right);
                row.Children.Add(remove);
                row.Children.Add(open);
                row.Children.Add(Text(item.Name + " · " + L.P(item.Windows.Count, "{0} window", "{0} windows"), "Petal.Body"));
                workspaces.Children.Add(row);
            }
        }
        FillWorkspaces();
        panel.Children.Add(workspaces);
        var saveNow = new Button { Content = L.T("Save the Windows Open Now…"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        saveNow.Click += (_, _) => Screen.SaveWorkspaceWindow.ShowSingle();
        panel.Children.Add(saveNow);

        panel.Children.Add(Text("Quick Look", "Petal.Label").WithMargin(0, 18, 0, 0));
        panel.Children.Add(Switch("Space shows the selected file", "In File Explorer and on the desktop: a picture, a page of a PDF, a video or a song, a document's words, what a ZIP or a folder holds, a font. Space or Esc closes it, and the arrow keys move along.", _s.QuickLook, v => _s.QuickLook = v));
        if (!Shell.Packaged.IsPackaged)
            panel.Children.Add(Switch("Thumbnails and previews in File Explorer", "Photoshop, Illustrator, EPS, InDesign, Krita and Procreate files, PDFs, 3D models, EPUBs, comic books and SVGs show what is inside, as a thumbnail and in the preview pane (Alt+P), for file types no other program shows.", _s.ExplorerThumbnails, v =>
            {
                _s.ExplorerThumbnails = v;
                _ = Task.Run(() => Shell.ExplorerThumbnails.Apply(v));
            }));
        panel.Children.Add(Text("Other programs", "Petal.Label").WithMargin(0, 18, 0, 0));
        panel.Children.Add(Switch("Let other programs run petals", "Stream Deck, AutoHotkey, Power Automate, scripts and the petal command can run DropWheel's own petals and open its wheels, for this Windows user only. Your own scripts on the wheels can't be run this way.", _s.LocalApi, v =>
            {
                _s.LocalApi = v;
                App.Current.ApplyLocalApi(v);
            }));
        var deck = System.IO.Path.Combine(AppContext.BaseDirectory, "integrations", "Petal.streamDeckPlugin");
        if (System.IO.File.Exists(deck))
        {
            var add = new Button { Content = L.T("Add to Stream Deck…"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0), ToolTip = L.T("Keys that run petals, open wheels and the command palette. Needs Stream Deck 6.4 or later.") };
            add.Click += (_, _) =>
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(deck) { UseShellExecute = true });
                }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    Log.Error(ex, "Opening the Stream Deck plugin");
                }
            };
            panel.Children.Add(add);
        }
        panel.Children.Add(AssistantCard());
        panel.Children.Add(Text("Other PCs", "Petal.Label").WithMargin(0, 18, 0, 0));
        panel.Children.Add(Switch("Let other PCs send me files", "PCs with DropWheel on the same network can send files with Send to PC. DropWheel asks every time, and saves them in Downloads\\DropWheel.", _s.ReceiveFromPcs, v =>
        {
            _s.ReceiveFromPcs = v;
            _ = Actions.PcDrop.ApplyAsync(v);
        }, top: 6));
        panel.Children.Add(Text(L.F("Other PCs see this one as “{0}”.", Actions.PcDrop.Name), "Petal.Caption").WithMargin(0, 6, 0, 0));
        return panel;
    }

    /// <summary>
    /// AI assistants: the lines that let Claude and others use DropWheel's tools ("petal mcp"), copied for the user to
    /// paste into the assistant's own settings. Nothing is changed in another program from here.
    /// </summary>
    private static StackPanel AssistantCard()
    {
        var card = new StackPanel();
        card.Children.Add(Text("AI assistants", "Petal.Label").WithMargin(0, 18, 0, 0));
        var about = Text("Claude and other AI assistants can use DropWheel's tools on your files: converting, resizing, compressing, reading the text in pictures, translating subtitles and more, all on this PC. Paste one of these into the assistant's settings, then start it again.", "Petal.Caption");
        about.TextWrapping = TextWrapping.Wrap;
        card.Children.Add(about.WithMargin(0, 4, 0, 0));
        var done = Text("", "Petal.Caption");
        var buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        void Add(string label, string tip, Func<string, string> text)
        {
            var button = new Button { Content = L.T(label), ToolTip = L.T(tip), Margin = new Thickness(0, 0, 8, 6) };
            button.Click += (_, _) =>
            {
                try
                {
                    Clipboard.SetText(text(Shell.AssistantSetup.Command()));
                    done.Text = L.T("Copied");
                }
                catch (System.Runtime.InteropServices.ExternalException ex)
                {
                    Log.Error(ex, "Copying the assistant's setup");
                    done.Text = "";
                }
            };
            buttons.Children.Add(button);
        }
        Add("Copy for Claude Desktop", "The lines for claude_desktop_config.json (in Claude: Settings › Developer › Edit Config). Cursor and most other assistants take the same lines.", Shell.AssistantSetup.Json);
        Add("Copy for Claude Code", "A command to type in a terminal.", Shell.AssistantSetup.ClaudeCode);
        Add("Copy for VS Code", "The lines for VS Code's mcp.json (in VS Code: Command Palette › MCP: Open User Configuration).", Shell.AssistantSetup.VsCode);
        var guide = new Button { Content = L.T("Read the Guide"), ToolTip = L.T("How to connect each assistant, every tool it can use, and what to do when it can't."), Margin = new Thickness(0, 0, 8, 6) };
        guide.Click += (_, _) => Guide.GuideWindow.ShowSingle("kind:assistant");
        buttons.Children.Add(guide);
        buttons.Children.Add(done);
        done.VerticalAlignment = VerticalAlignment.Center;
        card.Children.Add(buttons);
        return card;
    }

    private static List<(string, string)> Languages()
    {
        var list = new List<(string, string)> { ("auto", "Detect automatically"), ("ar", "العربية"), ("en", "English") };
        list.AddRange(Petal.Engines.Media.Transcriber.Languages.Where(c => c is not "ar" and not "en").Select(c => (c, System.Globalization.CultureInfo.GetCultureInfo(c).NativeName)));
        return list;
    }

    /// <summary>A shortcut row: click, then press the keys; with the default back and off.</summary>
    /// <summary>Game mode by itself, and where the frame counter sits.</summary>
    private void GameSettings(StackPanel panel)
    {
        panel.Children.Add(Text("Game mode", "Petal.Label").WithMargin(0, 18, 0, 0));
        panel.Children.Add(Text("While a game is played, DropWheel's own work gives way to it: the search index waits, conversions and AI run below the game, and cards that come by themselves wait. Turn it on from the Game wheel.", "Petal.Caption").WithMargin(0, 4, 0, 0));
        panel.Children.Add(Switch("On by itself while a game fills the screen", "A film played full screen counts too. Turning it off from the wheel keeps it off for that window.", _s.GameModeAuto, v =>
        {
            _s.GameModeAuto = v;
            Save();
        }, top: 6));
        var corner = Segments([("TopLeft", "Top left"), ("TopRight", "Top right"), ("BottomLeft", "Bottom left"), ("BottomRight", "Bottom right")], _s.FpsCorner);
        corner.Changed += v =>
        {
            _s.FpsCorner = v;
            Save();
            if (Screen.FpsMeter.IsOn)
            {
                Screen.FpsMeter.Stop();
                Screen.FpsMeter.Start();
            }
        };
        panel.Children.Add(Row("Frame counter", corner, 150, 10));
    }

    /// <summary>Instant Replay: on or off, its shortcut, how long, how sharp, the sounds and the screen.</summary>
    private void InstantReplaySettings(StackPanel panel)
    {
        panel.Children.Add(Text("Instant Replay", "Petal.Label").WithMargin(0, 18, 0, 0));
        panel.Children.Add(Text("While it is on, the last moments of the screen and its sound are kept in memory, never on disk. When something worth keeping happens (in a game, a call or a demo), press the shortcut and they are saved as a video in the recordings folder.", "Petal.Caption").WithMargin(0, 4, 0, 0));
        var on = (CheckBox)Switch("Keep the last moments", "Turned on again each time DropWheel starts, until you turn it off.", Screen.InstantReplay.IsOn || _s.ReplayOn, v =>
        {
            if (v)
                _ = Screen.InstantReplay.StartAsync();
            else
                Screen.InstantReplay.Stop();
        }, top: 6);
        // A start that failed turns the switch back off; starting again after a change leaves it on.
        void Reflect() => Dispatcher.BeginInvoke(() =>
        {
            bool want = Screen.InstantReplay.IsOn || _s.ReplayOn;
            if (on.IsChecked != want)
                on.IsChecked = want;
        });
        Screen.InstantReplay.Changed += Reflect;
        Closed += (_, _) => Screen.InstantReplay.Changed -= Reflect;
        panel.Children.Add(on);
        panel.Children.Add(ShortcutRow(() => _s.ReplayShortcut, v => _s.ReplayShortcut = v, Screen.InstantReplay.RegisterShortcut, "Ctrl+Alt+F10"));

        var memory = Text("", "Petal.Caption").WithMargin(150, 6, 0, 0);
        var tooLong = Text("", "Petal.Caption").WithMargin(150, 2, 0, 0);
        tooLong.SetResourceReference(TextBlock.ForegroundProperty, "Petal.Danger");
        void Changed()
        {
            Save();
            ShowMemory();
            _ = Screen.InstantReplay.ApplyAsync();
        }
        panel.Children.Add(Row("Keep the last", ReplayLength(ShowMemory), 150, 10));
        var size = Segments([(0, "As the screen"), (1080, "1080p"), (720, "720p")], _s.ReplayHeight is 0 or 720 ? _s.ReplayHeight : 1080);
        size.Changed += v =>
        {
            _s.ReplayHeight = v;
            Changed();
        };
        panel.Children.Add(Row("Picture size", size, 150, 8));
        var fps = Segments([(60, "60"), (30, "30")], _s.ReplayFps == 30 ? 30 : 60);
        fps.Changed += v =>
        {
            _s.ReplayFps = v;
            Changed();
        };
        panel.Children.Add(Row("Pictures a second", fps, 150, 8));
        var monitors = Screen.ScreenNative.Monitors();
        if (monitors.Count > 1)
        {
            var screens = Choice(monitors.Select((m, i) => (i, L.F(i == 0 ? "Screen {0} (main) · {1} × {2}" : "Screen {0} · {1} × {2}", i + 1, m.Bounds.Width, m.Bounds.Height))), Math.Clamp(_s.ReplayScreen, 0, monitors.Count - 1));
            screens.SelectionChanged += (_, _) =>
            {
                _s.ReplayScreen = ValueOf<int>(screens);
                Changed();
            };
            panel.Children.Add(Row("Screen", screens, 150, 8));
        }
        panel.Children.Add(memory);
        panel.Children.Add(tooLong);
        void ShowMemory()
        {
            var screen = Screen.InstantReplay.Screen();
            var (w, h) = Petal.Engines.Media.Replay.ReplayOptions.SizeFor(screen.Bounds.Width, screen.Bounds.Height, _s.ReplayHeight);
            int fps = _s.ReplayFps == 30 ? 30 : 60, sounds = Screen.InstantReplay.SoundsWanted;
            memory.Text = L.F("{0} × {1} · about {2} MB of memory", w, h, Screen.InstantReplay.MegabytesFor(w, h, fps, Screen.InstantReplay.Seconds, sounds));
            int fit = Screen.InstantReplay.SecondsThatFit(w, h, fps, sounds);
            tooLong.Text = fit < Screen.InstantReplay.Seconds
                ? L.F("This PC can spare memory for {0} at this picture size. For longer, choose a smaller picture or 30 pictures a second.", Screen.InstantReplay.Length(fit))
                : "";
            tooLong.Visibility = fit < Screen.InstantReplay.Seconds ? Visibility.Visible : Visibility.Collapsed;
        }
        ShowMemory();
        var encoder = Text("", "Petal.Caption").WithMargin(150, 2, 0, 0);
        panel.Children.Add(encoder);
        _ = ShowEncoderAsync();
        async Task ShowEncoderAsync()
        {
            bool card = await Petal.Engines.Media.MediaEncoders.HardwareH264Async();
            encoder.Text = L.T(card
                ? "The graphics card encodes the picture as it comes, so a game keeps its speed."
                : "This PC's graphics card doesn't encode video, so the processor does: 30 pictures a second at 720p at most.");
        }
        panel.Children.Add(Switch("Keep the PC's sound", "The game's or the call's sound goes into the video.", _s.ReplaySystemSound, v =>
        {
            _s.ReplaySystemSound = v;
            ShowMemory();
            _ = Screen.InstantReplay.ApplyAsync();
        }, top: 10));
        panel.Children.Add(Switch("Keep the microphone", "Your voice too, mixed with the PC's sound.", _s.ReplayMicrophone, v =>
        {
            _s.ReplayMicrophone = v;
            ShowMemory();
            _ = Screen.InstantReplay.ApplyAsync();
        }));
    }

    /// <summary>
    /// The length kept, anything from 5 seconds to 10 minutes: a slider in steps that grow with the length (5 seconds
    /// under a minute, 15 up to five, 30 above), and a box to type any length exactly ("90", "1:30").
    /// </summary>
    private FrameworkElement ReplayLength(Action changed)
    {
        int[] steps = [.. Enumerable.Range(1, 12).Select(i => i * 5), .. Enumerable.Range(1, 16).Select(i => 60 + i * 15), .. Enumerable.Range(1, 10).Select(i => 300 + i * 30)];
        int Nearest(int seconds) => Enumerable.Range(0, steps.Length).MinBy(i => Math.Abs(steps[i] - seconds));
        var slider = new Slider
        {
            Minimum = 0,
            Maximum = steps.Length - 1,
            Value = Nearest(Screen.InstantReplay.Seconds),
            SmallChange = 1,
            LargeChange = 4,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = L.T("From 5 seconds to 10 minutes"),
        };
        var box = new TextBox
        {
            Width = 72,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            FlowDirection = FlowDirection.LeftToRight,
            Text = Screen.InstantReplay.Clock(Screen.InstantReplay.Seconds),
            ToolTip = L.T("Type any length: 90 for 90 seconds, or 1:30"),
        };
        var said = Text(Screen.InstantReplay.Length(Screen.InstantReplay.Seconds), "Petal.Caption").WithMargin(12, 0, 0, 0);
        said.VerticalAlignment = VerticalAlignment.Center;
        bool moving = false;
        void Use(int seconds)
        {
            Screen.InstantReplay.SetLength(seconds);
            said.Text = Screen.InstantReplay.Length(Screen.InstantReplay.Seconds);
            SaveSoon();
            changed();
        }
        slider.ValueChanged += (_, e) =>
        {
            if (moving)
                return;
            int seconds = steps[(int)Math.Round(e.NewValue)];
            box.Text = Screen.InstantReplay.Clock(seconds);
            box.ClearValue(Control.BorderBrushProperty);
            Use(seconds);
        };
        void Typed()
        {
            if (Screen.InstantReplay.ParseLength(box.Text) is not { } seconds)
            {
                box.SetResourceReference(Control.BorderBrushProperty, "Petal.Danger");
                return;
            }
            box.ClearValue(Control.BorderBrushProperty);
            box.Text = Screen.InstantReplay.Clock(seconds);
            // The slider goes near it without changing what was typed.
            moving = true;
            slider.Value = Nearest(seconds);
            moving = false;
            Use(seconds);
        }
        box.LostKeyboardFocus += (_, _) => Typed();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Typed();
                e.Handled = true;
            }
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        Grid.SetColumn(box, 1);
        Grid.SetColumn(said, 2);
        grid.Children.Add(slider);
        grid.Children.Add(box);
        grid.Children.Add(said);
        return grid;
    }

    private UIElement ShortcutRow(Func<string> get, Action<string> set, Func<bool> register, string usual)
    {
        var warning = Text("", "Petal.Caption");
        warning.SetResourceReference(TextBlock.ForegroundProperty, "Petal.Danger");
        warning.Visibility = Visibility.Collapsed;
        var saved = Shortcut.Parse(get());
        bool recording = false;
        var record = new Button { MinWidth = 180, ToolTip = L.T("Click, then press the keys you want.") };
        void Show() => record.Content = recording ? L.T("Press the new shortcut…") : saved?.Display ?? L.T("Off");
        void Warn(string? text)
        {
            warning.Text = text ?? "";
            warning.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        }
        void Apply(Shortcut? shortcut)
        {
            recording = false;
            var before = get();
            set(shortcut?.ToString() ?? "");
            if (register())
            {
                saved = shortcut;
                Save();
                Warn(null);
            }
            else
            {
                set(before);
                register();
                Warn(L.F("Another program already uses {0}. Choose a different shortcut.", shortcut!.Display));
            }
            Show();
        }
        record.Click += (_, _) =>
        {
            if (recording) return;
            recording = true;
            Warn(null);
            Show();
            record.Focus();
        };
        record.PreviewKeyDown += (_, e) =>
        {
            if (!recording) return;
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Escape)
            {
                recording = false;
                Show();
                return;
            }
            if (Shortcut.IsModifier(key) || key is Key.ImeProcessed or Key.DeadCharProcessed)
                return;
            var candidate = new Shortcut(Keyboard.Modifiers, key);
            if (!candidate.IsValid)
            {
                Warn(L.T("Use Ctrl, Alt or Windows together with another key."));
                return;
            }
            Apply(candidate);
        };
        record.LostKeyboardFocus += (_, _) =>
        {
            if (!recording) return;
            recording = false;
            Show();
        };
        var reset = IconButton("rotateCcw", "Restore the default shortcut", 14);
        reset.Click += (_, _) => Apply(Shortcut.Parse(usual));
        var off = IconButton("x", "Turn the shortcut off", 14);
        off.Click += (_, _) => Apply(null);
        Show();
        var row = new StackPanel { Orientation = Orientation.Horizontal, Children = { record, reset.WithMargin(6, 0, 0, 0), off.WithMargin(2, 0, 0, 0) } };
        return new StackPanel { Children = { Row("Shortcut", row, 120, 8), warning.WithMargin(120, 4, 0, 0) } };
    }
}
