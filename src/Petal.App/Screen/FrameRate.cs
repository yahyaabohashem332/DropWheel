namespace Petal.App.Screen;

/// <summary>
/// The pictures a window shows a second, from the moments they reached the screen: how many in the last second, and
/// the "1% low", the rate of the slowest hundredth of the last ten seconds' frames (what a stutter feels like).
/// </summary>
internal sealed class FrameRate
{
    private static readonly TimeSpan Kept = TimeSpan.FromSeconds(10);
    private readonly Queue<TimeSpan> _frames = new();
    private readonly object _gate = new();

    public void Add(TimeSpan at)
    {
        lock (_gate)
        {
            // A moment from before the last one (a new window) starts afresh.
            if (_frames.Count > 0 && at < _frames.Last())
                _frames.Clear();
            _frames.Enqueue(at);
            while (_frames.Count > 0 && at - _frames.Peek() > Kept)
                _frames.Dequeue();
        }
    }

    public void Clear()
    {
        lock (_gate)
            _frames.Clear();
    }

    /// <summary>Frames shown in the second before <paramref name="now"/>; null before the first.</summary>
    public int? PerSecond(TimeSpan now)
    {
        lock (_gate)
        {
            if (_frames.Count == 0)
                return null;
            return _frames.Count(f => f > now - TimeSpan.FromSeconds(1) && f <= now);
        }
    }

    /// <summary>The 1% low over the last ten seconds, once there are frames enough to say (fifty).</summary>
    public double? OnePercentLow(TimeSpan now)
    {
        List<double> gaps;
        lock (_gate)
        {
            var recent = _frames.Where(f => f > now - Kept && f <= now).ToList();
            gaps = new List<double>(recent.Count);
            for (int i = 1; i < recent.Count; i++)
                gaps.Add((recent[i] - recent[i - 1]).TotalSeconds);
        }
        if (gaps.Count < 50)
            return null;
        gaps.Sort((a, b) => b.CompareTo(a));
        int slowest = Math.Max(1, gaps.Count / 100);
        double mean = gaps.Take(slowest).Average();
        return mean > 0 ? 1 / mean : null;
    }

    /// <summary>The colour a rate is shown in: smooth from 60, playable from 30, slow under.</summary>
    public static string Grade(int perSecond) => perSecond >= 60 ? "smooth" : perSecond >= 30 ? "playable" : "slow";
}
