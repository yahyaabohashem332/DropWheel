using System.Windows;
using System.Windows.Interop;
using Petal.App.Localization;
using Petal.App.Tools;
using Petal.App.Tools.Windows;

namespace Petal.App.Shell;

/// <summary>
/// The Store's trial is over: Buy opens the Store's own purchase dialog; closing the window without buying
/// quits Petal, whose wheel stays off until then.
/// </summary>
public sealed class TrialEndedWindow : ToolWindow
{
    private static TrialEndedWindow? _open;
    private bool _bought;

    /// <summary>
    /// Reads the licence now and keeps watching it while DropWheel runs (it lives by the clock for days): the window
    /// comes when the trial ends, and goes, without quitting, when DropWheel is bought, here or in the Store app.
    /// </summary>
    public static void Watch(System.Windows.Threading.Dispatcher dispatcher)
    {
        Packaged.LicenceChanged += licence => dispatcher.BeginInvoke(() =>
        {
            if (!licence.Active)
                ShowSingle();
            else if (_open is { } open)
            {
                open._bought = true;
                open.Close();
            }
        });
        var again = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromHours(1) };
        again.Tick += async (_, _) =>
        {
            // A bought copy needn't be looked at again; a trial, an ended one or an unanswered Store is.
            if (Packaged.Current is { Active: true, Trial: false })
                again.Stop();
            else
                await Packaged.CheckAsync();
        };
        again.Start();
        _ = Packaged.CheckAsync();
    }

    public static void ShowSingle()
    {
        if (_open is { IsLoaded: true })
        {
            _open.Activate();
            return;
        }
        _open = new TrialEndedWindow();
        _open.Closed += (_, _) => _open = null;
        _open.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _open.Show();
        _open.Activate();
    }

    private TrialEndedWindow() : base("Your Trial Has Ended", 440)
    {
        // The wheel stays off through Packaged.Locked, which is never saved: Paused is the user's own switch.
        var title = Text("Thank you for trying DropWheel", "Petal.Section");
        title.FontSize = 15;
        Body.Children.Add(title);
        Body.Children.Add(Text("The trial is over. Buy DropWheel in the Microsoft Store to keep converting and using the tools and the wheels. Your settings, wheels and history are kept.", "Petal.Body").WithMarginT(8));
        var status = Text("", "Petal.Caption");
        status.Margin = new Thickness(0, 10, 0, 0);
        Body.Children.Add(status);
        PrimaryButton.Content = L.T("Buy DropWheel");
        PrimaryButton.Click += async (_, _) =>
        {
            PrimaryButton.IsEnabled = false;
            if (await Packaged.BuyAsync(new WindowInteropHelper(this).Handle))
            {
                _bought = true;
                Close();
                return;
            }
            status.Text = L.T("The purchase didn't go through. You can try again.");
            PrimaryButton.IsEnabled = true;
        };
        ResetButton.Content = L.T("Quit DropWheel");
        ResetButton.Visibility = Visibility.Visible;
        ResetButton.Click += (_, _) => Close();
        Closed += (_, _) =>
        {
            // Only the Store's copy has a trial (a design snapshot of this window must not end the app).
            if (!_bought && Packaged.IsPackaged)
                App.Current.Quit();
        };
    }
}
