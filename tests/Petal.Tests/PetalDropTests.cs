using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Petal.Engines.Files.Sharing;

namespace Petal.Tests;

/// <summary>Sending files between PCs, tried on this PC alone (loopback): accepted, refused, and names kept inside the folder.</summary>
public sealed class PetalDropTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-drop-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Files_and_folders_arrive_whole_when_accepted()
    {
        var source = Directory.CreateDirectory(Path.Combine(_dir, "from")).FullName;
        var photo = Path.Combine(source, "photo.jpg");
        var bytes = new byte[300_000];
        new Random(5).NextBytes(bytes);
        await File.WriteAllBytesAsync(photo, bytes);
        var trip = Directory.CreateDirectory(Path.Combine(source, "Trip", "Day 1")).FullName;
        await File.WriteAllTextAsync(Path.Combine(trip, "notes.txt"), "سلام");
        var inbox = Path.Combine(_dir, "inbox");
        DropOffer? asked = null;
        var arrived = new TaskCompletionSource<IReadOnlyList<string>>();
        await using var receiver = DropReceiver.StartLocal("Other PC", "other", inbox, offer => { asked = offer; return Task.FromResult(true); });
        receiver.Received += (_, files) => arrived.TrySetResult(files);
        var outcome = await PetalDrop.SendAsync(new DropPeer("Other PC", "other", IPAddress.Loopback, receiver.Port), "This PC", [photo, Path.Combine(source, "Trip")]);
        Assert.Equal(DropOutcome.Sent, outcome);
        var files = await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, files.Count);
        Assert.Equal("This PC", asked!.From);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(inbox, "photo.jpg")));
        Assert.Equal("سلام", await File.ReadAllTextAsync(Path.Combine(inbox, "Trip", "Day 1", "notes.txt")));
        // Marked as from another computer, as a download is.
        Assert.Contains("ZoneId=3", await File.ReadAllTextAsync(Path.Combine(inbox, "photo.jpg") + ":Zone.Identifier"));
        // Sent again: kept beside the first, not over it.
        Assert.Equal(DropOutcome.Sent, await PetalDrop.SendAsync(new DropPeer("Other PC", "other", IPAddress.Loopback, receiver.Port), "This PC", [photo]));
        await Task.Delay(300);
        Assert.True(File.Exists(Path.Combine(inbox, "photo 2.jpg")));
    }

    [Fact]
    public async Task Nothing_is_saved_when_refused()
    {
        var file = Path.Combine(_dir, "secret.txt");
        await File.WriteAllTextAsync(file, "x");
        var inbox = Path.Combine(_dir, "inbox");
        await using var receiver = DropReceiver.StartLocal("Other PC", "other", inbox, _ => Task.FromResult(false));
        var outcome = await PetalDrop.SendAsync(new DropPeer("Other PC", "other", IPAddress.Loopback, receiver.Port), "This PC", [file]);
        Assert.Equal(DropOutcome.Declined, outcome);
        Assert.False(Directory.Exists(inbox) && Directory.EnumerateFiles(inbox, "*", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public async Task A_PC_that_isnt_there_is_unreachable()
    {
        var file = Path.Combine(_dir, "a.txt");
        await File.WriteAllTextAsync(file, "x");
        var outcome = await PetalDrop.SendAsync(new DropPeer("Gone", "gone", IPAddress.Loopback, 1), "This PC", [file]);
        Assert.Equal(DropOutcome.Unreachable, outcome);
    }

    [Theory]
    [InlineData("../../Windows/evil.dll", @"Windows\evil.dll")]
    [InlineData(@"C:\Users\x\a.txt", @"C\Users\x\a.txt")]
    [InlineData("Trip/./Day 1/a.jpg", @"Trip\Day 1\a.jpg")]
    [InlineData("..", null)]
    [InlineData("con:fig?.txt", "config.txt")]
    [InlineData("CON", "_CON")]
    [InlineData("music/nul.tar.gz", @"music\_nul.tar.gz")]
    [InlineData("LPT1 .txt", "_LPT1 .txt")]
    [InlineData("console.txt", "console.txt")]
    [InlineData("notes. . ", "notes")]
    public void Names_from_another_PC_stay_inside_the_folder(string name, string? safe) =>
        Assert.Equal(safe, PetalDrop.SafeRelativePath(name));

    [Fact]
    public void A_PC_name_is_one_short_line()
    {
        Assert.Equal("Sara's laptop", PetalDrop.ShortName("  Sara's\r\n laptop\u202E "));
        Assert.Equal(41, PetalDrop.ShortName(new string('x', 300)).Length);
    }

    [Fact]
    public async Task A_file_that_changes_while_its_offer_waits_is_never_sent_cut_or_shifted()
    {
        var first = Path.Combine(_dir, "notes.txt");
        var second = Path.Combine(_dir, "photo.jpg");
        await File.WriteAllTextAsync(first, "short");
        await File.WriteAllBytesAsync(second, [1, 2, 3, 4]);
        var inbox = Path.Combine(_dir, "inbox");
        var failed = new TaskCompletionSource<IReadOnlyList<string>>();
        await using var receiver = DropReceiver.StartLocal("Other PC", "other", inbox, async _ =>
        {
            // Saved again, larger, while its owner waits for the answer.
            await File.AppendAllTextAsync(first, " and now longer");
            return true;
        });
        receiver.Failed += (_, files) => failed.TrySetResult(files);
        var outcome = await PetalDrop.SendAsync(new DropPeer("Other PC", "other", IPAddress.Loopback, receiver.Port), "This PC", [first, second]);
        Assert.Equal(DropOutcome.Changed, outcome);
        Assert.Empty(await failed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(Directory.Exists(inbox) && Directory.EnumerateFiles(inbox, "*", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public async Task Nobody_answering_ends_the_wait_with_its_own_outcome()
    {
        var file = Path.Combine(_dir, "a.txt");
        await File.WriteAllTextAsync(file, "x");
        var never = new TaskCompletionSource<bool>();
        await using var receiver = DropReceiver.StartLocal("Other PC", "other", Path.Combine(_dir, "inbox"), _ => never.Task);
        var outcome = await PetalDrop.SendAsync(new DropPeer("Other PC", "other", IPAddress.Loopback, receiver.Port), "This PC", [file],
            answerWait: TimeSpan.FromMilliseconds(400)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DropOutcome.NoAnswer, outcome);
        Assert.True(PetalDrop.AnswerWait > TimeSpan.FromSeconds(120), "1.27's window declines after two minutes: its no must come in time.");
        never.SetResult(false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_transfer_that_breaks_off_or_stalls_leaves_no_cut_file_and_says_so(bool closes)
    {
        var inbox = Path.Combine(_dir, "inbox");
        var failed = new TaskCompletionSource<(string From, IReadOnlyList<string> Files)>();
        await using var receiver = DropReceiver.StartLocal("Other PC", "other", inbox, _ => Task.FromResult(true), stall: TimeSpan.FromMilliseconds(500));
        receiver.Failed += (from, files) => failed.TrySetResult((from, files));
        int received = 0;
        receiver.Received += (_, _) => Interlocked.Increment(ref received);
        // A sender as 1.27 writes the protocol: the offer as a block, the answer as a block, then the bytes.
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, receiver.Port);
        var stream = client.GetStream();
        var offer = JsonSerializer.SerializeToUtf8Bytes(new DropOffer("Laptop", [new DropFile("whole.txt", 3), new DropFile("holiday.mp4", 1000)]));
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, offer.Length);
        await stream.WriteAsync(length);
        await stream.WriteAsync(offer);
        await stream.ReadExactlyAsync(length);
        var answer = new byte[BinaryPrimitives.ReadInt32BigEndian(length)];
        await stream.ReadExactlyAsync(answer);
        Assert.Equal("yes", Encoding.UTF8.GetString(answer));
        await stream.WriteAsync(new byte[3 + 400]);
        await stream.FlushAsync();
        if (closes)
            client.Close();
        var (from, files) = await failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Laptop", from);
        Assert.Equal(Path.Combine(inbox, "whole.txt"), Assert.Single(files));
        Assert.Equal(["whole.txt"], Directory.EnumerateFiles(inbox).Select(Path.GetFileName));
        Assert.Equal(0, received);
    }

    [Fact]
    public void A_folder_with_a_subfolder_that_can_t_be_opened_is_still_sent()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "Documents")).FullName;
        File.WriteAllText(Path.Combine(folder, "letter.txt"), "x");
        var locked = Directory.CreateDirectory(Path.Combine(folder, "My Music"));
        File.WriteAllText(Path.Combine(locked.FullName, "song.mp3"), "x");
        var me = WindowsIdentity.GetCurrent().User!;
        var deny = new FileSystemAccessRule(me, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var security = locked.GetAccessControl();
        security.AddAccessRule(deny);
        locked.SetAccessControl(security);
        try
        {
            var files = PetalDrop.Collect([folder]);
            Assert.Equal("Documents/letter.txt", Assert.Single(files).File.Name);
        }
        finally
        {
            security.RemoveAccessRule(deny);
            locked.SetAccessControl(security);
        }
    }

    [Fact]
    public async Task A_second_offer_while_the_first_is_asked_is_turned_down()
    {
        var file = Path.Combine(_dir, "a.txt");
        await File.WriteAllTextAsync(file, "x");
        var inbox = Path.Combine(_dir, "inbox");
        var answer = new TaskCompletionSource<bool>();
        int asked = 0;
        await using var receiver = DropReceiver.StartLocal("Other PC", "other", inbox, _ => { Interlocked.Increment(ref asked); return answer.Task; });
        var peer = new DropPeer("Other PC", "other", IPAddress.Loopback, receiver.Port);
        var first = PetalDrop.SendAsync(peer, "This PC", [file]);
        for (int i = 0; i < 50 && Volatile.Read(ref asked) == 0; i++)
            await Task.Delay(20);
        Assert.Equal(DropOutcome.Declined, await PetalDrop.SendAsync(peer, "Someone", [file]));
        answer.SetResult(true);
        Assert.Equal(DropOutcome.Sent, await first);
        Assert.Equal(1, asked);
    }
}
