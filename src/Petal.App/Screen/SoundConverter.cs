using NAudio.Wave;

namespace Petal.App.Screen;

/// <summary>
/// Sound from one device made like another's (its rate, channels and samples), for a recording that goes on from a new
/// device after its own went away: the file keeps the format it began with. Chunk by chunk, carrying the resampling's
/// place across them, so the joins don't click.
/// </summary>
internal sealed class SoundConverter
{
    private readonly WaveFormat _from;
    private readonly WaveFormat _to;
    private readonly double _step;
    private float[]? _last;
    private double _at;

    public SoundConverter(WaveFormat from, WaveFormat to)
    {
        if (!Readable(from) || !Readable(to))
            throw new ArgumentException($"Sound as {from} can't be made into {to}.");
        _from = from;
        _to = to;
        _step = (double)from.SampleRate / to.SampleRate;
    }

    /// <summary>The same sound already: nothing to convert.</summary>
    public static bool Same(WaveFormat a, WaveFormat b) =>
        a.SampleRate == b.SampleRate && a.Channels == b.Channels && a.BitsPerSample == b.BitsPerSample && IsFloat(a) == IsFloat(b);

    /// <summary>Floating-point or whole-number samples of 16, 24 or 32 bits, as WASAPI gives them.</summary>
    public static bool Readable(WaveFormat f) =>
        f.Channels > 0 && f.SampleRate > 0 && (IsFloat(f) ? f.BitsPerSample == 32 : f.BitsPerSample is 16 or 24 or 32);

    internal static bool IsFloat(WaveFormat f) =>
        f.Encoding == WaveFormatEncoding.IeeeFloat
        || f is WaveFormatExtensible x && x.SubFormat == FloatSamples;

    /// <summary>KSDATAFORMAT_SUBTYPE_IEEE_FLOAT: what WASAPI's extensible format names for floating-point samples.</summary>
    private static readonly Guid FloatSamples = new("00000003-0000-0010-8000-00aa00389b71");

    public byte[] Convert(byte[] buffer, int count)
    {
        int frames = count / _from.BlockAlign;
        int channels = _to.Channels;
        // The frames in the new device's samples, with its channels laid out as the file's, after the last one of the chunk before.
        int carried = _last is null ? 0 : 1;
        var source = new float[(frames + carried) * channels];
        if (_last is not null)
            Array.Copy(_last, source, channels);
        var frame = new float[_from.Channels];
        for (int i = 0; i < frames; i++)
        {
            for (int c = 0; c < _from.Channels; c++)
                frame[c] = Sample(_from, buffer, i * _from.BlockAlign + c * (_from.BitsPerSample / 8));
            for (int c = 0; c < channels; c++)
                source[(i + carried) * channels + c] = Channel(frame, c, channels);
        }
        int total = frames + carried;
        if (total == 0)
            return [];
        // Each sample of the file's rate, between the two of the device's it falls between.
        var output = new List<float>((int)(frames / _step + 2) * channels);
        double t = _at;
        while (t <= total - 1)
        {
            int i = (int)t;
            double f = t - i;
            for (int c = 0; c < channels; c++)
            {
                float a = source[i * channels + c];
                float b = i + 1 < total ? source[(i + 1) * channels + c] : a;
                output.Add((float)(a + (b - a) * f));
            }
            t += _step;
        }
        // The next chunk starts from this one's last frame, kept as its first: the place is counted from there.
        _at = t - (total - 1);
        _last = new float[channels];
        Array.Copy(source, (total - 1) * channels, _last, 0, channels);
        var bytes = new byte[output.Count * (_to.BitsPerSample / 8)];
        for (int i = 0; i < output.Count; i++)
            Write(_to, bytes, i * (_to.BitsPerSample / 8), output[i]);
        return bytes;
    }

    /// <summary>The file's channel <paramref name="c"/> of <paramref name="count"/> from the device's frame.</summary>
    private static float Channel(float[] frame, int c, int count)
    {
        if (frame.Length == count)
            return frame[c];
        if (count == 1)
            return frame.Length >= 2 ? (frame[0] + frame[1]) / 2 : frame[0];
        if (frame.Length == 1)
            return frame[0];
        return c < frame.Length ? frame[c] : (frame[0] + frame[1]) / 2;
    }

    private static float Sample(WaveFormat f, byte[] b, int at) => IsFloat(f)
        ? BitConverter.ToSingle(b, at)
        : f.BitsPerSample switch
        {
            16 => BitConverter.ToInt16(b, at) / 32768f,
            24 => ((b[at] | b[at + 1] << 8 | (sbyte)b[at + 2] << 16)) / 8388608f,
            _ => BitConverter.ToInt32(b, at) / 2147483648f,
        };

    private static void Write(WaveFormat f, byte[] b, int at, float value)
    {
        if (IsFloat(f))
        {
            BitConverter.TryWriteBytes(b.AsSpan(at, 4), value);
            return;
        }
        value = Math.Clamp(value, -1f, 1f);
        switch (f.BitsPerSample)
        {
            case 16:
                BitConverter.TryWriteBytes(b.AsSpan(at, 2), (short)Math.Round(value * 32767));
                break;
            case 24:
                int v = (int)Math.Round(value * 8388607);
                b[at] = (byte)v;
                b[at + 1] = (byte)(v >> 8);
                b[at + 2] = (byte)(v >> 16);
                break;
            default:
                BitConverter.TryWriteBytes(b.AsSpan(at, 4), (int)Math.Round(value * 2147483647.0));
                break;
        }
    }
}
