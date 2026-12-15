// SPDX-License-Identifier: Apache-2.0
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Starling.Common;
using Starling.Net.Crypto;
using Starling.Url;

namespace Starling.Net.WebRtc;

/// <summary>
/// A self-signed certificate that authenticates one side of a DTLS
/// association. Peers check it by the SDP fingerprint (RFC 8122), not by a
/// chain of trust. The key is ECDSA P-256 or RSASSA-PKCS1-v1_5, the two
/// algorithms that the WebRTC specification's <c>generateCertificate()</c>
/// requires.
/// </summary>
public sealed class DtlsCertificate : IDisposable
{
    private const ushort EcdsaSecp256r1Sha256 = 0x0403;
    private const ushort RsaPkcs1Sha256 = 0x0401;
    private static readonly byte[] Exponent65537 = [1, 0, 1];

    private readonly AsymmetricAlgorithm _key;

    private DtlsCertificate(AsymmetricAlgorithm key, byte[] der, DateTimeOffset expires)
    {
        _key = key;
        Der = der;
        Expires = expires;
    }

    /// <summary>The DER encoding of the certificate.</summary>
    public byte[] Der { get; }

    /// <summary>When the certificate stops being usable for a new connection.</summary>
    public DateTimeOffset Expires { get; }

    /// <summary>The SHA-256 fingerprint as the SDP <c>fingerprint</c> attribute writes it, such as <c>AB:01:…</c>.</summary>
    public string Sha256Fingerprint => FormatFingerprint(SHA256.HashData(Der));

    /// <summary>Whether the key is RSA, which needs the ECDHE_RSA cipher suite.</summary>
    internal bool IsRsa => _key is RSA;

    /// <summary>Generates a key and a certificate that expires <paramref name="lifetime"/> from now.
    /// Returns <c>NotSupportedError</c> for a key algorithm that cannot authenticate DTLS here:
    /// anything except ECDSA on P-256, and RSASSA-PKCS1-v1_5 with SHA-256, a 1024 to 8192 bit
    /// modulus and the public exponent 65537.</summary>
    public static Result<DtlsCertificate, RtcError> Generate(KeyGenParams algorithm, TimeProvider time, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(algorithm);
        ArgumentNullException.ThrowIfNull(time);
        AsymmetricAlgorithm key;
        CertificateRequest request;
        switch (algorithm)
        {
            case EcKeyGenParams { Scheme: CryptoAlgorithm.Ecdsa, NamedCurve: "P-256" }:
                var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                key = ecdsa;
                request = new CertificateRequest("CN=WebRTC", ecdsa, HashAlgorithmName.SHA256);
                break;
            case RsaHashedKeyGenParams { Scheme: CryptoAlgorithm.RsassaPkcs1V15, Hash: DigestAlgorithm.Sha256, ModulusLength: >= 1024 and <= 8192 } rsaParams
                when rsaParams.PublicExponent.AsSpan().TrimStart((byte)0).SequenceEqual(Exponent65537):
                var rsa = RSA.Create((int)rsaParams.ModulusLength);
                key = rsa;
                request = new CertificateRequest("CN=WebRTC", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                break;
            default:
                return Result<DtlsCertificate, RtcError>.Err(new RtcError("NotSupportedError",
                    "WebRTC certificates support ECDSA P-256 and RSASSA-PKCS1-v1_5 with SHA-256 and the exponent 65537."));
        }

        var now = time.GetUtcNow();
        var expires = now + lifetime;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), expires);
        return Result<DtlsCertificate, RtcError>.Ok(new DtlsCertificate(key, certificate.RawData, expires));
    }

    public void Dispose() => _key.Dispose();

    /// <summary>Signs <paramref name="data"/> with SHA-256 and returns the TLS SignatureScheme (RFC 8446 §4.2.3) it used.</summary>
    internal (ushort Scheme, byte[] Signature) Sign(byte[] data) => _key switch
    {
        ECDsa ecdsa => (EcdsaSecp256r1Sha256, ecdsa.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)),
        RSA rsa => (RsaPkcs1Sha256, rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)),
        _ => throw new InvalidOperationException(),
    };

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

/// <summary>
/// The <c>RTCCertificate</c> interface: a DTLS certificate that script
/// generated and can reuse across connections of the same origin.
/// </summary>
public sealed class RtcCertificate
{
    /// <summary>The longest lifetime <c>generateCertificate()</c> grants, 365 days in milliseconds.</summary>
    public const ulong MaxLifetimeMilliseconds = 31_536_000_000;

    private RtcCertificate(DtlsCertificate certificate, Origin origin)
    {
        Certificate = certificate;
        Origin = origin;
    }

    /// <summary>The origin of the document that generated the certificate.</summary>
    public Origin Origin { get; }

    /// <summary>The <c>expires</c> attribute, in milliseconds since the Unix epoch.</summary>
    public long Expires => Certificate.Expires.ToUnixTimeMilliseconds();

    internal DtlsCertificate Certificate { get; }

    /// <summary><c>generateCertificate()</c>'s key generation for a normalized algorithm. It caps
    /// <paramref name="lifetimeMilliseconds"/> at <see cref="MaxLifetimeMilliseconds"/>.</summary>
    public static Result<RtcCertificate, RtcError> Generate(KeyGenParams algorithm, ulong lifetimeMilliseconds, Origin origin, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(origin);
        var lifetime = TimeSpan.FromMilliseconds(Math.Min(lifetimeMilliseconds, MaxLifetimeMilliseconds));
        var generated = DtlsCertificate.Generate(algorithm, time, lifetime);
        return generated.IsOk
            ? Result<RtcCertificate, RtcError>.Ok(new RtcCertificate(generated.Value, origin))
            : Result<RtcCertificate, RtcError>.Err(generated.Error);
    }

    /// <summary><c>getFingerprints()</c>: the SHA-256 fingerprint in lowercase hex, as RFC 8122 writes it.</summary>
    public IReadOnlyList<(string Algorithm, string Value)> Fingerprints() =>
        [("sha-256", Certificate.Sha256Fingerprint.ToLowerInvariant())];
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
