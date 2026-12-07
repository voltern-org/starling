namespace Starling.Net.Tls;

/// <summary>
/// A human-facing summary of the leaf certificate presented by a TLS peer,
/// captured after a successful TLS handshake.
/// </summary>
public sealed record CertificateSummary(
    string Subject,
    string Issuer,
    DateTimeOffset NotBefore,
    DateTimeOffset NotAfter);
