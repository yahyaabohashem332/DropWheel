using System.Globalization;
using System.Reflection;
using Petal.Core.Actions;
using Petal.Core.Jobs;
using Petal.Core.Models;
using Petal.Core.Recording;
using Petal.Core.Text;
using Petal.Core.Time;
using Petal.Core.Util;

namespace Petal.Tests;

/// <summary>Sums, amounts and dates read the same whatever the PC's region, and percentages count as fractions where they are used.</summary>
public sealed class CalculatorRepairTests
{
    public static TheoryData<string, double> Sums => new()
    {
        { "250*20%", 50 },
        { "50/10%", 500 },
        { "5%*100", 5 },
        { "20% of 50%", 0.1 },
        { "5+10%*3", 5.3 },
        { "sqrt 4%", 0.2 },
        { "50%^2", 0.25 },
        { "12% of 340", 40.8 },
        { "340 + 12%", 380.8 },
        { "1.234,56*2", 2469.12 },
        { "0,125*8", 1 },
        { "1,5+2.5", 4 },
        { "12,500.75", 12500.75 },
        { "12,500", 12500 },
        { "1,50,000.5", 150000.5 },
        { "1.234.567", 1234567 },
        { "٠٫٥ × ٤", 2 },
    };

    [Theory]
    [MemberData(nameof(Sums))]
    public void Sums_are_the_same_in_every_region(string sum, double answer)
    {
        foreach (var culture in new[] { "en-US", "ar-SA", "tr-TR", "fa-IR", "de-DE" })
        {
            var before = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            try
            {
                var result = Calculator.Evaluate(sum);
                Assert.True(result is not null, $"{sum} in {culture}");
                Assert.Equal(answer, result.Value, 6);
            }
            finally
            {
                CultureInfo.CurrentCulture = before;
            }
        }
    }

    [Theory]
    [InlineData("1,5.25")]
    [InlineData("1.2.3")]
    public void Numbers_whose_marks_make_no_sense_are_not_read(string sum) => Assert.Null(Calculator.Evaluate(sum));

    [Theory]
    [InlineData("100° c to f", 212, "°F")]
    [InlineData("120 square metres in sq ft", 1291.67, "ft²")]
    [InlineData("2 square kilometers in ha", 200, "ha")]
    public void Units_written_out_are_converted(string text, double answer, string unit)
    {
        var result = Calculator.Evaluate(text);
        Assert.NotNull(result);
        Assert.Equal(answer, result.Value, 1);
        Assert.Equal(unit, result.Unit);
    }

    [Fact]
    public void Every_unit_looked_for_in_running_text_is_one_that_converts()
    {
        var units = (string[])typeof(Calculator).GetField("RunningUnits", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var unread = units.Where(u => Calculator.FindMeasures("12 " + u).Count != 1).ToList();
        Assert.Empty(unread);
        Assert.Equal(0.125, Assert.Single(Calculator.FindMeasures("0,125 kg")).Value, 6);
    }

    [Theory]
    [InlineData("10", 10 * 60)]
    [InlineData("99999999999999999999", -1)]
    [InlineData("999999999999 h", -1)]
    [InlineData("１:３０", 90)]
    public void Durations_too_long_or_in_other_digits_neither_throw_nor_go_wrong(string text, int seconds)
    {
        var span = Durations.Parse(text);
        Assert.Equal(seconds < 0 ? null : TimeSpan.FromSeconds(seconds), span);
    }
}

/// <summary>What Circle Anything reads in money, dates, times, links and snippets.</summary>
public sealed class FinderRepairTests
{
    private static readonly DateTime Now = new(2026, 10, 27, 10, 0, 0);

    private static IReadOnlyList<Found> Find(string text, string culture = "en-GB", string? home = "USD") =>
        Finder.Find(text, Now, new CultureInfo(culture), home);

