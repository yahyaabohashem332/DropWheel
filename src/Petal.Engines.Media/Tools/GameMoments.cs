using System.Text;

namespace Petal.Engines.Media;

/// <summary>
/// Finds the moments of a gameplay recording that make good short clips, the way a streamer's editor would: where the
/// game bursts out (the sound jumps and stays loud: a goal, an explosion, a win), where the picture moves fast (a
/// chase, a fight, a race), and where the player cries out ("no way", "let's go", "يا سلام", laughter). Each is judged
/// against the recording's own usual: a loud game is not loud all the time. A clip shows the build-up and then the
/// payoff (the moment about two thirds of the way in) and ends once it calms down, never in the middle of a word. The
/// best are kept apart: no two overlap.
/// </summary>
public static class GameMoments
{
    /// <summary>The time the recording is judged in, in seconds.</summary>
    internal const double Step = 0.25;

    /// <summary>The share of a clip before its strongest moment.</summary>
    internal const double BuildUp = 0.65;

    /// <summary>The best moments, the best first: <paramref name="count"/> of them, then up to <paramref name="spare"/> more.</summary>
    /// <param name="levels">How loud the sound is.</param>
    /// <param name="motion">How much the picture changes; without it only the sound and the voice are judged.</param>
    /// <param name="segments">What was said, with the words' own times; empty when nothing was.</param>
    public static IReadOnlyList<Moment> Find(SoundLevels? levels, PictureMotion? motion, IReadOnlyList<TranscriptSegment> segments, ShortLength length, int count, int spare = 0)
    {
        var words = ShortMoments.Clean(segments);
        double duration = Math.Max(Math.Max(levels?.Length ?? 0, motion?.Length ?? 0), words.Count > 0 ? words[^1].End : 0);
        if (duration < 4)
            return [];
        var curve = Excitement.Of(levels, motion, words, duration);
        var (shortest, longest, ideal) = ShortMoments.Range(length);
        // A recording shorter than the clip asked for gives its best stretch.
        if (duration < shortest)
            (shortest, longest, ideal) = (Math.Max(3, duration * 0.6), duration, duration);
        var candidates = new List<Candidate>();
        foreach (int peak in curve.Peaks(shortest))
            if (Best(curve, words, peak, shortest, longest, ideal, duration) is { } c)
                candidates.Add(c);
        var picked = new List<Candidate>();
        foreach (var c in candidates.OrderByDescending(c => c.Total))
        {
            if (picked.Count >= count + spare)
                break;
            if (picked.Any(p => Math.Max(0, Math.Min(p.End, c.End) - Math.Max(p.Start, c.Start)) > 0.2 * Math.Min(p.End - p.Start, c.End - c.Start)))
                continue;
            picked.Add(c);
        }
        return picked.Select(c => ToMoment(c, curve, words)).ToList();
    }

    private sealed record Candidate(double Start, double End, int Peak, double Total);

    /// <summary>The best clip around a strong moment: of a length near the one wanted, starting in the calm before it and ending once it calms down.</summary>
    private static Candidate? Best(Excitement curve, List<ShortMoments.Word> words, int peak, double shortest, double longest, double ideal, double duration)
    {
        double at = curve.Time(peak);
        Candidate? best = null;
        foreach (double wanted in (double[])[shortest, ideal, longest])
        {
            double span = Math.Min(wanted, duration);
            double start = Math.Clamp(at - span * BuildUp, 0, Math.Max(0, duration - span));
            double end = Math.Min(duration, start + span);
            start = Snap(curve, words, start, Math.Max(0, start - 2), Math.Min(at - 1, start + 2), true);
            end = Snap(curve, words, end, Math.Max(at + 1.5, end - 2), Math.Min(duration, end + 2), false);
            double length = end - start;
            if (length < shortest - 2.01 || length > longest + 2.01)
                continue;
            double total = 0.6 * curve.Value(peak) + 0.4 * curve.TopThird(start, end) - 0.25 * Math.Abs(length - ideal) / ideal
                           // Cut off while it is still going on: the payoff is missed.
                           - 0.3 * Math.Max(0, curve.At(end) - curve.TopThird(start, end) * 0.6);
            if (best is null || total > best.Total)
                best = new Candidate(start, end, peak, total);
        }
        return best;
    }

