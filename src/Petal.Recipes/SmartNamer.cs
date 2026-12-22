using System.IO;
using System.Globalization;
using System.Text.RegularExpressions;
using Petal.Core.Formats;
using Petal.Core.Jobs;
using Petal.Core.Models;
using Petal.Core.Text;
using Petal.Engines.Imaging;

namespace Petal.Recipes;

/// <summary>
/// A name from what a file holds, for Rename's {content}: a document's title (from its properties, or with the AI model a
/// short name it suggests), an invoice's number and sender, a screenshot's first words, what a photo shows (with the
/// picture model), a recording's title or first sentence, in the language asked for or the file's own. Read on this PC,
/// or with the user's own key. Null when nothing useful is found; the old name stays then.
/// </summary>
public static partial class SmartNamer
{
    /// <summary>What a photo can show, in English and Arabic; the picture model picks the closest.</summary>
    public static readonly (string English, string Arabic)[] Subjects =
    [
        ("Beach", "شاطئ"), ("Mountains", "جبال"), ("Forest", "غابة"), ("City", "مدينة"), ("Street", "شارع"), ("Building", "مبنى"),
        ("Food", "طعام"), ("Coffee", "قهوة"), ("Cat", "قطة"), ("Dog", "كلب"), ("Bird", "طائر"), ("Car", "سيارة"),
        ("Flowers", "زهور"), ("Garden", "حديقة"), ("Sunset", "غروب"), ("Night sky", "سماء الليل"), ("Snow", "ثلج"), ("Desert", "صحراء"),
        ("Lake", "بحيرة"), ("Sea", "بحر"), ("Park", "منتزه"), ("Group photo", "صورة جماعية"), ("Portrait", "صورة شخصية"), ("Baby", "طفل"),
        ("Wedding", "زفاف"), ("Birthday", "عيد ميلاد"), ("Party", "حفلة"), ("Concert", "حفل موسيقي"), ("Football", "كرة قدم"), ("Mosque", "مسجد"),
        ("Museum", "متحف"), ("Document", "مستند"), ("Receipt", "إيصال"), ("Whiteboard", "سبورة"), ("Computer", "حاسوب"), ("Phone", "هاتف"),
        ("Book", "كتاب"), ("Airplane", "طائرة"), ("Train", "قطار"), ("Boat", "قارب"), ("Horse", "حصان"), ("Camel", "جمل"),
        ("Kitchen", "مطبخ"), ("Living room", "غرفة معيشة"), ("Office", "مكتب"), ("Classroom", "فصل دراسي"), ("Shop", "متجر"), ("Fruit", "فاكهة"),
    ];

    private static float[][]? _subjectMeaning;

    /// <summary>The languages names can be asked in: the eight of the interface.</summary>
    public static readonly IReadOnlyList<string> Languages = ["en", "ar", "tr", "fa", "ur", "id", "fr", "es"];

    /// <summary>For tests: writes in place of the model (what it is told, what it is shown), and the speech model to hear recordings with.</summary>
    internal static Func<string, string, string>? TestWriter { get; set; }

    internal static string? TestHearing { get; set; }

    /// <summary>The old way: Arabic for pictures and invoices when <paramref name="arabic"/>, documents in their own language.</summary>
    public static Task<string?> NameAsync(string path, ConverterRegistry converters, bool arabic, bool useModel, CancellationToken cancellationToken = default) =>
        NameAsync(path, converters, null, arabic ? "ar" : "en", useModel, cancellationToken);