    [Theory]
    [InlineData("$3 Million", 3_000_000, "USD")]
    [InlineData("5 Thousand dollars", 5_000, "USD")]
    [InlineData("3 Milyon TL", 3_000_000, "TRY")]
    [InlineData("50 Ribu Rp", 50_000, "IDR")]
    [InlineData("$2 Billion", 2_000_000_000, "USD")]
    [InlineData("$4 BN", 4_000_000_000, "USD")]
    [InlineData("0.285 EUR", 0.285, "EUR")]
    [InlineData("0,285 €", 0.285, "EUR")]
    [InlineData("0.500 TRY", 0.5, "TRY")]
    [InlineData("1.250 TRY", 1250, "TRY")]
    public void Money_is_read_at_its_size(string text, double amount, string code)
    {
        foreach (var culture in new[] { "en-US", "ar-SA", "tr-TR", "fa-IR", "de-DE" })
        {
            var money = Assert.Single(Find(text, culture), f => f.Kind == FoundKind.Money);
            Assert.Equal(amount, money.Amount, 6);
            Assert.Equal(code, money.Unit);
        }
    }

    [Theory]
    [InlineData("3:00 PM EST - 5:00 PM EST", -5)]
    [InlineData("10:00 GMT - 11:00 GMT", 0)]
    [InlineData("10:00 GMT -11:00", -11)]
    [InlineData("9:00 AM GMT+3", 3)]
    [InlineData("18:30 UTC +05:30", 5.5)]
    [InlineData("10:00 بتوقيت مكة - 11:00", 3)]
    [InlineData("10:00 بتوقيت غرينتش +2", 2)]
    public void The_end_of_a_range_is_not_an_offset_of_its_start(string text, double hours)
    {
        var first = Find(text).Where(f => f.Kind == FoundKind.When).OrderBy(f => f.Start).First();
        Assert.Equal(TimeSpan.FromHours(hours), first.Offset);
    }

    [Theory]
    [InlineData("۱۴۰۵/۰۵/۱۲", "fa-IR", 2026, 8, 3)]
    [InlineData("1405/05/12", "fa-IR", 2026, 8, 3)]
    [InlineData("1405/04/31", "fa-IR", 2026, 7, 22)]
    [InlineData("1447/05/12", "ar-SA", 2025, 11, 3)]
    [InlineData("١٤٤٧/٠٥/١٢", "en-GB", 2025, 11, 3)]
    [InlineData("12/05/1447", "en-US", 2025, 11, 3)]
    [InlineData("1405/05/12", "en-GB", 2026, 8, 3)]
    [InlineData("1453-05-29", "en-GB", 1453, 5, 29)]
    public void Persian_and_Hijri_dates_are_read_by_their_own_calendar(string text, string culture, int year, int month, int day)
    {
        var when = Assert.Single(Find(text, culture), f => f.Kind == FoundKind.When);
        Assert.Equal(new DateTime(year, month, day), when.When);
    }

    [Theory]
    [InlineData("0000-01-01")]
    [InlineData("0001-01-01 00:00 GMT+3")]
    [InlineData("9999-12-31 23:59 PST")]
    public void Empty_dates_of_databases_are_not_dates(string text) =>
        Assert.DoesNotContain(Find(text), f => f.Kind == FoundKind.When && f.HasDate);

    [Theory]
    [InlineData("２０２５-01-02 at 10:00")]
    [InlineData("IP ১৯২.১৬৮.০.১ and ２０２５")]
    [InlineData("call +९१ ९८७६५ ४३२१०")]
    public void Digits_of_other_scripts_never_stop_the_reading(string text)
    {
        _ = Find(text);
        _ = PrivateInfo.Find(text);
        _ = Durations.Parse(text);
        Assert.Equal(new DateTime(2025, 1, 2, 10, 0, 0), Find("２０２５-01-02 at 10:00").Single(f => f.Kind == FoundKind.When).When);
    }

    [Theory]
    [InlineData("see httpbin.org", "https://httpbin.org")]
    [InlineData("httpd.apache.org/docs", "https://httpd.apache.org/docs")]
    public void Addresses_that_begin_with_http_as_a_word_are_links(string text, string address) =>
        Assert.Equal(address, Assert.Single(Find(text), f => f.Kind == FoundKind.Link).Value);

