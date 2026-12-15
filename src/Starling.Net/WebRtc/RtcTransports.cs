// SPDX-License-Identifier: Apache-2.0
namespace Starling.Net.WebRtc;

// The IDL enumerations keep their Web IDL names, because the binding
// generator maps an IDL enumeration to the C# enumeration of the same name.
#pragma warning disable CA1707, CA1708, CA1008

/// <summary>The <c>RTCIceRole</c> values.</summary>
public enum RTCIceRole
{
    Unknown = 0,
    Controlling = 1,
    Controlled = 2,
}

/// <summary>The <c>RTCIceTransportState</c> values.</summary>
public enum RTCIceTransportState
{
    New = 0,
    Checking = 1,
    Connected = 2,
    Completed = 3,
    Disconnected = 4,
    Failed = 5,
    Closed = 6,
}

/// <summary>The <c>RTCIceGathererState</c> values.</summary>
public enum RTCIceGathererState
{
    New = 0,
    Gathering = 1,
    Complete = 2,
}

/// <summary>The <c>RTCDtlsTransportState</c> values.</summary>
public enum RTCDtlsTransportState
{
    New = 0,
    Connecting = 1,
    Connected = 2,
    Closed = 3,
    Failed = 4,
}

/// <summary>The <c>RTCSctpTransportState</c> values.</summary>
public enum RTCSctpTransportState
{
    Connecting = 0,
    Connected = 1,
    Closed = 2,
}

#pragma warning restore CA1707, CA1708, CA1008

/// <summary>The <c>RTCIceParameters</c> dictionary.</summary>
public sealed record RtcIceParameters(string UsernameFragment, string Password);

/// <summary>The <c>RTCIceCandidatePair</c> interface.</summary>
public sealed class RtcIceCandidatePair(RtcIceCandidate local, RtcIceCandidate remote)
{
    public RtcIceCandidate Local { get; } = local;

    public RtcIceCandidate Remote { get; } = remote;
}

/// <summary>
/// The <c>RTCIceTransport</c> of a connection. Starling bundles everything on
/// one RTP-component transport. Members run on the page's script thread.
/// </summary>
public sealed class RtcIceTransport
{
    private readonly List<RtcIceCandidate> _local = [];
    private readonly List<RtcIceCandidate> _remote = [];

    internal RtcIceTransport()
    {
    }

    public RTCIceRole Role { get; internal set; }

    public RTCIceComponent Component => RTCIceComponent.Rtp;

    public RTCIceTransportState State { get; internal set; }

    public RTCIceGathererState GatheringState { get; internal set; }

    /// <summary>The candidates gathered and reported in <c>icecandidate</c> events.</summary>
    public IReadOnlyList<RtcIceCandidate> LocalCandidates => _local;

    /// <summary>The candidates script passed to <c>addIceCandidate()</c>.</summary>
    public IReadOnlyList<RtcIceCandidate> RemoteCandidates => _remote;

    public RtcIceCandidatePair? SelectedCandidatePair { get; internal set; }

    /// <summary>Null until a local description is set.</summary>
    public RtcIceParameters? LocalParameters { get; internal set; }

    /// <summary>Null until a remote description is set.</summary>
    public RtcIceParameters? RemoteParameters { get; internal set; }

    internal void AddLocal(RtcIceCandidate candidate) => _local.Add(candidate);

    internal void AddRemote(RtcIceCandidate candidate) => _remote.Add(candidate);
}

/// <summary>The <c>RTCDtlsTransport</c> of a connection. Members run on the page's script thread.</summary>
public sealed class RtcDtlsTransport
{
    internal RtcDtlsTransport(RtcIceTransport iceTransport)
    {
        IceTransport = iceTransport;
    }

    public RtcIceTransport IceTransport { get; }

    public RTCDtlsTransportState State { get; internal set; }

    /// <summary>The remote certificate chain in DER, set when the state becomes connected.</summary>
    public IReadOnlyList<byte[]> RemoteCertificates { get; internal set; } = [];
}

/// <summary>The <c>RTCSctpTransport</c> of a connection. Members run on the page's script thread.</summary>
public sealed class RtcSctpTransport
{
    internal RtcSctpTransport(RtcDtlsTransport transport)
    {
        Transport = transport;
    }

    public RtcDtlsTransport Transport { get; }

    public RTCSctpTransportState State { get; internal set; }

    /// <summary>Null until an answer sets the size; positive infinity means no limit.</summary>
    public double? MaxMessageSize { get; internal set; }

    /// <summary>Null until the association is established.</summary>
    public ushort? MaxChannels { get; internal set; }
}
