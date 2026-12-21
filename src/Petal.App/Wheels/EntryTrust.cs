using System.Security.Cryptography;
using System.Text;
using Petal.App.Input;
using Petal.App.Settings;

namespace Petal.App.Wheels;

/// <summary>
/// Which petals are shown in full before they first run. A script always is, unless it was written here. A petal
/// that came with a shared wheel or imported settings is too when one press could do harm: a program (with what
/// it is given), an address that isn't a web page or an e-mail, keys typed into the app in front, or a folder on
/// another PC. Petals made here never ask. "Don't ask again" keeps the petal's fingerprint, so a changed petal
/// asks again.
/// </summary>
public static class EntryTrust
{
    /// <summary>Shows the petal and waits for Run or Cancel; tests put a stand-in here.</summary>
    internal static Func<WheelEntry, ScreenPoint, Task<bool>> Ask = (entry, at) =>
    {
        var answer = new TaskCompletionSource<bool>();
        ConfirmScriptWindow.Ask(entry, at, answer);
        return answer.Task;
    };

    public static bool NeedsAsking(WheelEntry e) =>
        e.Kind == EntryKind.Script
            ? !SettingsStore.Current.ApprovedPetals.Contains(ScriptRunner.Fingerprint(e))
            : e.FromElsewhere && Risky(e) && !SettingsStore.Current.ApprovedPetals.Contains(Fingerprint(e));

    /// <summary>Whether a petal from elsewhere is shown before it runs (scripts always are).</summary>
    public static bool Risky(WheelEntry e) => e.Kind switch
    {
        EntryKind.Script => true,
        EntryKind.App => !string.IsNullOrWhiteSpace(e.Path),
        EntryKind.Keystroke => !string.IsNullOrWhiteSpace(e.Keys),
        EntryKind.Link => !IsWebOrMail(e.Path),
        EntryKind.Folder => IsRemote(e.Path),
        _ => false,
    };

    public static string Fingerprint(WheelEntry e) => e.Kind == EntryKind.Script
        ? ScriptRunner.Fingerprint(e)
        : "entry:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{e.Kind}\n{e.Path}\n{e.Arguments}\n{e.Keys}")));

    /// <summary>Lets the petal run without asking from now on, until it changes.</summary>
    public static void Approve(WheelEntry e) => SettingsStore.Current.ApprovedPetals.Add(Fingerprint(e));

    /// <summary>An http, https or mailto address: opened in the browser or the mail program, which is harmless.</summary>
    public static bool IsWebOrMail(string? address) =>
        Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeMailto);

    /// <summary>A path on another PC (\\server\share, file://server/…), which Windows reaches by signing in to it.</summary>
    public static bool IsRemote(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var expanded = Environment.ExpandEnvironmentVariables(path.Trim());
        return expanded.StartsWith(@"\\", StringComparison.Ordinal) || expanded.StartsWith("//", StringComparison.Ordinal)
            || expanded.StartsWith("file:", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Marks every petal of these wheels, groups included, as having come from elsewhere.</summary>
    public static void MarkFromElsewhere(IEnumerable<WheelEntry> entries)
    {
        foreach (var e in entries)
        {
            if (e is null)
                continue;
            e.FromElsewhere = true;
            if (e.Children is { } children)
                MarkFromElsewhere(children);
        }
    }

    /// <summary>Every petal, groups and what is in them included.</summary>
    public static IEnumerable<WheelEntry> All(IEnumerable<WheelEntry> entries) =>
        entries.Where(e => e is not null).SelectMany(e => e.Children is { } children ? All(children).Prepend(e) : [e]);
}
