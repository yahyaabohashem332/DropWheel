using System.Text;

namespace Petal.Engines.Documents.Tests;

/// <summary>A PDF written object by object, for files built the way other programs build them and PDFsharp never would.</summary>
internal sealed class RawPdf
{
    public const string Helvetica = "<</Type/Font/Subtype/Type1/BaseFont/Helvetica/Encoding/WinAnsiEncoding>>";

    private readonly SortedDictionary<int, byte[]> _objects = [];

    public RawPdf Object(int number, string body)
    {
        _objects[number] = Encoding.Latin1.GetBytes(body);
        return this;
    }

    /// <summary>A stream; <paramref name="entries"/> are its dictionary's, without the brackets.</summary>
    public RawPdf Stream(int number, string entries, string data)
    {
        _objects[number] = Encoding.Latin1.GetBytes($"<<{entries}/Length {data.Length}>>\nstream\n{data}\nendstream");
        return this;
    }

    /// <summary>A picture of 20 by 20 pixels whose bytes spell <paramref name="mark"/> over and over, to be looked for in the file afterwards.</summary>
    public RawPdf Picture(int number, string mark) =>
        Stream(number, "/Type/XObject/Subtype/Image/Width 20/Height 20/ColorSpace/DeviceRGB/BitsPerComponent 8", string.Concat(Enumerable.Repeat(mark, 1200 / mark.Length + 1))[..1200]);

    public string Save(string dir, string name)
    {
        var file = new MemoryStream();
        void Write(string text) => file.Write(Encoding.Latin1.GetBytes(text));
        Write("%PDF-1.7\n");
        var offsets = new Dictionary<int, long>();
        foreach (var (number, body) in _objects)
        {
            offsets[number] = file.Position;
            Write($"{number} 0 obj\n");
            file.Write(body);
            Write("\nendobj\n");
        }
        long xref = file.Position;
        int size = _objects.Keys.Max() + 1;
        Write($"xref\n0 {size}\n0000000000 65535 f \n");
        for (int i = 1; i < size; i++)
            Write(offsets.TryGetValue(i, out var at) ? $"{at:D10} 00000 n \n" : "0000000000 65535 f \n");
        Write($"trailer\n<</Size {size}/Root 1 0 R>>\nstartxref\n{xref}\n%%EOF\n");
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, file.ToArray());
        return path;
    }
}
