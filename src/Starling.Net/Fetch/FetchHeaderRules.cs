// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using Starling.Net.Http;

namespace Starling.Net.Fetch;

/// <summary>The method and header classifications of the Fetch Standard
/// (§2.2.1 Methods and §2.2.2 Headers).</summary>
public static class FetchHeaderRules
{
    private static readonly FrozenSet<string> ForbiddenRequestHeaderNames = FrozenSet.Create(StringComparer.OrdinalIgnoreCase,
        "accept-charset", "accept-encoding", "access-control-request-headers", "access-control-request-method",
        "connection", "content-length", "cookie", "cookie2", "date", "dnt", "expect", "host", "keep-alive",
        "origin", "referer", "set-cookie", "te", "trailer", "transfer-encoding", "upgrade", "via");

    private static readonly FrozenSet<string> MethodOverrideHeaderNames = FrozenSet.Create(StringComparer.OrdinalIgnoreCase,
        "x-http-method", "x-http-method-override", "x-method-override");

    private static readonly FrozenSet<string> NormalizedMethods = FrozenSet.Create(StringComparer.OrdinalIgnoreCase,
        "DELETE", "GET", "HEAD", "OPTIONS", "POST", "PUT");

    private static readonly FrozenSet<string> SafelistedResponseHeaderNames = FrozenSet.Create(StringComparer.OrdinalIgnoreCase,
        "cache-control", "content-language", "content-length", "content-type", "expires", "last-modified", "pragma");

    /// <summary>The names a redirect that changes the method to GET removes.</summary>
    public static IReadOnlyList<string> RequestBodyHeaderNames { get; } =
        ["content-encoding", "content-language", "content-location", "content-type"];

    /// <summary>A forbidden method: <c>CONNECT</c>, <c>TRACE</c> or <c>TRACK</c>,
    /// in any case.</summary>
    public static bool IsForbiddenMethod(string method) => IsForbiddenMethod(method.AsSpan());

