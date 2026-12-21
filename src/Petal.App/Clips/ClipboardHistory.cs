using System.Collections.Specialized;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Petal.App.Input;
using Petal.App.Screen;
using Petal.App.Settings;
using Petal.App.Wheels;

namespace Petal.App.Clips;

public enum ClipKind
{
    Text,
    Picture,
    Files,
}

/// <summary>One thing that was copied: text, a picture (kept as PNG), or files.</summary>
public sealed class ClipItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public ClipKind Kind { get; set; }
    public string? Text { get; set; }
    public List<string>? Files { get; set; }

    /// <summary>For a picture: its PNG, in memory and (when the history is remembered) in a file.</summary>
    [JsonIgnore] public byte[]? Png { get; set; }
    public string? PngFile { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public DateTime Copied { get; set; } = DateTime.Now;
    public bool Pinned { get; set; }

    /// <summary>A line to show for it: the text's start, "Picture 800 × 600", the file names.</summary>
    [JsonIgnore]
    public string Preview => Kind switch
    {
        ClipKind.Text => string.Join(' ', (Text ?? "").Split((char[])['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim() is var t && t.Length > 80 ? t[..80] + "…" : string.Join(' ', (Text ?? "").Split((char[])['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim(),
        ClipKind.Picture => Localization.L.F("Picture {0} × {1}", Width, Height),
        _ => Files is { Count: 1 } one ? Path.GetFileName(one[0]) : Localization.L.P(Files?.Count ?? 0, "{0} file", "{0} files"),
    };

    [JsonIgnore] private BitmapSource? _thumbnail;

    /// <summary>A small picture for lists and petals, made once (a full-size decode each time made typing stutter).</summary>
    public BitmapSource? Thumbnail()
    {
        if (_thumbnail is not null)
            return _thumbnail;
        var png = Png ?? (PngFile is { } f && File.Exists(f) ? File.ReadAllBytes(f) : null);
        if (png is null)
            return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = new MemoryStream(png);
            image.DecodePixelWidth = Math.Min(Math.Max(Width, 1), 160);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return _thumbnail = image;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    public BitmapSource? Picture()
    {
        var png = Png ?? (PngFile is { } f && File.Exists(f) ? File.ReadAllBytes(f) : null);
        if (png is null)
            return null;
        try
        {
            var decoder = new PngBitmapDecoder(new MemoryStream(png), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            frame.Freeze();
            return frame;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or IOException)
        {
            return null;
        }
    }
}

/// <summary>What became of pasting a clip.</summary>
public enum ClipPaste
{
    /// <summary>Put on the clipboard and pasted into the app.</summary>
    Pasted,
    /// <summary>On the clipboard, but the keys to paste couldn't be pressed.</summary>
    OnClipboard,
    /// <summary>Its files or its picture aren't there any more.</summary>
    Gone,
    /// <summary>Another app holds the clipboard.</summary>
    Busy,
}

/// <summary>
/// What was copied lately, to paste again from the Clipboard wheel or its window. Kept while Petal runs
/// (and after it closes, when the user asks). Copies that password managers and other apps mark as private
/// are never kept, nor Petal's own borrowing of the clipboard.
/// </summary>
public static class ClipboardHistory
{
    public const int Keep = 30;
    private const int Pictures = 8;
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private static readonly List<ClipItem> Items = [];
    private static HwndSource? _window;
    private static int _paused;
    // The clipboard's number after DropWheel put a clip back on it: that change isn't something new the user copied.
    private static uint _ownChange;
    // Copies longer than this aren't kept: a shortened text would paste wrong without a word.
    internal const int LongestText = 1_000_000;
    private static System.Windows.Threading.DispatcherTimer? _settle;

    public static event Action? Changed;

    /// <summary>Newest first, pinned ones on top.</summary>
    public static IReadOnlyList<ClipItem> All
    {
        get
        {
            lock (Items)
                return Items.OrderByDescending(i => i.Pinned).ThenByDescending(i => i.Copied).ToList();
        }
    }

    private static string Folder => Path.Combine(SettingsStore.Directory, "Clipboard");

    private static string FilePath => Path.Combine(Folder, "history.json");

    public static void Start()
    {
        if (_window is not null)
            return;
        Load();
        _window = new HwndSource(new HwndSourceParameters("Petal clipboard") { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
        _window.AddHook(Hook);
        ScreenNative.AddClipboardFormatListener(_window.Handle);
        _settle = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _settle.Tick += (_, _) =>
        {
            _settle.Stop();
            Capture();
        };
        SettingsStore.Saved += s =>
        {
            if (!s.KeepClipboardHistory)
                Clear(keepPinned: true);
            Save();
        };
    }

    public static void Stop()
    {
        if (_window is null)
            return;
        ScreenNative.RemoveClipboardFormatListener(_window.Handle);
        _window.Dispose();
        _window = null;
        Save();
    }

    /// <summary>Petal is borrowing the clipboard: what passes through now isn't something the user copied.</summary>
    public static void Pause() => Interlocked.Increment(ref _paused);

    public static void Resume()
    {
        // The last change arrives a moment after; let it go by first.
        _ = Task.Delay(400).ContinueWith(_ => Interlocked.Decrement(ref _paused));
    }

    private static IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE && _paused == 0 && SettingsStore.Current.KeepClipboardHistory)
        {
            _settle?.Stop();
            _settle?.Start();
        }
        return IntPtr.Zero;
    }

    private static async void Capture()
    {
        if (_paused > 0)
            return;
        try
        {
            if (_ownChange != 0 && ScreenNative.GetClipboardSequenceNumber() == _ownChange)
                return;
            var data = Clipboard.GetDataObject();
            if (data is null || IsPrivate(data))
                return;
            ClipItem? item = null;
            if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                item = new ClipItem { Kind = ClipKind.Files, Files = [.. files] };
            else if (data.GetDataPresent(DataFormats.UnicodeText) && data.GetData(DataFormats.UnicodeText) is string text && text.Trim().Length > 0)
                item = text.Length > LongestText ? null : new ClipItem { Kind = ClipKind.Text, Text = text };
            else if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } image)
            {
                // Encoded away from the interface: a 4K picture takes a while.
                image.Freeze();
                var png = await Task.Run(() =>
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(image));
                    using var stream = new MemoryStream();
                    encoder.Save(stream);
                    return stream.Length < 40_000_000 ? stream.ToArray() : null;
                });
                if (png is not null)
                    item = new ClipItem { Kind = ClipKind.Picture, Png = png, Width = image.PixelWidth, Height = image.PixelHeight };
            }
            if (item is not null)
                Add(item);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or System.Runtime.InteropServices.COMException or OutOfMemoryException or InvalidOperationException or NotSupportedException or IOException)
        {
            // The app that copied keeps the clipboard busy, or renders it late; this one is let go.
        }
    }

    /// <summary>Copies that apps ask clipboard managers to leave alone (passwords, one-time codes).</summary>
    private static bool IsPrivate(IDataObject data)
    {
        var formats = data.GetFormats(false);
        if (formats.Contains("ExcludeClipboardContentFromMonitorProcessing") || formats.Contains("Clipboard Viewer Ignore"))
            return true;
        foreach (var name in new[] { "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
        {
            if (!formats.Contains(name))
                continue;
            try
            {
                if (data.GetData(name) is MemoryStream stream && stream.Length >= 4)
                {
                    var bytes = stream.ToArray();
                    if (BitConverter.ToInt32(bytes, 0) == 0)
                        return true;
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or System.Runtime.InteropServices.ExternalException)
            {
            }
        }
        return false;
    }

    internal static void Add(ClipItem item)
    {
        lock (Items)
        {
            // The same thing copied again moves to the top.
            var same = Items.FirstOrDefault(i => i.Kind == item.Kind && i.Kind switch
            {
                ClipKind.Text => i.Text == item.Text,
                ClipKind.Files => i.Files!.SequenceEqual(item.Files!, StringComparer.OrdinalIgnoreCase),
                _ => i.Png is { } a && item.Png is { } b && a.AsSpan().SequenceEqual(b),
            });
            if (same is not null)
            {
                same.Copied = DateTime.Now;
            }
            else
            {
                Items.Add(item);
                var extra = Items.Where(i => !i.Pinned).OrderByDescending(i => i.Copied).Skip(Keep)
                    // Pictures are big: only the latest few stay in memory.
                    .Concat(Items.Where(i => !i.Pinned && i.Kind == ClipKind.Picture).OrderByDescending(i => i.Copied).Skip(Pictures))
                    .Distinct().ToList();
                foreach (var old in extra)
                    Forget(old);
            }
        }
        Save();
        Changed?.Invoke();
    }

    private static void Forget(ClipItem item)
    {
        Items.Remove(item);
        if (item.PngFile is { } file)
            try { File.Delete(file); } catch (IOException) { }
    }

    public static void Remove(ClipItem item)
    {
        lock (Items)
            Forget(item);
        Save();
        Changed?.Invoke();
    }

    public static void TogglePin(ClipItem item)
    {
        item.Pinned = !item.Pinned;
        Save();
        Changed?.Invoke();
    }

    public static void Clear(bool keepPinned)
    {
        lock (Items)
            foreach (var item in Items.Where(i => !keepPinned || !i.Pinned).ToList())
                Forget(item);
        Save();
        Changed?.Invoke();
    }

    /// <summary>Puts a clip back on the clipboard: <see cref="ClipPaste.OnClipboard"/>, or why it couldn't be.</summary>
    public static ClipPaste Put(ClipItem item)
    {
        try
        {
            var data = new DataObject();
            switch (item.Kind)
            {
                case ClipKind.Text:
                    data.SetData(DataFormats.UnicodeText, item.Text ?? "");
                    break;
                case ClipKind.Files:
                    var list = new StringCollection();
                    list.AddRange(item.Files!.Where(f => File.Exists(f) || Directory.Exists(f)).ToArray());
                    if (list.Count == 0)
                        return ClipPaste.Gone;
                    data.SetFileDropList(list);
                    break;
                default:
                    if (item.Picture() is not { } picture)
                        return ClipPaste.Gone;
                    data.SetImage(picture);
                    break;
            }
            Clipboard.SetDataObject(data, true);
            _ownChange = ScreenNative.GetClipboardSequenceNumber();
            item.Copied = DateTime.Now;
            return ClipPaste.OnClipboard;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            return ClipPaste.Busy;
        }
    }

    /// <summary>Pastes a clip into the app that was in front, and leaves it on the clipboard.</summary>
    public static async Task<ClipPaste> PasteAsync(ClipItem item, IntPtr target)
    {
        var put = Put(item);
        if (put != ClipPaste.OnClipboard)
            return put;
        Changed?.Invoke();
        return await KeySender.SendAsync(target, [new KeyChord(ModifierKeys.Control, Key.V)]) ? ClipPaste.Pasted : ClipPaste.OnClipboard;
    }

    /// <summary>The card for a paste that didn't happen, or null when it did.</summary>
    public static (string Title, string Subtitle, bool Ok)? Card(ClipPaste result) => result switch
    {
        ClipPaste.OnClipboard => (Localization.L.T("On the clipboard"), Localization.L.T("Paste it with Ctrl+V."), true),
        ClipPaste.Gone => (Localization.L.T("Couldn't paste"), Localization.L.T("What was copied isn't there any more."), false),
        ClipPaste.Busy => (Localization.L.T("Couldn't paste"), Localization.L.T("The clipboard is busy. Try again."), false),
        _ => null,
    };

    // ---------- kept on disk ----------

    // The file was read (or there was none): only then may it be written over, or pinned clips would be lost.
    private static bool _readWell;

    internal static void Load()
    {
        _readWell = false;
        try
        {
            var items = Petal.Core.Util.SafeFile.ReadAllText(FilePath) is { } json
                ? (JsonSerializer.Deserialize<List<ClipItem>>(json, SettingsStore.Options) ?? []).Where(i => i is not null).ToList()
                : [];
            lock (Items)
            {
                Items.Clear();
                // Without "remember", only the pinned ones come back.
                Items.AddRange(items.Where(i => i.Pinned || SettingsStore.Current.RememberClipboardHistory));
            }
            _readWell = true;
        }
        catch (JsonException ex)
        {
            // Damaged: kept beside itself before a new one is written.
            Log.Error(ex, "Reading the clipboard history");
            _readWell = Petal.Core.Util.SafeFile.PutAside(FilePath) is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Held or refused: never written over this time.
            Log.Error(ex, "Reading the clipboard history");
        }
        if (_readWell)
            Save();
    }

    /// <summary>The pinned clips always; the rest only when the history is to be remembered. Pictures not kept leave the disk.</summary>
    internal static void Save()
    {
        if (!_readWell)
            return;
        try
        {
            List<ClipItem> keep, drop;
            lock (Items)
            {
                keep = Items.Where(i => i.Pinned || SettingsStore.Current.RememberClipboardHistory).ToList();
                drop = Items.Except(keep).Where(i => i.PngFile is not null).ToList();
            }
            // A picture no longer kept stays in memory for this session, and its file goes.
            foreach (var item in drop)
            {
                try
                {
                    if (item.Png is null && File.Exists(item.PngFile))
                        item.Png = File.ReadAllBytes(item.PngFile!);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
                item.PngFile = null;
            }
            if (keep.Count == 0)
            {
                if (File.Exists(FilePath))
                    File.Delete(FilePath);
            }
            else
            {
                Directory.CreateDirectory(Folder);
                foreach (var item in keep.Where(i => i.Kind == ClipKind.Picture && i.PngFile is null && i.Png is not null))
                {
                    item.PngFile = Path.Combine(Folder, item.Id + ".png");
                    File.WriteAllBytes(item.PngFile, item.Png!);
                }
                Petal.Core.Util.SafeFile.WriteAllText(FilePath, JsonSerializer.Serialize(keep, SettingsStore.Options));
            }
            // Any picture in the folder that no kept clip names (left by an older version too) goes.
            if (Directory.Exists(Folder))
            {
                var named = keep.Where(i => i.PngFile is not null).Select(i => Path.GetFullPath(i.PngFile!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var png in Directory.EnumerateFiles(Folder, "*.png"))
                    if (!named.Contains(Path.GetFullPath(png)))
                        try { File.Delete(png); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error(ex, "Saving the clipboard history");
        }
    }

    /// <summary>For tests: the history as it would be after a start, and its folder.</summary>
    internal static string FolderForTest => Folder;

    internal static void ForgetAllForTest()
    {
        lock (Items)
            Items.Clear();
    }
}
