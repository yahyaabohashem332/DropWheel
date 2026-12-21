using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Petal.App.Input;
using Petal.App.Localization;
using Petal.App.Settings;
using Petal.App.Tools;
using Petal.App.Tools.Windows;
using Petal.App.Util;
using Petal.Engines.Files.Sharing;

namespace Petal.App.Actions;

/// <summary>
/// This PC's side of sending to other PCs: receiving while it is switched on (asking each time), and
/// the name and id other PCs see.
/// </summary>
internal static class PcDrop
{
    private static DropReceiver? _receiver;

    public static string Name => Environment.MachineName;

    public static string Folder => Settings.SavedPlaces.Folder(Settings.SavedKind.FromPcs);

    /// <summary>Stable and random, so a PC never finds itself.</summary>
    public static string Id
    {
        get
        {
            var settings = SettingsStore.Current;
            if (string.IsNullOrEmpty(settings.DropId))
            {
                settings.DropId = Guid.NewGuid().ToString("N");
                SettingsStore.Save();
            }
            return settings.DropId;
        }
    }

    public static bool Receiving => _receiver is not null;

    /// <summary>Starts receiving again, into the folder now chosen.</summary>
    public static async Task RestartAsync()
    {
        if (!Receiving)
            return;
        await ApplyAsync(false);
        await ApplyAsync(true);
    }

    /// <summary>Starts or stops receiving as the setting says.</summary>
    public static async Task ApplyAsync(bool on)
    {
        if (on == Receiving)
            return;
        if (!on)
        {
            var old = _receiver;
            _receiver = null;
            if (old is not null)
                await old.DisposeAsync();
            return;
        }
        try
        {
            var dispatcher = Application.Current.Dispatcher;
            var receiver = DropReceiver.Start(Name, Id, Folder, offer => dispatcher.Invoke(() => ReceiveWindow.AskAsync(offer)));
            Hud.HudCard? card = null;
            receiver.Progress += (from, p) => dispatcher.BeginInvoke(() =>
            {
                if (card is null)
                {
                    card = Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), L.F("Receiving from {0}", from), "");
                    card.CancelRequested += receiver.CancelTransfers;
                }
                card.SetProgress(p);
            });
            receiver.Failed += (from, files) => dispatcher.BeginInvoke(() =>
            {
                var shown = card ?? Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), "", "");
                card = null;
                shown.Fail(L.F("Not everything came from {0}", from),
                    files.Count > 0 ? L.P(files.Count, "{0} file arrived whole · click to show", "{0} files arrived whole · click to show") : L.T("Nothing was saved"),
                    files.Count > 0 ? () => Shell.ExplorerSelection.Reveal(files) : null);
            });
            receiver.Received += (from, files) => dispatcher.BeginInvoke(() =>
            {
                var shown = card ?? Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), "", "");
                card = null;
                shown.Succeed(L.P(files.Count, "{0} file arrived", "{0} files arrived"), L.F("From {0} · click to show", from), () => Shell.ExplorerSelection.Reveal(files));
            });
            _receiver = receiver;
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            Log.Error(ex, "Receiving from other PCs");
            // The setting says on: the user is told it isn't, rather than other PCs finding nothing.
            Application.Current.Dispatcher.BeginInvoke(() => Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), "", "")
                .Fail(L.T("Files from other PCs can't be received"), L.T("Another program is using the network port DropWheel listens on. Close it, then turn receiving on again in Settings.")));
        }
    }
}

/// <summary>Finds the PCs on the network with Petal receiving, and sends the files to the one chosen.</summary>
internal sealed class SendToPcWindow : ToolWindow
{
    private readonly IReadOnlyList<string> _paths;
    private readonly StackPanel _pcs = new();
    private readonly TextBlock _status;

    public static void Show(IReadOnlyList<string> paths, ScreenPoint at)
    {
        var window = new SendToPcWindow(paths);
        window.ShowNear(at);
        window.Activate();
    }