    private static bool IsForbiddenMethod(ReadOnlySpan<char> method) =>
        method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase)
        || method.Equals("TRACE", StringComparison.OrdinalIgnoreCase)
        || method.Equals("TRACK", StringComparison.OrdinalIgnoreCase);

    /// <summary>"Normalize" a method: the six standard methods are upper-cased,
    /// any other method is kept as given.</summary>
    public static string NormalizeMethod(string method) =>
        NormalizedMethods.TryGetValue(method, out var normalized) ? normalized : method;

    /// <summary>True when <paramref name="method"/> is an HTTP token.</summary>
    public static bool IsMethod(string method)
    {
        return MimeTypeRecord.IsToken(method);
    }

    public static bool IsCorsSafelistedMethod(string method) => method is "GET" or "HEAD" or "POST";

    /// <summary>True when <paramref name="text"/> matches the HTTP
    /// reason-phrase production: tabs, spaces, visible ASCII and obs-text.</summary>
    public static bool IsReasonPhrase(string text)
    {
        foreach (var c in text)
        {
            if (c != '\t' && c is < ' ' or '\x7F' or > '\xFF')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A redirect status: 301, 302, 303, 307 or 308.</summary>
    public static bool IsRedirectStatus(int status) => status is 301 or 302 or 303 or 307 or 308;

    /// <summary>A null body status: 101, 103, 204, 205 or 304.</summary>
    public static bool IsNullBodyStatus(int status) => status is 101 or 103 or 204 or 205 or 304;

    /// <summary>A forbidden request-header: the client owns it, so script cannot set it.</summary>
    public static bool IsForbiddenRequestHeader(string name, string value)
    {
        if (ForbiddenRequestHeaderNames.Contains(name)
            || name.StartsWith("proxy-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("sec-", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!MethodOverrideHeaderNames.Contains(name))
        {
            return false;
        }

        var methods = value.AsSpan();
        foreach (var range in methods.Split(','))
        {
            if (IsForbiddenMethod(methods[range].Trim(" \t")))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsForbiddenResponseHeaderName(string name) =>
        name.Equals("set-cookie", StringComparison.OrdinalIgnoreCase)
        || name.Equals("set-cookie2", StringComparison.OrdinalIgnoreCase);

    /// <summary>A no-CORS-safelisted request-header name.</summary>
    public static bool IsNoCorsSafelistedRequestHeaderName(string name) =>
        name.Equals("accept", StringComparison.OrdinalIgnoreCase)
        || name.Equals("accept-language", StringComparison.OrdinalIgnoreCase)
        || name.Equals("content-language", StringComparison.OrdinalIgnoreCase)
        || name.Equals("content-type", StringComparison.OrdinalIgnoreCase);

    /// <summary>A no-CORS-safelisted request-header: a safelisted name whose
    /// value is CORS-safelisted.</summary>
    public static bool IsNoCorsSafelistedRequestHeader(string name, string value) =>
        IsNoCorsSafelistedRequestHeaderName(name) && IsCorsSafelistedRequestHeader(name, value);

    /// <summary>A CORS-safelisted request-header (§2.2.2).</summary>
    public static bool IsCorsSafelistedRequestHeader(string name, string value)
    {
        if (value.Length > 128)
        {
            return false;
        }

        if (name.Equals("accept", StringComparison.OrdinalIgnoreCase))
        {
            return !value.AsSpan().ContainsAny(CorsUnsafeBytes);
        }

        if (name.Equals("accept-language", StringComparison.OrdinalIgnoreCase)
            || name.Equals("content-language", StringComparison.OrdinalIgnoreCase))
        {
            return !value.AsSpan().ContainsAnyExcept(LanguageBytes);
        }

        if (name.Equals("content-type", StringComparison.OrdinalIgnoreCase))
        {
            if (value.AsSpan().ContainsAny(CorsUnsafeBytes))
            {
                return false;
            }

            var essence = EssenceSpan(value);
            return essence.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
                || essence.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
                || essence.Equals("text/plain", StringComparison.OrdinalIgnoreCase);
        }

        return name.Equals("range", StringComparison.OrdinalIgnoreCase) && IsSimpleRange(value);
    }

    /// <summary>The CORS-unsafe request-header names of <paramref name="headers"/>:
    /// lower-cased, sorted and without duplicates.</summary>
    public static IReadOnlyList<string> CorsUnsafeRequestHeaderNames(HttpHeaders headers)
    {
        HashSet<string>? unsafeNames = null;
        var safelistedSize = 0;
        foreach (var (name, value) in headers.Fields)
        {
            if (IsCorsSafelistedRequestHeader(name, value))
            {
                safelistedSize += value.Length;
            }
            else
            {
                (unsafeNames ??= new(StringComparer.OrdinalIgnoreCase)).Add(name);
            }
        }

        // Only an over-budget request needs the safelisted names as well.
        if (safelistedSize > 1024)
        {
            unsafeNames ??= new(StringComparer.OrdinalIgnoreCase);
            foreach (var header in headers.Fields)
            {
                unsafeNames.Add(header.Key);
            }
        }

        if (unsafeNames is null)
        {
            return [];
        }

        var result = new string[unsafeNames.Count];
        var index = 0;
        foreach (var name in unsafeNames)
        {
            result[index++] = name.ToLowerInvariant();
        }

        Array.Sort(result, StringComparer.Ordinal);
        return result;
    }

    /// <summary>A CORS-safelisted response-header name given the names of
    /// <c>Access-Control-Expose-Headers</c>.</summary>
    public static bool IsCorsSafelistedResponseHeaderName(string name, IReadOnlyCollection<string> exposed)
    {
        if (SafelistedResponseHeaderNames.Contains(name))
        {
            return true;
        }

        foreach (var candidate in exposed)
        {
            if (candidate.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>"Extract header list values" for a comma-separated list header:
    /// every value of every field, trimmed, without empty items.</summary>
    public static List<string> ExtractListValues(HttpHeaders headers, string name)
    {
        var values = new List<string>();
        var parts = ListValues(headers, name);
        while (parts.MoveNext())
        {
            values.Add(parts.CurrentString);
        }

        return values;
    }

    internal static bool HasNoSniff(HttpHeaders headers)
    {
        var parts = ListValues(headers, "X-Content-Type-Options");
        return parts.MoveNext() && parts.Current.Equals("nosniff", StringComparison.OrdinalIgnoreCase);
    }

    internal static ListValueEnumerator ListValues(HttpHeaders headers, string name) => new(headers.Fields, name);

    internal ref struct ListValueEnumerator(ReadOnlySpan<KeyValuePair<string, string>> fields, string name)
    {
        private readonly ReadOnlySpan<KeyValuePair<string, string>> _fields = fields;
        private ReadOnlySpan<char> _remaining;
        private int _index = -1;

        public readonly ListValueEnumerator GetEnumerator() => this;

        public ReadOnlySpan<char> Current { get; private set; }

        public readonly string CurrentString => Current.Length == _fields[_index].Value.Length
            ? _fields[_index].Value
            : Current.ToString();

        public bool MoveNext()
        {
            while (true)
            {
                while (_remaining.IsEmpty)
                {
                    if (++_index >= _fields.Length)
                    {
                        return false;
                    }
                    if (_fields[_index].Key.Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        _remaining = _fields[_index].Value.AsSpan();
                    }
                }

                var comma = _remaining.IndexOf(',');
                Current = (comma < 0 ? _remaining : _remaining[..comma]).Trim(" \t");
                _remaining = comma < 0 ? default : _remaining[(comma + 1)..];
                if (!Current.IsEmpty)
                {
                    return true;
                }
            }
        }
    }

    /// <summary>The lower-cased essence of a MIME type, or null when the value
    /// does not start with a <c>type/subtype</c> pair of tokens.</summary>
    public static string? MimeEssence(string value)
    {
        var essence = EssenceSpan(value);
        var slash = essence.IndexOf('/');
        if (slash <= 0 || !MimeTypeRecord.IsToken(essence[..slash]) || !MimeTypeRecord.IsToken(essence[(slash + 1)..]))
        {
            return null;
        }

        if (essence.Length == value.Length)
        {
            return value.ToLowerInvariant();
        }

        return MimeTypeRecord.LowercaseToken(essence);
    }

    private static ReadOnlySpan<char> EssenceSpan(string value)
    {
        var semicolon = value.IndexOf(';', StringComparison.Ordinal);
        return value.AsSpan(0, semicolon < 0 ? value.Length : semicolon).Trim(" \t\r\n");
    }

    private static readonly SearchValues<char> LanguageBytes =
        SearchValues.Create(" *,-.;=0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");

    private static readonly SearchValues<char> CorsUnsafeBytes = SearchValues.Create(
        "\"():<>?@[\\]{}\u007f\u0000\u0001\u0002\u0003\u0004\u0005\u0006\u0007\u0008\u000a\u000b\u000c\u000d\u000e\u000f"
        + "\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001a\u001b\u001c\u001d\u001e\u001f");

    private static bool IsSimpleRange(string value)
    {
        if (!value.StartsWith("bytes=", StringComparison.Ordinal))
        {
            return false;
        }

        var range = value.AsSpan(6);
        var dash = range.IndexOf('-');
        if (dash < 0)
        {
            return false;
        }

        var start = range[..dash];
        var end = range[(dash + 1)..];
        if (start.Length is 0 or > 19 || end.Length > 19 || range.Contains('\0')
            || !ulong.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out var first))
        {
            return false;
        }

        return end.IsEmpty || (ulong.TryParse(end, NumberStyles.None, CultureInfo.InvariantCulture, out var last) && first <= last);
    }
}