    [Fact]
    public void The_cursor_goes_back_past_line_ends_and_emoji_as_the_Left_key_does()
    {
        var now = new DateTime(2026, 1, 1);
        Assert.Equal(10, Snippets.Fill("Dear {cursor},\r\n\r\nRegards", now).CursorBack);
        Assert.Equal(10, Snippets.Fill("Dear {cursor},\n\nRegards", now).CursorBack);
        Assert.Equal(3, Snippets.Fill("{cursor}a😀b", now).CursorBack);
    }
}

/// <summary>The warning about fake links: well-known good links are quiet, the usual tricks are caught.</summary>
public sealed class LinkWarningTests
{
    [Theory]
    [InlineData("https://upload.wikimedia.org/wikipedia/commons/thumb/a/a7/Camponotus_flavomarginatus_ant.jpg/320px-Camponotus_flavomarginatus_ant.jpg")]
    [InlineData("https://example.com/images/products/photos/summer/collection")]
    [InlineData("https://github.com/dotnet/runtime")]
    [InlineData("https://gitlab.com/gitlab-org/gitlab")]
    [InlineData("https://www.ebay.com/itm/123")]
    [InlineData("https://www.etsy.com/shop/x")]
    [InlineData("https://www.amd.com/en")]
    [InlineData("https://www.bbc.com/news")]
    [InlineData("https://drive.google.com/file/d/1aBcDeFgHiJkLmNoPqRsTuVwXyZ012345/view")]
    [InlineData("https://teams.microsoft.com/l/meetup-join/19%3ameeting")]
    [InlineData("https://aws.amazon.com/s3/")]
    [InlineData("https://azure.microsoft.com/en-us/")]
    [InlineData("https://web.dev/articles/vitals")]
    [InlineData("https://dropwheel.app/download")]
    [InlineData("https://pages.dev")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://i.imgur.com/AbCdEfGhIjKlMnOpQrStUvWxYz.png")]
    [InlineData("https://www.google.com.tr/search?q=a")]
    [InlineData("https://www.bbc.co.uk/news")]
    [InlineData("https://news.ycombinator.com/item?id=1")]
    [InlineData("https://stackoverflow.com/questions/1")]
    [InlineData("https://www.apple.com/iphone/")]
    [InlineData("https://www.paypal.com/signin")]
    [InlineData("https://docs.docker.com/get-started/")]
    [InlineData("https://www.discovery.com/shows")]
    [InlineData("https://www.target.com.au/")]
    [InlineData("https://drive.proton.me/urls/ABC")]
    [InlineData("https://почта.рф/")]
    [InlineData("https://xn--mgbh0fb.xn--kgbechtv/")]
    [InlineData("http://192.168.1.1/admin")]
    [InlineData("http://example.com/")]
    [InlineData("https://cdn.shopify.com/s/files/1/0000/0001/products/a.jpg")]
    public void Ordinary_links_are_not_called_suspicious(string url)
    {
        var result = FakeLinkDetector.Analyze(url);
        Assert.False(result.IsSuspicious, url + ": " + string.Join(", ", result.Warnings.Select(w => w.Message)));
    }

    [Theory]
    [InlineData("https://paypa1.com/login")]
    [InlineData("https://g00gle.com/")]
    [InlineData("https://micros0ft.com/")]
    [InlineData("https://gooogle.com/")]
    [InlineData("https://googel.com/")]
    [InlineData("https://www.аррӏе.com/")]
    [InlineData("https://www.xn--80ak6aa92e.com/")]
    [InlineData("https://pаypal.com/")]
    [InlineData("https://google.com.secure-login.net/")]
    [InlineData("https://bit.ly/3abcd")]
    [InlineData("http://45.12.8.9/login")]
    [InlineData("http://free-gift.xyz/")]
    [InlineData("http://paypal.account-check.com/")]
    public void The_usual_tricks_are_caught(string url) => Assert.True(FakeLinkDetector.Analyze(url).IsSuspicious, url);

    [Fact]
    public void A_link_whose_text_names_another_site_is_suspicious() =>
        Assert.True(FakeLinkDetector.Analyze("https://evil.example/", "https://www.mybank.com").IsSuspicious);
}

/// <summary>Paths, models, files of the day and tools that end early.</summary>
public sealed class CoreFilesRepairTests
{
    [Fact]
    public void A_dropped_drive_is_the_drive_not_the_current_folder()
    {
        var drive = Path.GetPathRoot(Path.GetTempPath())!;
        var contents = FolderContents.Read([drive], TimeSpan.FromMilliseconds(50));
        Assert.Equal(drive, Assert.Single(contents.Folders));
        Assert.All(contents.Files, f => Assert.Equal(drive, f.Root));
        Assert.NotEqual("", FolderContents.NameOf(drive));
        Assert.Equal("Trip", FolderContents.NameOf(@"D:\Photos\Trip\"));
    }

    [Fact]
    public void A_watched_drive_takes_files_from_its_subfolders()
    {
        var rule = new WatchRule { Folder = @"Q:\", IncludeSubfolders = true, Kind = WatchedKind.Pictures };
        Assert.True(rule.Wants(@"Q:\DCIM\100CANON\a.jpg"));
        Assert.True(rule.Wants(@"Q:\a.jpg"));
        Assert.False(new WatchRule { Folder = @"Q:\", Kind = WatchedKind.Pictures }.Wants(@"Q:\DCIM\a.jpg"));
    }

    [Fact]
    public void Every_downloadable_model_is_in_the_catalogue()
    {
        var declared = typeof(ModelCatalog).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(ModelInfo)).Select(f => (ModelInfo)f.GetValue(null)!).ToList();
        Assert.NotEmpty(declared);
        Assert.Empty(declared.Where(m => !ModelCatalog.All.Contains(m)).Select(m => m.Id));
    }


    [Theory]
    [InlineData(5120, 1440, 4096, 1152)]
    [InlineData(1920, 1080, 1920, 1080)]
    [InlineData(2560, 1440, 2560, 1440)]
    [InlineData(3840, 2160, 3840, 2160)]
    public void The_studio_never_asks_for_a_video_wider_than_Windows_makes(int width, int height, int outWidth, int outHeight)
    {
        var look = new StudioLook { Background = "none" };
        Assert.Equal((outWidth, outHeight), StudioLayout.OutputSize(width, height, look, new StudioOutput()));
        var (w, h) = StudioLayout.OutputSize(3440, 1440, look, new StudioOutput { Quality = "2160" });
        Assert.True(w <= 4096 && w % 2 == 0 && h % 2 == 0, $"{w}×{h}");
    }

    [Fact]
    public void TypeScript_modules_are_not_camcorder_videos()
    {
        var folder = Directory.CreateTempSubdirectory("petal-mts-").FullName;
        try
        {
            var code = Path.Combine(folder, "config.mts");
            File.WriteAllText(code, "export const answer = 42;\n");
            Assert.Null(Petal.Core.Formats.Formats.FromPath(code));
            var camcorder = Path.Combine(folder, "00001.mts");
            var bytes = new byte[192 * 3];
            for (int i = 0; i < 3; i++)
                bytes[i * 192 + 4] = 0x47;
            File.WriteAllBytes(camcorder, bytes);
            Assert.Equal(Petal.Core.Formats.Formats.Ts, Petal.Core.Formats.Formats.FromPath(camcorder));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void A_day_of_the_time_log_that_is_held_is_never_written_over()
    {
        var folder = Directory.CreateTempSubdirectory("petal-time-").FullName;
        try
        {
            var day = new DateOnly(2026, 5, 1);
            var first = new TimeLog(folder);
            first.Add(day, "Word", 600);
            first.Save();
            var file = Path.Combine(folder, "2026-05-01.json");
            var log = new TimeLog(folder);
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.ThrowsAny<IOException>(() => log.Add(day, "Excel", 60));
                Assert.Empty(log.Range(day, day));
            }
            log.Add(day, "Excel", 60);
            log.Save();
            var entries = new TimeLog(folder).Range(day, day);
            Assert.Equal(600, entries.Single(e => e.App == "Word").Seconds);
            Assert.Equal(60, entries.Single(e => e.App == "Excel").Seconds);

            // A damaged day is kept aside before a new one is begun.
            File.WriteAllText(file, "{ not json");
            var again = new TimeLog(folder);
            again.Add(day, "Paint", 5);
            again.Save();
            Assert.True(File.Exists(Path.Combine(folder, "2026-05-01.damaged.json")));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task A_tool_that_ends_before_reading_its_input_is_reported_by_its_exit_code()
    {
        var input = new MemoryStream(new byte[8 << 20]);
        var result = await ProcessRunner.RunAsync(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/c", "exit 3"], standardInput: input);
        Assert.Equal(3, result.ExitCode);
    }

    [Fact]
    public void Undoing_a_rename_puts_back_what_is_left_and_loses_nothing()
    {
        var folder = Directory.CreateTempSubdirectory("petal-undo-").FullName;
        try
        {
            string P(string name) => Path.Combine(folder, name);
            foreach (var n in new[] { "2.jpg", "3.jpg", "4.jpg" })
                File.WriteAllText(P(n), n);
            // 2 → 1, 3 → 2, 4 → 3, then 1 is deleted and a new 4.jpg appears.
            var done = BatchRename.Undo([(P("1.jpg"), P("2.jpg")), (P("2.jpg"), P("3.jpg")), (P("3.jpg"), P("4.jpg"))]);
            Assert.Equal(3, done.Count);
            File.Delete(P("1.jpg"));
            File.WriteAllText(P("4.jpg"), "new");
            var back = BatchRename.Undo(done);
            Assert.Equal(2, back.Count);
            Assert.Empty(Directory.GetFiles(folder, ".petal-rename-*"));
            Assert.Equal("new", File.ReadAllText(P("4.jpg")));
            var texts = Directory.GetFiles(folder).Select(File.ReadAllText).Order().ToList();
            Assert.Equal(["3.jpg", "4.jpg", "new"], texts);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}

/// <summary>Floating text files read in their own encoding.</summary>
public sealed class FloatTextRepairTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-float-text-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public async Task Old_Arabic_and_Turkish_files_and_files_cut_in_a_letter_read_right()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var arabic = Path.Combine(_dir, "old.txt");
        await File.WriteAllBytesAsync(arabic, System.Text.Encoding.GetEncoding(1256).GetBytes("مرحبا بالعالم"));
        var saved = CultureInfo.CurrentCulture;
        try
        {
            // The PC's own code page is the one an older program saved with.
            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
            Assert.Equal("مرحبا بالعالم", await Petal.App.Actions.Float.TextFloatView.ReadAsync(arabic, 1 << 20));
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
        // UTF-8 cut after the first byte of a two-byte letter: the letters before it stay.
        var utf8 = Path.Combine(_dir, "long.txt");
        await File.WriteAllTextAsync(utf8, "abcسلام");
        var text = await Petal.App.Actions.Float.TextFloatView.ReadAsync(utf8, 4);
        Assert.StartsWith("abc", text);
        Assert.DoesNotContain('\uFFFD', text);
        Assert.DoesNotContain('Ø', text);
        Assert.Equal(3, Petal.App.Actions.Float.TextFloatView.WholeUtf8("abcس"u8.ToArray(), 4));
        Assert.Equal(5, Petal.App.Actions.Float.TextFloatView.WholeUtf8("abcس"u8.ToArray(), 5));
    }
}

/// <summary>The cache of floating files' copies doesn't grow for ever.</summary>
public sealed class FloatCacheTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-float-cache-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void Copies_unused_for_a_month_and_the_oldest_past_the_limit_go()
    {
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        string Make(string name, int daysAgo, int size)
        {
            var path = Path.Combine(_dir, name);
            File.WriteAllBytes(path, new byte[size]);
            File.SetLastWriteTimeUtc(path, now.AddDays(-daysAgo));
            File.SetLastAccessTimeUtc(path, now.AddDays(-daysAgo));
            return path;
        }
        var fresh = Make("fresh.pdf", 1, 400);
        var older = Make("older.mp4", 5, 400);
        var oldest = Make("oldest.m4a", 10, 400);
        var stale = Make("stale.pdf", 40, 10);
        Petal.App.Actions.Float.LayoutView.Trim(_dir, TimeSpan.FromDays(30), 1000, now);
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(older));
        Assert.False(File.Exists(oldest));
        Assert.False(File.Exists(stale));
    }
}
