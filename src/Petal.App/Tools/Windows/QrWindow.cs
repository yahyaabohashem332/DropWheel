using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Petal.App.Hud;
using Petal.App.Input;
using Petal.App.Localization;
using Petal.App.Settings;
using Petal.App.Shell;
using Petal.App.Tools.Parts;
using Petal.Core.Util;
using Petal.Engines.Imaging;

namespace Petal.App.Tools.Windows;

// ---------------------------------------------------------------------------------------------
// Create QR Code — a QR code, Data Matrix, Aztec or PDF417 holding text or a link, a Wi-Fi network, an e-mail, a
// number to call, a text message or a contact; or a code of bars (EAN-13, EAN-8, UPC-A, Code 128, Code 39,
// ITF-14) with its check digit worked out. Each kind has its own settings. Saved as PNG (in three sizes) or SVG,
// or copied. As a page: the options beside a large code.
// ---------------------------------------------------------------------------------------------

public sealed class QrWindow : ToolWindow
{
    private static QrWindow? _open;
    /// <summary>The kind of code being made.</summary>
    private BarcodeKind _type = BarcodeKind.Qr;
    /// <summary>What a square code holds: text, wifi, email, phone, sms or contact.</summary>
    private string _kind = "text";
    private readonly TextBox _mailTo = new() { FlowDirection = FlowDirection.LeftToRight }, _subject = new(), _phone = new() { FlowDirection = FlowDirection.LeftToRight },
        _smsNumber = new() { FlowDirection = FlowDirection.LeftToRight }, _name = new(), _contactPhone = new() { FlowDirection = FlowDirection.LeftToRight },
        _contactEmail = new() { FlowDirection = FlowDirection.LeftToRight };
    private readonly TextBox _mailBody = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 64, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBox _smsText = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 64, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly StackPanel _mailPanel = new(), _phonePanel = new(), _smsPanel = new(), _contactPanel = new();
    /// <summary>On the page: Small, Medium or Large when saved as PNG, and what that makes.</summary>
    private Segmented<int>? _size;
    private readonly TextBlock _sizeSays = new() { Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
    private Button? _copy, _save;
    private readonly TextBox _text = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 64, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBox _network = new();
    private readonly TextBox _wifiPassword = new() { FlowDirection = FlowDirection.LeftToRight };
    private readonly CheckBox _hidden = new() { Content = L.T("Hidden network"), Margin = new Thickness(0, 8, 0, 0) };
    private readonly StackPanel _textPanel = new(), _wifiPanel = new();
    private readonly ColorWell _dark = new(Color.FromRgb(0x14, 0x14, 0x18));
    private readonly ColorWell _light = new(Colors.White);
    private readonly Image _code = new() { FlowDirection = FlowDirection.LeftToRight, Width = 200, Height = 200 };
    private readonly TextBlock _problem = new() { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
    private readonly DispatcherTimer _redraw;
    private readonly TextBlock _hint;
    private Barcode? _barcode;
    /// <summary>Shows a QR code holding text, where a link or text handed to the window goes.</summary>
    private Action? _showText;

    // The kind of code, and the settings each kind has.
    private readonly ComboBox _typeChoice = new() { MinWidth = 160 };
    private readonly TextBlock _typeSays;
    private readonly FrameworkElement _contentsRow;
    private readonly StackPanel _barsPanel = new();
    /// <summary>A number or text for a code of bars, with what it may hold and what scanners will read.</summary>
    private readonly TextBox _number = new() { FlowDirection = FlowDirection.LeftToRight };
    private readonly TextBlock _numberLabel, _numberRule, _numberSays;
    private readonly Segmented<QrRedundancy> _strength;
    private readonly TextBlock _strengthSays;
    private readonly FrameworkElement _strengthRow;
    private readonly Segmented<bool> _shape;
    private readonly FrameworkElement _shapeRow;
    private readonly Segmented<int> _columns;
    private readonly FrameworkElement _columnsRow;
    private readonly Segmented<double> _height;
    private readonly FrameworkElement _heightRow;
    private readonly CheckBox _textUnder = new() { Content = L.T("Show the text under the bars"), IsChecked = true };
    private readonly CheckBox _checkCharacter = new() { Content = L.T("Add a check character") };
    private readonly FrameworkElement _checkRow;
    private readonly Segmented<BearerBars> _bearers;
    private readonly FrameworkElement _bearersRow;

    /// <param name="text">Text or a link to start from, e.g. a link copied to the clipboard.</param>
    public static void ShowSingle(string? text = null)
    {
        if (_open is not null)
        {
            if (text is not null)
            {
                // Shown where it went, whatever kind of code was being made.
                _open._showText?.Invoke();
                _open._text.Text = text;
            }
            if (_open.WindowState == WindowState.Minimized)
                _open.WindowState = WindowState.Normal;
            _open.Activate();
            return;
        }
        _open = new QrWindow();
        if (text is not null)
            _open._text.Text = text;
        _open.Closed += (_, _) => _open = null;
        _open.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _open.Show();
        _open.Activate();
    }

    /// <summary>The QR maker as a page of the main window.</summary>
    internal static QrWindow ForPage() => new(asPage: true);

    /// <summary>A code of the given kind, already holding <paramref name="text"/>, for snapshots.</summary>
    internal static QrWindow ForSnapshot(BarcodeKind kind, string text, BarcodeOptions? options = null)
    {
        var window = new QrWindow();
        window.Choose(kind);
        if (Barcodes.IsLinear(kind))
            window._number.Text = text;
        else
            window._text.Text = text;
        if (options is not null)
        {
            window._strength.Value = options.Strength;
            window._shape.Value = options.Rectangle;
            window._columns.Value = options.Columns;
            window._checkCharacter.IsChecked = options.CheckCharacter;
            window._bearers.Value = options.Bearers;
        }
        window.Encode();
        return window;
    }

    private static readonly (string Kind, string Label)[] Kinds =
        [("text", "Text or link"), ("wifi", "Wi-Fi"), ("email", "E-mail"), ("phone", "Phone"), ("sms", "SMS"), ("contact", "Contact")];

    /// <summary>What each kind of code is for.</summary>
    private static string UseOf(BarcodeKind kind) => kind switch
    {
        BarcodeKind.Qr => "For phones: links, Wi-Fi, contacts and any text.",
        BarcodeKind.DataMatrix => "Small and dense, for parts, medicines and labels.",
        BarcodeKind.Aztec => "For tickets and boarding passes; reads even when printed small.",
        BarcodeKind.Pdf417 => "For ID cards and shipping labels; holds a page of text.",
        BarcodeKind.Ean13 => "Products sold in shops around the world.",
        BarcodeKind.Ean8 => "Small packets in shops, where an EAN-13 doesn't fit.",
        BarcodeKind.UpcA => "Products sold in shops in the USA and Canada.",
        BarcodeKind.Code128 => "Shipping, stock and labels: letters, digits and signs.",
        BarcodeKind.Code39 => "Badges, stock and industry: capital letters and digits.",
        _ => "Cartons and cases of products (GTIN-14).",
    };

    private QrWindow(bool asPage = false) : base("Create QR Code", 420, asPage)
    {
        RenderOptions.SetBitmapScalingMode(_code, BitmapScalingMode.NearestNeighbor);
        var hint = Text("Type text or a link, and the code appears here.", "Petal.Caption");
        hint.HorizontalAlignment = HorizontalAlignment.Center;
        hint.VerticalAlignment = VerticalAlignment.Center;
        hint.TextWrapping = TextWrapping.Wrap;
        hint.TextAlignment = TextAlignment.Center;
        hint.Margin = new Thickness(16, 0, 16, 0);
        _hint = hint;
        // Wide enough for a code of bars or a PDF417; a square code stays as tall as the box.
        _code.Width = 330;
        if (asPage)
            _code.Height = 300;
        var stage = new Grid { Height = asPage ? 340 : 230 };
        stage.Children.Add(hint);
        stage.Children.Add(_code);
        var panel = new Border { CornerRadius = new CornerRadius(12), Child = stage };
        panel.SetResourceReference(Border.BackgroundProperty, "Petal.Control");
        _problem.Style = (Style)FindResource("Petal.Caption");
        _problem.SetResourceReference(TextBlock.ForegroundProperty, "Petal.Danger");
        _problem.TextWrapping = TextWrapping.Wrap;
        _problem.TextAlignment = TextAlignment.Center;

        double labels = asPage ? 118 : 100;
        var options = new StackPanel();

        // The kind of code: the technical names, which are the same in every language.
        foreach (var kind in Barcodes.All)
            _typeChoice.Items.Add(new ComboBoxItem { Content = Barcodes.Name(kind), Tag = kind, FlowDirection = FlowDirection.LeftToRight });
        _typeChoice.SelectedIndex = 0;
        _typeChoice.HorizontalAlignment = HorizontalAlignment.Left;
        _typeChoice.SelectionChanged += (_, _) =>
        {
            if (_typeChoice.SelectedItem is ComboBoxItem { Tag: BarcodeKind kind })
            {
                _type = kind;
                Sync();
            }
        };
        options.Children.Add(Row("Kind of code", _typeChoice, labels, asPage ? 0 : 12));
        _typeSays = Text("", "Petal.Caption").WithMargin(labels, 4, 0, 0);
        _typeSays.TextWrapping = TextWrapping.Wrap;
        options.Children.Add(_typeSays);

        // What a square code holds: a row of choices on the page, a list in the small window.
        FrameworkElement kinds;
        if (asPage)
        {
            var segments = Segments(Kinds.Select(k => (k.Kind, k.Label)), "text");
            segments.Changed += kind => { _kind = kind; Sync(); };
            _showText = () => { Choose(BarcodeKind.Qr); segments.Value = "text"; };
            kinds = segments;
        }
        else
        {
            var choice = Choice(Kinds.Select(k => (k.Kind, k.Label)), "text");
            choice.SelectionChanged += (_, _) => { _kind = ValueOf<string>(choice); Sync(); };
            _showText = () => { Choose(BarcodeKind.Qr); choice.SelectedItem = choice.Items.OfType<ComboBoxItem>().First(i => Equals(i.Tag, "text")); };
            kinds = choice;
        }
        _contentsRow = Row("Contents", kinds, labels, 12);
        options.Children.Add(_contentsRow);

        _textPanel.Children.Add(Row("Text", _text, labels, 10));
        options.Children.Add(_textPanel);
        _wifiPanel.Children.Add(Row("Network", _network, labels, 10));
        _wifiPanel.Children.Add(Row("Password", _wifiPassword, labels, 6));
        _hidden.Margin = new Thickness(labels, 8, 0, 0);
        _wifiPanel.Children.Add(_hidden);
        _wifiPanel.Children.Add(Text("Phones that scan it join the network without typing the password.", "Petal.Caption").WithMargin(labels, 4, 0, 0));
        options.Children.Add(_wifiPanel);
        _mailPanel.Children.Add(Row("To", _mailTo, labels, 10));
        _mailPanel.Children.Add(Row("Subject", _subject, labels, 6));
        _mailPanel.Children.Add(Row("Message", _mailBody, labels, 6));
        _mailPanel.Children.Add(Text("Phones that scan it open a new e-mail, ready to send.", "Petal.Caption").WithMargin(labels, 4, 0, 0));
        options.Children.Add(_mailPanel);
        _phonePanel.Children.Add(Row("Number", _phone, labels, 10));
        _phonePanel.Children.Add(Text("Phones that scan it offer to call the number.", "Petal.Caption").WithMargin(labels, 4, 0, 0));
        options.Children.Add(_phonePanel);
        _smsPanel.Children.Add(Row("Number", _smsNumber, labels, 10));
        _smsPanel.Children.Add(Row("Message", _smsText, labels, 6));
        _smsPanel.Children.Add(Text("Phones that scan it open a text message, ready to send.", "Petal.Caption").WithMargin(labels, 4, 0, 0));
        options.Children.Add(_smsPanel);
        _contactPanel.Children.Add(Row("Name", _name, labels, 10));
        _contactPanel.Children.Add(Row("Phone", _contactPhone, labels, 6));
        _contactPanel.Children.Add(Row("E-mail", _contactEmail, labels, 6));
        _contactPanel.Children.Add(Text("Phones that scan it offer to save the contact.", "Petal.Caption").WithMargin(labels, 4, 0, 0));
        options.Children.Add(_contactPanel);

        // A code of bars: one number or line of text, what it may hold, and what scanners will read.
        var numberRow = Row("Number", _number, labels, 12);
        _numberLabel = (TextBlock)numberRow.Children[0];
        _barsPanel.Children.Add(numberRow);
        _numberRule = Text("", "Petal.Caption").WithMargin(labels, 4, 0, 0);
        _numberRule.TextWrapping = TextWrapping.Wrap;
        _barsPanel.Children.Add(_numberRule);
        _numberSays = Text("", "Petal.Caption").WithMargin(labels, 4, 0, 0);
        _numberSays.TextWrapping = TextWrapping.Wrap;
        _numberSays.SetResourceReference(TextBlock.ForegroundProperty, "Petal.Accent");
        _barsPanel.Children.Add(_numberSays);
        options.Children.Add(_barsPanel);

        var colours = new StackPanel { Orientation = Orientation.Horizontal, Children = { _dark, _light } };
        _light.Margin = new Thickness(8, 0, 0, 0);
        options.Children.Add(Row("Colours", colours, labels, 14));

        // Each kind's own settings.
        _strength = Segments([(QrRedundancy.Low, "Low"), (QrRedundancy.Medium, "Standard"), (QrRedundancy.Quartile, "Strong"), (QrRedundancy.High, "Strongest")], QrRedundancy.Medium);
        _strengthSays = Text("", "Petal.Caption").WithMargin(labels, 4, 0, 0);
        _strengthSays.TextWrapping = TextWrapping.Wrap;
        _strengthRow = new StackPanel { Children = { Row("Strength", _strength, labels, 10), _strengthSays } };
        options.Children.Add(_strengthRow);
        _shape = Segments([(false, "Square"), (true, "Rectangle")], false);
        _shapeRow = new StackPanel
        {
            Children = { Row("Shape", _shape, labels, 10), Text("A rectangle fits a narrow strip of label.", "Petal.Caption").WithMargin(labels, 4, 0, 0) },
        };
        options.Children.Add(_shapeRow);
        _columns = Segments([(0, "Automatic"), (3, "Narrow"), (10, "Wide")], 0);
        _columnsRow = new StackPanel
        {
            Children = { Row("Width", _columns, labels, 10), Text("Automatic makes it about three times as wide as it is tall.", "Petal.Caption").WithMargin(labels, 4, 0, 0) },
        };
        options.Children.Add(_columnsRow);
        _height = Segments([(0.5, "Short"), (1.0, "Standard"), (1.5, "Tall")], 1.0);
        _textUnder.Margin = new Thickness(labels, 8, 0, 0);
        _heightRow = new StackPanel { Children = { Row("Height", _height, labels, 10), _textUnder } };
        options.Children.Add(_heightRow);
        _checkCharacter.Margin = new Thickness(labels, 8, 0, 0);
        _checkRow = new StackPanel
        {
            Children = { _checkCharacter, Text("For scanners set to check it (modulo 43); others read it as one more character.", "Petal.Caption").WithMargin(labels, 4, 0, 0) },
        };
        options.Children.Add(_checkRow);
        _bearers = Segments([(BearerBars.Frame, "Frame"), (BearerBars.TopAndBottom, "Top and bottom"), (BearerBars.None, "None")], BearerBars.Frame);
        _bearersRow = new StackPanel
        {
            Children = { Row("Bearer bars", _bearers, labels, 10), Text("They keep a scanner from reading only part of the code on a creased carton.", "Petal.Caption").WithMargin(labels, 4, 0, 0) },
        };
        options.Children.Add(_bearersRow);

        foreach (var box in new[] { _text, _network, _wifiPassword, _mailTo, _subject, _mailBody, _phone, _smsNumber, _smsText, _name, _contactPhone, _contactEmail, _number })
            box.TextChanged += (_, _) => Sync();
        foreach (var check in new[] { _hidden, _textUnder, _checkCharacter })
        {
            check.Checked += (_, _) => Sync();
            check.Unchecked += (_, _) => Sync();
        }
        _dark.Changed += _ => Sync();
        _light.Changed += _ => Sync();
        _strength.Changed += _ => Sync();
        _shape.Changed += _ => Sync();
        _columns.Changed += _ => Sync();
        _height.Changed += _ => Sync();
        _bearers.Changed += _ => Sync();

        ResetButton.Content = L.T("Copy Image");
        ResetButton.Visibility = Visibility.Visible;
        ResetButton.Click += (_, _) => Copy();
        PrimaryButton.Content = L.T("Save…");
        PrimaryButton.Click += (_, _) => Save();
        FooterNote = "PNG · SVG";

        if (asPage)
            PageRoot = PageLayout(options, panel);
        else
        {
            Body.Children.Add(panel);
            Body.Children.Add(_problem);
            foreach (var child in options.Children.OfType<UIElement>().ToList())
            {
                options.Children.Remove(child);
                Body.Children.Add(child);
            }
        }
        _redraw = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Background, (_, _) => Encode(), Dispatcher);
        Loaded += (_, _) => _text.Focus();
        if (asPage)
        {
            // The page opens at its heading: the box takes the keys, and is scrolled to only once it is used.
            bool used = false;
            _text.PreviewKeyDown += (_, _) => used = true;
            _text.PreviewMouseDown += (_, _) => used = true;
            _text.RequestBringIntoView += (_, e) => e.Handled = !used;
            _text.Loaded += (_, _) => _text.Focus();
        }
        Sync();
    }

    /// <summary>Picks a kind of code, as if chosen in the list.</summary>
    private void Choose(BarcodeKind kind) =>
        _typeChoice.SelectedItem = _typeChoice.Items.OfType<ComboBoxItem>().First(i => Equals(i.Tag, kind));

    /// <summary>
    /// The page: the options on one side, the code large on the other with Copy Image, Save and the size it is saved
    /// at under it; on a narrow page the code goes above the options.
    /// </summary>
    private FrameworkElement PageLayout(StackPanel options, Border preview)
    {
        PrimaryButton.Visibility = ResetButton.Visibility = Visibility.Collapsed;
        FooterNote = "";
        _copy = new Button { Content = L.T("Copy Image"), Margin = new Thickness(0, 0, 8, 0), MinWidth = 110 };
        _copy.Click += (_, _) => Copy();
        _save = new Button { Content = L.T("Save…"), Style = (Style)FindResource("Petal.PrimaryButton"), MinWidth = 110 };
        _save.Click += (_, _) => Save();
        _size = Segments([(0, "Small"), (1, "Medium"), (2, "Large")], 1);
        _size.Changed += _ => SayingSize();
        _sizeSays.Style = (Style)FindResource("Petal.Caption");
        var side = new StackPanel { Width = 360 };
        side.Children.Add(preview);
        side.Children.Add(_problem);
        side.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0), Children = { _copy, _save } });
        var size = Text("Size", "Petal.Caption").WithMargin(0, 16, 0, 6);
        side.Children.Add(size);
        side.Children.Add(_size);
        side.Children.Add(_sizeSays);
        side.Children.Add(Text("PNG · SVG", "Petal.Caption").WithMargin(0, 2, 0, 0));

        // The code at the end side, the options filling the rest; on a narrow page the code on top.
        options.MaxWidth = 640;
        options.HorizontalAlignment = HorizontalAlignment.Left;
        var dock = new DockPanel { LastChildFill = true };
        dock.Children.Add(side);
        dock.Children.Add(options);
        void Arrange(double width)
        {
            var narrow = width < 860;
            DockPanel.SetDock(side, narrow ? Dock.Top : Dock.Right);
            side.Margin = narrow ? new Thickness(0, 0, 0, 22) : new Thickness(36, 0, 0, 0);
            side.HorizontalAlignment = HorizontalAlignment.Left;
            side.VerticalAlignment = VerticalAlignment.Top;
        }
        dock.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        Arrange(1000);
        return dock;
    }

    /// <summary>
    /// Pixels a module in the PNG. A code of bars at Medium has modules of 0.339 mm at 300 dpi, an EAN's nominal
    /// size; square codes have larger modules, as phones read them from further away.
    /// </summary>
    private int Scale(int? size = null)
    {
        int index = size ?? _size?.Value ?? 1;
        return Barcodes.IsLinear(_type) ? new[] { 2, 4, 8 }[index] : new[] { 8, 16, 32 }[index];
    }

    /// <summary>How large the PNG will be, in pixels, and printed at 300 dpi.</summary>
    private void SayingSize()
    {
        if (_size is null)
            return;
        int scale = Scale();
        int w = (_barcode?.Width ?? 29) * scale, h = (_barcode?.Height ?? 29) * scale;
        var mm = (w * 25.4 / 300).ToString("0.#", CultureInfo.CurrentCulture) + " × " + (h * 25.4 / 300).ToString("0.#", CultureInfo.CurrentCulture);
        _sizeSays.Text = L.F("{0} px", $"{w} × {h}") + " · " + L.F("{0} mm printed at 300 dpi", mm);
    }

    private string Payload() => _kind switch
    {
        "wifi" => _network.Text.Length > 0 ? QrGenerator.WifiPayload(_network.Text, _wifiPassword.Text, _hidden.IsChecked == true) : "",
        "email" => _mailTo.Text.Trim().Length > 0 ? QrGenerator.EmailPayload(_mailTo.Text, _subject.Text, _mailBody.Text) : "",
        "phone" => QrGenerator.PhonePayload(_phone.Text) is { Length: > 4 } tel ? tel : "",
        "sms" => QrGenerator.SmsPayload(_smsNumber.Text, _smsText.Text) is var sms && _smsNumber.Text.Any(char.IsDigit) ? sms : "",
        "contact" => _name.Text.Trim().Length > 0 ? QrGenerator.ContactPayload(_name.Text, _contactPhone.Text, _contactEmail.Text) : "",
        _ => _text.Text,
    };

    private BarcodeOptions Options() => new()
    {
        Strength = _strength.Value,
        Rectangle = _shape.Value,
        Columns = _columns.Value,
        CheckCharacter = _checkCharacter.IsChecked == true,
        Bearers = _bearers.Value,
        ShowText = _textUnder.IsChecked == true,
        Height = _height.Value,
    };

    private void Sync()
    {
        bool bars = Barcodes.IsLinear(_type), square = !bars;
        static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;
        _typeSays.Text = L.T(UseOf(_type));
        _contentsRow.Visibility = Shown(square);
        _textPanel.Visibility = Shown(square && _kind == "text");
        _wifiPanel.Visibility = Shown(square && _kind == "wifi");
        _mailPanel.Visibility = Shown(square && _kind == "email");
        _phonePanel.Visibility = Shown(square && _kind == "phone");
        _smsPanel.Visibility = Shown(square && _kind == "sms");
        _contactPanel.Visibility = Shown(square && _kind == "contact");
        _barsPanel.Visibility = Shown(bars);
        _strengthRow.Visibility = Shown(_type is BarcodeKind.Qr or BarcodeKind.Aztec or BarcodeKind.Pdf417);
        _shapeRow.Visibility = Shown(_type == BarcodeKind.DataMatrix);
        _columnsRow.Visibility = Shown(_type == BarcodeKind.Pdf417);
        _heightRow.Visibility = Shown(bars);
        _checkRow.Visibility = Shown(_type == BarcodeKind.Code39);
        _bearersRow.Visibility = Shown(_type == BarcodeKind.Itf14);

        int digits = Barcodes.DigitsOf(_type);
        _numberLabel.Text = L.T(digits > 0 ? "Number" : "Text");
        _numberRule.Text = _type switch
        {
            BarcodeKind.Code128 => L.T("English letters, digits and the signs on a keyboard, up to 80."),
            BarcodeKind.Code39 => L.T("Capital letters, digits, spaces and - . $ / + %, up to 80."),
            _ => L.F("{0} digits: the check digit is worked out. Type all {1} to have yours checked.", digits, digits + 1),
        };
        _hint.Text = L.T(digits > 0 ? "Type the number, and the code appears here." : "Type text or a link, and the code appears here.");
        _redraw.Stop();
        _redraw.Start();
    }

    /// <summary>What the strength gives, for the kind of code: its share for repairs, or PDF417's level.</summary>
    private string StrengthSays(string data) => _type switch
    {
        BarcodeKind.Aztec => L.F("{0}% of the code is kept for repairing damage.", _strength.Value switch
        {
            QrRedundancy.Low => 10, QrRedundancy.Quartile => 40, QrRedundancy.High => 60, _ => 23,
        }),
        BarcodeKind.Pdf417 => L.F("Error correction level {0} of 8; the standard recommends {1} for this much text.",
            _barcode?.Level is >= 0 and var level ? level : Math.Clamp(Barcodes.Pdf417Level(data) + (_strength.Value switch
            {
                QrRedundancy.Low => -1, QrRedundancy.Quartile => 1, QrRedundancy.High => 2, _ => 0,
            }), 1, 8), Barcodes.Pdf417Level(data)),
        _ => L.F("Up to {0}% of the code can be damaged and it still reads.", _strength.Value switch
        {
            QrRedundancy.Low => 7, QrRedundancy.Quartile => 25, QrRedundancy.High => 30, _ => 15,
        }),
    };

    private void Encode()
    {
        _redraw.Stop();
        bool bars = Barcodes.IsLinear(_type);
        var payload = bars ? _number.Text : Payload();
        _barcode = null;
        _problem.Text = "";
        _problem.ToolTip = null;
        _numberSays.Text = "";
        if (payload.Trim().Length > 0)
        {
            try
            {
                _barcode = Barcodes.Make(_type, payload, Options());
                if (bars)
                {
                    // Held left to right inside an Arabic sentence.
                    var reads = "\u200E" + _barcode.Data + "\u200E";
                    _numberSays.Text = _barcode.Check is not { } check ? L.F("Scanners read {0}.", reads)
                        : _type == BarcodeKind.Code39 ? L.F("Check character {0}. Scanners read {1}.", check, reads)
                        : L.F("Check digit {0}. Scanners read {1}.", check, reads);
                }

                // Check for fake link if payload is a URL
                if (!bars && IsLikelyUrl(payload))
                {
                    var analysis = FakeLinkDetector.Analyze(payload);
                    if (analysis.IsSuspicious)
                    {
                        var topWarning = analysis.Warnings
                            .OrderByDescending(w => GetWarningSeverity(w.Type))
                            .First();
                        _problem.Text = L.F("⚠ {0} (Risk: {1}%)", L.T(topWarning.Message), analysis.RiskScore);
                        _problem.ToolTip = string.Join("\n", analysis.Warnings.Select(w => $"{L.T(w.Message)}: {L.T(w.Detail)}"));
                    }
                }
            }
            catch (BarcodeException ex)
            {
                _problem.Text = L.F(ex.Template, ex.Args);
            }
        }
        if (_barcode is not null && _problem.Text.Length == 0 && Contrast() is { } colours)
            _problem.Text = L.T(colours);
        _strengthSays.Text = StrengthSays(payload);
        RenderOptions.SetBitmapScalingMode(_code, bars ? BitmapScalingMode.HighQuality : BitmapScalingMode.NearestNeighbor);
        _code.Source = _barcode is null ? null : Render(_barcode, bars ? 3 : 4);
        _code.Opacity = _barcode is null ? 0 : 1;
        _hint.Visibility = _barcode is null ? Visibility.Visible : Visibility.Collapsed;
        PrimaryButton.IsEnabled = ResetButton.IsEnabled = _barcode is not null;
        if (_copy is not null && _save is not null)
            _copy.IsEnabled = _save.IsEnabled = _barcode is not null;
        SayingSize();
    }

    /// <summary>
    /// Scanners look for dark bars on a light ground, and need the two well apart: a contrast ratio of 3 or more
    /// (relative luminance, as WCAG measures it).
    /// </summary>
    private string? Contrast()
    {
        static double Luminance(Color c)
        {
            static double Channel(byte v)
            {
                double s = v / 255.0;
                return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        }
        double dark = Luminance(_dark.Color), light = Luminance(_light.Color);
        if (dark >= light)
            return "The code must be darker than its background, or most scanners won't read it.";
        return (light + 0.05) / (dark + 0.05) < 3 ? "The two colours are too close for scanners to tell apart." : null;
    }

    private static bool IsLikelyUrl(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Contains(' ')) return false;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private static int GetWarningSeverity(FakeLinkDetector.WarningType type) => type switch
    {
        FakeLinkDetector.WarningType.MismatchedDomain => 10,
        FakeLinkDetector.WarningType.BrandImpersonation => 9,
        FakeLinkDetector.WarningType.HomographAttack => 8,
        FakeLinkDetector.WarningType.UrlShortener => 7,
        FakeLinkDetector.WarningType.PunycodeDomain => 7,
        FakeLinkDetector.WarningType.IpAddress => 6,
        FakeLinkDetector.WarningType.SuspiciousTld => 5,
        FakeLinkDetector.WarningType.ExcessiveSubdomains => 4,
        FakeLinkDetector.WarningType.SuspiciousPath => 3,
        FakeLinkDetector.WarningType.MissingHttps => 2,
        _ => 1
    };

    /// <summary>The code as the PNG has it, <paramref name="scale"/> pixels a module, its text in Consolas.</summary>
    private BitmapSource Render(Barcode code, int scale)
    {
        int width = code.Width * scale, height = code.Height * scale;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(_light.Color), null, new Rect(0, 0, width, height));
            var dark = new SolidColorBrush(_dark.Color);
            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
                foreach (var r in code.Bars)
                {
                    double x = r.X * scale, y = r.Y * scale, w = r.Width * scale, h = r.Height * scale;
                    g.BeginFigure(new Point(x, y), true, true);
                    g.PolyLineTo([new Point(x + w, y), new Point(x + w, y + h), new Point(x, y + h)], false, false);
                }
            geometry.Freeze();
            dc.DrawGeometry(dark, null, geometry);
            var typeface = new Typeface("Consolas");
            foreach (var label in code.Labels)
            {
                var text = new FormattedText(label.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, label.Size * scale, dark, 1.0);
                dc.DrawText(text, new Point(label.X * scale - text.Width / 2, label.Baseline * scale - text.Baseline));
            }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private void Copy()
    {
        if (_barcode is null) return;
        try
        {
            Clipboard.SetImage(Render(_barcode, Barcodes.IsLinear(_type) ? 4 : 12));
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            // Another program holds the clipboard.
            Log.Info($"Copying a code: {ex.Message}");
            HudCard.ShowAt(Centre(), "Copied", "").Fail(L.T("Couldn't copy"), L.T("The clipboard is busy. Try again."));
            return;
        }
        HudCard.ShowAt(Centre(), "Copied", "").Succeed(L.T(_type == BarcodeKind.Qr ? "QR code copied" : "Code copied"), L.T("Paste it into a document or chat"), null);
    }

    /// <summary>A file name for the code: "QR code", or the kind and what it holds, e.g. "EAN-13 5901234123457".</summary>
    private string FileName()
    {
        if (_barcode is null || _type == BarcodeKind.Qr)
            return L.T("QR code");
        var name = Barcodes.Name(_type);
        if (Barcodes.IsLinear(_type))
        {
            var invalid = Path.GetInvalidFileNameChars();
            var data = new string(_barcode.Data.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
            if (data.Length > 0)
                name += " " + (data.Length > 40 ? data[..40] : data);
        }
        return name;
    }

    private void Save()
    {
        if (_barcode is null) return;
        var dialog = new SaveFileDialog
        {
            Filter = L.T("PNG image") + "|*.png|" + L.T("SVG image") + "|*.svg",
            FileName = FileName(),
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            AddExtension = true,
        };
        if (dialog.ShowDialog(Host) != true)
            return;
        try
        {
            var path = dialog.FileName;
            if (Path.GetExtension(path).Equals(".svg", StringComparison.OrdinalIgnoreCase))
                File.WriteAllText(path, Barcodes.ToSvg(_barcode, ColorWell.Hex(_dark.Color), ColorWell.Hex(_light.Color)));
            else
                File.WriteAllBytes(path, Barcodes.ToPng(_barcode, Scale(), new ImageMagick.MagickColor(_dark.Color.R, _dark.Color.G, _dark.Color.B),
                    new ImageMagick.MagickColor(_light.Color.R, _light.Color.G, _light.Color.B)));
            HudCard.ShowAt(Centre(), "Saved", "").Succeed(L.T(_type == BarcodeKind.Qr ? "QR code saved" : "Code saved"), Path.GetFileName(path), () => ExplorerSelection.Reveal([path]));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Saving a code");
            HudCard.ShowAt(Centre(), "Couldn't save", "").Fail(L.T("Couldn't save"), ex.Message);
        }
    }

    /// <summary>Just below the window, for the confirmation card.</summary>
    private ScreenPoint Centre()
    {
        var host = Host;
        var dpi = VisualTreeHelper.GetDpi(host);
        if (IsPage)
        {
            // Under the code on its page.
            var under = _code.PointToScreen(new Point(_code.ActualWidth / 2, _code.ActualHeight + 40));
            return new ScreenPoint((int)under.X, (int)under.Y);
        }
        return new ScreenPoint((int)((host.Left + host.ActualWidth / 2) * dpi.DpiScaleX), (int)((host.Top + host.ActualHeight + 30) * dpi.DpiScaleY));
    }
}
