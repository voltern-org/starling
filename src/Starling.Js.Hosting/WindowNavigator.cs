// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Hosting;

/// <summary>HTML "navigator compatibility mode", which the user agent string selects.</summary>
public enum NavigatorCompatibility
{
    Unknown = 0,
    Chrome,
    Gecko,
    WebKit,
}

/// <summary>The navigator members that the user agent string decides, as the browser it names reports them.
/// One parse of the string sets them all, so they cannot disagree with it or each other.</summary>
internal sealed record NavigatorIdentity(NavigatorCompatibility Compatibility, string Platform, string AppVersion, string Oscpu)
{
    public static NavigatorIdentity Parse(string userAgent)
    {
        var compatibility = userAgent.Contains("Chrome/", StringComparison.Ordinal) ? NavigatorCompatibility.Chrome
            : userAgent.Contains("AppleWebKit/", StringComparison.Ordinal) ? NavigatorCompatibility.WebKit : NavigatorCompatibility.Gecko;
        var open = userAgent.IndexOf('(', StringComparison.Ordinal);
        var close = open < 0 ? -1 : userAgent.IndexOf(')', open);
        var comment = close < 0 ? "" : userAgent[(open + 1)..close];
        var tokens = comment.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var system = tokens is [var first, ..] ? first : "";
        var platform = system switch
        {
            "Macintosh" => "MacIntel",
            "iPhone" or "iPad" => system,
            _ when system.StartsWith("Windows", StringComparison.Ordinal) => "Win32",
            _ => Array.Find(tokens, static t => t.StartsWith("Linux ", StringComparison.Ordinal)) ?? (system == "Linux" ? "Linux" : ""),
        };

        // HTML appVersion: Chrome and WebKit report the string after "Mozilla/"; Firefox reports only its window system.
        string appVersion;
        if (compatibility != NavigatorCompatibility.Gecko && userAgent.StartsWith("Mozilla/", StringComparison.Ordinal))
        {
            appVersion = userAgent["Mozilla/".Length..];
        }
        else
        {
            appVersion = system switch
            {
                "Macintosh" or "X11" or "Android" => $"5.0 ({system})",
                _ when system.StartsWith("Windows", StringComparison.Ordinal) => "5.0 (Windows)",
                _ => "5.0",
            };
        }

        // Firefox's oscpu is the comment without its window system and rv: tokens.
        var oscpuTokens = tokens.Where(t => t is not ("Macintosh" or "X11") && !t.StartsWith("rv:", StringComparison.Ordinal));
        return new NavigatorIdentity(compatibility, platform, appVersion, string.Join("; ", oscpuTokens));
    }
}

public sealed class WindowNavigator(string userAgent, IReadOnlyList<string> languages, UserActivation userActivation, SessionClipboard clipboard,
    LockManager locks, StorageManager storage, CredentialsContainer credentials)
{
    private readonly NavigatorIdentity _identity = NavigatorIdentity.Parse(userAgent);

    public string UserAgent { get; } = userAgent;

    public NavigatorCompatibility Compatibility => _identity.Compatibility;

    public string AppCodeName => "Mozilla";
    public string AppName => "Netscape";

    /// <summary>HTML appVersion, as the browser that the user agent string names reports it.</summary>
    public string AppVersion => _identity.AppVersion;

    /// <summary>HTML platform, as the browser that the user agent string names reports it, such as
    /// <c>MacIntel</c>, <c>Win32</c> or <c>Linux x86_64</c>. Empty for a system the string does not name.</summary>
    public string Platform => _identity.Platform;

    public string Product => "Gecko";

    /// <summary>HTML productSub: "20100101" in Gecko mode, else "20030107".</summary>
    public string ProductSub => Compatibility == NavigatorCompatibility.Gecko ? "20100101" : "20030107";

    /// <summary>HTML vendor: "Google Inc." or "Apple Computer, Inc." when the user agent
    /// string claims that engine, else the empty string.</summary>
    public string Vendor => Compatibility switch
    {
        NavigatorCompatibility.Chrome => "Google Inc.",
        NavigatorCompatibility.WebKit => "Apple Computer, Inc.",
        _ => "",
    };

    public string VendorSub => "";

    /// <summary>Gecko mode only: the operating system part of the user agent string, as Firefox reports it.</summary>
    public string Oscpu => _identity.Oscpu;

    /// <summary>Gecko mode only.</summary>
    public bool TaintEnabled() => false;

    /// <summary>The user's preferred languages, most preferred first: the list the
    /// page's HTTP client names in <c>Accept-Language</c>.</summary>
    public IReadOnlyList<string> Languages { get; } = languages.Count > 0 ? languages : throw new ArgumentException("At least one language is required.", nameof(languages));

    public string Language => Languages[0];
    public bool OnLine => true;
    public bool CookieEnabled => true;

    public int HardwareConcurrency => Environment.ProcessorCount;
    public int MaxTouchPoints => 0;
    public bool PdfViewerEnabled => false;

    /// <summary>Empty, because <see cref="PdfViewerEnabled"/> is false (HTML "PDF viewing support").</summary>
    public PluginArray Plugins { get; } = new([]);

    /// <inheritdoc cref="Plugins"/>
    public MimeTypeArray MimeTypes { get; } = new([]);

    public UserActivation UserActivation { get; } = userActivation;

    public WindowClipboard Clipboard { get; } = new(clipboard, userActivation);

    public LockManager Locks { get; } = locks;

    public StorageManager Storage { get; } = storage;

    public Gpu Gpu { get; } = new();

    public CredentialsContainer Credentials { get; } = credentials;

    public MediaCapabilities MediaCapabilities { get; } = new();

    /// <summary>WebDriver navigator.webdriver: true only under remote control, which Starling does not offer.</summary>
    public bool Webdriver => false;
    public bool JavaEnabled() => false;
}
