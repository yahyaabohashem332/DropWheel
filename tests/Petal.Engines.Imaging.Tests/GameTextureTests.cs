using System.Buffers.Binary;
using System.Text;
using ImageMagick;

namespace Petal.Engines.Imaging.Tests;

/// <summary>Game Texture: DDS through ImageMagick, KTX 2.0 written here and read back field by field as the specification lays it out.</summary>
public class GameTextureTests
{
    private static string Sample(string dir, int w, int h, bool alpha, string name = "wall")
    {
        using var image = Fixtures.Photo(w, h);
        if (alpha)
        {
            image.Alpha(AlphaAction.Set);
            Fixtures.Fill(image, 0, 0, w / 4, h / 4, new MagickColor(0, 0, 0, 0));
        }
        var path = Path.Combine(dir, name + ".png");
        image.Write(path, MagickFormat.Png32);
        return path;
    }

    [Theory]
    [InlineData(false, true, "BC1", "DXT1")]
    [InlineData(true, true, "BC3", "DXT5")]
    [InlineData(false, false, "RGBA8", "")]
    public async Task Dds_is_block_compressed_with_its_mipmaps(bool alpha, bool compressed, string encoding, string fourCc)
    {
        var dir = Fixtures.NewDirectory();
        var input = Sample(dir, 256, 128, alpha);
        var output = Path.Combine(dir, "wall Texture.dds");
        var result = await GameTextures.MakeAsync(input, output, new GameTextureOptions(TextureContainer.Dds, compressed));
        Assert.Equal(encoding, result.Encoding);
        Assert.Equal(9, result.Levels);
        Assert.Equal(9, GameTextures.DdsLevels(output));
        var bytes = File.ReadAllBytes(output);
        Assert.Equal("DDS ", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal(128, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12)));
        Assert.Equal(256, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16)));
        if (fourCc.Length > 0)
            Assert.Equal(fourCc, Encoding.ASCII.GetString(bytes, 84, 4));
        // Read back, it is the picture.
        using var back = new MagickImage(output);
        using var original = new MagickImage(input);
        Assert.Equal(original.Width, back.Width);
        double error = original.Compare(back, ErrorMetric.RootMeanSquared);
        Assert.True(error < (compressed ? 0.05 : 0.005), $"error {error:0.0000}");
        Assert.False(File.Exists(output + ".part"));
    }

    [Fact]
    public async Task Without_mipmaps_a_dds_holds_one_level()
    {
        var dir = Fixtures.NewDirectory();
        var output = Path.Combine(dir, "flat.dds");
        var result = await GameTextures.MakeAsync(Sample(dir, 64, 64, false), output, new GameTextureOptions(Mipmaps: false));
        Assert.Equal(1, result.Levels);
        Assert.Equal(1, GameTextures.DdsLevels(output));
    }

    [Fact]
    public async Task Power_of_two_resizes_to_the_nearest()
    {
        var dir = Fixtures.NewDirectory();
        var output = Path.Combine(dir, "pot.ktx2");
        var result = await GameTextures.MakeAsync(Sample(dir, 700, 300, false), output, new GameTextureOptions(TextureContainer.Ktx2, PowerOfTwo: true));
        Assert.Equal((512, 256), (result.Width, result.Height));
        Assert.Equal((512, 256), GameTextures.SizeFor(700, 300, true));
        Assert.Equal((1024, 1024), GameTextures.SizeFor(800, 900, true));
        Assert.Equal((301, 77), GameTextures.SizeFor(301, 77, false));
        Assert.Equal((16384, 8192), GameTextures.SizeFor(20000, 10000, false));
    }

    [Theory]
    [InlineData(false, 43u)]
    [InlineData(true, 37u)]
    public async Task Ktx2_is_laid_out_as_the_specification_says(bool linear, uint vkFormat)
    {
        var dir = Fixtures.NewDirectory();
        var input = Sample(dir, 20, 12, true);
        var output = Path.Combine(dir, "wall.ktx2");
        var result = await GameTextures.MakeAsync(input, output, new GameTextureOptions(TextureContainer.Ktx2, Linear: linear));
        var f = File.ReadAllBytes(output);
        uint U32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(at));
        ulong U64(int at) => BinaryPrimitives.ReadUInt64LittleEndian(f.AsSpan(at));

        Assert.Equal(new byte[] { 0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A }, f[..12]);
        Assert.Equal(vkFormat, U32(12));
        Assert.Equal(1u, U32(16));                 // typeSize
        Assert.Equal(20u, U32(20));
        Assert.Equal(12u, U32(24));
        Assert.Equal(0u, U32(28));                 // pixelDepth
        Assert.Equal(0u, U32(32));                 // layerCount
        Assert.Equal(1u, U32(36));                 // faceCount
        Assert.Equal(5u, U32(40));                 // levels: 20×12, 10×6, 5×3, 2×1, 1×1
        Assert.Equal(5, result.Levels);
        Assert.Equal(0u, U32(44));                 // no supercompression
        uint dfdOffset = U32(48), dfdLength = U32(52), kvdOffset = U32(56), kvdLength = U32(60);
        Assert.Equal(0ul, U64(64));
        Assert.Equal(0ul, U64(72));
        Assert.Equal(80u + 5 * 24, dfdOffset);
        Assert.Equal(92u, dfdLength);
        Assert.Equal(dfdOffset + dfdLength, kvdOffset);

        // The data format descriptor.
        Assert.Equal(92u, U32((int)dfdOffset));
        Assert.Equal(0u, U32((int)dfdOffset + 4));
        Assert.Equal(2u | 88u << 16, U32((int)dfdOffset + 8));
        uint model = U32((int)dfdOffset + 12);
        Assert.Equal(1u, model & 0xFF);                    // RGBSDA
        Assert.Equal(1u, model >> 8 & 0xFF);               // BT.709
        Assert.Equal(linear ? 1u : 2u, model >> 16 & 0xFF);
        Assert.Equal(0u, model >> 24);                      // straight alpha
        Assert.Equal(4u, U32((int)dfdOffset + 20));         // bytesPlane0
        for (int i = 0; i < 4; i++)
        {
            int at = (int)dfdOffset + 28 + i * 16;
            uint word = U32(at);
            Assert.Equal((uint)(i * 8), word & 0xFFFF);
            Assert.Equal(7u, word >> 16 & 0xFF);
            uint channel = word >> 24;
            Assert.Equal(i == 3 ? 15u : (uint)i, channel & 0xFu);
            Assert.Equal(i == 3 && !linear ? 0x10u : 0u, channel & 0xF0u);
            Assert.Equal(255u, U32(at + 12));
        }

        // Key/value data, sorted by key.
        var kvd = f.AsSpan((int)kvdOffset, (int)kvdLength).ToArray();
        int k = 0;
        var keys = new List<string>();
        while (k < kvd.Length)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(kvd.AsSpan(k));
            var text = Encoding.UTF8.GetString(kvd, k + 4, length);
            keys.Add(text);
            k += 4 + length;
            k = (k + 3) / 4 * 4;
        }
        Assert.Equal(["KTXorientation\0rd\0", "KTXwriter\0DropWheel\0"], keys);
        Assert.Equal(0u, kvdLength % 4);

        // Levels: smallest first in the file, each 4-aligned, sized to its pixels, the last one ending the file.
        var levels = Enumerable.Range(0, 5).Select(p => (Offset: U64(80 + p * 24), Length: U64(88 + p * 24), Full: U64(96 + p * 24))).ToList();
        (int W, int H)[] sizes = [(20, 12), (10, 6), (5, 3), (2, 1), (1, 1)];
        for (int p = 0; p < 5; p++)
        {
            Assert.Equal((ulong)(sizes[p].W * sizes[p].H * 4), levels[p].Length);
            Assert.Equal(levels[p].Length, levels[p].Full);
            Assert.Equal(0ul, levels[p].Offset % 4);
            if (p > 0)
                Assert.True(levels[p].Offset < levels[p - 1].Offset, "smaller levels come first");
        }
        Assert.True(levels[4].Offset >= kvdOffset + kvdLength);
        Assert.Equal((ulong)f.Length, levels[0].Offset + levels[0].Length);

        // Level 0 is the picture itself, pixel for pixel.
        using var original = new MagickImage(input);
        using var pixels = original.GetPixelsUnsafe();
        var rgba = pixels.ToByteArray(PixelMapping.RGBA)!;
        Assert.Equal(rgba, f.AsSpan((int)levels[0].Offset, (int)levels[0].Length).ToArray());
    }

    [Fact]
    public void Mipmaps_average_in_linear_light_and_by_coverage()
    {
        // A black and white checkerboard: its 1 × 1 copy is the grey of half the light (sRGB 188), not 128.
        byte[] checker = [0, 0, 0, 255, 255, 255, 255, 255, 255, 255, 255, 255, 0, 0, 0, 255];
        var chain = GameTextures.MipChain(checker, 2, 2, 2, linear: false);
        Assert.Equal(new byte[] { 188, 188, 188, 255 }, chain[1]);
        Assert.Equal(new byte[] { 128, 128, 128, 255 }, GameTextures.MipChain(checker, 2, 2, 2, linear: true)[1]);

        // A clear red pixel beside an opaque blue one: half see-through, and blue (the clear one's colour doesn't bleed in).
        byte[] edge = [255, 0, 0, 0, 0, 0, 255, 255];
        Assert.Equal(new byte[] { 0, 0, 255, 128 }, GameTextures.MipChain(edge, 2, 1, 2, linear: false)[1]);

        // Odd sides: 5 × 3 goes 2 × 1, then 1 × 1; a flat colour stays that colour.
        var flat = Enumerable.Repeat(new byte[] { 90, 140, 200, 255 }, 15).SelectMany(b => b).ToArray();
        var odd = GameTextures.MipChain(flat, 5, 3, GameTextures.Levels(5, 3), linear: false);
        Assert.Equal([60, 8, 4], odd.Select(l => l.Length));
        Assert.Equal(new byte[] { 90, 140, 200, 255 }, odd[2]);
    }

    [Fact]
    public void Levels_go_down_to_one_pixel()
    {
        Assert.Equal(1, GameTextures.Levels(1, 1));
        Assert.Equal(9, GameTextures.Levels(256, 128));
        Assert.Equal(10, GameTextures.Levels(1000, 3));
        Assert.Equal(512, GameTextures.NearestPowerOfTwo(700));
        Assert.Equal(1024, GameTextures.NearestPowerOfTwo(800));
    }
}