    internal static SendToPcWindow ForSnapshot(IReadOnlyList<string> paths, IReadOnlyList<DropPeer> peers)
    {
        var window = new SendToPcWindow(paths, search: false);
        window.ShowPeers(peers);
        return window;
    }

    private SendToPcWindow(IReadOnlyList<string> paths, bool search = true) : base("Send to PC", 420)
    {
        _paths = paths;
        var heading = Text(FileLabel(paths), "Petal.Section");
        Body.Children.Add(heading);
        // A large folder is measured away from the window, which shows at once.
        _ = SizeAsync();
        async Task SizeAsync()
        {
            try
            {
                long size = await Task.Run(() => PetalDrop.Collect(paths).Sum(f => f.File.Size));
                heading.Text = FileLabel(paths) + " · " + Sizes.Format(size);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Info($"send to PC: measuring ({ex.Message})");
                heading.Text = FileLabel(paths) + " · " + L.T("Some files here can't be read.");
            }
        }
        _status = Text("Looking for PCs with DropWheel on this network…", "Petal.Caption");
        _status.Margin = new Thickness(0, 8, 0, 8);
        Body.Children.Add(_status);
        Body.Children.Add(_pcs);
        Body.Children.Add(Text("The other PC needs DropWheel with “Let other PCs send me files” on (Settings › Work & Sharing). It asks before saving anything, and the files go straight across your network.", "Petal.Caption").WithMarginT(10));
        ResetButton.Content = L.T("Look Again");
        ResetButton.Visibility = Visibility.Visible;
        ResetButton.Click += async (_, _) => await SearchAsync();
        PrimaryButton.Content = L.T("Close");
        PrimaryButton.Click += (_, _) => Close();
        if (search)
            Loaded += async (_, _) => await SearchAsync();
    }

    private async Task SearchAsync()
    {
        _pcs.Children.Clear();
        _status.Text = L.T("Looking for PCs with DropWheel on this network…");
        ResetButton.IsEnabled = false;
        IReadOnlyList<DropPeer> peers = [];
        try
        {
            peers = await PetalDrop.DiscoverAsync(TimeSpan.FromSeconds(1.5), PcDrop.Id);
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            Log.Error(ex, "Looking for PCs");
        }
        finally
        {
            ResetButton.IsEnabled = true;
        }
        ShowPeers(peers);
    }

    private void ShowPeers(IReadOnlyList<DropPeer> peers)
    {
        _pcs.Children.Clear();
        _status.Text = peers.Count == 0 ? L.T("No PC with DropWheel receiving was found.") : L.T("Choose the PC to send to:");
        foreach (var peer in peers)
        {
            var target = peer;
            var button = new Button
            {
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children = { ThemedIcon("monitor", 18).WithMargin(0, 0, 10, 0), new TextBlock { Text = peer.Name, FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center } },
                },
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 6),
            };
            button.Click += async (_, _) => await SendAsync(target);
            _pcs.Children.Add(button);
        }
    }

    private async Task SendAsync(DropPeer peer)
    {
        Close();
        var card = Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), L.F("Waiting for {0} to accept…", peer.Name), "");
        card.SetProgress(null);
        var progress = new Progress<double>(p =>
        {
            card.SetProgress(p);
        });
        using var cancel = new CancellationTokenSource();
        card.CancelRequested += cancel.Cancel;
        DropOutcome outcome;
        try
        {
            outcome = await PetalDrop.SendAsync(peer, PcDrop.Name, _paths, progress, cancel.Token);
        }
        catch (OperationCanceledException)
        {
            card.Fail(L.T("Cancelled"), L.T("Nothing more is sent."));
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
        {
            Log.Error(ex, "Sending to another PC");
            outcome = DropOutcome.Failed;
        }
        finally
        {
            card.CancelRequested -= cancel.Cancel;
        }
        switch (outcome)
        {
            case DropOutcome.Sent:
                card.Succeed(L.F("Sent to {0}", peer.Name), L.P(_paths.Count, "{0} item", "{0} items"), null);
                break;
            case DropOutcome.Declined:
                card.Fail(L.F("{0} said no", peer.Name), L.T("Nothing was sent."));
                break;
            case DropOutcome.Unreachable:
                card.Fail(L.F("{0} can't be reached", peer.Name), L.T("It may have left the network, or its firewall keeps DropWheel out."));
                break;
            case DropOutcome.NoAnswer:
                card.Fail(L.F("{0} didn't answer", peer.Name), L.T("Nothing was sent."));
                break;
            case DropOutcome.Changed:
                card.Fail(L.T("Not sent"), L.T("A file changed or couldn't be read while it waited. Send it again."));
                break;
            default:
                card.Fail(L.T("Not sent"), L.T("The connection broke off. Try again."));
                break;
        }
    }
}

