namespace Petal.Engines.Media.Replay;

/// <summary>
/// The last moments of an MPEG transport stream of H.264, kept in memory one picture group at a time (from one key
/// frame to the next) so a clip can always begin on a key frame. Times are the stream's own presentation times in
/// seconds, which <see cref="ReplayCapture"/> sets to the wall clock since it started.
/// </summary>
public sealed class ReplayVideoRing
{
    internal const int PacketSize = 188;

    private sealed class Gop(double start, int capacity)
    {
        public readonly double Start = start;
        public double Last = start;
        public int Frames;
        public readonly MemoryStream Bytes = new(capacity);
    }

    private readonly object _lock = new();
    private readonly List<Gop> _gops = [];
    private Gop? _current;
    private readonly byte[] _partial = new byte[PacketSize];
    private int _partialCount;
    private byte[]? _pat, _pmt;
    private int _pmtPid = -1, _videoPid = -1;
    private long _lastPts = -1, _wrap;
    private long _bytes;

    /// <param name="keepSeconds">How much is kept: at least this much, from the key frame at or before it.</param>
    public ReplayVideoRing(double keepSeconds) => KeepSeconds = keepSeconds;

    public double KeepSeconds { get; set; }

    /// <summary>
    /// The most memory the pictures may take: past it the oldest go even within <see cref="KeepSeconds"/>, so a long
    /// length at a picture busier than expected never takes more than the PC can spare.
    /// </summary>
    public long MaxBytes { get; set; } = long.MaxValue;

    /// <summary>The time of the newest picture, or NaN before the first key frame.</summary>
    public double Newest
    {
        get
        {
            lock (_lock)
                return _current?.Last ?? (_gops.Count > 0 ? _gops[^1].Last : double.NaN);
        }
    }

    /// <summary>The time of the oldest key frame kept, or NaN.</summary>
    public double Oldest
    {
        get
        {
            lock (_lock)
                return _gops.Count > 0 ? _gops[0].Start : _current?.Start ?? double.NaN;
        }
    }

    /// <summary>Bytes held now.</summary>
    public long Bytes
    {
        get
        {
            lock (_lock)
                return _bytes;
        }
    }

    /// <summary>Pictures held now.</summary>
    public int Frames
    {
        get
        {
            lock (_lock)
                return _gops.Sum(g => g.Frames) + (_current?.Frames ?? 0);
        }
    }

