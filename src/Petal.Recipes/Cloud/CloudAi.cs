using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using Petal.Core.Text;

namespace Petal.Recipes.Cloud;

/// <summary>The companies whose models can be used with the user's own key, at the user's own cost.</summary>
public enum CloudProvider
{
    Gemini,
    ChatGpt,
    Claude,
}

/// <summary>A provider and the model chosen from it.</summary>
public sealed record CloudChoice(CloudProvider Provider, string Model);

/// <summary>What went wrong with a cloud model, in words to show (translated by the interface).</summary>
public sealed class CloudException(string message, Exception? inner = null) : InvalidOperationException(message, inner)
{
    /// <summary>The provider's own number for it (400, 429…), or 0 when it never answered.</summary>
    internal int Status { get; init; }
}

/// <summary>
/// The user's API keys, each kept encrypted for this Windows user (DPAPI), beside the settings but never in them:
/// they aren't in a backup, a shared wheel or a support report.
/// </summary>
public static class CloudKeys
{
    private static readonly byte[] Salt = Encoding.UTF8.GetBytes("DropWheel cloud key");

    private static string Folder => Path.Combine(
        Environment.GetEnvironmentVariable("PETAL_SETTINGS_DIR") is { Length: > 0 } own ? own : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Petal"), "keys");

    private static string FileOf(CloudProvider provider) => Path.Combine(Folder, provider.ToString().ToLowerInvariant() + ".key");

    public static bool Has(CloudProvider provider) => File.Exists(FileOf(provider));

    public static string? Get(CloudProvider provider)
    {
        try
        {
            return File.Exists(FileOf(provider)) ? Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(FileOf(provider)), Salt, DataProtectionScope.CurrentUser)) : null;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Set(CloudProvider provider, string key)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllBytes(FileOf(provider), ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), Salt, DataProtectionScope.CurrentUser));
    }

    public static void Remove(CloudProvider provider)
    {
        if (File.Exists(FileOf(provider)))
            File.Delete(FileOf(provider));
    }
}

/// <summary>
/// Models in the cloud, used with the user's own key instead of downloading a model. Nothing goes to any of them
/// until the user has added a key and chosen that model for the job: the default is always this PC.
/// </summary>
public static class CloudAi
{
    /// <summary>The model used for writing and answers; null for this PC. Set by the interface from the settings.</summary>
    public static CloudChoice? Writing { get; set; }

    /// <summary>The model used for translation; null for this PC.</summary>
    public static CloudChoice? Translating { get; set; }

    /// <summary>The model used for describing pictures; null for this PC.</summary>
    public static CloudChoice? Seeing { get; set; }

    public static bool CanWrite => Writing is { } c && CloudKeys.Has(c.Provider);

    public static bool CanTranslate => Translating is { } c && CloudKeys.Has(c.Provider);

    public static bool CanSee => Seeing is { } c && CloudKeys.Has(c.Provider);

    public static string Name(CloudProvider provider) => provider switch
    {
        CloudProvider.Gemini => "Gemini",
        CloudProvider.ChatGpt => "ChatGPT",
        _ => "Claude",
    };

    /// <summary>The model a provider opens on, until the user chooses another from its list.</summary>
    public static string DefaultModel(CloudProvider provider) => provider switch
    {
        CloudProvider.Gemini => "gemini-3.8-flash",
        CloudProvider.ChatGpt => "gpt-5",
        _ => "claude-opus-5-5",
    };

    /// <summary>Where a provider gets its keys, for the link in Settings.</summary>
    public static string KeysPage(CloudProvider provider) => provider switch
    {
        CloudProvider.Gemini => "https://aistudio.google.com/apikey",
        CloudProvider.ChatGpt => "https://platform.openai.com/api-keys",
        _ => "https://console.anthropic.com/settings/keys",
    };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    /// <summary>
    /// The room an answer gets, in pieces of words, and what it gets when that wasn't enough. Thinking counts towards it on
    /// the newest models, so a short answer still needs some; the older models refuse to be offered more than the first.
    /// </summary>
    private const int Room = 4000, MoreRoom = 16000;

