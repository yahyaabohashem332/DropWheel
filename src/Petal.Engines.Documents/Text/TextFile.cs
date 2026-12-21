using System.Text;

namespace Petal.Engines.Documents.Text;

/// <summary>Reads text files whatever their encoding, and writes them the way Windows apps expect.</summary>
internal static class TextFile
{
    /// <summary>UTF-8 with a byte order mark: Excel and older Windows tools need it to recognise UTF-8.</summary>
    public static readonly Encoding Utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    public static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    static TextFile() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static void EnsureCodePages()
    {
        // Touching the class runs the static constructor that registers the code-page provider.
    }

    public static string ReadAllText(string path) => Decode(File.ReadAllBytes(path));

    public static string Decode(byte[] bytes)
    {
        var (encoding, skip) = Detect(bytes);
        return encoding.GetString(bytes, skip, bytes.Length - skip);
    }

    /// <summary>
    /// A page of HTML or XHTML: text that isn't Unicode is read in the encoding the page names at its top
    /// (charset="windows-1256", encoding="iso-8859-9"), else as any other text.
    /// </summary>
    public static string DecodeMarkup(byte[] bytes)
    {
        if (Unicode(bytes) is null && Declared(bytes) is { } declared)
            return declared.GetString(bytes);
        return Decode(bytes);
    }

    private static Encoding? Declared(byte[] bytes)
    {
        var top = Encoding.Latin1.GetString(bytes, 0, Math.Min(bytes.Length, 2048));
        var match = System.Text.RegularExpressions.Regex.Match(top, @"(?:charset|encoding)\s*=\s*[""']?\s*([\w.:-]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success)
            return null;
        try
        {
            var encoding = Encoding.GetEncoding(match.Groups[1].Value);
            // The bytes have shown already that they are no UTF-16.
            return encoding is UnicodeEncoding or UTF32Encoding ? null : encoding;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public static (Encoding Encoding, int BomLength) Detect(ReadOnlySpan<byte> b)
    {
        if (Unicode(b) is { } unicode)
            return unicode;
        if (MostlyUtf8(b))
            return (Utf8NoBom, 0);
        try
        {
            // The page Windows uses for programs without Unicode, which the command line's fixed culture doesn't tell.
            return (Encoding.GetEncoding(0), 0);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return (Encoding.Latin1, 0);
        }
    }

    /// <summary>UTF-8 with a few damaged bytes: letters of several bytes that are whole far outnumber the bytes that fit nowhere.</summary>
    private static bool MostlyUtf8(ReadOnlySpan<byte> b)
    {
        int whole = 0, bad = 0;
        while (b.Length > 0)
        {
            var status = Rune.DecodeFromUtf8(b, out _, out var used);
            if (status != System.Buffers.OperationStatus.Done)
                bad++;
            else if (used > 1)
                whole++;
            b = b[Math.Max(used, 1)..];
        }
        return whole > 4 * bad;
    }

    /// <summary>The Unicode encoding the bytes are surely in, by their mark or their make-up; null when they are in none.</summary>
    private static (Encoding Encoding, int BomLength)? Unicode(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF)
            return (Utf8NoBom, 3);
        if (b.Length >= 4 && b[0] == 0xFF && b[1] == 0xFE && b[2] == 0 && b[3] == 0)
            return (new UTF32Encoding(false, true), 4);
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE)
            return (Encoding.Unicode, 2);
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF)
            return (Encoding.BigEndianUnicode, 2);

        if (LooksLikeUtf16(b, out var bigEndian))
            return (bigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode, 0);

        try
        {
            StrictUtf8.GetCharCount(b);
            return (Utf8NoBom, 0);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static bool LooksLikeUtf16(ReadOnlySpan<byte> b, out bool bigEndian)
    {
        bigEndian = false;
        var n = Math.Min(b.Length, 4096) & ~1;
        if (n < 8)
            return false;
        int evenZeros = 0, oddZeros = 0;
        for (var i = 0; i < n; i += 2)
        {
            if (b[i] == 0) evenZeros++;
            if (b[i + 1] == 0) oddZeros++;
        }
        var pairs = n / 2;
        if (oddZeros > pairs * 0.4 && evenZeros < pairs * 0.05)
            return true;
        if (evenZeros > pairs * 0.4 && oddZeros < pairs * 0.05)
        {
            bigEndian = true;
            return true;
        }
        return false;
    }

    /// <summary>Normalises CRLF / CR line endings to LF.</summary>
    public static string NormalizeNewlines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');
}