    /// <summary>
    /// A clip's edge near <paramref name="near"/>, between <paramref name="from"/> and <paramref name="to"/>: where it
    /// is calmest, never inside a word, a start before a sentence rather than in one.
    /// </summary>
    private static double Snap(Excitement curve, List<ShortMoments.Word> words, double near, double from, double to, bool isStart)
    {
        if (to <= from)
            return Math.Clamp(near, Math.Min(from, to), Math.Max(from, to));
        double best = near, bestCost = double.MaxValue;
        for (double t = from; t <= to + 1e-9; t += Step)
        {
            double cost = curve.At(t) + 0.15 * Math.Abs(t - near);
            foreach (var w in words)
            {
                if (w.Start > t + 0.3)
                    break;
                // Inside a word, or too close to one.
                if (t > w.Start - 0.08 && t < w.End + 0.08)
                    cost += 10;
            }
            if (cost < bestCost)
            {
                bestCost = cost;
                best = t;
            }
        }
        return Math.Round(OutOfWords(words, best, isStart), 3);
    }

    /// <summary>A time inside a word moved to the gap before it (a clip's start) or after it (its end), so no word is clipped.</summary>
    internal static double OutOfWords(List<ShortMoments.Word> words, double t, bool before)
    {
        for (int i = 0; i < words.Count; i++)
        {
            var w = words[i];
            if (w.Start > t)
                break;
            if (t <= w.Start || t >= w.End)
                continue;
            if (before)
                return i > 0 ? Math.Max(words[i - 1].End, (words[i - 1].End + w.Start) / 2) : Math.Max(0, w.Start - 0.05);
            return i + 1 < words.Count ? Math.Min(words[i + 1].Start, (w.End + words[i + 1].Start) / 2) : w.End + 0.05;
        }
        return t;
    }

    private static Moment ToMoment(Candidate c, Excitement curve, List<ShortMoments.Word> words)
    {
        var said = words.Where(w => w.Start >= c.Start - 0.05 && w.End <= c.End + 0.05)
            .Select(w => new SpokenWord(w.Text.Replace(ShortMoments.LaughMark, ""), w.Start, w.End)).ToList();
        var reasons = curve.Reasons(c.Peak);
        var opening = new StringBuilder();
        foreach (var w in said)
        {
            opening.Append(opening.Length > 0 ? " " : "").Append(w.Text);
            if (ShortMoments.EndsSentence(w.Text))
                break;
        }
        return new Moment(c.Start, c.End, Score(c.Total), reasons, said) { Opening = opening.ToString(), Raw = c.Total };
    }

    /// <summary>The judgement as a score from 1 to 99.</summary>
    internal static int Score(double total) => (int)Math.Round(Math.Clamp(100 * (1 - Math.Exp(-Math.Max(0, total) / 1.6)), 1, 99));

    // ---------- the excitement ----------

    /// <summary>Words a player cries out, as <see cref="ShortMoments.Key"/> writes them with each run of a letter once ("nooo" is "no").</summary>
    internal static readonly HashSet<string> CriesOut = new(new[]
    {
        "wow", "whoa", "woah", "omg", "bro", "dude", "clutch", "insane", "crazy", "holy", "letsgo", "unbelievable", "incredible",
        "boom", "damn", "dang", "ez", "gg", "noway",
        "سلام", "والله", "يلا", "ياه", "مستحيل", "جنون", "اركض", "روعه", "ويلي", "ياربي", "يارب", "بطل",
        "vay", "oha", "hadi", "vamos", "dios", "allez", "incroyable", "wah", "gila", "ayo",
    }.Select(Cry), StringComparer.Ordinal);

