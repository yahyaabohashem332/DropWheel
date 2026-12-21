using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Petal.Core.Models;

namespace Petal.Recipes;

/// <summary>
/// A text was too long to be done whole, or its answer was: said in words to show (translated by the interface), so
/// nobody takes a part for all of it.
/// </summary>
/// <param name="written">What was written before it stopped.</param>
public sealed class TextTooLongException(string message, string written = "") : InvalidOperationException(message)
{
    internal const string Asked = "This text is too long for the AI model. Try a shorter part of it.";
    internal const string Cut = "The answer was cut short, because it's longer than the AI model can write at once. Try a shorter text.";

    /// <summary>What was written before it stopped; its end is missing.</summary>
    public string Written => written;
}

public static partial class AskPetal
{
    /// <summary>The longest text handed to the model on this PC at once; the rest is left out, unless all of it is asked for.</summary>
    public const int MaxWritingText = 6000;

    /// <summary>For tests: what writes instead of a model (what it is told, the text, the most it may write), and whether its answer was cut short.</summary>
    internal static readonly AsyncLocal<Func<string, string, int, (string Text, bool Cut)>?> TestWriter = new();

    /// <summary>
    /// Free writing with the same model, on this PC: a summary, a rewrite or a translation of a text,
    /// following <paramref name="instruction"/>. Returns the model's answer only. A <paramref name="temperature"/> of 0
    /// gives the same answer every time, for answers that must only repeat what they were given.
    /// </summary>
    public static Task<string> WriteAsync(string instruction, string text, int maxTokens = 700, CancellationToken cancellationToken = default, double temperature = 0.2) =>
        WriteAsync(instruction, text, null, maxTokens, cancellationToken, temperature);

