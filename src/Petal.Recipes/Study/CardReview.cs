using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Petal.Recipes.Study;

/// <summary>How well a card was known when it came up: didn't know it, knew it with effort, knew it easily.</summary>
public enum ReviewGrade
{
    Again,
    Hard,
    Easy,
}

/// <summary>
/// One card to review and where it stands: its words, the study file it came from, and when it is next due. The
/// scheduling is SM-2's, made simpler: an ease that grows with easy answers and shrinks with hard or forgotten ones,
/// and an interval in whole days that it multiplies.
/// </summary>
public sealed record ReviewCard
{
    /// <summary>The card's own name in its deck: the page's, from its words, so a file made again keeps its progress.</summary>
    public string Id { get; init; } = "";
    public string Deck { get; init; } = "";
    public string Front { get; init; } = "";
    public string Back { get; init; } = "";
    public string Where { get; init; } = "";
    public DateOnly Due { get; init; }
    public int Interval { get; init; }
    public double Ease { get; init; } = CardScheduler.StartEase;
    public int Reps { get; init; }
    public int Lapses { get; init; }

    /// <summary>Not yet answered once.</summary>
    [JsonIgnore]
    public bool IsNew => Reps == 0 && Lapses == 0;
}

/// <summary>A study file whose cards are reviewed: its title, its language and where it was last seen.</summary>
public sealed record ReviewDeck
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Language { get; init; } = "";
    public string File { get; init; } = "";
    public DateOnly Added { get; init; }
}

public static class CardScheduler
{
    public const double StartEase = 2.5;
    public const double LeastEase = 1.3;
    public const double MostEase = 3.0;
    public const int LongestInterval = 365;

    /// <summary>
    /// The card after an answer on <paramref name="today"/>. Didn't know: back to the start, due again today, ease down
    /// 0.2. Hard: a day the first time, then 1.2 times longer (at least a day more), ease down 0.15. Easy: three days the
    /// first time, a week the second, then the interval times the ease (at least a day more), ease up 0.1.
    /// </summary>
    public static ReviewCard Grade(ReviewCard card, ReviewGrade grade, DateOnly today)
    {
        switch (grade)
        {
            case ReviewGrade.Again:
                return card with
                {
                    Reps = 0,
                    Lapses = card.Lapses + 1,
                    Interval = 0,
                    Ease = Math.Max(LeastEase, card.Ease - 0.2),
                    Due = today,
                };
            case ReviewGrade.Hard:
            {
                int interval = card.Reps == 0 ? 1 : Math.Max(card.Interval + 1, (int)Math.Round(card.Interval * 1.2));
                interval = Math.Min(LongestInterval, interval);
                return card with
                {
                    Reps = card.Reps + 1,
                    Interval = interval,
                    Ease = Math.Max(LeastEase, card.Ease - 0.15),
                    Due = today.AddDays(interval),
                };
            }
            default:
            {
                int interval = card.Reps switch
                {
                    0 => 3,
                    1 => Math.Max(7, card.Interval + 1),
                    _ => Math.Max(card.Interval + 1, (int)Math.Round(card.Interval * card.Ease)),
                };
                interval = Math.Min(LongestInterval, interval);
                return card with
                {
                    Reps = card.Reps + 1,
                    Interval = interval,
                    Ease = Math.Min(MostEase, card.Ease + 0.1),
                    Due = today.AddDays(interval),
                };
            }
        }
    }
}

/// <summary>The cards of a study file as its page holds them, read from the page itself.</summary>
public sealed record StudyCards(string DeckId, string Title, string Language, IReadOnlyList<(string Id, string Front, string Back, string Where)> Cards)
{
    private static readonly Regex DataScript = new("<script type=\"application/json\" id=\"data\">(.*?)</script>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex TitleTag = new("<title>(.*?)</title>", RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>
    /// The cards in a study file DropWheel wrote (an HTML page with its data inside); null for any other page.
    /// A study file without cards (made to explain or to present) gives an empty list.
    /// </summary>
    public static StudyCards? Read(string path)
    {
        var html = File.ReadAllText(path, Encoding.UTF8);
        return Parse(html);
    }

    public static StudyCards? Parse(string html)
    {
        var data = DataScript.Match(html);
        if (!data.Success)
            return null;
        JsonDocument json;
        try
        {
            json = JsonDocument.Parse(data.Groups[1].Value);
        }
        catch (JsonException)
        {
            return null;
        }
        using (json)
        {
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("parts", out _))
                return null;
            var title = TitleTag.Match(html) is { Success: true } t ? WebUtility.HtmlDecode(t.Groups[1].Value).Trim() : "";
            var language = root.TryGetProperty("lang", out var lang) && lang.ValueKind == JsonValueKind.String ? lang.GetString() ?? "" : "";
            var cards = new List<(string, string, string, string)>();
            var seen = new HashSet<string>();
            if (root.TryGetProperty("cards", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in list.EnumerateArray())
                {
                    string S(string name) => c.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    var (id, front, back) = (S("id"), S("f").Trim(), S("b").Trim());
                    if (id.Length == 0 || front.Length == 0 || back.Length == 0 || !seen.Add(id))
                        continue;
                    cards.Add((id, front, back, S("w")));
                }
            }
            return new StudyCards(DeckIdOf(title, language), title, language, cards);
        }
    }

    /// <summary>A deck's name from its title and language: the same study file made again, or moved, is the same deck.</summary>
    public static string DeckIdOf(string title, string language)
    {
        var key = new string(title.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray()) + "\n" + language;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..12].ToLowerInvariant();
    }
}

