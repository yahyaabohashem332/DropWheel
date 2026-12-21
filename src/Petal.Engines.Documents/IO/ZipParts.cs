using System.IO.Compression;

namespace Petal.Engines.Documents.IO;

/// <summary>Reads the parts of files that are archives inside, within what memory can hold.</summary>
internal static class ZipParts
{
    /// <summary>Far above any chapter, page or picture; a small file made to unpack to gigabytes is refused.</summary>
    private const long Most = 512L * 1024 * 1024;

    public static void Check(long unpackedSize)
    {
        if (unpackedSize > Most)
            throw new InvalidDataException("This file unpacks to more than DropWheel can hold.");
    }

    /// <summary>All of a stream whose size isn't known beforehand (RAR and 7-Zip entries), counted while it is read.</summary>
    public static byte[] Read(Stream stream)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = stream.Read(chunk)) > 0)
        {
            buffer.Write(chunk, 0, read);
            Check(buffer.Length);
        }
        return buffer.ToArray();
    }

    /// <summary>The entry's bytes. .NET never unpacks more of an entry than the size it states.</summary>
    public static byte[] Read(ZipArchiveEntry entry)
    {
        Check(entry.Length);
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
