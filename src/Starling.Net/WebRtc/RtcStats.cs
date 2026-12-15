// SPDX-License-Identifier: Apache-2.0
namespace Starling.Net.WebRtc;

/// <summary>One stats object of an <c>RTCStatsReport</c> (WebRTC Statistics, §3).
/// Each case holds the members of its <c>RTCStats</c>-derived dictionary.</summary>
public abstract record RtcStats
{
    private protected RtcStats()
    {
    }

    /// <summary>Stable across calls for the same object, and unpredictable to the page.</summary>
    public required string Id { get; init; }

    /// <summary>Milliseconds since the Unix epoch, the value of <c>Performance.timeOrigin + Performance.now()</c>.</summary>
    public required double Timestamp { get; init; }

    /// <summary>The <c>RTCStatsType</c> string.</summary>
    public abstract string Type { get; }
}

/// <summary><c>RTCPeerConnectionStats</c>.</summary>
public sealed record RtcPeerConnectionStats : RtcStats
{
    public override string Type => "peer-connection";

    public required uint DataChannelsOpened { get; init; }

    public required uint DataChannelsClosed { get; init; }
}

/// <summary><c>RTCDataChannelStats</c>.</summary>
public sealed record RtcDataChannelStats : RtcStats
{
    public override string Type => "data-channel";

    public required string Label { get; init; }

    public required string Protocol { get; init; }

    /// <summary>Null while the channel has no stream id.</summary>
    public required ushort? DataChannelIdentifier { get; init; }

    public required RTCDataChannelState State { get; init; }

    public required uint MessagesSent { get; init; }

    public required ulong BytesSent { get; init; }

    public required uint MessagesReceived { get; init; }

    public required ulong BytesReceived { get; init; }
}

/// <summary><c>RTCTransportStats</c> for the connection's one bundled DTLS and ICE transport.
/// Byte and packet counts cover DTLS datagrams, not ICE checks.</summary>
public sealed record RtcTransportStats : RtcStats
{
    public override string Type => "transport";

    public required ulong PacketsSent { get; init; }

    public required ulong PacketsReceived { get; init; }

    public required ulong BytesSent { get; init; }

    public required ulong BytesReceived { get; init; }

    public required RTCIceRole IceRole { get; init; }

    public required string IceLocalUsernameFragment { get; init; }

    public required RTCDtlsTransportState DtlsState { get; init; }

    public required RTCIceTransportState IceState { get; init; }

    public required string? SelectedCandidatePairId { get; init; }

    public required string LocalCertificateId { get; init; }

    public required string? RemoteCertificateId { get; init; }

    /// <summary><c>client</c>, <c>server</c> or <c>unknown</c>.</summary>
    public required string DtlsRole { get; init; }

    /// <summary>Null until DTLS connects; then the version and suite in their IANA forms.</summary>
    public required (string TlsVersion, string DtlsCipher, ushort TlsGroup)? Negotiated { get; init; }

    public required uint SelectedCandidatePairChanges { get; init; }
}

/// <summary><c>RTCIceCandidatePairStats</c>.</summary>
public sealed record RtcIceCandidatePairStats : RtcStats
{
    public override string Type => "candidate-pair";

    public required string TransportId { get; init; }

    public required string LocalCandidateId { get; init; }

    public required string RemoteCandidateId { get; init; }

    /// <summary>The <c>RTCStatsIceCandidatePairState</c> string.</summary>
    public required string State { get; init; }

    public required bool Nominated { get; init; }

    public required ulong PacketsSent { get; init; }

    public required ulong PacketsReceived { get; init; }

    public required ulong BytesSent { get; init; }

    public required ulong BytesReceived { get; init; }

    /// <summary>Seconds, summed over every check response.</summary>
    public required double TotalRoundTripTime { get; init; }

    /// <summary>Seconds; null until a check response arrives.</summary>
    public required double? CurrentRoundTripTime { get; init; }

    public required ulong RequestsSent { get; init; }

    public required ulong RequestsReceived { get; init; }

    public required ulong ResponsesSent { get; init; }

    public required ulong ResponsesReceived { get; init; }
}

/// <summary><c>RTCIceCandidateStats</c> for a local or remote candidate.</summary>
public sealed record RtcIceCandidateStats : RtcStats
{
    public override string Type => IsRemote ? "remote-candidate" : "local-candidate";

    public required bool IsRemote { get; init; }

    public required string TransportId { get; init; }

    /// <summary>An IP address or, for a remote mDNS candidate, the name it was signaled with.</summary>
    public required string Address { get; init; }

    public required int Port { get; init; }

    public required string Protocol { get; init; }

    public required RTCIceCandidateType CandidateType { get; init; }

    public required uint Priority { get; init; }

    public required string Foundation { get; init; }

    public required string? RelatedAddress { get; init; }

    public required int? RelatedPort { get; init; }

    public required string? UsernameFragment { get; init; }

    /// <summary>The STUN or TURN server URL of a local server-reflexive or relay candidate. Null otherwise.</summary>
    public required string? Url { get; init; }

    /// <summary>The transport to the TURN server of a local relay candidate. Null otherwise.</summary>
    public required RTCIceServerTransportProtocol? RelayProtocol { get; init; }

    public required RTCIceTcpCandidateType? TcpType { get; init; }
}

/// <summary><c>RTCCertificateStats</c>.</summary>
public sealed record RtcCertificateStats : RtcStats
{
    public override string Type => "certificate";

    /// <summary>Uppercase hex bytes separated by colons.</summary>
    public required string Fingerprint { get; init; }

    public required string FingerprintAlgorithm { get; init; }

    public required string Base64Certificate { get; init; }
}