    /// <summary>
    /// The same, with the answer handed to <paramref name="partial"/> as it is written, so it can be shown word by word
    /// (on the thread that reads the model's output). Another <paramref name="model"/> can write it (a larger one, on every
    /// core: it is waited for), and its answer can be begun for it (<paramref name="begun"/>, given back with the rest).
    /// </summary>
    /// <param name="whole">
    /// A part won't do: a text too long to be read whole, or an answer that stopped for want of room, is a
    /// <see cref="TextTooLongException"/> instead of being passed off as all of it.
    /// </param>
    public static async Task<string> WriteAsync(string instruction, string text, Action<string>? partial, int maxTokens = 700, CancellationToken cancellationToken = default,
        double temperature = 0.2, ModelInfo? model = null, string begun = "", bool whole = false)
    {
        if (TestWriter.Value is { } writer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (written, stopped) = writer(instruction, text, maxTokens);
            return whole && stopped ? throw new TextTooLongException(TextTooLongException.Cut, written) : written;
        }
        if (Cloud.CloudAi.CanWrite)
        {
            // A cloud model can't be handed the start of its answer: it is asked to begin that way.
            var told = begun.Length > 0 ? instruction + $" Begin your reply with exactly: {begun}" : instruction;
            string WithStart(string words) => begun.Length == 0 || words.TrimStart().StartsWith(begun.Trim(), StringComparison.Ordinal) ? words : begun + words;
            var answer = await Cloud.CloudAi.WriteAsync(Cloud.CloudAi.Writing!, told, text, partial is null ? null : words => partial(WithStart(words)), maxTokens, temperature, cancellationToken: cancellationToken, whole: whole).ConfigureAwait(false);
            return WithStart(answer);
        }
        var folder = RuntimeFolder();
        var weights = ModelStore.Find(model ?? ModelCatalog.Qwen) ?? throw new InvalidOperationException("The AI model isn't downloaded yet.");
        var work = Path.Combine(Path.GetTempPath(), "Petal", $"write-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        try
        {
            var clean = text.Replace("<|", "< |").Trim();
            if (clean.Length > MaxWritingText)
                clean = whole ? throw new TextTooLongException(TextTooLongException.Asked) : clean[..MaxWritingText];
            // Gemma marks its turns its own way; Qwen the ChatML way.
            bool gemma = Path.GetFileName(weights).Contains("gemma", StringComparison.OrdinalIgnoreCase);
            await File.WriteAllTextAsync(Path.Combine(work, PromptFile), gemma
                    ? $"<|turn>system\n{instruction}<turn|>\n<|turn>user\n{clean}<turn|>\n<|turn>model\n{begun}"
                    : $"<|im_start|>system\n{instruction}<|im_end|>\n<|im_start|>user\n{clean}<|im_end|>\n<|im_start|>assistant\n{begun}",
                new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            var start = new ProcessStartInfo(Path.Combine(folder, "llama-completion.exe"))
            {
                WorkingDirectory = work,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            int threads = Math.Clamp(Environment.ProcessorCount - (model is null ? 1 : 0), 1, 8);
            foreach (var arg in new[] { "-m", weights, "-f", PromptFile, "-n", maxTokens.ToString(CultureInfo.InvariantCulture), "--temp", temperature.ToString("0.##", CultureInfo.InvariantCulture), "--repeat-penalty", "1.1",
                         "-no-cnv", "--no-display-prompt", "-c", "8192", "-t", threads.ToString(CultureInfo.InvariantCulture) })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("The AI model didn't start.");
            using var ended = new Ended(process);
            using var kill = cancellationToken.Register(() => { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var output = new StringBuilder();
            var buffer = new char[256];
            int read;
            while ((read = await process.StandardOutput.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false)) > 0)
            {
                output.Append(buffer, 0, read);
                if (partial is not null && !cancellationToken.IsCancellationRequested)
                    partial(CleanAnswer(begun + output));
            }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _ = await errors.ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException("The AI model stopped unexpectedly.");
            var answer = CleanAnswer(begun + output);
            // The program ends the same way when the model was done and when it had written as much as it may; only an
            // answer that was done has the mark of its end.
            if (whole && !Marks.Any(m => output.ToString().Contains(m, StringComparison.Ordinal)))
                throw new TextTooLongException(TextTooLongException.Cut, answer);
            return answer;
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // Given to the program by their names alone, from their own folder: it can't open a file by a path with letters
    // outside the PC's own code page, and the temporary folder's path has the user's name in it.
    private const string PromptFile = "prompt.txt", SchemaFile = "schema.json";

    /// <summary>
    /// The model's program goes when this does, and when what was reading it stops, however that happens: it would go on
    /// writing for minutes, with every core and up to seven gigabytes.
    /// </summary>
    private sealed class Ended : IDisposable
    {
        private readonly Process _process;

        public Ended(Process process)
        {
            _process = process;
            try
            {
                Translation.GemmaServer.Tie(process);
            }
            catch (InvalidOperationException)
            {
                // Over already.
            }
        }

        public void Dispose()
        {
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }
    }

    // ---- long texts ----

    /// <summary>The most characters rewritten at once: an answer as long as the text itself must fit in what a model may write.</summary>
    private const int Longest = 2000, LongestInCloud = 4000;

    /// <summary>The longest text a cloud model summarises at once; the older ones hold little more.</summary>
    private const int CondensedInCloud = 24_000;

    /// <summary>
    /// A whole text written again (corrected, rewritten, translated), however long it is: a part at a time, cut between
    /// paragraphs where it can be, and joined with the line breaks that parted them. A part whose answer doesn't fit is
    /// halved; nothing is ever left out without a word (<see cref="TextTooLongException"/>).
    /// </summary>
    /// <param name="partial">Hears the whole answer so far.</param>
    /// <param name="cloud">The cloud model to use; when none is given, the one chosen for writing, or this PC.</param>
    public static async Task<string> RewriteAsync(string instruction, string text, Action<string>? partial = null, CancellationToken cancellationToken = default,
        double temperature = 0.2, Cloud.CloudChoice? cloud = null)
    {
        var result = new StringBuilder();
        var left = new Stack<string>(Enumerable.Reverse(Parts(text, cloud is not null || Cloud.CloudAi.CanWrite ? LongestInCloud : Longest)));
        while (left.TryPop(out var part))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var words = part.Trim();
            if (words.Length == 0)
            {
                result.Append(part);
                continue;
            }
            int at = part.IndexOf(words, StringComparison.Ordinal);
            var before = result.ToString() + part[..at];
            Action<string>? hears = partial is null ? null : so => partial(before + so);
            string answer;
            try
            {
                answer = cloud is not null
                    ? await Cloud.CloudAi.WriteAsync(cloud, instruction, words, hears, temperature: temperature, cancellationToken: cancellationToken, whole: true).ConfigureAwait(false)
                    : await WriteAsync(instruction, words, hears, words.Length + 200, cancellationToken, temperature, whole: true).ConfigureAwait(false);
            }
            catch (TextTooLongException) when (words.Length > 200)
            {
                foreach (var half in Enumerable.Reverse(Parts(part, part.Length / 2 + 1)))
                    left.Push(half);
                continue;
            }
            // Without an answer, the text would lose this part.
            if (answer.Length == 0 && result.Length + left.Count > 0)
                answer = words;
            result.Append(part, 0, at).Append(answer).Append(part, at + words.Length, part.Length - at - words.Length);
        }
        return result.ToString().Trim();
    }

    /// <summary>
    /// A text cut into parts of at most <paramref name="longest"/> characters, each after a line break where it can be, else
    /// after a sentence, else after a word. Together they are the text again, to the letter.
    /// </summary>
    internal static List<string> Parts(string text, int longest)
    {
        var parts = new List<string>();
        for (int start = 0; start < text.Length;)
        {
            int end = Math.Min(start + longest, text.Length);
            if (end < text.Length)
            {
                // A cut near the start would make many small parts of it.
                int least = start + longest / 3;
                int cut = text.LastIndexOf('\n', end - 1, end - least);
                for (int i = end - 1; cut < 0 && i > least; i--)
                    if (char.IsWhiteSpace(text[i]) && ".!?؟۔。".Contains(text[i - 1]))
                        cut = i;
                for (int i = end - 1; cut < 0 && i > least; i--)
                    if (char.IsWhiteSpace(text[i]))
                        cut = i;
                end = cut >= 0 ? cut + 1 : char.IsHighSurrogate(text[end - 1]) && end - 1 > start ? end - 1 : end;
            }
            parts.Add(text[start..end]);
            start = end;
        }
        return parts;
    }

    /// <summary>
    /// A summary of a whole text, however long: one longer than the model reads at once is boiled down to notes first, a
    /// part at a time, so the summary is of all of it and not of its beginning.
    /// </summary>
    public static async Task<string> SummarizeAsync(string text, bool points, bool arabic, Action<string>? partial = null, CancellationToken cancellationToken = default) =>
        await WriteAsync(Instructions.Summary(points, arabic),
            await CondenseAsync(text, (part, parts) => $"This is part {part} of {parts} of a longer text. Write short notes of its main points, in {(arabic ? "Arabic" : "the same language as the text")}. Reply with the notes only.",
                null, cancellationToken).ConfigureAwait(false),
            partial, 500, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// A text as it is when the model can read it whole, otherwise notes of all its parts in order, and notes of those
    /// notes until they can be read whole.
    /// </summary>
    /// <param name="told">What the model is told about a part: its number (from 1) and how many there are.</param>
    /// <param name="progress">Hears a number for each part done, going towards 1 and never there.</param>
    internal static async Task<string> CondenseAsync(string text, Func<int, int, string> told, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        int size = Cloud.CloudAi.CanWrite ? CondensedInCloud : MaxWritingText - 500;
        double done = 0;
        while (text.Trim().Length > size)
        {
            var parts = MeetingNotes.Chunks(text, size);
            var notes = new List<string>(parts.Count);
            for (int i = 0; i < parts.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                notes.Add((await WriteAsync(told(i + 1, parts.Count), parts[i], 800, cancellationToken).ConfigureAwait(false)).Trim());
                progress?.Report(done + (1 - done) * 0.85 * (i + 1) / parts.Count);
            }
            done += (1 - done) * 0.85;
            var joined = string.Join("\n\n", notes.Where(n => n.Length > 0));
            // Notes as long as the text wouldn't come to an end: each then gives as much of its beginning as there is room for.
            if (joined.Length > size && joined.Length > text.Length * 0.8)
            {
                int share = Math.Max(1, size / Math.Max(1, notes.Count) - 2);
                return string.Join("\n\n", notes.Where(n => n.Length > 0).Select(n => n.Length > share ? n[..share] : n));
            }
            text = joined;
        }
        return text.Trim();
    }

    /// <summary>
    /// What the model is given for a question about text from the screen: the text, the questions so far with their
    /// answers (so the next can follow on), and the new question.
    /// </summary>
    public static string ScreenQuestion(string text, IReadOnlyList<(string Question, string Answer)> earlier, string question)
    {
        // The question comes last, so a long text gives way to it, and the oldest questions before that.
        int asked = question.Length + 200;
        while (earlier.Count > 0 && asked + earlier.Sum(e => e.Question.Length + e.Answer.Length + 30) > MaxWritingText / 2)
            earlier = earlier.Skip(1).ToList();
        int room = Math.Max(0, MaxWritingText - asked - earlier.Sum(e => e.Question.Length + e.Answer.Length + 30));
        if (!Cloud.CloudAi.CanWrite && text.Length > room)
            text = text[..room] + " …";
        var sb = new StringBuilder();
        sb.Append("Text from the screen:\n\"\"\"\n").Append(text).Append("\n\"\"\"\n\n");
        foreach (var (q, a) in earlier)
            sb.Append("Question: ").Append(q).Append("\nAnswer: ").Append(a).Append("\n\n");
        sb.Append("Question: ").Append(question);
        return sb.ToString();
    }

    /// <summary>What the model is told for each kind of writing; the answer comes back in the text's language.</summary>
    public static class Instructions
    {
        private static string Language(bool arabic) => arabic ? "Arabic" : "the same language as the text";

        /// <summary>Into a language by its English name; text already in it goes into English instead.</summary>
        public static string TranslateInto(string language) =>
            $"Translate the user's text into {language}. If it is already in {language}, translate it into English instead. Keep the meaning, names, numbers and line breaks. Reply with the translation only, nothing else.";

        public static string Translate(bool intoEnglish) =>
            $"Translate the user's text into {(intoEnglish ? "English" : "Arabic")}. Keep the meaning, names, numbers and line breaks. Reply with the translation only, nothing else.";

        public static string Summary(bool points, bool arabic) => points
            ? $"Summarize the user's text as 3 to 6 short bullet points starting with \"• \", in {Language(arabic)}. Reply with the bullet points only."
            : $"Summarize the user's text in 2 or 3 sentences, in {Language(arabic)}. Reply with the summary only.";

        /// <summary>What something circled on the screen means, said simply, in the reader's language.</summary>
        public static string Explain(string language) =>
            $"The user circled the text below on their screen and wants to understand it. Explain it simply and briefly in {language}: " +
            "what it means and anything worth knowing about it. If it is a word, a name or a term, define it. If it is code, an error message or a formula, " +
            "say what it does or how to fix it. Do not repeat the text. Use at most six short sentences.";

        /// <summary>A question about something circled on the screen, answered from it first.</summary>
        public static string Answer(string language) =>
            $"Answer the user's question about the text from their screen, briefly and accurately, in {language}. Use the text first; " +
            "if the answer is not in it, say so in a few words, then answer from what you know and say that you did.";

        public static string Rewrite(string style, bool arabic) => style switch
        {
            "short" => $"Rewrite the user's text to be much shorter, keeping what matters, in {Language(arabic)}. Reply with the new text only.",
            "formal" => $"Rewrite the user's text in a polite, formal tone, in {Language(arabic)}. Reply with the new text only.",
            "friendly" => $"Rewrite the user's text in a warm, friendly tone, in {Language(arabic)}. Reply with the new text only.",
            "fix" => $"Correct the spelling, grammar and punctuation of the user's text, changing nothing else, in {Language(arabic)}. Reply with the corrected text only.",
            _ => $"Rewrite the user's text so it is clear and easy to read, keeping its meaning, in {Language(arabic)}. Reply with the new text only.",
        };
    }

    /// <summary>What an answer ends with when it is done.</summary>
    private static readonly string[] Marks = ["<|im_end|>", "<|endoftext|>", "[end of text]", "<|im_start|>", "<turn|>", "<|turn>"];

    /// <summary>The answer without the marks the model ends with.</summary>
    internal static string CleanAnswer(string output)
    {
        foreach (var mark in Marks)
        {
            int at = output.IndexOf(mark, StringComparison.Ordinal);
            if (at >= 0)
                output = output[..at];
        }
        return output.Trim();
    }
}
