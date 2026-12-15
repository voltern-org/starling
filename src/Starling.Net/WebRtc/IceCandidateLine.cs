// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;

namespace Starling.Net.WebRtc;

/// <summary>The candidate types of RFC 8445 section 5.1.1.</summary>
public enum IceCandidateKind
{
    Unknown = 0,
    Host = 1,
    ServerReflexive = 2,
    PeerReflexive = 3,
    Relay = 4,
}

/// <summary>
/// One <c>candidate</c> attribute value (RFC 8839 section 5.1), without the
/// <c>a=</c> prefix, such as <c>candidate:1 1 udp 2130706431 192.0.2.1 50000 typ host</c>.
/// </summary>
public sealed record IceCandidateLine
{
    public required string Foundation { get; init; }

    public required int Component { get; init; }

    /// <summary>The transport in lowercase, <c>udp</c> or <c>tcp</c>.</summary>
    public required string Protocol { get; init; }

    public required uint Priority { get; init; }

    /// <summary>An IP address or, for an mDNS candidate, a <c>.local</c> host name.</summary>
    public required string Address { get; init; }

    public required int Port { get; init; }

    public required IceCandidateKind Kind { get; init; }

    public string? RelatedAddress { get; init; }

    public int? RelatedPort { get; init; }

    public string? TcpType { get; init; }

    public string? UsernameFragment { get; init; }

    /// <summary>For a local server-reflexive or relay candidate, the URL of the STUN or TURN server
    /// that gave it. It is not part of the SDP attribute, so <see cref="ToString"/> leaves it out.</summary>
    public string? ServerUrl { get; init; }

    public string KindName => Kind switch
    {
        IceCandidateKind.Host => "host",
        IceCandidateKind.ServerReflexive => "srflx",
        IceCandidateKind.PeerReflexive => "prflx",
        IceCandidateKind.Relay => "relay",
        _ => "",
    };

    /// <summary>Parses the attribute value. The <c>candidate:</c> prefix is required. Returns null for a malformed line.</summary>
    public static IceCandidateLine? Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        const string Prefix = "candidate:";
        if (!value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var parts = value[Prefix.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 8 || !string.Equals(parts[6], "typ", StringComparison.Ordinal))
        {
            return null;
        }

        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var component)
            || !uint.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var priority)
            || !int.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port > 65535)
        {
            return null;
        }

        var kind = parts[7] switch
        {
            "host" => IceCandidateKind.Host,
            "srflx" => IceCandidateKind.ServerReflexive,
            "prflx" => IceCandidateKind.PeerReflexive,
            "relay" => IceCandidateKind.Relay,
            _ => IceCandidateKind.Unknown,
        };
        if (kind == IceCandidateKind.Unknown)
        {
            return null;
        }

        string? relatedAddress = null;
        int? relatedPort = null;
        string? tcpType = null;
        string? ufrag = null;
        for (var i = 8; i + 1 < parts.Length; i += 2)
        {
            switch (parts[i])
            {
                case "raddr":
                    relatedAddress = parts[i + 1];
                    break;
                case "rport" when int.TryParse(parts[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var rport):
                    relatedPort = rport;
                    break;
                case "tcptype":
                    tcpType = parts[i + 1];
                    break;
                case "ufrag":
                    ufrag = parts[i + 1];
                    break;
            }
        }

        return new IceCandidateLine
        {
            Foundation = parts[0],
            Component = component,
            Protocol = parts[2].ToLowerInvariant(),
            Priority = priority,
            Address = parts[4],
            Port = port,
            Kind = kind,
            RelatedAddress = relatedAddress,
            RelatedPort = relatedPort,
            TcpType = tcpType,
            UsernameFragment = ufrag,
        };
    }

    public override string ToString()
    {
        var text = new StringBuilder("candidate:");
        text.Append(CultureInfo.InvariantCulture, $"{Foundation} {Component} {Protocol} {Priority} {Address} {Port} typ {KindName}");
        if (RelatedAddress is not null && RelatedPort is { } relatedPort)
        {
            text.Append(CultureInfo.InvariantCulture, $" raddr {RelatedAddress} rport {relatedPort}");
        }

        if (TcpType is not null)
        {
            text.Append(" tcptype ").Append(TcpType);
        }

        if (UsernameFragment is not null)
        {
            text.Append(" ufrag ").Append(UsernameFragment);
        }

        return text.ToString();
    }
}
