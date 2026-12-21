using System.IO;
using System.Text;
using System.Text.Json;
using Petal.Core.Models;
using Petal.Core.Text;
using Petal.Engines.Documents;
using Petal.Recipes.Questions;
using Petal.Recipes.Translation;

namespace Petal.Recipes.Study;

/// <summary>A card to learn from: what it asks, what it answers, and where in the file that is.</summary>
public sealed record StudyCard(string Front, string Back, string Where)
{
    /// <summary>The file's own sentence that says it, when that is clear ("" otherwise).</summary>
    public string Quote { get; init; } = "";
}

/// <summary>A question with its choices, which one is right and why.</summary>
public sealed record StudyQuestion(string Question, IReadOnlyList<string> Options, int Correct, string Why, string Where)
{
    /// <summary>The file's own sentence that says it, when that is clear ("" otherwise).</summary>
    public string Quote { get; init; } = "";
}

/// <summary>What a lecture or a document comes to.</summary>
public sealed record StudyPack(string Summary, IReadOnlyList<StudyCard> Cards, IReadOnlyList<StudyQuestion> Quiz)
{
    /// <summary>How many stretches of the file gave nothing the model could be read for, said so it never looks whole when it isn't.</summary>
    public int Missed { get; init; }
}

/// <summary>How much to make from each stretch of the file.</summary>
public enum StudyAmount
{
    Fewer,
    Normal,
    More,
}

/// <summary>
/// Study notes from a lecture or a document: a summary, cards and a quiz, written from the file's own words and each
/// saying where in the file it comes from. A long file is read a stretch at a time, as the model holds only a few pages.
/// </summary>
public static class StudyMaker
{
    /// <summary>The most characters of a file given to the model at once, with room for what it writes.</summary>
    private const int Stretch = 3500;

    /// <summary>What it needs on this PC: the program and the model here already, or else the one that does well on any PC.</summary>
    public static IReadOnlyList<ModelInfo> Models =>
        [ModelCatalog.LlamaCpp, new[] { ModelCatalog.GemmaTranslator, ModelCatalog.GemmaQuick }.FirstOrDefault(ModelStore.IsAvailable) ?? ModelCatalog.GemmaQuick];

    public static bool Ready => Cloud.CloudAi.CanWrite || Models.All(ModelStore.IsAvailable);

    /// <summary>Stretches of the text, cut between passages, each knowing the first and last place it holds.</summary>
    internal static List<(string Text, PlacedText First, PlacedText Last)> Stretches(IReadOnlyList<PlacedText> places, int most = Stretch)
    {
        var stretches = new List<(string Text, PlacedText First, PlacedText Last)>();
        var text = new StringBuilder();
        PlacedText? first = null, last = null;
        void Close()
        {
            if (first is not null && text.Length > 0)
                stretches.Add((text.ToString().Trim(), first, last!));
            text.Clear();
            first = null;
        }
        foreach (var place in places)
        {
            var words = place.Text.Trim();
            if (words.Length == 0)
                continue;
            // A place longer than a stretch is cut, at a sentence where it can be.
            foreach (var piece in GemmaTranslation.Parts(words, most))
            {
                if (text.Length > 0 && text.Length + piece.Length + 1 > most)
                    Close();
                first ??= place;
                last = place;
                text.Append(piece).Append('\n');
            }
        }
        Close();
        return stretches;
    }

    private static string Writing(string into) => Translator.EnglishName(into);

    private static (int Cards, int Questions) PerStretch(StudyAmount amount) => amount switch
    {
        StudyAmount.Fewer => (3, 1),
        StudyAmount.More => (8, 4),
        _ => (5, 2),
    };

    internal static string Instruction(string into, StudyAmount amount)
    {
        var (cards, questions) = PerStretch(amount);
        return "You make study material from the user's text, for a student preparing for an exam. Use only what the text says: invent nothing, and add no facts of your own. "
            + $"Write everything in {Writing(into)}. Reply with one JSON object and nothing else, with these keys: "
            + "\"notes\": a list of the main points, in short sentences; "
            + $"\"cards\": a list of up to {cards} objects with \"q\" (a question or a term worth remembering) and \"a\" (its short answer); "
            + $"\"quiz\": a list of up to {questions} objects with \"q\" (a question), \"options\" (exactly four different answers, only one of them right, the others believable), \"answer\" (the number of the right one, counting from 0) and \"why\" (one sentence saying why, from the text). "
            + "Ask about what matters, not about small details, and never ask about the text itself. If the text has nothing to learn from, reply with empty lists.";
    }

