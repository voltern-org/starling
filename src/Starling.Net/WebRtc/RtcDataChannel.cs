// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Net.WebSockets;

namespace Starling.Net.WebRtc;

/// <summary>
/// The script state of one <c>RTCDataChannel</c>. Public members run on the
/// page's script thread. The transport changes this state only in tasks it
/// posts to that thread.
/// </summary>
public sealed class RtcDataChannel
{
    private readonly RtcPeerConnection _connection;

    internal RtcDataChannel(RtcPeerConnection connection, RtcDataChannelOptions options)
    {
        _connection = connection;
        Label = options.Label;
        Ordered = options.Ordered;
        MaxPacketLifeTime = options.MaxPacketLifeTime;
        MaxRetransmits = options.MaxRetransmits;
        Protocol = options.Protocol;
        Negotiated = options.Negotiated;
        Id = options.Id;
    }

    public string Label { get; }

    public bool Ordered { get; }

    public ushort? MaxPacketLifeTime { get; }

    public ushort? MaxRetransmits { get; }

    public string Protocol { get; }

    public bool Negotiated { get; }

    /// <summary>The SCTP stream, or null until the DTLS role decides which half of the ids this side uses.</summary>
    public ushort? Id { get; internal set; }

    public RTCDataChannelState ReadyState { get; internal set; }

    public uint BufferedAmount { get; internal set; }

    public uint BufferedAmountLowThreshold { get; set; }

    /// <summary>Starts as <c>arraybuffer</c>, as the WebRTC specification requires.</summary>
    public BinaryType BinaryType { get; set; } = BinaryType.Arraybuffer;

    /// <summary><c>send(USVString)</c>. Returns the error script sees, or null.</summary>
    public RtcError? TrySend(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return _connection.Send(this, Encoding.UTF8.GetBytes(text), binary: false);
    }

    /// <summary><c>send()</c> with a Blob, ArrayBuffer or view. Returns the error script sees, or null.</summary>
    public RtcError? TrySend(ReadOnlyMemory<byte> data) => _connection.Send(this, data.ToArray(), binary: true);

    /// <summary><c>close()</c>: starts the closing procedure of RFC 8831 section 6.7.</summary>
    public void Close() => _connection.CloseChannel(this);
}

/// <summary>The checked <c>RTCDataChannelInit</c> of a new channel.</summary>
public sealed record RtcDataChannelOptions(string Label)
{
    public bool Ordered { get; init; } = true;

    public ushort? MaxPacketLifeTime { get; init; }

    public ushort? MaxRetransmits { get; init; }

    public string Protocol { get; init; } = "";

    public bool Negotiated { get; init; }

    public ushort? Id { get; init; }
}

/// <summary>An event a peer connection fires on itself or on one of its data channels, in a task of its own.</summary>
public abstract record RtcPeerEvent
{
    private RtcPeerEvent()
    {
    }

    public sealed record SignalingStateChanged : RtcPeerEvent;

    public sealed record IceGatheringStateChanged : RtcPeerEvent;

    public sealed record IceConnectionStateChanged : RtcPeerEvent;

    public sealed record ConnectionStateChanged : RtcPeerEvent;

    public sealed record NegotiationNeeded : RtcPeerEvent;

    /// <summary>A gathered candidate, or null once gathering finished.</summary>
    public sealed record IceCandidate(RtcIceCandidate? Candidate) : RtcPeerEvent;

    /// <summary>The remote opened a channel. It is already open.</summary>
    public sealed record DataChannel(RtcDataChannel Channel) : RtcPeerEvent;

    public sealed record ChannelOpen(RtcDataChannel Channel) : RtcPeerEvent;

    public sealed record ChannelText(RtcDataChannel Channel, string Data) : RtcPeerEvent;

    public sealed record ChannelBinary(RtcDataChannel Channel, byte[] Data) : RtcPeerEvent;

    public sealed record ChannelBufferedAmountLow(RtcDataChannel Channel) : RtcPeerEvent;

    public sealed record ChannelClosing(RtcDataChannel Channel) : RtcPeerEvent;

    public sealed record ChannelClose(RtcDataChannel Channel) : RtcPeerEvent;
}
