namespace Starling.Url;

/// <summary>
/// URL value type modeled on the WHATWG URL spec
/// (<see href="https://url.spec.whatwg.org/#concept-url"/>). Constructed
/// either positionally or via the
/// <see cref="UrlParser.Parse(string)"/> state machine which populates the
/// optional <see cref="Username"/>/<see cref="Password"/> as well.
/// </summary>
public sealed record Url(
    string Scheme,
    string? Host,
    int? Port,
    string Path,
    string? Query,
    string? Fragment)
{
    /// <summary>Optional username component of the URL's authority.</summary>
    public string? Username { get; init; }

    /// <summary>Optional password component of the URL's authority.</summary>
    public string? Password { get; init; }

    public bool IsFile => Scheme.Equals("file", StringComparison.OrdinalIgnoreCase);
    public bool IsHttp => Scheme.Equals("http", StringComparison.OrdinalIgnoreCase);
    public bool IsHttps => Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
    public bool IsData => Scheme.Equals("data", StringComparison.OrdinalIgnoreCase);
    public bool IsBlob => Scheme.Equals("blob", StringComparison.OrdinalIgnoreCase);

    /// <summary>[Secure Contexts §3.2] Whether a document or worker at this URL
    /// can be a secure context. <c>file:</c> counts as trustworthy here because
    /// Starling gives file URLs an opaque origin, which §3.1 would reject.</summary>
    public bool IsPotentiallyTrustworthy => Scheme switch
    {
        "about" => Path is "blank" or "srcdoc",
        "data" or "file" => true,
        _ => Origin.Of(this).IsPotentiallyTrustworthy,
    };

    /// <summary>True if Scheme is one of <c>http</c>, <c>https</c>,
    /// <c>ws</c>, <c>wss</c>, <c>ftp</c>, <c>file</c> — the "special schemes"
    /// from §3.1 with built-in default port + authority rules.</summary>
    public bool IsSpecial => SpecialSchemes.IsSpecial(Scheme);

    /// <summary>Default port for the scheme, or null if none defined.</summary>
    public int? DefaultPort => SpecialSchemes.DefaultPort(Scheme);

    public override string ToString()
    {
        var authority = Host is not null || IsFile;
        // URL §4.5 serializer: without a host, a path whose first segment is
        // empty gets "/." so that it does not read back as an authority.
        var prefix = authority ? "://" : Path.StartsWith("//", StringComparison.Ordinal) ? ":/." : ":";
        var credentials = authority && (!string.IsNullOrEmpty(Username) || !string.IsNullOrEmpty(Password));
        if (!credentials && Port is null && Query is null && Fragment is null)
        {
            return string.Concat(Scheme, prefix, Host, Path);
        }

        var password = credentials && !string.IsNullOrEmpty(Password);
        var hasPort = authority && Port.HasValue;
        return string.Concat(Scheme, prefix,
            credentials ? Username : null, password ? ":" : null, password ? Password : null, credentials ? "@" : null,
            Host, hasPort ? ":" : null, hasPort ? Port.GetValueOrDefault().ToString() : null,
            Path, Query is null ? null : "?", Query, Fragment is null ? null : "#", Fragment);
    }

    /// <summary>
    /// Translate a <c>file://</c> URL to a local filesystem path. Throws if not
    /// a file URL.
    /// </summary>
    public string ToFileSystemPath()
    {
        if (!IsFile)
        {
            throw new InvalidOperationException($"URL is not a file:// URL: {this}");
        }

        // WHATWG: file URLs may have an empty host (file:///foo) or "localhost".
        // For relative file paths supplied as `file://./foo.html` we treat the
        // path verbatim. This is loose vs spec, but keeps local file inputs useful.
        var path = Path.AsSpan();
        if (path.StartsWith("//", StringComparison.Ordinal))
        {
            path = path[1..];
        }

        // A Windows file URL path is "/C:/dir/file". The disk path has no leading slash.
        if (OperatingSystem.IsWindows() && path.Length >= 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':')
        {
            path = path[1..];
        }

        return path.Length == Path.Length ? Path : path.ToString();
    }
}
