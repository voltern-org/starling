// SPDX-License-Identifier: Apache-2.0
using System.Globalization;

namespace Starling.Net.WebRtc;

// The IDL enumerations keep their Web IDL names, because the binding
// generator maps an IDL enumeration to the C# enumeration of the same name.
#pragma warning disable CA1707, CA1708, CA1008

/// <summary>The <c>RTCSdpType</c> values of the WebRTC specification.</summary>
public enum RTCSdpType
{
    Offer = 0,
    Pranswer = 1,
    Answer = 2,
    Rollback = 3,
}

/// <summary>The <c>RTCDataChannelState</c> values.</summary>
public enum RTCDataChannelState
{
    Connecting = 0,
    Open = 1,
    Closing = 2,
    Closed = 3,
}

/// <summary>The <c>RTCIceComponent</c> values.</summary>
public enum RTCIceComponent
{
    Rtp = 0,
    Rtcp = 1,
}

/// <summary>The <c>RTCIceProtocol</c> values.</summary>
public enum RTCIceProtocol
{
    Udp = 0,
    Tcp = 1,
}

/// <summary>The <c>RTCIceCandidateType</c> values.</summary>
public enum RTCIceCandidateType
{
    Host = 0,
    Srflx = 1,
    Prflx = 2,
    Relay = 3,
}

/// <summary>The <c>RTCIceTcpCandidateType</c> values.</summary>
public enum RTCIceTcpCandidateType
{
    Active = 0,
    Passive = 1,
    So = 2,
}

/// <summary>The <c>RTCIceServerTransportProtocol</c> values.</summary>
public enum RTCIceServerTransportProtocol
{
    Udp = 0,
    Tcp = 1,
    Tls = 2,
}

#pragma warning restore CA1707, CA1708, CA1008

/// <summary>
/// Whether the host lets page script open WebRTC connections. A connection
/// sends UDP to addresses the page and the remote peer choose, and reveals
/// the machine's local addresses to both, so only the embedding host grants it.
/// </summary>
public enum WebRtcNetworkAccess
{
    /// <summary>The default. <see cref="RtcPeerConnection.Create"/> returns <c>NotAllowedError</c>.</summary>
    Denied = 0,

    Allowed = 1,
}

/// <summary>The <c>RTCSignalingState</c> values. Script sees <see cref="RtcStateNames"/>.</summary>
public enum RtcSignalingState
{
    Unknown = 0,
    Stable = 1,
    HaveLocalOffer = 2,
    HaveRemoteOffer = 3,
    HaveLocalPranswer = 4,
    HaveRemotePranswer = 5,
    Closed = 6,
}

/// <summary>The <c>RTCIceGatheringState</c> values.</summary>
public enum RtcIceGatheringState
{
    Unknown = 0,
    New = 1,
    Gathering = 2,
    Complete = 3,
}

/// <summary>The <c>RTCIceConnectionState</c> values.</summary>
public enum RtcIceConnectionState
{
    Unknown = 0,
    New = 1,
    Checking = 2,
    Connected = 3,
    Completed = 4,
    Disconnected = 5,
    Failed = 6,
    Closed = 7,
}

/// <summary>The <c>RTCPeerConnectionState</c> values.</summary>
public enum RtcPeerConnectionState
{
    Unknown = 0,
    New = 1,
    Connecting = 2,
    Connected = 3,
    Disconnected = 4,
    Failed = 5,
    Closed = 6,
}

/// <summary>The IDL strings of the multi-word WebRTC states.</summary>
public static class RtcStateNames
{
    public static string Of(RtcSignalingState state) => state switch
    {
        RtcSignalingState.HaveLocalOffer => "have-local-offer",
        RtcSignalingState.HaveRemoteOffer => "have-remote-offer",
        RtcSignalingState.HaveLocalPranswer => "have-local-pranswer",
        RtcSignalingState.HaveRemotePranswer => "have-remote-pranswer",
        RtcSignalingState.Closed => "closed",
        _ => "stable",
    };

    public static string Of(RtcIceGatheringState state) => state switch
    {
        RtcIceGatheringState.Gathering => "gathering",
        RtcIceGatheringState.Complete => "complete",
        _ => "new",
    };

    public static string Of(RtcIceConnectionState state) => state switch
    {
        RtcIceConnectionState.Checking => "checking",
        RtcIceConnectionState.Connected => "connected",
        RtcIceConnectionState.Completed => "completed",
        RtcIceConnectionState.Disconnected => "disconnected",
        RtcIceConnectionState.Failed => "failed",
        RtcIceConnectionState.Closed => "closed",
        _ => "new",
    };