/// <summary>
/// Every card being reviewed and every study file they came from, kept in one file in DropWheel's own folder
/// (%LOCALAPPDATA%\Petal\study\cards.json), written whole to a temporary file and then put in its place.
/// </summary>
public sealed class CardStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private readonly object _gate = new();
    private Contents _contents;

    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Petal", "study", "cards.json");

    private static CardStore? _shared;

    /// <summary>The one store DropWheel uses (tests make their own).</summary>
    public static CardStore Shared => _shared ??= new CardStore(DefaultPath);

    /// <summary>Something was added, answered or removed.</summary>
    public event Action? Changed;

    public CardStore(string path)
    {
        FilePath = path;
        _contents = Load(path);
    }

    public string FilePath { get; }

    private sealed class Contents
    {
        public int Version { get; set; } = 1;
        public List<ReviewDeck> Decks { get; set; } = [];
        public List<ReviewCard> Cards { get; set; } = [];
    }

    private static Contents Load(string path)
    {
        try
        {
            if (!File.Exists(path))
                return new Contents();
            return JsonSerializer.Deserialize<Contents>(File.ReadAllText(path, Encoding.UTF8), Options) ?? new Contents();
        }
        catch (JsonException)
        {
            // A damaged file is kept aside, not written over: what was learned there may still be read by hand.
            try { File.Copy(path, path + ".damaged", overwrite: true); } catch (IOException) { }
            return new Contents();
        }
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temporary = FilePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_contents, Options), new UTF8Encoding(false));
        File.Move(temporary, FilePath, overwrite: true);
    }

    public IReadOnlyList<ReviewDeck> Decks
    {
        get { lock (_gate) return _contents.Decks.ToList(); }
    }

    public IReadOnlyList<ReviewCard> Cards
    {
        get { lock (_gate) return _contents.Cards.ToList(); }
    }

    /// <summary>How many of a deck's cards are kept.</summary>
    public int CountIn(string deck)
    {
        lock (_gate) return _contents.Cards.Count(c => c.Deck == deck);
    }

    /// <summary>
    /// A study file's cards added for review: new ones due <paramref name="today"/>; those already kept keep where they
    /// stand and take the file's words, which may have been put right. Returns how many were new.
    /// </summary>
    public int Add(StudyCards file, string path, DateOnly today)
    {
        int added = 0;
        lock (_gate)
        {
            var deck = _contents.Decks.FindIndex(d => d.Id == file.DeckId);
            var entry = new ReviewDeck { Id = file.DeckId, Title = file.Title, Language = file.Language, File = path, Added = deck >= 0 ? _contents.Decks[deck].Added : today };
            if (deck >= 0)
                _contents.Decks[deck] = entry;
            else
                _contents.Decks.Add(entry);
            var kept = new Dictionary<string, int>();
            for (int i = 0; i < _contents.Cards.Count; i++)
                if (_contents.Cards[i].Deck == file.DeckId)
                    kept[_contents.Cards[i].Id] = i;
            foreach (var (id, front, back, where) in file.Cards)
            {
                if (kept.TryGetValue(id, out var at))
                {
                    _contents.Cards[at] = _contents.Cards[at] with { Front = front, Back = back, Where = where };
                    continue;
                }
                _contents.Cards.Add(new ReviewCard { Id = id, Deck = file.DeckId, Front = front, Back = back, Where = where, Due = today });
                added++;
            }
            Save();
        }
        Changed?.Invoke();
        return added;
    }

    /// <summary>Reads a study file's page and adds its cards; null when it isn't a study file DropWheel wrote.</summary>
    public int? AddFile(string path, DateOnly today) =>
        StudyCards.Read(path) is { } file ? Add(file, path, today) : null;

    /// <summary>
    /// The cards due on <paramref name="today"/> or before: those seen before first (the longest overdue first), then new
    /// ones in the order of their files, at most <paramref name="newCards"/> new ones in a day.
    /// </summary>
    public IReadOnlyList<ReviewCard> Due(DateOnly today, int newCards = 20)
    {
        lock (_gate)
        {
            var due = _contents.Cards.Where(c => c.Due <= today).ToList();
            var seen = due.Where(c => !c.IsNew).OrderBy(c => c.Due).ThenBy(c => c.Interval);
            var fresh = due.Where(c => c.IsNew).Take(Math.Max(0, newCards));
            return seen.Concat(fresh).ToList();
        }
    }

    /// <summary>The first day after <paramref name="today"/> with cards due, and how many; null when there are none.</summary>
    public (DateOnly Day, int Count)? Next(DateOnly today)
    {
        lock (_gate)
        {
            var later = _contents.Cards.Where(c => c.Due > today).ToList();
            if (later.Count == 0)
                return null;
            var day = later.Min(c => c.Due);
            return (day, later.Count(c => c.Due == day));
        }
    }

    /// <summary>An answer to a card, kept at once.</summary>
    public ReviewCard Answer(ReviewCard card, ReviewGrade grade, DateOnly today)
    {
        ReviewCard after;
        lock (_gate)
        {
            int at = _contents.Cards.FindIndex(c => c.Deck == card.Deck && c.Id == card.Id);
            after = CardScheduler.Grade(at >= 0 ? _contents.Cards[at] : card, grade, today);
            if (at >= 0)
            {
                _contents.Cards[at] = after;
                Save();
            }
        }
        Changed?.Invoke();
        return after;
    }

    /// <summary>A study file's cards, and what was learned of them, forgotten.</summary>
    public void Remove(string deck)
    {
        lock (_gate)
        {
            _contents.Decks.RemoveAll(d => d.Id == deck);
            _contents.Cards.RemoveAll(c => c.Deck == deck);
            Save();
        }
        Changed?.Invoke();
    }

    public ReviewDeck? DeckOf(ReviewCard card)
    {
        lock (_gate) return _contents.Decks.FirstOrDefault(d => d.Id == card.Deck);
    }
}
