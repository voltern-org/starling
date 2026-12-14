using System.Collections.Frozen;
using System.Text;

namespace Starling.Net.Http.Cookies;

/// <summary>
/// Mozilla's Public Suffix List, used to reject cookies whose <c>Domain</c>
/// attribute is itself a registry-controlled label (e.g. <c>com</c>,
/// <c>co.uk</c>, <c>github.io</c>).
/// </summary>
/// <remarks>
/// <para>
/// Source file <c>Resources/Psl/effective_tld_names.dat</c> is bundled at
/// build time. Refresh quarterly via <c>tools/update-psl</c> (TBD).
/// </para>
/// <para>
/// Algorithm follows the official rules at
/// <see href="https://publicsuffix.org/list/"/>:
/// <list type="number">
///   <item>The matching rule is the rule with the most labels that matches.</item>
///   <item>An exception rule (prefixed <c>!</c>) wins over any non-exception rule.</item>
///   <item>If no rule matches, the default rule is <c>*</c> (matches one label).</item>
///   <item>If the matching rule is an exception, drop its leftmost label.</item>
///   <item>The domain is a public suffix iff it has the same label count as the prevailing rule.</item>
/// </list>
/// </para>
/// </remarks>
public sealed class PublicSuffixList
{
    private readonly FrozenSet<string> _exact;
    private readonly FrozenSet<string> _wildcard;   // suffix portion (after "*.")
    private readonly FrozenSet<string> _exception;  // matched verbatim (without leading "!")

    private PublicSuffixList(HashSet<string> exact, HashSet<string> wildcard, HashSet<string> exception)
    {
        _exact = exact.ToFrozenSet(StringComparer.Ordinal);
        _wildcard = wildcard.ToFrozenSet(StringComparer.Ordinal);
        _exception = exception.ToFrozenSet(StringComparer.Ordinal);
    }

    /// <summary>Total rule count; useful for sanity-checking the bundle loaded.</summary>
    public int RuleCount => _exact.Count + _wildcard.Count + _exception.Count;

    private static readonly Lazy<PublicSuffixList> _default = new(LoadEmbedded);
    public static PublicSuffixList Default => _default.Value;

    /// <summary>
    /// True if <paramref name="domain"/> is itself a public suffix (i.e. it
    /// is not registrable). Lookup is case-insensitive; trailing dots are
    /// stripped.
    /// </summary>
    public bool IsPublicSuffix(string domain)
    {
        if (string.IsNullOrEmpty(domain))
        {
            return false;
        }

        return IsSuffix(Normalize(domain));
    }

    private bool IsSuffix(ReadOnlySpan<char> domain)
    {
        // Only a rule covering all labels can make the whole domain a suffix.
        // A single label also matches the default "*" rule.
        var dot = domain.IndexOf('.');
        if (dot >= 0 && !_exact.GetAlternateLookup<ReadOnlySpan<char>>().Contains(domain)
            && !_wildcard.GetAlternateLookup<ReadOnlySpan<char>>().Contains(domain[(dot + 1)..]))
        {
            return false;
        }

        var exceptions = _exception.GetAlternateLookup<ReadOnlySpan<char>>();
        while (!exceptions.Contains(domain))
        {
            if (dot < 0)
            {
                return true;
            }

            domain = domain[(dot + 1)..];
            dot = domain.IndexOf('.');
        }

        return false;
    }

    /// <summary>
    /// The registrable domain of <paramref name="host"/>: its public suffix and
    /// one more label. Null for an IP address, or for a host that is itself a
    /// public suffix.
    /// </summary>
    public string? RegistrableDomain(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.Length == 0 || host.StartsWith('[') || System.Net.IPAddress.TryParse(host, out _))
        {
            return null;
        }

        var normalized = Normalize(host);
        var dot = normalized.LastIndexOf('.');
        if (dot < 0 || !IsSuffix(normalized[(dot + 1)..].Trim()))
        {
            return null;
        }

        do
        {
            dot = normalized[..dot].LastIndexOf('.');
            var candidate = normalized[(dot + 1)..];
            if (!IsSuffix(candidate.Trim()))
            {
                return candidate.Length == host.Length && candidate.SequenceEqual(host) ? host : candidate.ToString();
            }
        }
        while (dot >= 0);

        return null;
    }

    /// <summary>
    /// Parse a PSL data file. Lines beginning with <c>//</c> and blank lines
    /// are skipped. Both ICANN and PRIVATE sections are loaded — the cookie
    /// blocking algorithm doesn't distinguish between them.
    /// </summary>
    public static PublicSuffixList Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var exact = new HashSet<string>(StringComparer.Ordinal);
        var wildcard = new HashSet<string>(StringComparer.Ordinal);
        var exception = new HashSet<string>(StringComparer.Ordinal);

        var data = text.AsSpan();
        foreach (var range in data.Split('\n'))
        {
            var line = data[range].Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            // Many entries have inline whitespace separating extra commentary.
            // The rule is the first whitespace-separated token.
            var space = line.IndexOf(' ');
            if (space > 0)
            {
                line = line[..space];
            }

            if (line[0] == '!')
            {
                exception.Add(line[1..].ToString().ToLowerInvariant());
            }
            else if (line.StartsWith("*.", StringComparison.Ordinal))
            {
                wildcard.Add(line[2..].ToString().ToLowerInvariant());
            }
            else
            {
                exact.Add(line.ToString().ToLowerInvariant());
            }
        }

        return new PublicSuffixList(exact, wildcard, exception);
    }

    private static PublicSuffixList LoadEmbedded()
    {
        var assembly = typeof(PublicSuffixList).Assembly;
        const string resourceName = "Starling.Net.Resources.Psl.effective_tld_names.dat";
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException(
                $"Embedded PSL not found ({resourceName}). Searched: " +
                string.Join(", ", assembly.GetManifestResourceNames()));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return Parse(reader.ReadToEnd());
    }

    private static ReadOnlySpan<char> Normalize(string domain) =>
        domain.ToLowerInvariant().AsSpan().Trim().TrimEnd('.');
}