/// <summary>
/// "Files from …": what another PC wants to send, to accept or decline. Declines by itself before the sender stops
/// waiting. It comes up without taking the keyboard, and its buttons answer only after a moment, so a key or a click meant
/// for another window can't accept files from someone else.
/// </summary>
internal sealed class ReceiveWindow : ToolWindow
{
    private readonly TaskCompletionSource<bool> _answer = new();

    public static Task<bool> AskAsync(DropOffer offer)
    {
        var window = new ReceiveWindow(offer) { WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true, ShowActivated = false };
        window.Show();
        return window._answer.Task;
    }

    internal static ReceiveWindow ForSnapshot(DropOffer offer)
    {
        var window = new ReceiveWindow(offer);
        window.PrimaryButton.IsEnabled = window.ResetButton.IsEnabled = true;
        return window;
    }

    private ReceiveWindow(DropOffer offer) : base("Files from Another PC", 420)
    {
        Body.Children.Add(Text(L.F("{0} wants to send you {1} ({2}).", offer.From, L.P(offer.Files.Count, "{0} file", "{0} files"), Sizes.Format(offer.Total)), "Petal.Body"));
        var list = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        foreach (var file in offer.Files.Take(12))
            // In a right-to-left line the name comes first, then its size ("trip.jpg · 3.4 م.ب").
            list.Children.Add(Text(file.Name + (L.IsRightToLeft ? "\u200F · " : " · ") + Sizes.Format(file.Size), "Petal.Caption"));
        if (offer.Files.Count > 12)
            list.Children.Add(Text(L.F("…and {0} more", offer.Files.Count - 12), "Petal.Caption"));
        Body.Children.Add(list);
        Body.Children.Add(Text(L.F("They are saved in {0}.", PcDrop.Folder), "Petal.Caption").WithMarginT(10));
        ResetButton.Content = L.T("Decline");
        ResetButton.Visibility = Visibility.Visible;
        ResetButton.Click += (_, _) => Answer(false);
        PrimaryButton.Content = L.T("Accept");
        PrimaryButton.IsDefault = false;
        PrimaryButton.Click += (_, _) => Answer(true);
        PrimaryButton.IsEnabled = ResetButton.IsEnabled = false;
        var ready = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        ready.Tick += (_, _) =>
        {
            ready.Stop();
            PrimaryButton.IsEnabled = ResetButton.IsEnabled = true;
        };
        ready.Start();
        Closed += (_, _) =>
        {
            ready.Stop();
            _answer.TrySetResult(false);
        };
        // Before the sender stops waiting (PetalDrop.AnswerWait), so it hears "no" rather than nothing.
        var timeout = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(110) };
        timeout.Tick += (_, _) =>
        {
            timeout.Stop();
            Answer(false);
        };
        timeout.Start();
        Closed += (_, _) => timeout.Stop();
    }

    private void Answer(bool yes)
    {
        _answer.TrySetResult(yes);
        Close();
    }
}