    public static string Of(RtcPeerConnectionState state) => state switch
    {
        RtcPeerConnectionState.Connecting => "connecting",
        RtcPeerConnectionState.Connected => "connected",
        RtcPeerConnectionState.Disconnected => "disconnected",
        RtcPeerConnectionState.Failed => "failed",
        RtcPeerConnectionState.Closed => "closed",
        _ => "new",
    };
}

/// <summary>Why a WebRTC operation failed: the DOMException name script sees, or <c>TypeError</c>.</summary>
public sealed record RtcError(string Name, string Message);

/// <summary>The <c>RTCSessionDescription</c> interface: a description type and its SDP.</summary>
public sealed class RtcSessionDescription(RTCSdpType type, string sdp)
{
    public RTCSdpType Type { get; } = type;

    public string Sdp { get; } = sdp;
}

/// <summary>The <c>RTCIceCandidate</c> interface. The read-only fields come
/// from parsing <see cref="Candidate"/>, and are null when it does not parse.</summary>
public sealed class RtcIceCandidate
{
    private readonly IceCandidateLine? _line;

    public RtcIceCandidate(string candidate, string? sdpMid, ushort? sdpMLineIndex, string? usernameFragment)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        Candidate = candidate;
        SdpMid = sdpMid;
        SdpMLineIndex = sdpMLineIndex;
        _line = IceCandidateLine.Parse(candidate);
        UsernameFragment = usernameFragment ?? _line?.UsernameFragment;
    }

    public string Candidate { get; }

    public string? SdpMid { get; }

    public ushort? SdpMLineIndex { get; }

    public string? UsernameFragment { get; }

    public string? Foundation => _line?.Foundation;

    public RTCIceComponent? Component => _line?.Component switch
    {
        1 => RTCIceComponent.Rtp,
        2 => RTCIceComponent.Rtcp,
        _ => null,
    };

    public uint? Priority => _line?.Priority;

    public string? Address => _line?.Address;

    public RTCIceProtocol? Protocol => _line?.Protocol switch
    {
        "udp" => RTCIceProtocol.Udp,
        "tcp" => RTCIceProtocol.Tcp,
        _ => null,
    };

    public ushort? Port => _line is { } line ? (ushort)line.Port : null;

    public RTCIceCandidateType? Type => _line?.Kind switch
    {
        IceCandidateKind.Host => RTCIceCandidateType.Host,
        IceCandidateKind.ServerReflexive => RTCIceCandidateType.Srflx,
        IceCandidateKind.PeerReflexive => RTCIceCandidateType.Prflx,
        IceCandidateKind.Relay => RTCIceCandidateType.Relay,
        _ => null,
    };

    public RTCIceTcpCandidateType? TcpType => _line?.TcpType switch
    {
        "active" => RTCIceTcpCandidateType.Active,
        "passive" => RTCIceTcpCandidateType.Passive,
        "so" => RTCIceTcpCandidateType.So,
        _ => null,
    };

    public string? RelatedAddress => _line?.RelatedAddress;

    public ushort? RelatedPort => _line?.RelatedPort is { } port ? (ushort)port : null;

    /// <summary>For a local relay candidate, the transport to the TURN server, which is always UDP. Otherwise null.</summary>
    public RTCIceServerTransportProtocol? RelayProtocol => _line?.Kind == IceCandidateKind.Relay && ServerUrl is not null ? RTCIceServerTransportProtocol.Udp : null;

    /// <summary>For a local server-reflexive or relay candidate, the STUN or TURN server URL that gave it. Otherwise null.</summary>
    public string? Url => ServerUrl;

    /// <summary>Set only for a candidate this side gathered.</summary>
    internal string? ServerUrl { get; init; }

    internal IceCandidateLine? Line => _line;
}

/// <summary>One entry of <c>RTCConfiguration.iceServers</c>.</summary>
public sealed record RtcIceServer(IReadOnlyList<string> Urls)
{
    public string? Username { get; init; }

    public string? Credential { get; init; }

    // Keeps the credential out of ToString, which logs may record.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Urls = [").AppendJoin(", ", Urls).Append(']');
        return true;
    }
}

/// <summary>The validated <c>RTCConfiguration</c> of a peer connection.</summary>
public sealed record RtcConfiguration
{
    public required IReadOnlyList<RtcIceServer> IceServers { get; init; }

    /// <summary><c>all</c> or <c>relay</c>.</summary>
    public required string IceTransportPolicy { get; init; }

