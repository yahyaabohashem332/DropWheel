using System;
using System.Diagnostics;

namespace Petal.Shell;

/// <summary>
/// How long a preview may take. File Explorer waits on its thumbnail process, and a slow file (a huge model, a deep
/// design file) would keep that process busy for the whole folder: past the time given, the next check throws
/// <see cref="TimeoutException"/>, which no reader here catches, and Explorer shows the file's icon. Checked by stream
/// reads and by the loops that do the work; free when no time was given (the app's own previews).
/// </summary>
internal static class Budget
{
    [ThreadStatic]
    private static long _until;

    [ThreadStatic]
    private static int _ticks;

    /// <summary>Gives the work on this thread <paramref name="time"/>; disposing ends it.</summary>
    public static Scope Start(TimeSpan time)
    {
        var before = _until;
        long until = Stopwatch.GetTimestamp() + (long)(time.TotalSeconds * Stopwatch.Frequency);
        // Within a shorter time already given, that one stands.
        _until = before != 0 ? Math.Min(before, until) : until;
        _ticks = 0;
        return new Scope(before);
    }

    /// <summary>A step of work: every few thousand, the clock is looked at.</summary>
    public static void Tick()
    {
        if (_until != 0 && (++_ticks & 4095) == 0)
            Check();
    }

    /// <summary>Looks at the clock now (a stream read, which may itself be slow).</summary>
    public static void Check()
    {
        if (_until != 0 && Stopwatch.GetTimestamp() > _until)
            throw new TimeoutException("The preview took too long.");
    }

    public readonly struct Scope(long before) : IDisposable
    {
        public void Dispose() => _until = before;
    }
}
