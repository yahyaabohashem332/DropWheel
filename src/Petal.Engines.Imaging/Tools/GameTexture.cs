using System.Buffers.Binary;
using System.Text;
using ImageMagick;

namespace Petal.Engines.Imaging;

public enum TextureContainer
{
    /// <summary>DirectDraw Surface: Unity, Unreal, Godot, DirectX games and mods.</summary>
    Dds,
    /// <summary>Khronos' KTX 2.0: Vulkan, OpenGL, WebGL (three.js, Babylon.js), Godot.</summary>
    Ktx2,
}

/// <param name="Compressed">DDS: BC1 (no transparency) or BC3 (with it), a quarter to an eighth of the memory; off: the pixels as they are.</param>
/// <param name="Mipmaps">The smaller copies a game draws far away, each half the last, down to one pixel.</param>
/// <param name="PowerOfTwo">Resized to the nearest 64, 128, 256… on each side, as older engines and compressed mipmaps need.</param>
/// <param name="Linear">Data rather than colour (normal, roughness or height maps): KTX2 says so, so nothing converts it as sRGB.</param>
public sealed record GameTextureOptions(
    TextureContainer Container = TextureContainer.Dds,
    bool Compressed = true,
    bool Mipmaps = true,
    bool PowerOfTwo = false,
    bool Linear = false);

/// <param name="Encoding">What the pixels are stored as: BC1, BC3 or RGBA8 (with sRGB or linear for KTX2).</param>
public sealed record GameTextureResult(string Output, int Width, int Height, int Levels, string Encoding);

/// <summary>
/// A picture as a game texture: DDS (block-compressed BC1/BC3 or plain, through ImageMagick) or KTX 2.0 (RGBA8, written
/// here, as ImageMagick doesn't), with its mipmaps, optionally resized to powers of two.
/// </summary>
public static class GameTextures
{
    public const int Largest = 16384;

