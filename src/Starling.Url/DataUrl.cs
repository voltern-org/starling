using System.Buffers.Text;

namespace Starling.Url;

/// <summary>
/// Decode <c>data:</c> URLs into their MIME type + payload bytes per
/// <see href="https://datatracker.ietf.org/doc/html/rfc2397">RFC 2397</see>.
/// </summary>
/// <remarks>
/// Form: <c>data:[&lt;mediatype&gt;][;base64],&lt;data&gt;</c>. When base64
/// is absent the payload is URL-encoded text; we percent-decode it to bytes.
/// Used by <c>ImageFetcher</c> so inline <c>&lt;img src="data:..."&gt;</c>
/// (very common on Google et al. for icons) decodes locally instead of
/// hitting the network.
/// </remarks>
public static class DataUrl
{
    public readonly record struct Payload(string MediaType, byte[] Bytes);
    public const int MaxPayloadBytes = 32 * 1024 * 1024; // 32 MiB

    /// <summary>
    /// Attempt to decode a <see cref="Url"/> whose scheme is <c>data</c>.
    /// Returns <c>false</c> for any other scheme, malformed data URLs, or
    /// payloads that exceed <paramref name="maxBytes"/>.
    /// </summary>
    public static bool TryDecode(Url url, out Payload payload, int maxBytes = MaxPayloadBytes)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        payload = default;
        if (!url.IsData || string.IsNullOrEmpty(url.Path))
        {
            return false;
        }

        // The parser separates '?' and '#' from the opaque path. They are
        // literal payload characters here, even when the component is empty.
        var raw = url.Path;
        var query = url.Query;
        var fragment = url.Fragment;
        var comma = raw.IndexOf(',');
        if (comma < 0 && (query is not null || fragment is not null))
        {
            // Only a delimiter outside the path can split the metadata.
            raw = string.Concat(raw, query is null ? null : "?", query, fragment is null ? null : "#", fragment);
            comma = raw.IndexOf(',');
            query = fragment = null;
        }
        if (comma < 0)
        {
            return false;
        }

        var meta = raw.AsSpan(0, comma);
        var body = raw.AsSpan(comma + 1);
        byte[] bytes;
        if (meta.EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
        {
            meta = meta[..^";base64".Length];
            body = body.Trim();
            if (query is not null || fragment is not null
                || ((long)body.Length + 3) / 4 * 3 > maxBytes || !Base64.IsValid(body, out var length))
            {
                return false;
            }

            bytes = GC.AllocateUninitializedArray<byte>(length);
            if (!Convert.TryFromBase64Chars(body, bytes, out var written) || written != length)
            {
                return false;
            }
        }
        else
        {
            if ((long)body.Length + (query?.Length ?? 0) + (fragment?.Length ?? 0) > 3L * maxBytes)
            {
                return false;
            }

            var length = Percent.DecodedLength(body)
                + (query is null ? 0 : 1 + Percent.DecodedLength(query))
                + (fragment is null ? 0 : 1 + Percent.DecodedLength(fragment));
            if (length > maxBytes)
            {
                return false;
            }

            bytes = GC.AllocateUninitializedArray<byte>((int)length);
            var offset = Percent.DecodeInto(body, bytes);
            if (query is not null)
            {
                bytes[offset++] = (byte)'?';
                offset += Percent.DecodeInto(query, bytes.AsSpan(offset));
            }
            if (fragment is not null)
            {
                bytes[offset++] = (byte)'#';
                Percent.DecodeInto(fragment, bytes.AsSpan(offset));
            }
        }

        payload = new Payload(meta.IsEmpty ? "text/plain;charset=US-ASCII" : meta.ToString(), bytes);
        return true;
    }
}