    /// <summary>The waits before asking a busy provider again, when it doesn't say how long itself. Settable for tests.</summary>
    internal static TimeSpan[] Waits { get; set; } = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)];

    /// <summary>For tests: how long a silent connection is waited for.</summary>
    internal static TimeSpan? TestPatience { get; set; }

    private const string Unreachable = "The cloud model couldn't be reached. Check the internet connection.";
    private const string Trouble = "The provider's service is having trouble. Try again later.";

    /// <summary>For tests: a server in place of each provider's.</summary>
    internal static string? TestServer { get; set; }

    private static string GeminiBase => TestServer ?? "https://generativelanguage.googleapis.com";
    private static string OpenAiBase => TestServer ?? "https://api.openai.com";

    private static string Key(CloudProvider provider) =>
        CloudKeys.Get(provider) ?? throw new CloudException("Add your API key in Settings › AI Models first.");

    /// <summary>
    /// Writes with a cloud model: its answer, handed to <paramref name="partial"/> as it comes. One that ran out of room
    /// before a word of it came is asked for again with more.
    /// </summary>
    /// <param name="picture">A picture to look at, as bytes and its type ("image/png").</param>
    /// <param name="whole">An answer without its end is no use: it too is asked for again with more room, and is a <see cref="TextTooLongException"/> when that isn't enough either.</param>
    public static async Task<string> WriteAsync(CloudChoice choice, string instruction, string text, Action<string>? partial = null, int maxTokens = Room, double temperature = 0.2,
        (byte[] Bytes, string Type)? picture = null, CancellationToken cancellationToken = default, bool whole = false)
    {
        maxTokens = Math.Max(maxTokens, Room);
        var (answer, cut) = await AnswerAsync(choice, instruction, text, partial, maxTokens, temperature, picture, cancellationToken).ConfigureAwait(false);
        if (cut && (whole || answer.Length == 0) && maxTokens < MoreRoom)
        {
            try
            {
                (answer, cut) = await AnswerAsync(choice, instruction, text, partial, MoreRoom, temperature, picture, cancellationToken).ConfigureAwait(false);
            }
            catch (CloudException ex) when (ex.Status == 400)
            {
                // An older model, which can't write that much.
            }
        }
        return cut && (whole || answer.Length == 0) ? throw new TextTooLongException(TextTooLongException.Cut, answer) : answer;
    }

    /// <summary>One answer, and whether it stopped for want of room before its end.</summary>
    private static async Task<(string Text, bool Cut)> AnswerAsync(CloudChoice choice, string instruction, string text, Action<string>? partial, int maxTokens, double temperature,
        (byte[] Bytes, string Type)? picture, CancellationToken cancellationToken)
    {
        var answer = new StringBuilder();
        using var patience = new Patience(maxTokens, cancellationToken);
        void Add(string words)
        {
            answer.Append(words);
            if (answer.Length > 0)
                patience.Begun();
            partial?.Invoke(answer.ToString());
        }
        try
        {
            bool cut = choice.Provider switch
            {
                CloudProvider.Gemini => await GeminiAsync(choice.Model, instruction, text, Add, maxTokens, temperature, picture, patience).ConfigureAwait(false),
                CloudProvider.ChatGpt => await OpenAiAsync(choice.Model, instruction, text, Add, maxTokens, picture, patience).ConfigureAwait(false),
                _ => await ClaudeAsync(choice.Model, instruction, text, Add, maxTokens, picture, patience).ConfigureAwait(false),
            };
            return (answer.ToString().Trim(), cut);
        }
        catch (Exception ex) when (Lost(ex, cancellationToken) is { } lost)
        {
            throw lost;
        }
    }

    /// <summary>
    /// A connection that failed, in whatever way each library says so, in words to show; null for anything else. A wait
    /// that ran out looks like a cancelled one, but nobody cancelled it.
    /// </summary>
    private static CloudException? Lost(Exception ex, CancellationToken cancellationToken) => ex switch
    {
        AnthropicApiException refused => Refused(refused),
        AnthropicIOException or HttpRequestException or IOException => new CloudException(Unreachable, ex),
        AnthropicException => new CloudException(Trouble, ex),
        OperationCanceledException when !cancellationToken.IsCancellationRequested => new CloudException(Trouble, ex),
        _ => null,
    };

    /// <summary>
    /// How long a silent connection is waited for. A model that thinks first may say nothing for minutes, the longer the
    /// more it may write; once its words come, a minute and a half without any means they won't.
    /// </summary>
    private sealed class Patience : IDisposable
    {
        private readonly CancellationTokenSource _own;
        private TimeSpan _most;

        public Patience(int maxTokens, CancellationToken cancellationToken)
        {
            _own = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _most = TestPatience ?? TimeSpan.FromSeconds(Math.Max(300, maxTokens / 50));
            Heard();
        }

        public CancellationToken Token => _own.Token;

        /// <summary>Something came: the wait starts again.</summary>
        public void Heard() => _own.CancelAfter(_most);

        /// <summary>The answer's words are coming.</summary>
        public void Begun() => _most = TestPatience ?? TimeSpan.FromSeconds(90);

        public void Dispose() => _own.Dispose();
    }

    /// <summary>
    /// Each line translated into a language by the chosen model: numbered in batches, so the lines stay lines, and a
    /// line that doesn't come back is asked for alone. An answer that ran out of room gives the lines it holds whole, and the
    /// rest are asked for again.
    /// </summary>
    public static async Task<IReadOnlyList<string>> TranslateAsync(IReadOnlyList<string> lines, string into, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var choice = Translating ?? throw new CloudException("Add your API key in Settings › AI Models first.");
        var result = new string[lines.Count];
        string language = Translation.Translator.EnglishName(into);
        var batch = new List<int>();
        int chars = 0, done = 0;
        async Task TogetherAsync(List<int> asked, int room)
        {
            var prompt = new StringBuilder();
            for (int i = 0; i < asked.Count; i++)
                prompt.Append(i + 1).Append(". ").Append(lines[asked[i]].Replace('\n', ' ')).Append('\n');
            var (reply, cut) = ("", true);
            try
            {
                (reply, cut) = await AnswerAsync(choice, BatchInstruction(language), prompt.ToString(), null, room, 0.2, null, cancellationToken).ConfigureAwait(false);
            }
            catch (CloudException ex) when (ex.Status == 400 && room > Room)
            {
                // An older model, which can't write that much: fewer lines at a time.
            }
            var parsed = NumberedLines(reply);
            // Where it stopped, its last line isn't whole.
            if (cut && parsed.Count > 0)
                parsed.Remove(parsed.Keys.Max());
            var missing = new List<int>();
            for (int i = 0; i < asked.Count; i++)
            {
                if (parsed.TryGetValue(i + 1, out var line))
                    result[asked[i]] = line;
                else
                    missing.Add(asked[i]);
            }
            done += asked.Count - missing.Count;
            progress?.Report((double)done / lines.Count);
            if (missing.Count == 0)
                return;
            if (cut)
            {
                if (missing.Count < asked.Count)
                    await TogetherAsync(missing, room).ConfigureAwait(false);
                else if (room < MoreRoom)
                    await TogetherAsync(asked, MoreRoom).ConfigureAwait(false);
                else if (asked.Count > 1)
                {
                    await TogetherAsync(asked[..(asked.Count / 2)], Room).ConfigureAwait(false);
                    await TogetherAsync(asked[(asked.Count / 2)..], Room).ConfigureAwait(false);
                }
                else
                    throw new TextTooLongException(TextTooLongException.Cut, reply);
                return;
            }
            foreach (int i in missing)
            {
                var alone = await WriteAsync(choice, BatchInstruction(language), "1. " + lines[i].Replace('\n', ' '), cancellationToken: cancellationToken, whole: true).ConfigureAwait(false);
                result[i] = NumberedLines(alone).TryGetValue(1, out var single) ? single : alone;
                progress?.Report((double)++done / lines.Count);
            }
        }
        async Task SendAsync()
        {
            if (batch.Count > 0)
                await TogetherAsync([.. batch], Room).ConfigureAwait(false);
            batch.Clear();
            chars = 0;
        }
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || !line.Any(char.IsLetter))
            {
                result[i] = line;
                done++;
                continue;
            }
            batch.Add(i);
            chars += line.Length;
            if (batch.Count >= 40 || chars > 6000)
                await SendAsync().ConfigureAwait(false);
        }
        await SendAsync().ConfigureAwait(false);
        return result;
    }

    internal static string BatchInstruction(string language) =>
        $"Translate each numbered line into {language}, keeping the meaning, names and numbers. Each line may be a fragment of a document; translate it as it stands. " +
        "If a line is already in that language, repeat it. Reply with the same numbers, one line each in the form \"1. text\", and nothing else.";

    /// <summary>A reply's lines by their numbers, which a model may write in the digits of the language it was asked for (١, ۱).</summary>
    internal static Dictionary<int, string> NumberedLines(string reply)
    {
        var lines = new Dictionary<int, string>();
        foreach (var raw in reply.Replace("\r\n", "\n").Split('\n'))
        {
            var match = System.Text.RegularExpressions.Regex.Match(raw.Trim(), @"^(\d+)[.)]\s*(.*)$");
            var digits = string.Concat(match.Groups[1].Value.Select(c => (char)('0' + (int)char.GetNumericValue(c))));
            if (match.Success && int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int number))
                lines[number] = match.Groups[2].Value.Trim();
        }
        return lines;
    }

    /// <summary>The models a provider offers this key, as text models people would choose; a refused key throws.</summary>
    public static async Task<IReadOnlyList<string>> ModelsAsync(CloudProvider provider, CancellationToken cancellationToken = default)
    {
        var key = Key(provider);
        try
        {
            switch (provider)
            {
                case CloudProvider.Gemini:
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, GeminiBase + "/v1beta/models?pageSize=200");
                    request.Headers.Add("x-goog-api-key", key);
                    var json = await GetJsonAsync(request, cancellationToken).ConfigureAwait(false);
                    return (json["models"]?.AsArray() ?? [])
                        .Select(m => m?["name"]?.GetValue<string>()?.Replace("models/", "") ?? "")
                        .Where(n => n.StartsWith("gemini", StringComparison.Ordinal) && !System.Text.RegularExpressions.Regex.IsMatch(n, "embedding|tts|image|live|transcribe|omni|aqa"))
                        .OrderBy(n => n, StringComparer.Ordinal).ToList();
                }
                case CloudProvider.ChatGpt:
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, OpenAiBase + "/v1/models");
                    request.Headers.Add("Authorization", "Bearer " + key);
                    var json = await GetJsonAsync(request, cancellationToken).ConfigureAwait(false);
                    return (json["data"]?.AsArray() ?? [])
                        .Select(m => m?["id"]?.GetValue<string>() ?? "")
                        .Where(n => n.StartsWith("gpt-", StringComparison.Ordinal) && !System.Text.RegularExpressions.Regex.IsMatch(n, "audio|realtime|transcribe|tts|image|search|instruct"))
                        .OrderBy(n => n, StringComparer.Ordinal).ToList();
                }
                default:
                {
                    var client = Claude(key);
                    var names = new List<string>();
                    var page = await client.Models.List(cancellationToken: cancellationToken).ConfigureAwait(false);
                    await foreach (var model in page.Paginate(cancellationToken).ConfigureAwait(false))
                        names.Add(model.ID);
                    return names;
                }
            }
        }
        catch (JsonException ex)
        {
            // A network's sign-in page in place of the provider's answer.
            throw new CloudException(Unreachable, ex);
        }
        catch (Exception ex) when (Lost(ex, cancellationToken) is { } lost)
        {
            throw lost;
        }
    }

    private static async Task<JsonNode> GetJsonAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw Refused(response.StatusCode, body);
        return JsonNode.Parse(body) ?? new JsonObject();
    }

    /// <summary>What an error from a provider means to the person paying for the key.</summary>
    internal static CloudException Refused(HttpStatusCode status, string body) => (int)status switch
    {
        400 when body.Contains("API key", StringComparison.OrdinalIgnoreCase) || body.Contains("API_KEY", StringComparison.Ordinal) => new CloudException("The API key was refused. Check it in Settings › AI Models."),
        401 or 403 => new CloudException("The API key was refused. Check it in Settings › AI Models.") { Status = (int)status },
        404 => new CloudException("This model isn't available with your key. Choose another in Settings › AI Models."),
        402 or 429 => new CloudException("The provider says the key is out of credit or over its limit. Try again later, or check your account."),
        >= 500 => new CloudException(Trouble),
        _ => new CloudException("The cloud model refused the request: " + Excerpt(body)) { Status = (int)status },
    };

    /// <summary>What a provider says went wrong after its answer had begun.</summary>
    private static CloudException Broken(JsonNode error)
    {
        var said = error.ToJsonString();
        bool spent = said.Contains("quota", StringComparison.OrdinalIgnoreCase) || said.Contains("rate_limit", StringComparison.OrdinalIgnoreCase) || said.Contains("RESOURCE_EXHAUSTED", StringComparison.Ordinal);
        return Refused(spent ? HttpStatusCode.TooManyRequests : HttpStatusCode.InternalServerError, said);
    }

    private static CloudException Refused(AnthropicApiException ex) => Refused(ex.StatusCode, ex.ResponseBody ?? ex.Message);

    private static string Excerpt(string body)
    {
        try
        {
            if (JsonNode.Parse(body)?["error"]?["message"]?.GetValue<string>() is { Length: > 0 } message)
                return message;
        }
        catch (JsonException)
        {
        }
        return body.Length > 200 ? body[..200] : body;
    }

    private static async IAsyncEnumerable<string> EventsAsync(Func<HttpRequestMessage> ask, Patience patience, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var response = await SendAsync(ask, patience, cancellationToken).ConfigureAwait(false);
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            patience.Heard();
            if (line.StartsWith("data:", StringComparison.Ordinal))
                yield return line[5..].Trim();
        }
    }

    /// <summary>
    /// The start of an answer. A provider that is busy, or asked too often this minute, is asked again a few times: a long
    /// file takes dozens of requests, and one such moment would lose all that was already paid for.
    /// </summary>
    private static async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> ask, Patience patience, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            patience.Heard();
            using var request = ask();
            var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return response;
            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                // Out of credit doesn't pass by waiting.
                bool passing = (int)response.StatusCode is 429 or 500 or 502 or 503 or 504 or 529 && !body.Contains("insufficient_quota", StringComparison.Ordinal);
                if (!passing || attempt >= Waits.Length)
                    throw Refused(response.StatusCode, body);
                var wait = response.Headers.RetryAfter?.Delta ?? Waits[attempt];
                if (wait > TimeSpan.FromMinutes(1))
                    throw Refused(response.StatusCode, body);
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<bool> GeminiAsync(string model, string instruction, string text, Action<string> add, int maxTokens, double temperature, (byte[] Bytes, string Type)? picture, Patience patience)
    {
        var input = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } };
        if (picture is { } p)
            input.Add(new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(p.Bytes), ["mime_type"] = p.Type });
        var body = new JsonObject
        {
            ["model"] = model,
            ["input"] = input,
            ["system_instruction"] = instruction,
            ["store"] = false,
            ["stream"] = true,
            ["generation_config"] = new JsonObject { ["temperature"] = temperature, ["max_output_tokens"] = maxTokens },
        };
        var (json, key) = (body.ToJsonString(), Key(CloudProvider.Gemini));
        HttpRequestMessage Ask()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, GeminiBase + "/v1beta/interactions?alt=sse") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            request.Headers.Add("x-goog-api-key", key);
            return request;
        }
        bool cut = false;
        await foreach (var data in EventsAsync(Ask, patience, patience.Token).ConfigureAwait(false))
        {
            if (Parse(data) is not JsonObject node)
                continue;
            if (node["error"] is { } error)
                throw Broken(error);
            if (Word(node["event_type"]) == "step.delta" && Word(node["delta"]?["type"]) == "text" && Word(node["delta"]?["text"]) is { } words)
                add(words);
            switch (Word((node["interaction"] as JsonObject)?["status"]) ?? Word(node["status"]))
            {
                case "incomplete":
                    cut = true;
                    break;
                case "failed":
                    throw Broken(node);
            }
        }
        return cut;
    }

    private static async Task<bool> OpenAiAsync(string model, string instruction, string text, Action<string> add, int maxTokens, (byte[] Bytes, string Type)? picture, Patience patience)
    {
        JsonNode content = text;
        if (picture is { } p)
            content = new JsonArray
            {
                new JsonObject { ["type"] = "text", ["text"] = text },
                new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{p.Type};base64,{Convert.ToBase64String(p.Bytes)}" } },
            };
        var body = new JsonObject
        {
            ["model"] = model,
            ["stream"] = true,
            ["max_completion_tokens"] = maxTokens,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = instruction },
                new JsonObject { ["role"] = "user", ["content"] = content },
            },
        };
        var (json, key) = (body.ToJsonString(), Key(CloudProvider.ChatGpt));
        HttpRequestMessage Ask()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, OpenAiBase + "/v1/chat/completions") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            request.Headers.Add("Authorization", "Bearer " + key);
            return request;
        }
        bool cut = false;
        await foreach (var data in EventsAsync(Ask, patience, patience.Token).ConfigureAwait(false))
        {
            if (data == "[DONE]")
                break;
            if (Parse(data) is not JsonObject node)
                continue;
            if (node["error"] is { } error)
                throw Broken(error);
            if (node["choices"] is not JsonArray { Count: > 0 } choices || choices[0] is not JsonObject said)
                continue;
            if (Word((said["delta"] as JsonObject)?["content"]) is { } words)
                add(words);
            switch (Word(said["finish_reason"]))
            {
                case "length":
                    cut = true;
                    break;
                case "content_filter":
                    throw new CloudException("The cloud model declined this request.");
            }
        }
        return cut;
    }

    private static string? Word(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var word) ? word : null;

    private static JsonNode? Parse(string data)
    {
        try
        {
            return JsonNode.Parse(data);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly Lock ClaudeGate = new();
    private static (string Key, string? Server, AnthropicClient Client)? _claude;

    /// <summary>One client for a key, kept: each has its own connections, and a long file makes hundreds of requests.</summary>
    private static AnthropicClient Claude(string key)
    {
        lock (ClaudeGate)
        {
            if (_claude is { } kept && kept.Key == key && kept.Server == TestServer)
                return kept.Client;
            var client = TestServer is { } server ? new AnthropicClient { ApiKey = key, BaseUrl = server, MaxRetries = Waits.Length } : new AnthropicClient { ApiKey = key, MaxRetries = Waits.Length };
            // The one before may still be answering, so it isn't closed here.
            _claude = (key, TestServer, client);
            return client;
        }
    }

    private static async Task<bool> ClaudeAsync(string model, string instruction, string text, Action<string> add, int maxTokens, (byte[] Bytes, string Type)? picture, Patience patience)
    {
        var client = Claude(Key(CloudProvider.Claude));
        UserMessageParam message = picture is { } p
            ? new UserMessageParam
            {
                Content = new List<ContentBlockParam>
                {
                    new ImageBlockParam { Source = new Base64ImageSource { Data = Convert.ToBase64String(p.Bytes), MediaType = p.Type == "image/png" ? MediaType.ImagePng : MediaType.ImageJpeg } },
                    new TextBlockParam { Text = text },
                },
            }
            : new UserMessageParam { Content = text };
        var parameters = new MessageCreateParams { Model = model, MaxTokens = maxTokens, System = instruction, Messages = [message] };
        bool refused = false, cut = false;
        await foreach (var streamEvent in client.Messages.CreateStreaming(parameters, patience.Token).ConfigureAwait(false))
        {
            patience.Heard();
            if (streamEvent.TryPickContentBlockDelta(out var delta) && delta.Delta.TryPickText(out var words))
                add(words.Text);
            else if (streamEvent.TryPickDelta(out var ending))
            {
                refused |= ending.Delta.StopReason == StopReason.Refusal;
                cut |= ending.Delta.StopReason == StopReason.MaxTokens;
            }
        }
        if (refused)
            throw new CloudException("The cloud model declined this request.");
        return cut;
    }
}