    /// <param name="language">The language of the names ("ar", "fr"…), or null for each file's own.</param>
    /// <param name="fallback">The language of names for what has no words of its own: a photo, a song's kind.</param>
    public static async Task<string?> NameAsync(string path, ConverterRegistry converters, string? language, string fallback, bool useModel, CancellationToken cancellationToken = default)
    {
        var format = Formats.FromPath(path);
        if (format is null)
            return null;
        try
        {
            if (format.Family is FormatFamily.Image)
                return await PictureNameAsync(path, language ?? fallback, useModel, cancellationToken);
            if (format.Family is FormatFamily.Audio or FormatFamily.Video)
                return await RecordingNameAsync(path, language, useModel, cancellationToken);
            // A title someone gave it, when it isn't a program's stand-in.
            if (Titled(await PropertyTitleAsync(path, format, cancellationToken)) is { } title
                && (language is null || SameScript(title, language)))
                return title;
            if (DocumentText.CanRead(format, converters))
            {
                var text = await DocumentText.ReadAsync(path, converters, new ConversionSettings(), null, cancellationToken);
                return await DocumentNameAsync(text, language, useModel, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return null;
        }
        return null;
    }

    private static async Task<string?> PictureNameAsync(string path, string language, bool useModel, CancellationToken cancellationToken)
    {
        var file = Path.GetFileName(path);
        bool screenshot = file.StartsWith("Screenshot", StringComparison.OrdinalIgnoreCase) || file.StartsWith("لقطة", StringComparison.Ordinal)
            || Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase);
        if (screenshot)
        {
            var text = await ImageRedactor.ReadTextAsync(path, cancellationToken);
            if (FirstWords(text) is { } words)
                return Word(language, "Screenshot") + " " + words;
        }
        // The picture model says what it shows, in a few English words, put into the language asked for.
        if (useModel && (PictureDescriber.ModelReady || TestWriter is not null))
        {
            var seen = TestWriter is { } writer ? writer("picture", path)
                : await PictureDescriber.AskAsync(path, "Name this photo for a file name, in 2 to 5 words: what or who it shows, and where. No full sentence.", cancellationToken);
            if (Tidy(Sentence(seen, 6)) is { Length: >= 3 } named)
                return language == "en" ? named : await IntoAsync(named, language, cancellationToken) ?? (language == "ar" ? null : named);
        }
        bool arabic = language == "ar";
        if (!Meaning.IsReady)
            return null;
        var picture = await Task.Run(() => Meaning.EmbedImage(path), cancellationToken);
        _subjectMeaning ??= Subjects.Select(s => Meaning.EmbedText("a photo of " + s.English.ToLowerInvariant())).ToArray();
        int best = -1;
        float bestScore = float.MinValue;
        for (int i = 0; i < _subjectMeaning.Length; i++)
        {
            float score = Meaning.Similarity(picture, _subjectMeaning[i]);
            if (score > bestScore)
                (best, bestScore) = (i, score);
        }
        if (best < 0 || bestScore < 0.18f)
            return null;
        if (arabic || language == "en")
            return arabic ? Subjects[best].Arabic : Subjects[best].English;
        return await IntoAsync(Subjects[best].English, language, cancellationToken) ?? Subjects[best].English;
    }

    /// <summary>
    /// A recording's name: its title (with the artist, for a song), else what it begins by saying, heard by the speech model
    /// on this PC and made into a short name by the AI model, else its first sentence.
    /// </summary>
    private static async Task<string?> RecordingNameAsync(string path, string? language, bool useModel, CancellationToken cancellationToken)
    {
        var info = await Engines.Media.MediaProbe.ProbeAsync(path, cancellationToken);
        string? Tag(string key) => info.Tags.FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase)).Value?.Trim() is { Length: > 0 } v ? v : null;
        if (Titled(Tag("title")) is { } title)
            return Tidy(Tag("artist") is { } artist && info.Video is null ? artist + " - " + title : title);
        var hearing = TestHearing ?? new[] { ModelCatalog.WhisperBalanced, ModelCatalog.WhisperAccurate, ModelCatalog.WhisperFast }.Select(ModelStore.Find).FirstOrDefault(p => p is not null);
        if (hearing is null || !File.Exists(hearing))
            return null;
        var samples = await Engines.Media.Transcriber.ReadSpeechAsync(path, cancellationToken);
        // The first minute says what it is about.
        if (samples.Length > 60 * 16000)
            samples = samples[..(60 * 16000)];
        var heard = await Engines.Media.Transcriber.TranscribeAsync(samples, new Engines.Media.TranscribeOptions(hearing), null, cancellationToken);
        var said = string.Join(' ', heard.Segments.Select(s => s.Text.Trim())).Trim();
        if (said.Count(char.IsLetter) < 8)
            return null;
        if (useModel && CanWrite
            // Its own language is the one Whisper heard, said outright: left to the model, it once named English in Spanish.
            && Tidy(await WriteAsync(Instruction("recording", language ?? (Languages.Contains(heard.Language) ? heard.Language : null)), said.Length > 2000 ? said[..2000] : said, cancellationToken)) is { Length: >= 3 } suggested)
            return suggested;
        return Tidy(Sentence(said, 8));
    }

    /// <summary>A document's name: an invoice by its number, sender and date, else what the model suggests, else its first real line.</summary>
    public static Task<string?> DocumentNameAsync(string text, bool arabic, bool useModel, CancellationToken cancellationToken = default) =>
        DocumentNameAsync(text, arabic ? "ar" : null, useModel, cancellationToken);

    /// <param name="language">The language of the name, or null for the document's own.</param>
    public static async Task<string?> DocumentNameAsync(string text, string? language, bool useModel, CancellationToken cancellationToken = default)
    {
        text = text.Trim();
        if (text.Length == 0)
            return null;
        if (Invoice(text, language ?? (Arabic(text) ? "ar" : "en")) is { } invoice)
            return invoice;
        if (useModel && CanWrite)
        {
            var head = text.Length > 2000 ? text[..2000] : text;
            if (Tidy(await WriteAsync(Instruction("document", language), head, cancellationToken)) is { Length: >= 3 } suggested)
                return suggested;
        }
        var first = FirstWords(text);
        return language is null || first is null || SameScript(first, language) ? first : await IntoAsync(first, language, cancellationToken) ?? first;
    }

    private static string Instruction(string what, string? language) =>
        $"Suggest a short, clear file name of 2 to 6 words for this {what}, {(language is null ? $"in the same language as the {what} itself" : "in " + LanguageName(language))}. "
        + "Say what it is about, as a person would name it. Reply with the name only: no extension, no quotes, no date.";

    /// <summary>A model that writes: the user's own key, else Gemma on this PC, else the small Qwen.</summary>
    public static bool CanWrite => TestWriter is not null || Cloud.CloudAi.CanWrite || Study.StudyMaker.Models.All(ModelStore.IsAvailable) || AskPetal.ModelReady;

    private static async Task<string> WriteAsync(string instruction, string text, CancellationToken cancellationToken)
    {
        if (TestWriter is { } writer)
            return writer(instruction, text);
        if (!Cloud.CloudAi.CanWrite && Study.StudyMaker.Models is var gemma && gemma.All(ModelStore.IsAvailable))
        {
            var clean = text.Replace("<|", "< |").Replace("|>", "| >").Trim();
            var prompt = $"<|turn>system\n{instruction}<turn|>\n<|turn>user\n{clean}<turn|>\n<|turn>model\n";
            return Translation.GemmaTranslation.Reply(await Translation.GemmaServer.CompleteAsync(gemma[1], prompt, 40, 0, 1.0, cancellationToken).ConfigureAwait(false));
        }
        return await AskPetal.WriteAsync(instruction, text, 40, cancellationToken, 0).ConfigureAwait(false);
    }

    /// <summary>A few words put into another language by the AI model; null without one.</summary>
    private static async Task<string?> IntoAsync(string words, string language, CancellationToken cancellationToken)
    {
        if (!CanWrite)
            return null;
        var put = await WriteAsync($"Translate this file name into {LanguageName(language)}. Reply with the translated name only.", words, cancellationToken);
        return Tidy(put) is { Length: >= 2 } named && SameScript(named, language) ? named : null;
    }

    internal static string LanguageName(string code) => code switch
    {
        "ar" => "Arabic",
        "tr" => "Turkish",
        "fa" => "Persian",
        "ur" => "Urdu",
        "id" => "Indonesian",
        "fr" => "French",
        "es" => "Spanish",
        _ => "English",
    };

    /// <summary>Written in the letters of the language: Arabic letters for Arabic, Persian and Urdu, Latin ones for the rest.</summary>
    internal static bool SameScript(string text, string language) => language is "ar" or "fa" or "ur" ? Arabic(text) : !Arabic(text) || text.Count(char.IsLetter) == 0;

    private static bool Arabic(string text)
    {
        int arabic = text.Count(c => c is >= '\u0600' and <= '\u06FF' or >= '\u0750' and <= '\u077F' or >= '\uFB50' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFF');
        int letters = text.Count(char.IsLetter);
        return letters > 0 && arabic * 2 >= letters;
    }

    /// <summary>A word a name begins with, in each language.</summary>
    internal static string Word(string language, string word) => (word, language) switch
    {
        ("Invoice", "ar") => "فاتورة",
        ("Invoice", "tr") => "Fatura",
        ("Invoice", "fa") => "فاکتور",
        ("Invoice", "ur") => "انوائس",
        ("Invoice", "id") => "Faktur",
        ("Invoice", "fr") => "Facture",
        ("Invoice", "es") => "Factura",
        ("Screenshot", "ar") => "لقطة",
        ("Screenshot", "tr") => "Ekran görüntüsü",
        ("Screenshot", "fa") => "عکس صفحه",
        ("Screenshot", "ur") => "اسکرین شاٹ",
        ("Screenshot", "id") => "Tangkapan layar",
        ("Screenshot", "fr") => "Capture",
        ("Screenshot", "es") => "Captura",
        _ => word,
    };

    /// <summary>The title in a PDF's or an Office file's properties.</summary>
    private static async Task<string?> PropertyTitleAsync(string path, FileFormat format, CancellationToken cancellationToken)
    {
        if (format == Formats.Pdf)
            return (await Engines.Documents.Pdf.PdfMetadataEditor.ReadAsync(path, cancellationToken)).FirstOrDefault(f => f.Key == "Title")?.Value;
        if (format.Family is FormatFamily.Document or FormatFamily.Spreadsheet or FormatFamily.Slides
            && Path.GetExtension(path).ToLowerInvariant() is ".docx" or ".docm" or ".xlsx" or ".xlsm" or ".pptx" or ".pptm")
            return await Task.Run(() =>
            {
                using var package = System.IO.Packaging.Package.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                return package.PackageProperties.Title;
            }, cancellationToken);
        return null;
    }

    /// <summary>
    /// A title worth a name: not what a program writes by itself ("Microsoft Word - Document1.docx", "PowerPoint
    /// Presentation", "Untitled"), nor a file name, nor a run of digits.
    /// </summary>
    internal static string? Titled(string? title)
    {
        if (Tidy(title) is not { Length: >= 3 } clean || clean.Count(char.IsLetter) < 3)
            return null;
        if (StandIn().IsMatch(clean) || Path.HasExtension(clean) && Path.GetExtension(clean).Length is >= 3 and <= 5 && !clean.Contains(' '))
            return null;
        return clean;
    }

    [GeneratedRegex(@"^(untitled|document\s?\d*|doc\d+|presentation\s?\d*|powerpoint presentation|book\s?\d*|workbook\s?\d*|sheet\s?\d*|title|slide \d+|new document|microsoft (word|excel|powerpoint)\b.*|mso\w*|.*\.(docx?|xlsx?|pptx?|pdf|txt)|track\s?\d+|audio track|video|new recording\s?\d*|recording\s?\d*|بدون عنوان|مستند\s?\d*|عرض تقديمي\s?\d*)$", RegexOptions.IgnoreCase)]
    private static partial Regex StandIn();

    /// <summary>What a model said, cut to its first sentence and <paramref name="most"/> words.</summary>
    internal static string Sentence(string said, int most)
    {
        var first = Regex.Split(said.Trim(), @"(?<=[.!?؟。])\s+")[0];
        return string.Join(' ', first.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(most)).TrimEnd('.', '!', '?', '؟', ',', '،');
    }

    /// <summary>"Invoice 55 Acme 2026-05-03" for an invoice or a receipt.</summary>
    internal static string? Invoice(string text, bool arabic) => Invoice(text, arabic ? "ar" : "en");

    /// <summary>"Invoice 55 Acme 2026-05-03" for an invoice or a receipt, its first word in <paramref name="language"/>.</summary>
    internal static string? Invoice(string text, string language)
    {
        var head = text.Length > 1500 ? text[..1500] : text;
        // One word alone calls a letter that says "confirm receipt" an invoice. It is one when the word is in its first
        // lines, as a title, or when it reads like one: two of an invoice's words, or one with an amount of money.
        if (!InvoiceWord().IsMatch(head))
            return null;
        bool titled = head.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(4).Any(l => l.Length <= 40 && InvoiceWord().IsMatch(l));
        if (!titled && !Organizer.LooksLikeInvoice(head))
            return null;
        var from = head.Replace("\r", "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length >= 3 && l.Count(char.IsLetter) >= 3 && !InvoiceWord().IsMatch(l));
        var date = DatePattern().Match(head) is { Success: true } m ? m.Value.Replace('/', '-').Replace('.', '-') : null;
        var parts = new List<string> { Word(language, "Invoice") };
        // Its number, when it has one that isn't its date.
        if (InvoiceNumber().Match(head) is { Success: true } number && !DatePattern().IsMatch(number.Groups["n"].Value))
            parts.Add(number.Groups["n"].Value);
        if (from is not null)
            parts.Add(Tidy(string.Join(' ', from.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(4))) ?? "");
        if (date is not null)
            parts.Add(date);
        return string.Join(' ', parts.Where(p => p.Length > 0));
    }

    /// <summary>The first line that reads like words, cut to six of them.</summary>
    internal static string? FirstWords(string text)
    {
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            int letters = line.Count(char.IsLetter);
            if (letters < 4 || letters < line.Length * 0.5)
                continue;
            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(6);
            return Tidy(string.Join(' ', words));
        }
        return null;
    }

    /// <summary>
    /// Safe for a file name: no characters Windows refuses, no quotes or marks of a model's reply, no name Windows keeps
    /// for itself (CON, NUL, COM1…), at most 60 characters cut at a word.
    /// </summary>
    public static string? Tidy(string? name)
    {
        if (name is null)
            return null;
        // A line's end parts words; what Windows refuses, quotes and a reply's marks go.
        var clean = new string(name.Select(c => char.IsControl(c) ? ' ' : c).Where(c => !Path.GetInvalidFileNameChars().Contains(c)
            && c is not '"' and not '“' and not '”' and not '«' and not '»' and not '*' and not '`' and not '\u200E' and not '\u200F').ToArray());
        clean = string.Join(' ', clean.Split((char[])[' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim(' ', '.', '-', '_', '#');
        if (clean.Length > 60)
        {
            var cut = clean[..60];
            int space = cut.LastIndexOf(' ');
            clean = (space >= 30 ? cut[..space] : cut).TrimEnd(' ', '.', '-', '_');
        }
        if (Reserved().IsMatch(clean))
            clean += " 1";
        return clean.Length == 0 ? null : clean;
    }

    [GeneratedRegex(@"^(con|prn|aux|nul|com\d|lpt\d)(\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Reserved();

    [GeneratedRegex(@"(?:invoice|inv|receipt|فاتورة|فاتوره|إيصال|ايصال)\s*(?:no\.?|number|nr\.?|#|رقم)?\s*[:#.]?\s*(?<n>[A-Z]{0,4}-?\d[\dA-Z/-]{1,14})\b", RegexOptions.IgnoreCase)]
    private static partial Regex InvoiceNumber();

    [GeneratedRegex(@"\b(invoice|receipt|tax invoice)\b|فاتورة|إيصال|ايصال", RegexOptions.IgnoreCase)]
    private static partial Regex InvoiceWord();

    [GeneratedRegex(@"\b(20\d\d[-/.]\d{1,2}[-/.]\d{1,2}|\d{1,2}[-/.]\d{1,2}[-/.]20\d\d)\b")]
    private static partial Regex DatePattern();
}