    public static Task<GameTextureResult> MakeAsync(string input, string output, GameTextureOptions options, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            using var image = ImageLoader.Load(input);
            image.Alpha(AlphaAction.Set);
            cancellationToken.ThrowIfCancellationRequested();
            var (w, h) = SizeFor((int)image.Width, (int)image.Height, options.PowerOfTwo);
            if (w != image.Width || h != image.Height)
            {
                image.FilterType = FilterType.Lanczos;
                image.Resize(new MagickGeometry((uint)w, (uint)h) { IgnoreAspectRatio = true });
            }
            var temp = output + ".part";
            try
            {
                var result = options.Container == TextureContainer.Dds ? WriteDds(image, temp, options) : WriteKtx2(image, temp, options, cancellationToken);
                File.Move(temp, output, true);
                return result with { Output = output };
            }
            finally
            {
                File.Delete(temp);
            }
        }, cancellationToken);

    /// <summary>The size the texture comes out at: as it is (within the largest a GPU takes), or the nearest power of two on each side.</summary>
    public static (int Width, int Height) SizeFor(int width, int height, bool powerOfTwo)
    {
        if (powerOfTwo)
            return (Math.Min(Largest, NearestPowerOfTwo(width)), Math.Min(Largest, NearestPowerOfTwo(height)));
        if (width <= Largest && height <= Largest)
            return (width, height);
        double scale = (double)Largest / Math.Max(width, height);
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    /// <summary>The power of two nearest on a log scale (700 becomes 512, 800 becomes 1024).</summary>
    internal static int NearestPowerOfTwo(int n)
    {
        if (n <= 1)
            return 1;
        int up = SpriteSheets.NextPowerOfTwo(n), down = up / 2;
        return n / (double)down <= up / (double)n ? down : up;
    }

    /// <summary>How many levels a full chain has: down to 1 × 1.</summary>
    public static int Levels(int width, int height)
    {
        int levels = 1;
        for (int side = Math.Max(width, height); side > 1; side >>= 1)
            levels++;
        return levels;
    }

    /// <summary>About how large the file comes out: each level's blocks or pixels, and the header.</summary>
    public static long EstimateBytes(int width, int height, GameTextureOptions o, bool alpha)
    {
        int levels = o.Mipmaps ? Levels(width, height) : 1;
        long bytes = o.Container == TextureContainer.Dds ? 128 : 300;
        for (int i = 0; i < levels; i++)
        {
            long w = Math.Max(1, width >> i), h = Math.Max(1, height >> i);
            bytes += o.Container == TextureContainer.Dds && o.Compressed ? (w + 3) / 4 * ((h + 3) / 4) * (alpha ? 16 : 8) : w * h * 4;
        }
        return bytes;
    }

    private static GameTextureResult WriteDds(MagickImage image, string path, GameTextureOptions o)
    {
        bool alpha = !image.IsOpaque;
        string compression = !o.Compressed ? "none" : alpha ? "dxt5" : "dxt1";
        int levels = o.Mipmaps ? Levels((int)image.Width, (int)image.Height) : 1;
        image.Settings.SetDefine(MagickFormat.Dds, "compression", compression);
        image.Settings.SetDefine(MagickFormat.Dds, "mipmaps", (levels - 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (o.Compressed)
            image.Settings.SetDefine(MagickFormat.Dds, "cluster-fit", "true");
        image.Write(path, MagickFormat.Dds);
        // What ImageMagick really wrote: the mipmap count is in the header (it makes none for some sizes).
        int written = DdsLevels(path);
        return new GameTextureResult(path, (int)image.Width, (int)image.Height, written, !o.Compressed ? "RGBA8" : alpha ? "BC3" : "BC1");
    }

    /// <summary>The levels a DDS holds: its header's mipmap count when the flag says there is one, else 1.</summary>
    public static int DdsLevels(string path)
    {
        Span<byte> header = stackalloc byte[32];
        using var stream = File.OpenRead(path);
        if (stream.Read(header) < 32 || header[0] != 'D' || header[1] != 'D' || header[2] != 'S' || header[3] != ' ')
            throw new InvalidDataException("Not a DDS file.");
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(header[28..]);
        const uint MipMapCount = 0x20000;
        return (flags & MipMapCount) != 0 && count > 0 ? (int)count : 1;
    }

    // ---------------------------------------------------------------------------------------------
    // KTX 2.0 (https://registry.khronos.org/KTX/specs/2.0/ktxspec.v2.html)

    private static readonly byte[] Identifier = [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];
    internal const uint R8G8B8A8Unorm = 37, R8G8B8A8Srgb = 43;

    private static GameTextureResult WriteKtx2(MagickImage image, string path, GameTextureOptions o, CancellationToken ct)
    {
        int width = (int)image.Width, height = (int)image.Height;
        int count = o.Mipmaps ? Levels(width, height) : 1;
        var levels = MipChain(Rgba(image), width, height, count, o.Linear, ct);
        File.WriteAllBytes(path, Ktx2(width, height, levels, o.Linear));
        return new GameTextureResult(path, width, height, count, o.Linear ? "RGBA8 linear" : "RGBA8 sRGB");
    }

    /// <summary>
    /// The picture and its smaller copies, each half the last (an odd side's last pixel takes three). Worked in floating
    /// point and rounded only once per level: colour averaged in linear light (a fine checkerboard's copy is mid grey, not
    /// dark), weighted by alpha (a clear pixel's hidden colour doesn't bleed into the edge).
    /// </summary>
    internal static IReadOnlyList<byte[]> MipChain(byte[] rgba, int width, int height, int count, bool linear, CancellationToken ct = default)
    {
        var levels = new List<byte[]>(count) { rgba };
        if (count == 1)
            return levels;
        var toLinear = new float[256];
        for (int i = 0; i < 256; i++)
            toLinear[i] = linear ? i / 255f : SrgbToLinear(i / 255f);
        // Premultiplied: r·a, g·a, b·a, a.
        var current = new float[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            float a = rgba[i * 4 + 3] / 255f;
            current[i * 4] = toLinear[rgba[i * 4]] * a;
            current[i * 4 + 1] = toLinear[rgba[i * 4 + 1]] * a;
            current[i * 4 + 2] = toLinear[rgba[i * 4 + 2]] * a;
            current[i * 4 + 3] = a;
        }
        int w = width, h = height;
        for (int level = 1; level < count; level++)
        {
            ct.ThrowIfCancellationRequested();
            int w2 = Math.Max(1, w / 2), h2 = Math.Max(1, h / 2);
            var next = new float[w2 * h2 * 4];
            for (int y = 0; y < h2; y++)
            {
                int y0 = Math.Min(h - 1, 2 * y), y1 = h == 1 ? 0 : (y == h2 - 1 ? h - 1 : 2 * y + 1);
                for (int x = 0; x < w2; x++)
                {
                    int x0 = Math.Min(w - 1, 2 * x), x1 = w == 1 ? 0 : (x == w2 - 1 ? w - 1 : 2 * x + 1);
                    float r = 0, g = 0, b = 0, a = 0;
                    int n = 0;
                    for (int sy = y0; sy <= y1; sy++)
                        for (int sx = x0; sx <= x1; sx++)
                        {
                            int k = (sy * w + sx) * 4;
                            r += current[k]; g += current[k + 1]; b += current[k + 2]; a += current[k + 3];
                            n++;
                        }
                    int d = (y * w2 + x) * 4;
                    next[d] = r / n; next[d + 1] = g / n; next[d + 2] = b / n; next[d + 3] = a / n;
                }
            }
            var bytes = new byte[w2 * h2 * 4];
            for (int i = 0; i < w2 * h2; i++)
            {
                float a = next[i * 4 + 3];
                for (int c = 0; c < 3; c++)
                {
                    float v = a > 0 ? next[i * 4 + c] / a : 0;
                    bytes[i * 4 + c] = Byte(linear ? v : LinearToSrgb(v));
                }
                bytes[i * 4 + 3] = Byte(a);
            }
            levels.Add(bytes);
            (current, w, h) = (next, w2, h2);
        }
        return levels;
    }

    private static byte Byte(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255f), 0, 255);

    internal static float SrgbToLinear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);

    internal static float LinearToSrgb(float c) => c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1 / 2.4f) - 0.055f;

    private static byte[] Rgba(MagickImage image)
    {
        using var pixels = image.GetPixelsUnsafe();
        return pixels.ToByteArray(PixelMapping.RGBA) ?? throw new InvalidOperationException("No pixels.");
    }

    /// <summary>The whole file: header, index, level index, data format descriptor, key/value data, then the levels smallest first.</summary>
    internal static byte[] Ktx2(int width, int height, IReadOnlyList<byte[]> levels, bool linear)
    {
        int levelCount = levels.Count;
        var dfd = Descriptor(linear);
        var kvd = KeyValues([("KTXorientation", "rd"), ("KTXwriter", "DropWheel")]);
        const int HeaderAndIndex = 12 + 9 * 4 + 4 * 4 + 2 * 8;
        int dfdOffset = HeaderAndIndex + levelCount * 24;
        int kvdOffset = dfdOffset + dfd.Length;
        long data = kvdOffset + kvd.Length;
        // RGBA8: a texel is 4 bytes, so levels align to lcm(4, 4) = 4.
        data = Align(data, 4);
        var offsets = new long[levelCount];
        long at = data;
        for (int p = levelCount - 1; p >= 0; p--)
        {
            at = Align(at, 4);
            offsets[p] = at;
            at += levels[p].Length;
        }
        var file = new byte[at];
        var s = file.AsSpan();
        Identifier.CopyTo(s);
        int o = 12;
        void U32(uint v) { BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(o), v); o += 4; }
        void U64(ulong v) { BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(o), v); o += 8; }
        U32(linear ? R8G8B8A8Unorm : R8G8B8A8Srgb);
        U32(1);                     // typeSize: bytes
        U32((uint)width);
        U32((uint)height);
        U32(0);                     // pixelDepth: 2D
        U32(0);                     // layerCount: not an array
        U32(1);                     // faceCount: not a cubemap
        U32((uint)levelCount);
        U32(0);                     // supercompressionScheme: none
        U32((uint)dfdOffset);
        U32((uint)dfd.Length);
        U32((uint)kvdOffset);
        U32((uint)kvd.Length);
        U64(0);                     // sgdByteOffset
        U64(0);                     // sgdByteLength
        for (int p = 0; p < levelCount; p++)
        {
            U64((ulong)offsets[p]);
            U64((ulong)levels[p].Length);
            U64((ulong)levels[p].Length);
        }
        dfd.CopyTo(s[dfdOffset..]);
        kvd.CopyTo(s[kvdOffset..]);
        for (int p = 0; p < levelCount; p++)
            levels[p].CopyTo(s[(int)offsets[p]..]);
        return file;
    }

    /// <summary>
    /// The Khronos Data Format Descriptor of R8G8B8A8 (one basic block, four samples): RGBSDA, BT.709 primaries, sRGB
    /// or linear transfer, straight alpha; for sRGB the alpha sample is marked linear, as it isn't encoded.
    /// </summary>
    internal static byte[] Descriptor(bool linear)
    {
        const int BlockSize = 24 + 16 * 4;
        var d = new byte[4 + BlockSize];
        int o = 0;
        void U32(uint v) { BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o), v); o += 4; }
        U32((uint)d.Length);                        // dfdTotalSize
        U32(0);                                     // vendorId 0 (Khronos), descriptorType 0 (basic)
        U32(2 | (uint)BlockSize << 16);             // versionNumber 2 (1.3), descriptorBlockSize
        const uint Rgbsda = 1, Bt709 = 1, LinearTransfer = 1, Srgb = 2, Straight = 0;
        U32(Rgbsda | Bt709 << 8 | (linear ? LinearTransfer : Srgb) << 16 | Straight << 24);
        U32(0);                                     // texelBlockDimension 0–3: 1 × 1 × 1 × 1, stored less one
        U32(4);                                     // bytesPlane0 = 4, planes 1–3 none
        U32(0);                                     // bytesPlane4–7
        const uint LinearFlag = 0x10;
        (uint Channel, uint Flags)[] samples = [(0, 0), (1, 0), (2, 0), (15, linear ? 0 : LinearFlag)];
        for (int i = 0; i < 4; i++)
        {
            U32((uint)(i * 8) | 7u << 16 | (samples[i].Channel | samples[i].Flags) << 24); // bitOffset, bitLength − 1, channelType
            U32(0);                                 // samplePosition 0–3
            U32(0);                                 // sampleLower
            U32(255);                               // sampleUpper
        }
        return d;
    }

    /// <summary>Key/value pairs sorted by key, each a length, "key\0value\0", and padding to four bytes (counted in the total).</summary>
    internal static byte[] KeyValues(IEnumerable<(string Key, string Value)> pairs)
    {
        using var buffer = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (var (key, value) in pairs.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var bytes = Encoding.UTF8.GetBytes(key + "\0" + value + "\0");
            BinaryPrimitives.WriteUInt32LittleEndian(length, (uint)bytes.Length);
            buffer.Write(length);
            buffer.Write(bytes);
            while (buffer.Length % 4 != 0)
                buffer.WriteByte(0);
        }
        return buffer.ToArray();
    }

    private static long Align(long n, int to) => (n + to - 1) / to * to;
}