    private static string SummaryInstruction(string into) =>
        $"Below are notes from a lecture or a document, in order. Write them up as study notes in {Writing(into)}: a short overview first, then the main points under short headings starting with \"## \", as bullet points starting with \"- \". Keep to what the notes say. Reply with the study notes only.";

    private static async Task<string> WriteAsync(string instruction, string text, int most, CancellationToken cancellationToken)
    {
        if (Cloud.CloudAi.CanWrite)
            return await AskPetal.WriteAsync(instruction, text, most, cancellationToken, 0.2).ConfigureAwait(false);
        var model = Models[1];
        var clean = text.Replace("<|", "< |").Replace("|>", "| >").Trim();
        var prompt = $"<|turn>system\n{instruction}<turn|>\n<|turn>user\n{clean}<turn|>\n<|turn>model\n";
        return GemmaTranslation.Reply(await GemmaServer.CompleteAsync(model, prompt, most, 0.2, 1.05, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The most a reply may run to: the stretch, the instruction and this fit the model's 4096 pieces.</summary>
    private const int ReplyRoom = 1800;

    /// <summary>The most notes given to the model at once for the summary: more on a key, whose models read far more.</summary>
    private static int SummaryRoom => Cloud.CloudAi.CanWrite ? 40_000 : Stretch * 2;

    /// <summary>What one stretch of the file came to; null when the reply couldn't be read.</summary>
    internal static (List<string> Notes, List<StudyCard> Cards, List<StudyQuestion> Quiz)? Parse(string reply, string where)
    {
        int open = reply.IndexOf('{');
        if (open < 0)
            return null;
        if (Read(reply[open..], where) is { } whole)
            return whole;
        // A reply cut short where the model ran out of room: what was finished in it is kept.
        return Whole(reply[open..]) is { } mended ? Read(mended, where) : null;
    }

    /// <summary>
    /// A reply cut in the middle, closed after its last finished value: the open strings dropped, the open lists and
    /// objects closed. Null when there is nothing finished in it.
    /// </summary>
    internal static string? Whole(string cut)
    {
        // Where each finished value ends, and what is still open there.
        var open = new Stack<char>();
        var ends = new List<(int At, string Closers)>();
        bool inString = false, escaped = false;
        for (int i = 0; i < cut.Length; i++)
        {
            char c = cut[i];
            if (inString)
            {
                if (escaped)
                    escaped = false;
                else if (c == '\\')
                    escaped = true;
                else if (c == '"')
                {
                    inString = false;
                    // A string ends a value only where it isn't an object's key.
                    int next = i + 1;
                    while (next < cut.Length && char.IsWhiteSpace(cut[next]))
                        next++;
                    if (next >= cut.Length || cut[next] != ':')
                        ends.Add((i + 1, string.Concat(open)));
                }
                continue;
            }
            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                    open.Push('}');
                    break;
                case '[':
                    open.Push(']');
                    break;
                case '}' or ']':
                    if (open.Count == 0)
                        return null;
                    open.Pop();
                    ends.Add((i + 1, string.Concat(open)));
                    if (open.Count == 0)
                        return cut[..(i + 1)];
                    break;
            }
        }
        // The latest place whose closing reads, from the end back.
        for (int e = ends.Count - 1; e >= 0; e--)
        {
            var candidate = cut[..ends[e].At].TrimEnd() + ends[e].Closers;
            try
            {
                using var _ = JsonDocument.Parse(candidate, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                return candidate;
            }
            catch (JsonException)
            {
            }
        }
        return null;
    }

    private static (List<string> Notes, List<StudyCard> Cards, List<StudyQuestion> Quiz)? Read(string reply, string where)
    {
        int close = reply.LastIndexOf('}');
        if (close < 0)
            return null;
        try
        {
            using var json = JsonDocument.Parse(reply[..(close + 1)], new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = json.RootElement;
            var notes = new List<string>();
            var cards = new List<StudyCard>();
            var quiz = new List<StudyQuestion>();
            if (root.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.Array)
                notes.AddRange(n.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!.Trim()).Where(s => s.Length > 0));
            if (root.TryGetProperty("cards", out var c) && c.ValueKind == JsonValueKind.Array)
                foreach (var card in c.EnumerateArray())
                    if (Str(card, "q") is { Length: > 0 } q && Str(card, "a") is { Length: > 0 } a)
                        cards.Add(new StudyCard(q, a, where));
            if (root.TryGetProperty("quiz", out var z) && z.ValueKind == JsonValueKind.Array)
                foreach (var item in z.EnumerateArray())
                    if (Question(item, where) is { } question)
                        quiz.Add(question);
            return (notes, cards, quiz);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

    /// <summary>A question only when it is one: four different answers and a right one among them.</summary>
    private static StudyQuestion? Question(JsonElement e, string where)
    {
        var q = Str(e, "q");
        if (q.Length == 0 || !e.TryGetProperty("options", out var o) || o.ValueKind != JsonValueKind.Array)
            return null;
        var options = o.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!.Trim()).ToList();
        if (options.Count != 4 || options.Any(s => s.Length == 0) || options.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 4)
            return null;
        if (!e.TryGetProperty("answer", out var a))
            return null;
        int correct = a.ValueKind == JsonValueKind.Number && a.TryGetInt32(out var number) ? number
            : a.ValueKind == JsonValueKind.String ? options.FindIndex(s => string.Equals(s, a.GetString()!.Trim(), StringComparison.OrdinalIgnoreCase)) : -1;
        return correct is < 0 or > 3 ? null : new StudyQuestion(q, options, correct, Str(e, "why"), where);
    }

    /// <summary>The same thing asked twice in different stretches is one card.</summary>
    internal static List<T> Distinct<T>(IEnumerable<T> items, Func<T, string> key)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<T>();
        foreach (var item in items)
            if (seen.Add(new string(key(item).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray())))
                kept.Add(item);
        return kept;
    }

    /// <summary>The language a file's words are in, for writing back in it.</summary>
    public static string LanguageOf(IReadOnlyList<PlacedText> places) =>
        LanguageGuess.Of(string.Join(' ', places.Take(30).Select(p => p.Text))) is { } code && Translator.Languages.Any(l => l.Code == code) ? code : "en";

    /// <summary>Makes the pack. <paramref name="placeName"/> says a place in the interface's language ("Page 3").</summary>
    public static async Task<StudyPack> MakeAsync(IReadOnlyList<PlacedText> places, string into, StudyAmount amount, Func<PlacedText, PlacedText, string> placeName, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var stretches = Stretches(places);
        if (stretches.Count == 0)
            throw new InvalidOperationException("There are no words to read in this file.");
        var instruction = Instruction(into, amount);
        var notes = new List<string>();
        var cards = new List<StudyCard>();
        var quiz = new List<StudyQuestion>();
        int missed = 0;
        try
        {
            for (int i = 0; i < stretches.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (text, first, last) = stretches[i];
                var where = placeName(first, last);
                var made = await StretchAsync(instruction, text, where, cancellationToken).ConfigureAwait(false);
                if (made is var (n, c, q))
                {
                    notes.AddRange(n);
                    cards.AddRange(c);
                    quiz.AddRange(q);
                }
                else
                    missed++;
                progress?.Report((i + 1.0) / (stretches.Count + 1));
            }
            if (notes.Count == 0 && cards.Count == 0 && quiz.Count == 0)
                throw new InvalidOperationException("The model didn't find anything to make notes from in this file.");
            // Every stretch's notes reach the summary: when there are more than the model reads at once, they are
            // shortened a group at a time first.
            var material = await GatherAsync(notes.Select(n => "- " + n).ToList(), SummaryRoom,
                group => WriteAsync(ShortenInstruction(into), group, 900, cancellationToken), cancellationToken).ConfigureAwait(false);
            var summary = await WriteAsync(SummaryInstruction(into), material, 1300, cancellationToken).ConfigureAwait(false);
            progress?.Report(1);
            return new StudyPack(summary.Trim(), Distinct(cards, c => c.Front), Distinct(quiz, q => q.Question)) { Missed = missed };
        }
        finally
        {
            GemmaTranslation.Finished();
        }
    }

    /// <summary>
    /// One stretch's notes, cards and questions: asked again when the reply can't be read, then in two halves (a reply
    /// in Arabic, Persian or Urdu with many cards can run past the room there is). Null when nothing came of it.
    /// </summary>
    private static async Task<(List<string> Notes, List<StudyCard> Cards, List<StudyQuestion> Quiz)?> StretchAsync(string instruction, string text, string where, CancellationToken cancellationToken)
    {
        async Task<(List<string> Notes, List<StudyCard> Cards, List<StudyQuestion> Quiz)?> Once(string part)
        {
            try
            {
                return Parse(await WriteAsync(instruction, part, ReplyRoom, cancellationToken).ConfigureAwait(false), where);
            }
            catch (TextTooLongException)
            {
                return null;
            }
        }
        if (await Once(text).ConfigureAwait(false) is { } made)
            return made;
        var halves = GemmaTranslation.Parts(text, Math.Max(400, text.Length / 2 + 1)).ToList();
        if (halves.Count < 2)
            return await Once(text).ConfigureAwait(false);
        (List<string> Notes, List<StudyCard> Cards, List<StudyQuestion> Quiz)? joined = null;
        foreach (var half in halves)
            if (await Once(half).ConfigureAwait(false) is var (n, c, q))
            {
                joined ??= ([], [], []);
                joined.Value.Notes.AddRange(n);
                joined.Value.Cards.AddRange(c);
                joined.Value.Quiz.AddRange(q);
            }
        return joined;
    }

    private static string ShortenInstruction(string into) =>
        $"Below are notes from part of a lecture or a document, in order. Shorten them to their main points, in {Writing(into)}, as bullet points starting with \"- \". Keep to what the notes say. Reply with the notes only.";

    /// <summary>
    /// Notes the model can read at once: as they are when they fit in <paramref name="room"/>, otherwise each group of
    /// them shortened, again until they fit, so the last stretch counts as much as the first.
    /// </summary>
    internal static async Task<string> GatherAsync(IReadOnlyList<string> lines, int room, Func<string, Task<string>> shorten, CancellationToken cancellationToken)
    {
        var current = lines.Where(l => l.Trim().Length > 0).ToList();
        for (int round = 0; round < 6; round++)
        {
            var all = string.Join('\n', current);
            if (all.Length <= room)
                return all;
            var groups = new List<string>();
            var group = new StringBuilder();
            foreach (var line in current)
            {
                var piece = line.Length > room ? line[..room] : line;
                if (group.Length > 0 && group.Length + piece.Length + 1 > room)
                {
                    groups.Add(group.ToString());
                    group.Clear();
                }
                group.Append(piece).Append('\n');
            }
            if (group.Length > 0)
                groups.Add(group.ToString());
            var shorter = new List<string>();
            foreach (var g in groups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var written = (await shorten(g.Trim()).ConfigureAwait(false)).Trim();
                shorter.AddRange((written.Length > 0 ? written : g).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));
            }
            // Notes that don't get shorter wouldn't come to an end: each group then gives an equal share of its start.
            if (string.Join('\n', shorter).Length >= all.Length)
                break;
            current = shorter;
        }
        int share = Math.Max(40, room / Math.Max(1, current.Count) - 1);
        var fair = string.Join('\n', current.Select(l => l.Length > share ? l[..share] : l));
        return fair.Length > room ? fair[..room] : fair;
    }

    /// <summary>The notes as a text file: the summary, the cards, then the quiz with its answers at the end of each question.</summary>
    public static string Markdown(string title, StudyPack pack, string cardsHeading, string quizHeading, string answerWord)
    {
        var sb = new StringBuilder();
        sb.Append("# ").AppendLine(title).AppendLine();
        sb.AppendLine(pack.Summary).AppendLine();
        if (pack.Cards.Count > 0)
        {
            sb.Append("## ").AppendLine(cardsHeading).AppendLine();
            foreach (var c in pack.Cards)
                sb.Append("- **").Append(c.Front).Append("** ").Append(c.Back).Append(" (").Append(c.Where).AppendLine(")");
            sb.AppendLine();
        }
        if (pack.Quiz.Count > 0)
        {
            sb.Append("## ").AppendLine(quizHeading).AppendLine();
            int number = 1;
            foreach (var q in pack.Quiz)
            {
                sb.Append(number++).Append(". ").AppendLine(q.Question);
                for (int i = 0; i < q.Options.Count; i++)
                    sb.Append("   - ").Append((char)('A' + i)).Append(") ").AppendLine(q.Options[i]);
                sb.Append("   - **").Append(answerWord).Append("** ").Append((char)('A' + q.Correct)).Append(") ").Append(q.Options[q.Correct]);
                if (q.Why.Length > 0)
                    sb.Append(": ").Append(q.Why);
                sb.Append(" (").Append(q.Where).AppendLine(")").AppendLine();
            }
        }
        return sb.ToString();
    }
}
