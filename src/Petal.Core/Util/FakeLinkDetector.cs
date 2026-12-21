using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Petal.Core.Util;

/// <summary>
/// Detects suspicious/fake links using local heuristic rules only (offline, privacy-first).
/// Checks for homograph attacks, URL shorteners, suspicious TLDs, brand impersonation, etc.
/// </summary>
public static class FakeLinkDetector
{
    // Known URL shorteners (high risk - hide destination)
    private static readonly HashSet<string> UrlShorteners = new(StringComparer.OrdinalIgnoreCase)
    {
        "bit.ly", "tinyurl.com", "t.co", "goo.gl", "ow.ly", "is.gd", "buff.ly", "adf.ly", "shorte.st",
        "cutt.ly", "rebrand.ly", "short.io", "lnkd.in", "fb.me", "trib.al", "ift.tt", "wp.me",
        "v.gd", "tr.im", "url.ie", "qr.ae", "po.st", "bc.vc", "link.tl", "fur.ly", "cli.gs",
        "u.to", "rzl.io", "shorturl.at", "rb.gy", "dub.sh", "kutt.it", "shorturl.com"
    };

    // Suspicious TLDs (often used for phishing, spam, malware)
    private static readonly HashSet<string> SuspiciousTlds = new(StringComparer.OrdinalIgnoreCase)
    {
        "tk", "ml", "ga", "cf", "gq", "xyz", "top", "loan", "work", "party", "bid", "review",
        "racing", "stream", "download", "click", "link", "country", "science", "trade", "gdn",
        "men", "mom", "wang", "club", "online", "site", "space", "website", "webcam", "accountant",
        "date", "faith", "cricket", "win", "pw", "cfd", "monster", "autos", "homes", "motorcycles",
        "yachts", "boats", "hair", "beauty", "skin", "makeup", "quest", "zip", "mov", "meme",
        "plumbing", "phd", "prof", "esq", "foo", "bar", "baz"
    };

    // Known major brands (for impersonation detection)
    private static readonly HashSet<string> MajorBrands = new(StringComparer.OrdinalIgnoreCase)
    {
        "google", "microsoft", "apple", "amazon", "facebook", "instagram", "whatsapp", "twitter",
        "x.com", "linkedin", "github", "gitlab", "bitbucket", "paypal", "stripe", "square",
        "shopify", "ebay", "etsy", "walmart", "target", "bestbuy", "homedepot", "lowes",
        "netflix", "spotify", "youtube", "twitch", "discord", "slack", "teams", "zoom",
        "dropbox", "box", "drive", "onedrive", "icloud", "adobe", "salesforce", "oracle",
        "ibm", "intel", "amd", "nvidia", "qualcomm", "cisco", "vmware", "docker", "kubernetes",
        "aws", "azure", "gcp", "cloudflare", "fastly", "akamai", "digitalocean", "linode",
        "bankofamerica", "chase", "wellsfargo", "citibank", "capitalone", "americanexpress",
        "visa", "mastercard", "discover", "paypal", "venmo", "cashapp", "zelle", "wise",
        "binance", "coinbase", "kraken", "crypto", "blockchain", "metamask", "trustwallet"
    };

