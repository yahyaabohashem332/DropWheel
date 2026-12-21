using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Petal.Engines.Files.Archives;

/// <summary>
/// The names in a ZIP that doesn't say they are UTF-8: UTF-8 all the same when they read as it (macOS and many programs
/// leave the flag out), else the PC's DOS code page, which older ZIP programs and Explorer write.
/// </summary>
internal sealed class ZipNames : Encoding
{
    private static readonly Encoding Strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
    private readonly Encoding _old;

    public ZipNames(int codePage)
    {
        RegisterProvider(CodePagesEncodingProvider.Instance);
        Encoding old;
        try
        {
            old = GetEncoding(codePage);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            old = GetEncoding(437);
        }
        // A PC set to UTF-8 everywhere has no DOS code page of its own: its region's, else the first one.
        _old = old is UTF8Encoding ? GetEncoding(437) : old;
    }

    public static ZipNames ForThisPc()
    {
        var page = (int)GetOEMCP();
        return new ZipNames(page == 65001 ? CultureInfo.CurrentCulture.TextInfo.OEMCodePage : page);
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    private Encoding For(byte[] bytes, int index, int count)
    {
        try
        {
            Strict.GetCharCount(bytes, index, count);
            return Strict;
        }
        catch (DecoderFallbackException)
        {
            return _old;
        }
    }

    public override int GetCharCount(byte[] bytes, int index, int count) => For(bytes, index, count).GetCharCount(bytes, index, count);

    public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex) =>
        For(bytes, byteIndex, byteCount).GetChars(bytes, byteIndex, byteCount, chars, charIndex);

    public override int GetMaxCharCount(int byteCount) => Math.Max(Strict.GetMaxCharCount(byteCount), _old.GetMaxCharCount(byteCount));

    // Only ever used to read; what is written is UTF-8.
    public override int GetByteCount(char[] chars, int index, int count) => Strict.GetByteCount(chars, index, count);

    public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex) => Strict.GetBytes(chars, charIndex, charCount, bytes, byteIndex);

    public override int GetMaxByteCount(int charCount) => Strict.GetMaxByteCount(charCount);
}
