using System.Windows;
using Petal.App.Localization;

namespace Petal.App.Util;

/// <summary>Short questions, asked with Windows' own box in the direction of the interface's language.</summary>
internal static class Ask
{
    /// <summary>For tests, which have nobody to answer: called instead of showing the box.</summary>
    internal static Func<string, MessageBoxButton, MessageBoxResult>? Answer { get; set; }

    /// <summary>OK or Cancel; Cancel is what Enter and Esc give, so nothing is lost by accident.</summary>
    public static bool Confirm(Window? owner, string question, string title) =>
        Show(owner, question, title, MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK;

    public static MessageBoxResult Show(Window? owner, string text, string title, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult first)
    {
        if (Answer is { } answer)
            return answer(text, buttons);
        var options = L.IsRightToLeft ? MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign : MessageBoxOptions.None;
        return owner is { IsVisible: true }
            ? MessageBox.Show(owner, text, title, buttons, image, first, options)
            : MessageBox.Show(text, title, buttons, image, first, options);
    }
}
