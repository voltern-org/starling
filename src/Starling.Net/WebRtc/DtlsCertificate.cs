// SPDX-License-Identifier: Apache-2.0
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Starling.Net.WebRtc;

/// <summary>
/// A self-signed ECDSA P-256 certificate that authenticates one side of a
/// DTLS association. Peers check it by the SDP fingerprint (RFC 8122), not by
/// a chain of trust.
/// </summary>
public sealed class DtlsCertificate : IDisposable
{
    private DtlsCertificate(ECDsa key, byte[] der, DateTimeOffset expires)
    {
        Key = key;
        Der = der;
        Expires = expires;
    }

    internal ECDsa Key { get; }

    /// <summary>The DER encoding of the certificate.</summary>
    public byte[] Der { get; }

    public DateTimeOffset Expires { get; }

    /// <summary>The SHA-256 fingerprint as the SDP <c>fingerprint</c> attribute writes it, such as <c>AB:01:…</c>.</summary>
    public string Sha256Fingerprint => FormatFingerprint(SHA256.HashData(Der));

    public static DtlsCertificate Generate(TimeProvider time, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(time);
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=WebRTC", key, HashAlgorithmName.SHA256);
        var now = time.GetUtcNow();
        var expires = now + lifetime;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), expires);
        return new DtlsCertificate(key, certificate.RawData, expires);
    }

    public void Dispose() => Key.Dispose();

    internal static string FormatFingerprint(ReadOnlySpan<byte> digest)
    {
        var text = new StringBuilder(digest.Length * 3);
        foreach (var b in digest)
        {
            if (text.Length > 0)
            {
                text.Append(':');
            }

            text.Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
        }

        return text.ToString();
    }
}

/// <summary>An SDP <c>fingerprint</c> attribute: a hash function name and the digest it gave.</summary>
public sealed record DtlsFingerprint(string Algorithm, byte[] Value)
{
    /// <summary>Parses <c>sha-256 AB:CD:…</c>. Returns null for an unknown hash or a malformed digest.</summary>
    public static DtlsFingerprint? Parse(string attributeValue)
    {
        ArgumentNullException.ThrowIfNull(attributeValue);
        var space = attributeValue.IndexOf(' ', StringComparison.Ordinal);
        if (space <= 0)
        {
            return null;
        }

        var algorithm = attributeValue[..space].ToLowerInvariant();
        if (HashLength(algorithm) is not { } length)
        {
            return null;
        }

        var hex = attributeValue[(space + 1)..].Trim().Replace(":", "", StringComparison.Ordinal);
        if (hex.Length != length * 2)
        {
            return null;
        }

        try
        {
            return new DtlsFingerprint(algorithm, Convert.FromHexString(hex));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="der"/> hashes to this digest.</summary>
    public bool Matches(ReadOnlySpan<byte> der)
    {
        var digest = Algorithm switch
        {
            "sha-1" => SHA1.HashData(der),
            "sha-256" => SHA256.HashData(der),
            "sha-384" => SHA384.HashData(der),
            "sha-512" => SHA512.HashData(der),
            _ => [],
        };
        return digest.Length > 0 && CryptographicOperations.FixedTimeEquals(digest, Value);
    }

    private static int? HashLength(string algorithm) => algorithm switch
    {
        "sha-1" => 20,
        "sha-256" => 32,
        "sha-384" => 48,
        "sha-512" => 64,
        _ => null,
    };
}