    /// <summary>Takes more of the stream, in pieces of any size.</summary>
    public void Write(ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            while (data.Length > 0)
            {
                if (_partialCount == 0 && data[0] != 0x47)
                {
                    // Out of step: on to the next sync byte.
                    int next = data.IndexOf((byte)0x47);
                    if (next < 0)
                        return;
                    data = data[next..];
                }
                int take = Math.Min(PacketSize - _partialCount, data.Length);
                data[..take].CopyTo(_partial.AsSpan(_partialCount));
                _partialCount += take;
                data = data[take..];
                if (_partialCount == PacketSize)
                {
                    _partialCount = 0;
                    Packet(_partial);
                }
            }
        }
    }

    private void Packet(byte[] p)
    {
        int pid = (p[1] & 0x1F) << 8 | p[2];
        bool unitStart = (p[1] & 0x40) != 0;
        int control = (p[3] >> 4) & 3;
        int payload = 4;
        bool randomAccess = false;
        if ((control & 2) != 0)
        {
            int length = p[4];
            if (length > 0)
                randomAccess = (p[5] & 0x40) != 0;
            payload = 5 + length;
        }
        if ((control & 1) == 0 || payload >= PacketSize)
            payload = PacketSize;

        if (pid == 0)
        {
            _pat = (byte[])p.Clone();
            if (unitStart && payload < PacketSize)
                _pmtPid = ProgramMapPid(p.AsSpan(payload));
            return;
        }
        if (pid == _pmtPid)
        {
            _pmt = (byte[])p.Clone();
            if (unitStart && payload < PacketSize)
                _videoPid = VideoPid(p.AsSpan(payload)) is { } found ? found : _videoPid;
            return;
        }
        if (pid != _videoPid)
            return;

        if (unitStart && Pts(p.AsSpan(payload)) is { } raw)
        {
            double time = Unwrap(raw) / 90000.0;
            if (randomAccess)
            {
                if (_current is not null)
                    Finish(_current);
                _current = new Gop(time, _gops.Count > 0 ? (int)Math.Min(int.MaxValue / 2, _gops[^1].Bytes.Length + _gops[^1].Bytes.Length / 4) : 1 << 20);
            }
            if (_current is not null)
            {
                _current.Frames++;
                _current.Last = Math.Max(_current.Last, time);
            }
        }
        if (_current is null)
            return;
        _current.Bytes.Write(p, 0, PacketSize);
        _bytes += PacketSize;
    }

    private void Finish(Gop gop)
    {
        _gops.Add(gop);
        // The oldest group goes once the next one alone still reaches back far enough.
        double newest = gop.Last;
        while (_gops.Count >= 2 && (_gops[1].Start <= newest - KeepSeconds || _bytes > MaxBytes))
        {
            _bytes -= _gops[0].Bytes.Length;
            _gops.RemoveAt(0);
        }
    }

    /// <summary>Presentation times are 33 bits of 90 kHz and start again every 26.5 hours.</summary>
    private long Unwrap(long raw)
    {
        const long Span = 1L << 33;
        long value = raw + _wrap;
        if (_lastPts >= 0 && value < _lastPts - Span / 2)
        {
            _wrap += Span;
            value += Span;
        }
        _lastPts = Math.Max(_lastPts, value);
        return value;
    }

    private static int ProgramMapPid(ReadOnlySpan<byte> payload)
    {
        int at = 1 + payload[0];
        if (at + 8 > payload.Length || payload[at] != 0)
            return -1;
        int sectionLength = (payload[at + 1] & 0x0F) << 8 | payload[at + 2];
        int end = Math.Min(payload.Length - 4, at + 3 + sectionLength - 4);
        for (int i = at + 8; i + 4 <= end; i += 4)
        {
            int program = payload[i] << 8 | payload[i + 1];
            if (program != 0)
                return (payload[i + 2] & 0x1F) << 8 | payload[i + 3];
        }
        return -1;
    }

    private static int? VideoPid(ReadOnlySpan<byte> payload)
    {
        int at = 1 + payload[0];
        if (at + 12 > payload.Length || payload[at] != 2)
            return null;
        int sectionLength = (payload[at + 1] & 0x0F) << 8 | payload[at + 2];
        int end = Math.Min(payload.Length - 4, at + 3 + sectionLength - 4);
        int infoLength = (payload[at + 10] & 0x0F) << 8 | payload[at + 11];
        for (int i = at + 12 + infoLength; i + 5 <= end;)
        {
            int type = payload[i];
            int pid = (payload[i + 1] & 0x1F) << 8 | payload[i + 2];
            int esInfo = (payload[i + 3] & 0x0F) << 8 | payload[i + 4];
            if (type == 0x1B)
                return pid;
            i += 5 + esInfo;
        }
        return null;
    }

    private static long? Pts(ReadOnlySpan<byte> pes)
    {
        if (pes.Length < 14 || pes[0] != 0 || pes[1] != 0 || pes[2] != 1 || (pes[7] & 0x80) == 0)
            return null;
        return (long)((pes[9] >> 1) & 0x07) << 30 | (long)pes[10] << 22 | (long)(pes[11] >> 1) << 15 | (long)pes[12] << 7 | (long)(pes[13] >> 1);
    }

    /// <summary>
    /// Writes a stream that plays from the key frame at or before <paramref name="from"/> to the end of the group
    /// holding <paramref name="to"/>; null when nothing that old or new is kept. The times say where it really begins
    /// and the last picture in it.
    /// </summary>
    public (double Start, double Last)? Snapshot(double from, double to, Stream output)
    {
        List<Gop> chosen;
        byte[]? pat, pmt;
        lock (_lock)
        {
            var all = _current is null ? _gops.ToList() : [.. _gops, _current];
            if (all.Count == 0 || _pat is null || _pmt is null)
                return null;
            int first = 0;
            for (int i = 0; i < all.Count; i++)
                if (all[i].Start <= from)
                    first = i;
            chosen = all.Skip(first).TakeWhile(g => g.Start < to).ToList();
            if (chosen.Count == 0)
                return null;
            pat = _pat;
            pmt = _pmt;
            // The bytes are copied under the lock: the group being written grows meanwhile.
            output.Write(pat);
            output.Write(pmt);
            foreach (var gop in chosen)
                output.Write(gop.Bytes.GetBuffer(), 0, (int)gop.Bytes.Length);
            return (chosen[0].Start, chosen[^1].Last);
        }
    }

    /// <summary>Forgets everything kept (a new stream begins).</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _gops.Clear();
            _current = null;
            _partialCount = 0;
            _pat = _pmt = null;
            _pmtPid = _videoPid = -1;
            _lastPts = -1;
            _wrap = 0;
            _bytes = 0;
        }
    }
}
