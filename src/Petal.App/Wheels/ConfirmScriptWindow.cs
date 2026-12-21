using System.Windows;
using System.Windows.Controls;
using Petal.App.Input;
using Petal.App.Localization;
using Petal.App.Settings;
using Petal.App.Tools;
using Petal.App.Tools.Windows;

namespace Petal.App.Wheels;

/// <summary>
/// Shown before a petal runs for the first time when it wasn't made in DropWheel on this PC: a script, or a
/// program, address, keys or folder that came with a shared wheel or imported settings. It shows exactly what
/// will run, and Run or Cancel.
/// </summary>
internal sealed class ConfirmScriptWindow : ToolWindow
{
    private readonly TaskCompletionSource<bool> _answer;

    private ConfirmScriptWindow(WheelEntry entry, TaskCompletionSource<bool> answer) : base(TitleOf(entry.Kind), 520)
    {
        _answer = answer;
        bool script = entry.Kind == EntryKind.Script;
        Body.Children.Add(Text(entry.Name ?? (script ? L.T("Script") : Rings.Item(entry).Name), "Petal.Section"));
        Body.Children.Add(Text(script
            ? "This script came from somewhere else, such as settings you imported. Run it only if you trust where it came from."
            : "This petal came from somewhere else, with a shared wheel or settings you imported. Use it only if you trust where it came from.", "Petal.Body").WithMarginT(8));
        switch (entry.Kind)
        {
            case EntryKind.Script:
                Body.Children.Add(Row("Runs with", new TextBlock { Text = entry.Shell == ScriptShell.Cmd ? "Command Prompt" : "PowerShell", VerticalAlignment = VerticalAlignment.Center }, 90, 10));
                Body.Children.Add(Row("Gets", new TextBlock { Text = L.T(InputName(entry.Input)), VerticalAlignment = VerticalAlignment.Center }, 90, 6));
                Body.Children.Add(Exact(entry.Script ?? "", 220));
                break;
            case EntryKind.App:
                Body.Children.Add(Text("Program", "Petal.Caption").WithMarginT(10));
                Body.Children.Add(Exact(entry.Path ?? "", 60));
                Body.Children.Add(Text("Arguments", "Petal.Caption").WithMarginT(8));
                Body.Children.Add(Exact(string.IsNullOrWhiteSpace(entry.Arguments) ? L.T("None") : entry.Arguments, 120));
                break;
            case EntryKind.Keystroke:
                Body.Children.Add(Text("Keys", "Petal.Caption").WithMarginT(10));
                Body.Children.Add(Exact(entry.Keys ?? "", 120));
                Body.Children.Add(Text("They go to the app that was in front when the wheel opened.", "Petal.Caption").WithMarginT(4));
                break;
            default:
                Body.Children.Add(Text(entry.Kind == EntryKind.Folder ? "Folder" : "Address", "Petal.Caption").WithMarginT(10));
                Body.Children.Add(Exact(entry.Path ?? "", 120));
                break;
        }
        var always = new CheckBox { Content = L.T(script ? "Don't ask again for this script" : "Don't ask again for this petal"), Margin = new Thickness(0, 12, 0, 0) };
        Body.Children.Add(always);
        Body.Children.Add(Text(script ? "DropWheel asks again if the script changes." : "DropWheel asks again if the petal changes.", "Petal.Caption").WithMarginT(4));
        PrimaryButton.Content = L.T(entry.Kind is EntryKind.Script or EntryKind.App ? "Run" : "Open");
        if (entry.Kind == EntryKind.Keystroke)
            PrimaryButton.Content = L.T("Press the Keys");
        PrimaryButton.Click += (_, _) =>
        {
            if (always.IsChecked == true)
            {
                EntryTrust.Approve(entry);
                SettingsStore.Save();
            }
            _answer.TrySetResult(true);
            Close();
        };
        Closed += (_, _) => _answer.TrySetResult(false);
    }

    private static string TitleOf(EntryKind kind) => kind switch
    {
        EntryKind.Script => "Run This Script?",
        EntryKind.App => "Run This Program?",
        EntryKind.Keystroke => "Press These Keys?",
        EntryKind.Folder => "Open This Folder?",
        _ => "Open This Address?",
    };

    /// <summary>The text as it is, whole, in a box that can be read and copied but not changed.</summary>
    private static TextBox Exact(string text, double most) => new()
    {
        Text = text,
        IsReadOnly = true,
        TextWrapping = TextWrapping.Wrap,
        AcceptsReturn = true,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        MaxHeight = most,
        FlowDirection = FlowDirection.LeftToRight,
        FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"),
        FontSize = 12,
        Margin = new Thickness(0, 4, 0, 0),
    };

    public static string InputName(ScriptInput input) => input switch
    {
        ScriptInput.Clipboard => "The text on the clipboard",
        ScriptInput.SelectedText => "The selected text",
        ScriptInput.SelectedFiles => "The files selected in File Explorer",
        _ => "Nothing",
    };

    public static void Ask(WheelEntry entry, ScreenPoint at, TaskCompletionSource<bool> answer) =>
        new ConfirmScriptWindow(entry, answer).ShowNear(at);
}
