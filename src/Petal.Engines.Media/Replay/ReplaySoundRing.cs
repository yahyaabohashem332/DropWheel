using System.Text;

namespace Petal.Engines.Media.Replay;

/// <summary>How a device's sound is laid out: samples a second, channels, and 16-bit whole numbers or 32-bit floats.</summary>
public sealed record SoundLayout(int SampleRate, int Channels, int BitsPerSample, bool Float)
{
    public int FrameBytes => Channels * BitsPerSample / 8;
}

/// <summary>
/// The last moments of a device's sound, each piece placed by when it was heard on the same clock as the pictures.
/// Windows hands the PC's sound over only while something plays: what lies between is silence, written as such.
/// </summary>
public sealed class ReplaySoundRing
{
    private readonly object _lock = new();
    private readonly List<(double Start, byte[] Data)> _pieces = [];
    private double _next = double.NaN;
    private double _drift;

    public ReplaySoundRing(SoundLayout layout, double keepSeconds)
    {
        if (layout.FrameBytes <= 0 || layout.SampleRate <= 0)
            throw new ArgumentException("A sound needs samples and channels.", nameof(layout));
        Layout = layout;
        KeepSeconds = keepSeconds;
    }

    public SoundLayout Layout { get; }

    public double KeepSeconds { get; set; }

    /// <summary>
    /// A piece just heard: <paramref name="heardAt"/> is the clock when it arrived, which is when its last sample
    /// played. Pieces that follow on without a gap are laid end to end, whatever the moment each arrived; the sound card's
    /// clock and the PC's drift apart by a few seconds a day, so once the pieces' arrivals are 20 ms off on average they
    /// move by that much at once. After a pause the clock places them.
    /// </summary>
    public void Write(ReadOnlySpan<byte> data, double heardAt)
    {
        int frames = data.Length / Layout.FrameBytes;
        if (frames == 0)
            return;
        double length = (double)frames / Layout.SampleRate;
        double measured = heardAt - length;
        lock (_lock)
        {
            double start;
            if (!double.IsNaN(_next) && Math.Abs(measured - _next) < 0.1)
            {
                _drift = _drift * 0.98 + (measured - _next) * 0.02;
                start = _next;
                if (Math.Abs(_drift) > 0.02)
                {
                    start += _drift;
                    _drift = 0;
                }
            }
            else
            {
                start = measured;
                _drift = 0;
            }
            _pieces.Add((start, data[..(frames * Layout.FrameBytes)].ToArray()));
            _next = start + length;
            while (_pieces.Count > 0 && _pieces[0].Start + (double)_pieces[0].Data.Length / Layout.FrameBytes / Layout.SampleRate < _next - KeepSeconds - 5)
                _pieces.RemoveAt(0);
        }
    }

    /// <summary>Seconds of sound held now.</summary>
    public double Held
    {
        get
        {
            lock (_lock)
                return _pieces.Sum(p => (double)p.Data.Length / Layout.FrameBytes / Layout.SampleRate);
        }
    }

    /// <summary>A WAV of exactly <paramref name="from"/> to <paramref name="to"/>, silent where nothing was heard.</summary>
    public void WriteWav(double from, double to, Stream output)
    {
        int frameBytes = Layout.FrameBytes;
        long frames = Math.Max(0, (long)Math.Round((to - from) * Layout.SampleRate));
        long dataBytes = frames * frameBytes;
        if (dataBytes > uint.MaxValue - 64)
            throw new ArgumentOutOfRangeException(nameof(to), "Too long for a WAV.");
        var body = new byte[dataBytes];
        lock (_lock)
        {
            foreach (var (start, data) in _pieces)
            {
                long at = (long)Math.Round((start - from) * Layout.SampleRate);
                long count = data.Length / frameBytes;
                long skip = Math.Max(0, -at);
                long end = Math.Min(frames, at + count);
                if (end <= Math.Max(0, at))
                    continue;
                long first = Math.Max(0, at);
                Buffer.BlockCopy(data, (int)(skip * frameBytes), body, (int)(first * frameBytes), (int)((end - first) * frameBytes));
            }
        }
        using var writer = new BinaryWriter(output, Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write((uint)(36 + dataBytes));
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16u);
        writer.Write((ushort)(Layout.Float ? 3 : 1));
        writer.Write((ushort)Layout.Channels);
        writer.Write((uint)Layout.SampleRate);
        writer.Write((uint)(Layout.SampleRate * frameBytes));
        writer.Write((ushort)frameBytes);
        writer.Write((ushort)Layout.BitsPerSample);
        writer.Write("data"u8);
        writer.Write((uint)dataBytes);
        writer.Write(body);
    }

    public void Clear()
    {
        lock (_lock)
        {
            _pieces.Clear();
            _next = double.NaN;
            _drift = 0;
        }
    }
}
