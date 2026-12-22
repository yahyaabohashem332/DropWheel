using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Petal.Engines.Documents.IO;

namespace Petal.Engines.Documents.Office;

/// <summary>
/// Whether an old PowerPoint file (.ppt, .pps, .pot) needs a password to open. Such a file is encrypted (its
/// "Current User" stream's token says so, [MS-PPT] 2.3.2), but so is one with only a password to change it: PowerPoint
/// encrypts that with its own fixed password and opens it without asking. Only the first kind makes PowerPoint wait on
/// its password box, so the fixed password is tried on the file's verifier ([MS-OFFCRYPTO] 2.3.5, RC4 CryptoAPI).
/// </summary>
internal static class PptPassword
{
    private const uint EncryptedToken = 0xF3D1C4DF;

    /// <summary>The password PowerPoint encrypts a file with when it has only a password to modify.</summary>
    private const string Fixed = "/01Hannes Ruescher/01";

    /// <summary>True only when the file is sure to need a password to open; a file that can't be read is left to PowerPoint.</summary>
    public static bool NeedsOne(string path)
    {
        try
        {
            var file = CompoundFile.Open(path);
            if (file.Read("Current User") is not { Length: >= 16 } user || BinaryPrimitives.ReadUInt32LittleEndian(user.AsSpan(12)) != EncryptedToken)
                return false;
            if (file.Read("PowerPoint Document") is not { } document)
                return false;
            var verifiers = Verifiers(document);
            return verifiers.Count > 0 && !verifiers.Any(v => v.Opens(Fixed));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return false;
        }
    }

    private sealed record Verifier(byte[] Salt, byte[] Encrypted, int KeyBits)
    {
        public bool Opens(string password)
        {
            var start = SHA1.HashData([.. Salt, .. Encoding.Unicode.GetBytes(password)]);
            var block = SHA1.HashData([.. start, 0, 0, 0, 0]);
            var key = new byte[KeyBits == 40 ? 16 : KeyBits / 8];
            block.AsSpan(0, Math.Min(block.Length, KeyBits / 8)).CopyTo(key);
            var plain = Rc4(key, Encrypted);
            return SHA1.HashData(plain.AsSpan(0, 16)).AsSpan().SequenceEqual(plain.AsSpan(16, 20));
        }
    }

    /// <summary>The CryptSession10Container records (type 0x2F14, kept unencrypted) whose EncryptionInfo is RC4 CryptoAPI.</summary>
    private static List<Verifier> Verifiers(byte[] document)
    {
        ReadOnlySpan<byte> mark = [0x0F, 0x00, 0x14, 0x2F];
        var verifiers = new List<Verifier>();
        for (var at = 0; at + 8 < document.Length;)
        {
            var found = document.AsSpan(at).IndexOf(mark);
            if (found < 0)
                break;
            at += found;
            if (Parse(document.AsSpan(at + 8)) is { } verifier)
                verifiers.Add(verifier);
            at += mark.Length;
        }
        return verifiers;
    }

    private static Verifier? Parse(ReadOnlySpan<byte> info)
    {
        if (info.Length < 12)
            return null;
        var major = BinaryPrimitives.ReadUInt16LittleEndian(info);
        var minor = BinaryPrimitives.ReadUInt16LittleEndian(info[2..]);
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(info[8..]);
        if (major is not (2 or 3 or 4) || minor != 2 || headerSize is < 32 or > 1024 || info.Length < 12 + headerSize + 60)
            return null;
        var keyBits = BinaryPrimitives.ReadInt32LittleEndian(info[(12 + 16)..]);
        if (keyBits == 0)
            keyBits = 40;
        if (keyBits is < 40 or > 128 || keyBits % 8 != 0)
            return null;
        var verifier = info[(12 + headerSize)..];
        if (BinaryPrimitives.ReadInt32LittleEndian(verifier) != 16 || BinaryPrimitives.ReadInt32LittleEndian(verifier[36..]) != 20)
            return null;
        return new Verifier(verifier.Slice(4, 16).ToArray(), [.. verifier.Slice(20, 16), .. verifier.Slice(40, 20)], keyBits);
    }

    private static byte[] Rc4(byte[] key, byte[] data)
    {
        var s = new byte[256];
        for (var i = 0; i < 256; i++)
            s[i] = (byte)i;
        for (int i = 0, j = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 255;
            (s[i], s[j]) = (s[j], s[i]);
        }
        var output = new byte[data.Length];
        for (int n = 0, i = 0, j = 0; n < data.Length; n++)
        {
            i = (i + 1) & 255;
            j = (j + s[i]) & 255;
            (s[i], s[j]) = (s[j], s[i]);
            output[n] = (byte)(data[n] ^ s[(s[i] + s[j]) & 255]);
        }
        return output;
    }
}