    /// <summary>Words said all the time that are a cry only when drawn out ("nooo"), shouted or exclaimed.</summary>
    internal static readonly HashSet<string> CriesWhenLong = new(new[]
    {
        "no", "yes", "yeah", "go", "oh", "what", "run", "nice", "wait", "لا", "يا", "اه", "شو", "ايش", "yok", "si", "oui", "non",
    }.Select(Cry), StringComparer.Ordinal);

    /// <summary>A word as it is looked up among the cries: every run of a letter once ("noooo" is "no", "يااااه" is "ياه").</summary>
    internal static string Cry(string key)
    {
        var sb = new StringBuilder(key.Length);
        foreach (char c in key)
            if (sb.Length == 0 || sb[^1] != c)
                sb.Append(c);
        return sb.ToString();
    }

    /// <summary>How much a word is a cry: 0 for an ordinary word.</summary>
    internal static double CryOf(string text, string key, bool shouted)
    {
        var once = Cry(key);
        bool drawnOut = key.Length >= once.Length + 2;
        bool exclaimed = text.Contains('!');
        double cry = CriesOut.Contains(once) ? 0.6 : CriesWhenLong.Contains(once) && (drawnOut || shouted || exclaimed) ? 0.5 : 0;
        if (exclaimed)
            cry += 0.4;
        if (shouted)
            cry += 0.4;
        return cry;
    }

    /// <summary>How exciting each quarter of a second is, and why.</summary>
    internal sealed class Excitement
    {
        private readonly double[] _value;
        private readonly double[] _loud, _rise, _move, _voice;
        private readonly bool[] _laugh;

        private Excitement(double[] value, double[] loud, double[] rise, double[] move, double[] voice, bool[] laugh)
        {
            (_value, _loud, _rise, _move, _voice, _laugh) = (value, loud, rise, move, voice, laugh);
        }

        public int Count => _value.Length;

        public double Time(int i) => (i + 0.5) * Step;

        public double Value(int i) => _value[Math.Clamp(i, 0, _value.Length - 1)];

        public double At(double t) => Value((int)(t / Step));

        /// <summary>The mean of the top third of a stretch: how much happens in it, without the calm around it.</summary>
        public double TopThird(double from, double to)
        {
            int a = Math.Clamp((int)(from / Step), 0, Count - 1), b = Math.Clamp((int)Math.Ceiling(to / Step), a + 1, Count);
            var part = _value[a..b].OrderByDescending(v => v).ToArray();
            int n = Math.Max(1, part.Length / 3);
            return part.Take(n).Average();
        }

        public static Excitement Of(SoundLevels? levels, PictureMotion? motion, List<ShortMoments.Word> words, double duration)
        {
            int n = Math.Max(1, (int)Math.Ceiling(duration / Step));
            var loud = new double[n];
            var move = new double[n];
            var voice = new double[n];
            var laugh = new bool[n];
            for (int i = 0; i < n; i++)
            {
                double t = i * Step;
                loud[i] = levels is { Count: > 0 } ? levels.Mean(t, t + Step) : 0;
                move[i] = motion is { Count: > 0 } ? motion.Mean(t, t + Step) : 0;
            }
            // How much louder than in the two seconds before: a burst.
            var rise = new double[n];
            for (int i = 0; i < n; i++)
            {
                double low = double.MaxValue;
                for (int k = Math.Max(0, i - 8); k < i; k++)
                    low = Math.Min(low, loud[k]);
                rise[i] = low == double.MaxValue ? 0 : Math.Max(0, loud[i] - low);
            }
            double speech = levels?.Speech ?? -20;
            foreach (var w in words)
            {
                int i = Math.Clamp((int)(w.Start / Step), 0, n - 1);
                bool laughs = w.Text.EndsWith(ShortMoments.LaughMark, StringComparison.Ordinal)
                              || w.Key.Length >= 4 && (w.Key.StartsWith("haha", StringComparison.Ordinal) || w.Key.All(c => c == 'ه'));
                // Said loud: a shout.
                bool shouted = levels is not null && levels.Mean(w.Start, Math.Max(w.Start + 0.1, w.End)) > speech + 6;
                double cry = CryOf(w.Text, w.Key, shouted);
                if (laughs)
                {
                    cry += 0.8;
                    laugh[i] = true;
                }
                voice[i] += cry;
            }
            var zLoud = Above(loud, 1.5);
            var zRise = Above(rise, 1.5);
            var zMove = Above(move, 0.004);
            var raw = new double[n];
            for (int i = 0; i < n; i++)
                raw[i] = 0.4 * Math.Min(zLoud[i], 4) + 0.3 * Math.Min(zRise[i], 4) + 0.45 * Math.Min(zMove[i], 4) + 0.8 * Math.Min(voice[i], 2);
            // Steadied over a second and a half: a moment, not a single frame.
            var value = new double[n];
            for (int i = 0; i < n; i++)
            {
                double sum = 0;
                int c = 0;
                for (int k = Math.Max(0, i - 3); k <= Math.Min(n - 1, i + 3); k++)
                {
                    sum += raw[k];
                    c++;
                }
                value[i] = sum / c;
            }
            return new Excitement(value, zLoud, zRise, zMove, voice, laugh);
        }