    // Brands that are everyday words too: another site may well have a part, or a name, almost like them.
    private static readonly HashSet<string> EverydayWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "square", "target", "teams", "zoom", "box", "drive", "slack", "stripe", "discover", "oracle", "docker", "chase",
        "visa", "wise", "crypto", "blockchain", "apple", "kraken"
    };

    // What stands before a country's ending and belongs to it: "co.uk", "com.tr".
    private static readonly HashSet<string> SecondLevels = new(StringComparer.OrdinalIgnoreCase)
    {
        "co", "com", "net", "org", "gov", "edu", "ac", "or", "ne", "go", "gob", "gen", "web", "my", "sch"
    };

    // Homograph lookalike characters (Cyrillic, Greek, etc. that look like Latin)
    private static readonly Dictionary<char, char> HomographMap = new()
    {
        // Cyrillic lookalikes
        { 'а', 'a' }, { 'е', 'e' }, { 'о', 'o' }, { 'р', 'p' }, { 'с', 'c' }, { 'у', 'y' },
        { 'х', 'x' }, { 'і', 'i' }, { 'ј', 'j' }, { 'ԁ', 'd' }, { 'ԉ', 'g' }, { 'ӏ', 'l' },
        { 'ѕ', 's' }, { 'ԛ', 'q' }, { 'ԝ', 'w' }, { 'ԟ', 'h' }, { 'ԡ', 'k' }, { 'ԧ', 'r' },
        { 'ԫ', 'u' }, { 'ԭ', 'b' }, { 'ѵ', 'v' }, { 'ԯ', 'n' }, { 'Ա', 'm' },
        // Greek lookalikes
        { 'α', 'a' }, { 'β', 'b' }, { 'ε', 'e' }, { 'ζ', 'z' }, { 'η', 'h' }, { 'ι', 'i' },
        { 'κ', 'k' }, { 'μ', 'm' }, { 'ν', 'v' }, { 'ο', 'o' }, { 'ρ', 'p' }, { 'τ', 't' },
        { 'υ', 'y' }, { 'χ', 'x' }, { 'ω', 'w' }, { 'Α', 'A' }, { 'Β', 'B' }, { 'Ε', 'E' },
        { 'Ζ', 'Z' }, { 'Η', 'H' }, { 'Ι', 'I' }, { 'Κ', 'K' }, { 'Μ', 'M' }, { 'Ν', 'N' },
        { 'Ο', 'O' }, { 'Ρ', 'P' }, { 'Τ', 'T' }, { 'Υ', 'Y' }, { 'Χ', 'X' }, { 'Ω', 'W' },
        // Armenian lookalikes
        { 'ա', 'a' }, { 'բ', 'b' }, { 'ց', 'c' }, { 'դ', 'd' }, { 'ե', 'e' }, { 'ֆ', 'f' },
        { 'հ', 'h' }, { 'ի', 'i' }, { 'յ', 'y' }, { 'կ', 'k' }, { 'լ', 'l' },
        { 'մ', 'm' }, { 'ն', 'n' }, { 'ո', 'o' }, { 'պ', 'p' }, { 'ր', 'r' }, { 'ս', 's' },
        { 'տ', 't' }, { 'ւ', 'u' }, { 'խ', 'x' }, { 'ყ', 'q' }, { 'զ', 'z' }
    };

    // Regex for IP address in URL
    private static readonly Regex IpAddressRegex = new(@"^\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}$", RegexOptions.Compiled);

    // Regex for excessive subdomains (subdomain.subdomain.domain.tld)
    private static readonly Regex ExcessiveSubdomainsRegex = new(@"^(?:[a-z0-9-]+\.){4,}", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// What a warning has to add up to before a link is called suspicious. One small sign, such as plain http, is on far too
    /// many good links for the warning to mean anything.
    /// </summary>
    private const int Suspicious = 25;

    /// <summary>Result of link analysis.</summary>
    public sealed record AnalysisResult(
        bool IsSuspicious,
        IReadOnlyList<Warning> Warnings,
        int RiskScore // 0-100
    );

    /// <summary>A specific warning about the link: both texts are interface strings, to be translated where they are shown.</summary>
    public sealed record Warning(
        WarningType Type,
        string Message,
        string Detail
    );

    /// <summary>Type of warning.</summary>
    public enum WarningType
    {
        HomographAttack,
        UrlShortener,
        SuspiciousTld,
        BrandImpersonation,
        IpAddress,
        ExcessiveSubdomains,
        PunycodeDomain,
        SuspiciousPath,
        MismatchedDomain, // Displayed text vs actual URL
        MissingHttps
    }

    /// <summary>
    /// Analyzes a URL for suspicious characteristics.
    /// </summary>
    public static AnalysisResult Analyze(string url, string? displayedText = null)
    {
        var warnings = new List<Warning>();
        int riskScore = 0;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            warnings.Add(new Warning(WarningType.MismatchedDomain, "This isn't a link", "Nothing opens at this address."));
            return new AnalysisResult(true, warnings, 100);
        }

        // Check HTTPS
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add(new Warning(WarningType.MissingHttps, "Not a secure connection", "Others on the way can read what is sent to this site."));
            riskScore += 10;
        }

        string host = Readable(uri.Host.ToLowerInvariant());
        var labels = host.Split('.');

        // Check for IP address instead of domain; a router or a printer at home has nothing else.
        if (IpAddressRegex.IsMatch(host))
        {
            if (!IsHome(host))
            {
                warnings.Add(new Warning(WarningType.IpAddress, "The address is a number, not a name", "A number hides whose site it is."));
                riskScore += 25;
            }
        }
        else
        {
            // Check for names in other alphabets: only those made to look like English letters are a trap.
            if (labels.Any(LooksLatin))
            {
                warnings.Add(new Warning(WarningType.HomographAttack, "Letters that only look like English ones", "The name uses letters of another alphabet to look like a name you know."));
                riskScore += 40;
            }

            // Check for URL shortener
            if (IsUrlShortener(host))
            {
                warnings.Add(new Warning(WarningType.UrlShortener, "A shortened link", "It doesn't show where it leads."));
                riskScore += 30;
            }

            // Check for suspicious TLD
            if (SuspiciousTlds.Contains(labels[^1]))
            {
                warnings.Add(new Warning(WarningType.SuspiciousTld, "Many fake sites have this ending", "Open it only if you know the site."));
                riskScore += 20;
            }

            // Check for brand impersonation
            int likeness = Impersonation(labels);
            if (likeness > 0)
            {
                warnings.Add(new Warning(WarningType.BrandImpersonation, "It may imitate a well-known site", "The name is like a well-known one, but it is another site."));
                riskScore += likeness;
            }

            // Check for excessive subdomains
            if (ExcessiveSubdomainsRegex.IsMatch(host))
            {
                warnings.Add(new Warning(WarningType.ExcessiveSubdomains, "An unusually long name", "Only the end of the name says whose site it is."));
                riskScore += 15;
            }
        }

        // Check if displayed text differs from actual URL (mismatch)
        if (displayedText is not null && !string.IsNullOrWhiteSpace(displayedText))
        {
            if (TryExtractUrl(displayedText, out var displayedUri))
            {
                if (!displayedUri.Host.Equals(uri.Host, StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add(new Warning(WarningType.MismatchedDomain, "Link text doesn't match destination", "The text names one site, and the link leads to another."));
                    riskScore += 50;
                }
            }
        }

        // Cap risk score
        riskScore = Math.Min(riskScore, 100);

        return new AnalysisResult(riskScore >= Suspicious, warnings, riskScore);
    }

    /// <summary>
    /// Checks if a domain is a known URL shortener.
    /// </summary>
    public static bool IsUrlShortener(string host) => UrlShorteners.Contains(host.ToLowerInvariant());

    /// <summary>The host with its xn-- parts turned back into the letters they stand for, and as it is when they stand for none.</summary>
    private static string Readable(string host)
    {
        try
        {
            return new IdnMapping().GetUnicode(host).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return host;
        }
    }

    /// <summary>An address of the home or office network, or of this PC.</summary>
    private static bool IsHome(string host) =>
        IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes() is var b
        && (b[0] is 10 or 127 || (b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] is >= 16 and < 32) || (b[0] == 169 && b[1] == 254));

    /// <summary>
    /// Foreign letters among Latin ones, or a part made only of letters that look Latin ("аррӏе"). A name written in its own
    /// alphabet ("почта", "موقع") is neither.
    /// </summary>
    private static bool LooksLatin(string label)
    {
        var letters = label.Where(char.IsLetter).ToList();
        bool foreign = letters.Any(HomographMap.ContainsKey);
        return foreign && (letters.Any(char.IsAsciiLetter) || letters.All(HomographMap.ContainsKey));
    }

    /// <summary>The name as an eye in a hurry reads it: lookalike letters, accents and digits as the Latin letter they resemble.</summary>
    private static string AsRead(string label)
    {
        var read = new StringBuilder(label.Length);
        foreach (char c in label.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            read.Append(c switch
            {
                '0' => 'o',
                '1' => 'l',
                '3' => 'e',
                '5' => 's',
                'ı' => 'i',
                _ => HomographMap.TryGetValue(c, out var latin) ? char.ToLowerInvariant(latin) : c,
            });
        }
        return read.ToString();
    }

    /// <summary>How much the host looks like a well-known site without being it, as points of risk.</summary>
    private static int Impersonation(string[] labels)
    {
        if (labels.Length < 2)
            return 0;
        // The part a site is registered by: "example" in "www.example.co.uk".
        int own = labels.Length >= 3 && labels[^1].Length == 2 && SecondLevels.Contains(labels[^2]) ? labels.Length - 3 : labels.Length - 2;
        var name = labels[own];
        if (MajorBrands.Contains(name))
            return 0;
        // "google.com.phishing-site.com": a whole address in front of the real one.
        for (int i = 0; i + 1 < own; i++)
            if (MajorBrands.Contains(labels[i]) && SecondLevels.Contains(labels[i + 1]))
                return 40;
        var read = AsRead(name);
        foreach (var brand in MajorBrands)
        {
            if (brand.Length >= 4 && read == brand)
                return 40;
            if (brand.Length >= 6 && !EverydayWords.Contains(brand) && EditDistance(name, brand) <= (brand.Length >= 9 ? 2 : 1))
                return 40;
        }
        // "paypal.example.com" may be a company's own page about PayPal, so it takes another sign beside it.
        return labels.Take(own).Any(l => l.Length >= 6 && MajorBrands.Contains(l) && !EverydayWords.Contains(l)) ? 20 : 0;
    }

    /// <summary>
    /// How many letters have to be changed, added, left out or swapped with their neighbour to make one into the other.
    /// </summary>
    private static int EditDistance(string a, string b)
    {
        int n = a.Length, m = b.Length;
        var d = new int[n + 1, m + 1];

        for (int i = 0; i <= n; i++) d[i, 0] = i;
        for (int j = 0; j <= m; j++) d[0, j] = j;

        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                    d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
            }
        }
        return d[n, m];
    }

    /// <summary>
    /// Tries to extract a URL from displayed text.
    /// </summary>
    private static bool TryExtractUrl(string text, out Uri? uri)
    {
        uri = null;
        text = text.Trim();
        if (Uri.TryCreate(text, UriKind.Absolute, out var result) &&
            (result.Scheme == Uri.UriSchemeHttp || result.Scheme == Uri.UriSchemeHttps))
        {
            uri = result;
            return true;
        }
        return false;
    }

    /// <summary>The warning that matters most for a suspicious link; null when it looks safe.</summary>
    public static Warning? MostSerious(AnalysisResult result) =>
        result.IsSuspicious ? result.Warnings.OrderByDescending(w => GetWarningSeverity(w.Type)).FirstOrDefault() : null;

    /// <summary>
    /// Gets a short summary for UI display.
    /// </summary>
    public static string GetSummary(AnalysisResult result)
    {
        if (!result.IsSuspicious)
            return "✓ Link appears safe";

        var topWarning = result.Warnings.OrderByDescending(w => GetWarningSeverity(w.Type)).First();
        return $"⚠ {topWarning.Message} (Risk: {result.RiskScore}%)";
    }

    private static int GetWarningSeverity(WarningType type) => type switch
    {
        WarningType.MismatchedDomain => 10,
        WarningType.BrandImpersonation => 9,
        WarningType.HomographAttack => 8,
        WarningType.UrlShortener => 7,
        WarningType.PunycodeDomain => 7,
        WarningType.IpAddress => 6,
        WarningType.SuspiciousTld => 5,
        WarningType.ExcessiveSubdomains => 4,
        WarningType.SuspiciousPath => 3,
        WarningType.MissingHttps => 2,
        _ => 1
    };
}