    /// <summary><c>balanced</c>, <c>max-compat</c> or <c>max-bundle</c>.</summary>
    public required string BundlePolicy { get; init; }

    public required string RtcpMuxPolicy { get; init; }

    public required byte IceCandidatePoolSize { get; init; }

    /// <summary>The configured certificates. The first one authenticates DTLS; when the list is
    /// empty, the connection generates an ECDSA P-256 certificate that is not part of the configuration.</summary>
    public required IReadOnlyList<RtcCertificate> Certificates { get; init; }

    /// <summary>The TURN servers among <see cref="IceServers"/> that Starling can use: <c>turn:</c>
    /// URLs over UDP (RFC 7065). A <c>turns:</c> URL or <c>transport=tcp</c> is accepted but gathers nothing.</summary>
    internal List<TurnServer> TurnServers()
    {
        var servers = new List<TurnServer>();
        foreach (var server in IceServers)
        {
            if (server.Username is not { } userName || server.Credential is not { } credential)
            {
                continue;
            }

            foreach (var url in server.Urls)
            {
                const string Prefix = "turn:";
                if (!url.StartsWith(Prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var query = url.IndexOf('?', StringComparison.Ordinal);
                if (query >= 0 && !string.Equals(url[(query + 1)..], "transport=udp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (ParseHostPort(query < 0 ? url[Prefix.Length..] : url[Prefix.Length..query]) is { } endpoint)
                {
                    servers.Add(new TurnServer(endpoint.Host, endpoint.Port, userName, credential, url));
                }
            }
        }

        return servers;
    }

    /// <summary>The STUN servers among <see cref="IceServers"/>. A <c>stuns:</c> URL is accepted but gathers nothing.</summary>
    internal List<StunServer> StunServers()
    {
        var servers = new List<StunServer>();
        foreach (var server in IceServers)
        {
            foreach (var url in server.Urls)
            {
                if (ParseStunUrl(url) is { } stun)
                {
                    servers.Add(stun);
                }
            }
        }

        return servers;
    }

    /// <summary>Checks each ICE server URL (RFC 7064, RFC 7065) as the
    /// WebRTC specification's "validate an ICE server" requires.</summary>
    public static RtcError? Validate(IReadOnlyList<RtcIceServer> servers)
    {
        ArgumentNullException.ThrowIfNull(servers);
        foreach (var server in servers)
        {
            if (server.Urls.Count == 0)
            {
                return new RtcError("SyntaxError", "An ICE server has no URLs.");
            }

            foreach (var url in server.Urls)
            {
                var colon = url.IndexOf(':', StringComparison.Ordinal);
                var scheme = colon < 0 ? "" : url[..colon];
                if (scheme is not ("stun" or "stuns" or "turn" or "turns") || colon == url.Length - 1 || url.Contains('#', StringComparison.Ordinal))
                {
                    return new RtcError("SyntaxError", $"'{url}' is not a valid STUN or TURN URL.");
                }

                if (scheme is "turn" or "turns" && (server.Username is null || server.Credential is null))
                {
                    return new RtcError("InvalidAccessError", $"The TURN server '{url}' needs a username and a credential.");
                }

                if (scheme is "stun" or "stuns" && url.Contains('?', StringComparison.Ordinal))
                {
                    return new RtcError("SyntaxError", $"The STUN URL '{url}' must not have a query.");
                }
            }
        }

        return null;
    }

    private static StunServer? ParseStunUrl(string url)
    {
        const string Prefix = "stun:";
        return url.StartsWith(Prefix, StringComparison.Ordinal) && ParseHostPort(url[Prefix.Length..]) is { } endpoint
            ? new StunServer(endpoint.Host, endpoint.Port, url)
            : null;
    }

    private static (string Host, int Port)? ParseHostPort(string hostPort)
    {
        var port = 3478;
        string host;
        if (hostPort.StartsWith('['))
        {
            var close = hostPort.IndexOf(']', StringComparison.Ordinal);
            if (close < 0)
            {
                return null;
            }

            host = hostPort[1..close];
            var rest = hostPort[(close + 1)..];
            if (rest.StartsWith(':') && !int.TryParse(rest[1..], NumberStyles.None, CultureInfo.InvariantCulture, out port))
            {
                return null;
            }
        }
        else
        {
            var colon = hostPort.LastIndexOf(':');
            host = colon < 0 ? hostPort : hostPort[..colon];
            if (colon >= 0 && !int.TryParse(hostPort[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port))
            {
                return null;
            }
        }

        return host.Length == 0 || port is 0 or > 65535 ? null : (host, port);
    }
}