        /// <summary>How far above the recording's usual each value is, in its usual spread (never less than <paramref name="least"/>); 0 for at or under it.</summary>
        internal static double[] Above(double[] values, double least)
        {
            var sorted = (double[])values.Clone();
            Array.Sort(sorted);
            double median = sorted[sorted.Length / 2];
            var deviations = values.Select(v => Math.Abs(v - median)).OrderBy(d => d).ToArray();
            double spread = Math.Max(least, 1.4826 * deviations[deviations.Length / 2]);
            return values.Select(v => Math.Max(0, (v - median) / spread)).ToArray();
        }

        /// <summary>
        /// The strongest moments: each the highest within half the shortest clip either side, and above most of the
        /// recording (its top two fifths).
        /// </summary>
        public IEnumerable<int> Peaks(double shortest)
        {
            int reach = Math.Max(2, (int)(shortest / 2 / Step));
            var sorted = _value.OrderBy(v => v).ToArray();
            double floor = sorted[(int)(sorted.Length * 0.6)];
            for (int i = 0; i < Count; i++)
            {
                double v = _value[i];
                if (v <= floor || v <= 0.05)
                    continue;
                bool highest = true;
                for (int k = Math.Max(0, i - reach); k <= Math.Min(Count - 1, i + reach) && highest; k++)
                    highest = _value[k] < v || _value[k] == v && k >= i;
                if (highest)
                    yield return i;
            }
        }

        /// <summary>Why the moment around <paramref name="peak"/> stands out (within two seconds of it), the strongest first.</summary>
        public IReadOnlyList<MomentReason> Reasons(int peak)
        {
            double move = 0, burst = 0, voice = 0;
            bool laughs = false;
            for (int k = Math.Max(0, peak - 8); k <= Math.Min(Count - 1, peak + 8); k++)
            {
                move = Math.Max(move, _move[k]);
                burst = Math.Max(burst, Math.Max(_loud[k], _rise[k]));
                voice += _voice[k];
                laughs |= _laugh[k];
            }
            var reasons = new List<(MomentReason Reason, double Strength)>();
            if (move >= 1.5)
                reasons.Add((MomentReason.Action, move));
            if (burst >= 2)
                reasons.Add((MomentReason.Peak, burst));
            if (voice >= 0.9)
                reasons.Add((MomentReason.Reaction, 1 + voice));
            if (laughs)
                reasons.Add((MomentReason.Laughter, 2.5));
            if (reasons.Count == 0)
                reasons.Add((MomentReason.Lively, 1));
            return reasons.OrderByDescending(r => r.Strength).Take(3).Select(r => r.Reason).ToList();
        }
    }
}
