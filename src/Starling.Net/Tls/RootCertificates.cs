using System.Security.Cryptography.X509Certificates;

namespace Starling.Net.Tls;

/// <summary>Trust anchors supplied explicitly by a caller for custom verification.</summary>
public sealed class RootCertificates
{
    private RootCertificates(X509Certificate2Collection certificates)
    {
        Certificates = certificates;
    }

    public X509Certificate2Collection Certificates { get; }

    public static RootCertificates FromPem(Stream pemStream)
    {
        if (pemStream is null)
        {
            throw new ArgumentNullException(nameof(pemStream));
        }

        using var reader = new StreamReader(pemStream);
        var pem = reader.ReadToEnd();
        var certificates = new X509Certificate2Collection();
        certificates.ImportFromPem(pem);
        if (certificates.Count == 0)
        {
            throw new InvalidDataException("root certificate bundle is empty");
        }

        return new RootCertificates(certificates);
    }
}
