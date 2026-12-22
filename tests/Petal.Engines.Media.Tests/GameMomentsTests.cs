using Xunit.Abstractions;

namespace Petal.Engines.Media.Tests;

/// <summary>Make Shorts for gameplay: the moments found by the sound, the picture and the player's cries, and the tall layout.</summary>
[Collection("Models")]
public sealed class GameMomentsTests(ITestOutputHelper output)
{
    /// <summary>A recording's sound, 20 levels a second: a steady game around −30 dB, louder where asked.</summary>
    private static SoundLevels Sound(double seconds, params (double From, double To, double Db)[] bursts)
    {
        var random = new Random(7);
        var db = new float[(int)(seconds * SoundLevels.PerSecond)];
        for (int i = 0; i < db.Length; i++)
        {
            double t = i / (double)SoundLevels.PerSecond;
            db[i] = (float)(-30 + random.NextDouble() * 4 - 2);
            foreach (var (from, to, level) in bursts)
                if (t >= from && t < to)
                    db[i] = (float)(level + random.NextDouble() * 2 - 1);
        }
        return new SoundLevels(db);
    }

    /// <summary>A recording's picture, 4 changes a second: a little all the time, more where asked.</summary>
    private static PictureMotion Picture(double seconds, params (double From, double To, double Change)[] action)
    {
        var random = new Random(11);
        var change = new float[(int)(seconds * PictureMotion.Rate)];
        for (int i = 0; i < change.Length; i++)
        {
            double t = i / PictureMotion.Rate;
            change[i] = (float)(0.02 + random.NextDouble() * 0.01);
            foreach (var (from, to, c) in action)
                if (t >= from && t < to)
                    change[i] = (float)c;
        }
        return new PictureMotion(change);
    }

    [Fact]
    public void A_burst_of_sound_and_action_is_the_moment_shown_after_its_build_up()
    {
        var found = GameMoments.Find(Sound(300, (150, 153, -8)), Picture(300, (148, 154, 0.14)), [], ShortLength.Quick, 1);
        var best = Assert.Single(found);
        output.WriteLine($"{best.Start:0.00}–{best.End:0.00} {best.Score} {string.Join(",", best.Reasons)}");
        Assert.InRange(best.Length, 10, 32);
        // The burst is in it, with more of the clip before it than after: the build-up, then the payoff.
        Assert.True(best.Start < 149 && best.End > 153.5, "the burst is cut");
        Assert.True(151 - best.Start > best.End - 152, "no build-up");
        Assert.Contains(MomentReason.Action, best.Reasons);
        Assert.Contains(MomentReason.Peak, best.Reasons);
        Assert.InRange(best.Score, 60, 99);
    }

    [Fact]
    public void Two_bursts_give_two_clips_apart_the_bigger_first()
    {
        var found = GameMoments.Find(Sound(400, (80, 83, -12), (300, 304, -4)), Picture(400, (80, 83, 0.08), (299, 305, 0.16)), [], ShortLength.Quick, 2);
        Assert.Equal(2, found.Count);
        Assert.True(found[0].Start > 250, "the bigger burst is not first");
        Assert.True(found[1].End < 120);
        Assert.True(found[0].Score > found[1].Score);
    }

    [Fact]
    public void A_steady_recording_has_no_strong_moment()
    {
        var found = GameMoments.Find(Sound(200), Picture(200), [], ShortLength.Quick, 3);
        Assert.All(found, m => Assert.True(m.Score < 50, $"{m.Start:0}: {m.Score}"));
    }

    [Fact]
    public void A_cry_is_found_and_a_clip_never_starts_or_ends_in_a_word()
    {
        var words = new List<SpokenWord>();
        // Talk all through, a word every 0.4 s, and a cry at 100 s.
        string[] said = ["we", "go", "left", "then", "up", "the", "hill", "and", "wait"];
        for (double t = 0.2; t < 200; t += 0.4)
            words.Add(new SpokenWord(Math.Abs(t - 100.2) < 0.01 ? "NOOOO!" : t > 100.5 && t < 101 ? "way!" : said[words.Count % said.Length], t, t + 0.3));
        var segments = new List<TranscriptSegment> { new(TimeSpan.Zero, TimeSpan.FromSeconds(200), "") { Words = words } };
        var best = GameMoments.Find(Sound(200, (100, 101.5, -14)), Picture(200), segments, ShortLength.Quick, 1)[0];
        output.WriteLine($"{best.Start:0.00}–{best.End:0.00} {string.Join(",", best.Reasons)}");
        Assert.InRange(100.2, best.Start, best.End);
        Assert.Contains(MomentReason.Reaction, best.Reasons);
        foreach (double edge in (double[])[best.Start, best.End])
            Assert.DoesNotContain(words, w => edge > w.Start && edge < w.End);
        Assert.Contains(best.Words, w => w.Text == "NOOOO!");
    }

    [Fact]
    public void Cries_are_read_drawn_out_and_ordinary_words_are_not()
    {
        Assert.Equal("no", GameMoments.Cry("noooo"));
        Assert.Equal("ياه", GameMoments.Cry("يااااه"));
        Assert.True(GameMoments.CryOf("Noooo", "noooo", false) > 0);
        Assert.True(GameMoments.CryOf("wow", "wow", false) > 0);
        Assert.True(GameMoments.CryOf("والله", "والله", false) > 0);
        Assert.Equal(0, GameMoments.CryOf("no", "no", false));
        Assert.Equal(0, GameMoments.CryOf("table", "table", false));
        Assert.True(GameMoments.CryOf("no", "no", true) > 0);
    }

