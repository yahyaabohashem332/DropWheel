using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using Petal.App.Localization;
using Petal.App.Settings;
using Petal.Recipes.Study;

namespace Petal.App.Tools.Windows;

/// <summary>
/// Today's Review: the cards of the study files made with DropWheel (or dropped here), due today by spaced repetition.
/// A card's question shows first; Show Answer turns it; Didn't Know, Hard and Easy say when it comes back.
/// </summary>
public sealed class CardReviewWindow : ToolWindow
{
    private static CardReviewWindow? _open;

    private readonly CardStore _store;
    private readonly Func<DateOnly> _today;
    private readonly List<ReviewCard> _queue = [];
    private int _done;
    private bool _turned;

    private readonly TextBlock _summary = Text("", "Petal.Section");
    private readonly Border _card = new() { CornerRadius = new CornerRadius(14), Padding = new Thickness(22, 18, 22, 18), MinHeight = 190, Margin = new Thickness(0, 12, 0, 0) };
    private readonly TextBlock _deck = Text("", "Petal.Caption");
    private readonly TextBlock _front = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, FontSize = 20, Margin = new Thickness(0, 14, 0, 0) };
    private readonly Border _line = Divider();
    private readonly TextBlock _back = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, FontSize = 16 };
    private readonly TextBlock _where = Text("", "Petal.Caption");
    private readonly TextBlock _empty = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _face = new();
    private readonly Button _show = new() { Content = L.T("Show Answer"), MinWidth = 160, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0) };
    private readonly Grid _grades = new() { Margin = new Thickness(0, 14, 0, 0) };
    private readonly TextBlock[] _when = new TextBlock[3];
    private readonly StackPanel _decks = new();
    private readonly CheckBox _remind = new() { Margin = new Thickness(0, 12, 0, 0) };

    public static void ShowSingle()
    {
        if (_open is { IsLoaded: true })
        {
            _open.Activate();
            return;
        }
        _open = new CardReviewWindow(CardStore.Shared, () => DateOnly.FromDateTime(DateTime.Now));
        _open.Closed += (_, _) => _open = null;
        _open.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _open.Show();
        _open.Activate();
    }

    /// <summary>For design snapshots: the window on a store of its own, not shown.</summary>
    internal static CardReviewWindow ForSnapshot(CardStore store, DateOnly today, bool turned)
    {
        var window = new CardReviewWindow(store, () => today);
        if (turned)
            window.Turn();
        return window;
    }

    private CardReviewWindow(CardStore store, Func<DateOnly> today) : base("Today's Review", 520)
    {
        _store = store;
        _today = today;
        AllowDrop = true;

        Body.Children.Add(_summary);

        _card.SetResourceReference(Border.BackgroundProperty, "Petal.Surface");
        _card.SetResourceReference(Border.BorderBrushProperty, "Petal.ControlBorder");
        _card.BorderThickness = new Thickness(1);
        _deck.TextAlignment = TextAlignment.Center;
        _deck.TextTrimming = TextTrimming.CharacterEllipsis;
        _front.SetResourceReference(TextBlock.ForegroundProperty, "Petal.Text");
        _back.SetResourceReference(TextBlock.ForegroundProperty, "Petal.Text");
        _empty.SetResourceReference(TextBlock.ForegroundProperty, "Petal.TextSecondary");
        _line.Margin = new Thickness(0, 14, 0, 14);
        _where.TextAlignment = TextAlignment.Center;
        _where.Margin = new Thickness(0, 10, 0, 0);
        _face.Children.Add(_deck);
        _face.Children.Add(_front);
        _face.Children.Add(_line);
        _face.Children.Add(_back);
        _face.Children.Add(_where);
        _card.Child = _face;
        Body.Children.Add(_card);

        _show.Click += (_, _) => Turn();
        Body.Children.Add(_show);

        (ReviewGrade Grade, string Label)[] grades = [(ReviewGrade.Again, "Didn't Know"), (ReviewGrade.Hard, "Hard"), (ReviewGrade.Easy, "Easy")];
        for (int i = 0; i < grades.Length; i++)
        {
            _grades.ColumnDefinitions.Add(new ColumnDefinition());
            var (grade, label) = grades[i];
            var button = new Button { Content = L.T(label), Margin = new Thickness(i == 0 ? 0 : 4, 0, i == grades.Length - 1 ? 0 : 4, 0) };
            if (grade == ReviewGrade.Easy)
                button.Style = (Style)FindResource("Petal.PrimaryButton");
            button.ToolTip = L.F("Key {0}", i + 1);
            button.Click += (_, _) => Answer(grade);
            _when[i] = Text("", "Petal.Caption");
            _when[i].TextAlignment = TextAlignment.Center;
            _when[i].Margin = new Thickness(0, 4, 0, 0);
            var column = new StackPanel { Children = { button, _when[i] } };
            Grid.SetColumn(column, i);
            _grades.Children.Add(column);
        }
        Body.Children.Add(_grades);

        Body.Children.Add(SectionTitle("Study files").WithMarginT(22));
        Body.Children.Add(_decks);
        var add = new Button { Content = L.T("Add a Study File…"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        add.Click += (_, _) => Choose();
        Body.Children.Add(add);
        Body.Children.Add(Text("Study files made with DropWheel add their cards here by themselves. Drop an older one on this window to add it.", "Petal.Caption").WithMarginT(6));

        _remind.Content = L.T("Remind me once a day when cards are due");
        _remind.IsChecked = SettingsStore.Current.ReviewReminder;
        _remind.Click += (_, _) =>
        {
            SettingsStore.Current.ReviewReminder = _remind.IsChecked == true;
            SettingsStore.Save();
        };
        Body.Children.Add(_remind);

        PrimaryButton.Content = L.T("Done");
        PrimaryButton.Click += (_, _) => Close();

        Drop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
                AddFiles(files);
        };
        PreviewKeyDown += OnKey;
        Start();
    }

    /// <summary>What is due now, from the start.</summary>
    private void Start()
    {
        _queue.Clear();
        _queue.AddRange(_store.Due(_today()));
        _done = 0;
        ShowDecks();
        ShowCard();
    }

    private void ShowCard()
    {
        _turned = false;
        int left = _queue.Count;
        if (left == 0)
        {
            _summary.Text = _done > 0 ? L.T("All done for today") : L.T("Nothing to review today");
            var next = _store.Next(_today());
            _empty.Text = _store.Cards.Count == 0
                ? L.T("Make a study file from a book, lecture or notes, and its cards come here to review a little every day.")
                : next is { } n ? L.F("Next review: {0}, {1}.", Day(n.Day.DayNumber - _today().DayNumber), L.P(n.Count, "{0} card", "{0} cards"))
                : "";
            _face.Children.Clear();
            _face.Children.Add(_empty);
            _show.Visibility = Visibility.Collapsed;
            _grades.Visibility = Visibility.Collapsed;
            FooterNote = "";
            return;
        }
        if (!_face.Children.Contains(_front))
        {
            _face.Children.Clear();
            foreach (var part in new UIElement[] { _deck, _front, _line, _back, _where })
                _face.Children.Add(part);
        }
        var card = _queue[0];
        var deck = _store.DeckOf(card);
        _summary.Text = L.P(left, "{0} card to review", "{0} cards to review");
        _deck.Text = deck?.Title ?? "";
        // The card in its own language's direction, whatever the window's.
        var direction = deck?.Language is "ar" or "fa" or "ur" ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        foreach (var text in new[] { _deck, _front, _back, _where })
            text.FlowDirection = direction;
        _front.Text = card.Front;
        _back.Text = card.Back;
        _where.Text = card.Where;
        _line.Visibility = _back.Visibility = _where.Visibility = Visibility.Collapsed;
        _show.Visibility = Visibility.Visible;
        _grades.Visibility = Visibility.Collapsed;
        FooterNote = card.IsNew ? L.T("A new card") : L.P(_done, "{0} answered", "{0} answered");
    }

    private void Turn()
    {
        if (_queue.Count == 0 || _turned)
            return;
        _turned = true;
        _line.Visibility = _back.Visibility = Visibility.Visible;
        _where.Visibility = string.IsNullOrWhiteSpace(_where.Text) ? Visibility.Collapsed : Visibility.Visible;
        _show.Visibility = Visibility.Collapsed;
        _grades.Visibility = Visibility.Visible;
        var card = _queue[0];
        var today = _today();
        foreach (var (grade, i) in new[] { (ReviewGrade.Again, 0), (ReviewGrade.Hard, 1), (ReviewGrade.Easy, 2) })
            _when[i].Text = Day(CardScheduler.Grade(card, grade, today).Due.DayNumber - today.DayNumber);
    }

    private void Answer(ReviewGrade grade)
    {
        if (!_turned || _queue.Count == 0)
            return;
        var card = _queue[0];
        _queue.RemoveAt(0);
        ReviewCard after;
        try
        {
            after = _store.Answer(card, grade, _today());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error(ex, "Keeping a review answer");
            FooterNote = L.T("The answer couldn't be kept.");
            after = CardScheduler.Grade(card, grade, _today());
        }
        // Not known: it comes back after a few others today.
        if (grade == ReviewGrade.Again)
            _queue.Insert(Math.Min(_queue.Count, 4), after);
        _done++;
        ShowCard();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox)
            return;
        if (!_turned && e.Key is Key.Space or Key.Enter && _queue.Count > 0)
        {
            Turn();
            e.Handled = true;
        }
        else if (_turned && e.Key is Key.D1 or Key.NumPad1 or Key.D2 or Key.NumPad2 or Key.D3 or Key.NumPad3)
        {
            Answer(e.Key is Key.D1 or Key.NumPad1 ? ReviewGrade.Again : e.Key is Key.D2 or Key.NumPad2 ? ReviewGrade.Hard : ReviewGrade.Easy);
            e.Handled = true;
        }
    }

    /// <summary>The daily reminder is due: asked for, not yet given today, DropWheel not paused, and 9 in the morning or later.</summary>
    internal static bool ShouldRemind(bool on, DateOnly? last, bool paused, DateTime now) =>
        on && !paused && now.Hour >= 9 && last != DateOnly.FromDateTime(now);

    /// <summary>When a card comes back, in words: today, tomorrow, in 3 days.</summary>
    internal static string Day(int days) => days <= 0 ? L.T("Today") : days == 1 ? L.T("Tomorrow") : L.P(days, "In {0} day", "In {0} days");

    private void ShowDecks()
    {
        _decks.Children.Clear();
        var decks = _store.Decks;
        if (decks.Count == 0)
        {
            _decks.Children.Add(Text("None yet.", "Petal.Caption").WithMarginT(4));
            return;
        }
        foreach (var deck in decks.OrderBy(d => d.Title, StringComparer.CurrentCultureIgnoreCase))
        {
            var row = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var name = Text(deck.Title.Length > 0 ? deck.Title : Path.GetFileNameWithoutExtension(deck.File));
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.TextWrapping = TextWrapping.NoWrap;
            name.VerticalAlignment = VerticalAlignment.Center;
            name.ToolTip = deck.File;
            var count = Text(L.P(_store.CountIn(deck.Id), "{0} card", "{0} cards"), "Petal.Caption");
            count.VerticalAlignment = VerticalAlignment.Center;
            count.Margin = new Thickness(10, 0, 6, 0);
            var remove = IconButton("trash", "Remove this file's cards");
            remove.Click += (_, _) =>
            {
                if (MessageBox.Show(this, L.F("Remove the cards of \u201C{0}\u201D and what you have learned of them?", name.Text), L.T("Today's Review"),
                        MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                    return;
                try
                {
                    _store.Remove(deck.Id);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Error(ex, "Removing a study file's cards");
                    FooterNote = L.T("The cards couldn't be removed.");
                    return;
                }
                Start();
            };
            Grid.SetColumn(count, 1);
            Grid.SetColumn(remove, 2);
            row.Children.Add(name);
            row.Children.Add(count);
            row.Children.Add(remove);
            _decks.Children.Add(row);
        }
    }

    private void Choose()
    {
        var dialog = new OpenFileDialog { Filter = L.T("Study files") + "|*.html;*.htm", Multiselect = true };
        if (dialog.ShowDialog(this) == true)
            AddFiles(dialog.FileNames);
    }

    private void AddFiles(IEnumerable<string> files)
    {
        int added = 0, studyFiles = 0, others = 0;
        foreach (var file in files.Where(f => Path.GetExtension(f) is ".html" or ".htm" || Path.GetExtension(f).Equals(".html", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                if (_store.AddFile(file, _today()) is { } n)
                {
                    added += n;
                    studyFiles++;
                }
                else
                {
                    others++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Error(ex, "Adding a study file's cards");
                others++;
            }
        }
        Start();
        FooterNote = studyFiles == 0 ? L.T("That isn't a study file made with DropWheel.")
            : L.P(added, "{0} new card added", "{0} new cards added") + (others > 0 ? " · " + L.T("Some files weren't study files.") : "");
    }
}