    // ---------- the layout ----------

    private static SeenFace Face(double x, double y, double h) => new(x - h * 0.4, y - h / 2, h * 0.8, h, 0);

    [Fact]
    public void A_small_face_that_stays_put_is_the_players_camera()
    {
        var frames = Enumerable.Range(0, 32).Select(f => new List<SeenFace> { Face(0.86 + (f % 3) * 0.002, 0.8, 0.12) }).ToList();
        var camera = GameFraming.FindCamera(frames);
        Assert.NotNull(camera);
        Assert.InRange(camera!.CentreX, 0.85, 0.87);
        Assert.InRange(camera.Height, 0.11, 0.13);
        // A face filling the picture is a talk; one that moves about is someone in the game.
        Assert.Null(GameFraming.FindCamera(Enumerable.Range(0, 32).Select(_ => new List<SeenFace> { Face(0.5, 0.45, 0.45) }).ToList()));
        Assert.Null(GameFraming.FindCamera(Enumerable.Range(0, 32).Select(f => new List<SeenFace> { Face(0.2 + f * 0.02, 0.5, 0.1) }).ToList()));
        // One seen now and then is not a camera.
        Assert.Null(GameFraming.FindCamera(Enumerable.Range(0, 32).Select(f => f % 2 == 0 ? new List<SeenFace> { Face(0.86, 0.8, 0.12) } : []).ToList()));
    }

    [Fact]
    public void The_camera_is_shown_head_and_shoulders_inside_the_picture()
    {
        var camera = new CameraBox(0.82, 0.7, 0.08, 0.14);
        var (x, y, w, h) = GameFraming.CameraCrop(camera, 1920, 1080, 1080 / 692.0);
        Assert.Equal(1080 / 692.0, w / (double)h, 1);
        Assert.InRange(h, 380, 430);
        Assert.True(x >= 0 && y >= 0 && x + w <= 1920 && y + h <= 1080);
        // The face is in it.
        Assert.InRange(camera.CentreX * 1920, x, x + w);
        Assert.InRange(camera.CentreY * 1080, y, y + h);
    }

    [Fact]
    public void The_window_follows_the_action_and_holds_still_when_little_moves()
    {
        // The action on the right for ten seconds, then nothing.
        var frames = Enumerable.Range(0, 80).Select(f => f < 40 ? (0.05, 0.85) : (0.0, 0.5)).ToList();
        var keys = GameFraming.Follow(frames, 0.316);
        Assert.True(keys[0].X > 0.7, $"{keys[0].X}");
        Assert.True(keys.All(k => k.X > 0.7), "the window went back to the middle while nothing moved");
        Assert.Equal(0.5, Assert.Single(GameFraming.Follow(Enumerable.Range(0, 20).Select(_ => (0.0, 0.5)).ToList(), 0.316)).X);
        // Change all across the picture: the middle.
        var columns = Enumerable.Repeat(100.0, 160).ToArray();
        Assert.Equal(0.5, GameFraming.Middle(columns, 90).X, 3);
    }

    [Fact]
    public void Change_between_frames_counts_a_cut_no_more_than_a_cut()
    {
        var black = new byte[100];
        var white = Enumerable.Repeat((byte)255, 100).ToArray();
        var half = black.Select((_, i) => i < 10 ? (byte)255 : (byte)0).ToArray();
        Assert.Equal(PictureMotion.Cut, PictureMotion.Change(white, black));
        Assert.Equal(0.1, PictureMotion.Change(half, black), 3);
    }

    // ---------- clips made ----------

    [Fact]
    public async Task A_game_is_watched_and_made_tall_with_the_camera_above_it()
    {
        var input = await Fixtures.GetAsync("talk.mp4");
        var info = await MediaProbe.ProbeAsync(input);
        var motion = await PictureMotion.MeasureAsync(input, info);
        Assert.InRange(motion.Length, 11, 12.6);
        // The test picture moves all the time.
        Assert.True(motion.Mean(1, 10) > 0.005, $"{motion.Mean(1, 10)}");
        var moment = new Moment(1, 7, 80, [MomentReason.Action], []);
        foreach (var framing in new[] { ShortFraming.GameAndCamera, ShortFraming.Action })
        {
            var result = Path.Combine(Fixtures.NewDir(), $"game {framing}.mp4");
            var options = new ShortOptions(ShortShape.Tall, framing, CutPauses: false) { Camera = framing == ShortFraming.GameAndCamera ? new CameraBox(0.8, 0.65, 0.08, 0.14) : null };
            await ShortClip.RenderAsync(input, moment, result, options);
            var made = await MediaProbe.ProbeAsync(result);
            output.WriteLine($"{framing}: {made.Width}x{made.Height} {made.DurationSeconds:0.00} s");
            Assert.Equal((1080, 1920), (made.Width, made.Height));
            Assert.InRange(made.DurationSeconds, 5.8, 6.2);
            // To look at by eye.
            if (Environment.GetEnvironmentVariable("PETAL_GAME_OUT") is { Length: > 0 } keep)
                await File.WriteAllBytesAsync(Path.Combine(keep, $"game {framing}.png"), await MediaPreview.ExtractFrameAsync(result, TimeSpan.FromSeconds(3), 540));
        }
    }
}
