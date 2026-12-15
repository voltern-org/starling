// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Starling.Common;

namespace Starling.Net.WebRtc;

/// <summary>
/// The state and transport of one <c>RTCPeerConnection</c> (WebRTC: Real-Time
/// Communication in Browsers). It negotiates one SCTP data channel section
/// with JSEP (RFC 8829) and carries the channels over ICE, DTLS and SCTP.
/// Public members run on the page's script thread. Transport work runs on a
/// <see cref="TransportLoop"/>, which changes script state only through tasks
/// posted with <see cref="ScriptTaskHost.PostTask"/>. Audio and video
/// sections in a remote offer are rejected.
/// </summary>
public sealed class RtcPeerConnection
{
    private const int MaxEarlyPackets = 64;
    private const long DefaultRemoteMaxMessageSize = 65536;

    /// <summary>WebRTC's canSendSize: the bytes one channel may queue. Chromium uses the same limit.</summary>
    private const long SendBufferSize = 16 * 1024 * 1024;

    private readonly Action<Action> _postTask;
    private readonly Action<RtcPeerEvent> _dispatch;
    private readonly Func<bool> _allCandidatesProhibited;
    private bool _prohibited;
    private readonly TransportLoop _loop;
    private readonly IceAgent _ice;
    private readonly DtlsCertificate _certificate;
    private readonly ulong _sessionId = BinaryPrimitives.ReadUInt64BigEndian(RandomNumberGenerator.GetBytes(8)) >> 2;
    private ulong _sessionVersion = 1;
    private RtcConfiguration _configuration;

    // Script state.
    private readonly List<RtcDataChannel> _channels = [];
    private readonly HashSet<RtcDataChannel> _registered = [];
    private readonly List<IceCandidateLine> _localCandidates = [];
    private LocalSdp? _currentLocal;
    private LocalSdp? _pendingLocal;
    private RemoteSdp? _currentRemote;
    private RemoteSdp? _pendingRemote;
    private LocalSdp? _lastOffer;
    private LocalSdp? _lastAnswer;
    private bool _closed;
    private bool _gatheringStarted;
    private bool _gatheringComplete;
    private bool _transportStarted;
    private bool? _dtlsClient;
    private bool _dataNegotiated;
    private bool _negotiationNeededQueued;
    private string? _remoteUfrag;
    private long _maxMessageSize = DefaultRemoteMaxMessageSize;
    private long _maxBufferSize = SendBufferSize;

    // Transport state, owned by the loop.
    private readonly Dictionary<ushort, ChannelLink> _links = [];
    private readonly List<byte[]> _earlyPackets = [];
    private DtlsConnection? _dtls;
    private SctpAssociation? _sctp;
    private IceState _iceState = IceState.New;
    private DtlsState _dtlsState = DtlsState.New;
    private RtcIceConnectionState _postedIce = RtcIceConnectionState.New;
    private RtcPeerConnectionState _postedConnection = RtcPeerConnectionState.New;
    private RTCDtlsTransportState _postedDtls = RTCDtlsTransportState.New;
    private RtcFailure? _dtlsFailure;

    // Script state of the transports.
    private readonly RtcIceTransport _iceTransport = new();
    private readonly RtcDtlsTransport _dtlsTransport;
    private RtcSctpTransport? _lastStableSctp;

    // Stats.
    private readonly TimeProvider _time;
    private readonly byte[] _statsSalt = RandomNumberGenerator.GetBytes(16);
    private long _channelStatsKeys;

    private RtcPeerConnection(RtcConfiguration configuration, ScriptTaskHost host, TimeProvider time, Func<bool> allCandidatesProhibited, Action<RtcPeerEvent> dispatch)
    {
        _configuration = configuration;
        _time = time;
        _allCandidatesProhibited = allCandidatesProhibited;
        _postTask = host.PostTask;
        _dispatch = dispatch;
        _certificate = DtlsCertificate.Generate(time, TimeSpan.FromDays(30));
        _dtlsTransport = new RtcDtlsTransport(_iceTransport);
        _loop = new TransportLoop(time, host.Lifetime, _ => FailTransport(new RtcFailure(RtcErrorDetail.DtlsFailure, "The transport stopped after an internal error.")));
        _ice = new IceAgent(_loop, controlling: true)
        {
            CandidateGathered = OnCandidateGathered,
            GatheringComplete = OnGatheringComplete,
            StateChanged = OnIceStateChanged,
            PacketReceived = OnIcePacket,
            RoleChanged = controlling => Post(() => _iceTransport.Role = controlling ? RTCIceRole.Controlling : RTCIceRole.Controlled),
            SelectedPairChanged = OnSelectedPairChanged,
        };
        host.Lifetime.Register(_ice.ReleaseSockets);
    }

    public RtcSignalingState SignalingState { get; private set; } = RtcSignalingState.Stable;

    public RtcIceGatheringState IceGatheringState { get; private set; } = RtcIceGatheringState.New;

    public RtcIceConnectionState IceConnectionState { get; private set; } = RtcIceConnectionState.New;

    public RtcPeerConnectionState ConnectionState { get; private set; } = RtcPeerConnectionState.New;

    /// <summary>Null until a remote description is set; then whether it offered trickle ICE.</summary>
    public bool? CanTrickleIceCandidates { get; private set; }

    public RtcConfiguration Configuration => _configuration;

    internal uint DataChannelsOpened { get; set; }

    internal uint DataChannelsClosed { get; set; }

    internal long NextChannelStatsKey() => ++_channelStatsKeys;

    /// <summary>The <c>sctp</c> attribute: null until a description with a data channel section is set.</summary>
    public RtcSctpTransport? Sctp { get; private set; }

    /// <summary>The SHA-256 fingerprint of this connection's DTLS certificate.</summary>
    public string CertificateFingerprint => _certificate.Sha256Fingerprint;

    public RtcSessionDescription? LocalDescription => Describe(_pendingLocal ?? _currentLocal);

    public RtcSessionDescription? CurrentLocalDescription => Describe(_currentLocal);

    public RtcSessionDescription? PendingLocalDescription => Describe(_pendingLocal);

    public RtcSessionDescription? RemoteDescription => Describe(_pendingRemote ?? _currentRemote);

    public RtcSessionDescription? CurrentRemoteDescription => Describe(_currentRemote);

    public RtcSessionDescription? PendingRemoteDescription => Describe(_pendingRemote);

    /// <summary>Creates a connection. <paramref name="dispatch"/> runs in posted tasks and fires events on the script objects.
    /// Without <see cref="WebRtcNetworkAccess.Allowed"/> from the host, it returns <c>NotAllowedError</c>
    /// and opens no socket. <paramref name="allCandidatesProhibited"/> runs on the script thread when
    /// gathering or connectivity checks start, such as CSP's "Should RTC connections be blocked for
    /// global?". Once it returns true, the connection gathers and connects to nothing.</summary>
    public static Result<RtcPeerConnection, RtcError> Create(WebRtcNetworkAccess access, RtcConfiguration configuration, ScriptTaskHost host, TimeProvider time,
        Func<bool> allCandidatesProhibited, Action<RtcPeerEvent> dispatch)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(allCandidatesProhibited);
        ArgumentNullException.ThrowIfNull(dispatch);
        if (access != WebRtcNetworkAccess.Allowed)
        {
            return Result<RtcPeerConnection, RtcError>.Err(new RtcError("NotAllowedError", "The host has not allowed WebRTC network access."));
        }

        return Result<RtcPeerConnection, RtcError>.Ok(new RtcPeerConnection(configuration, host, time, allCandidatesProhibited, dispatch));
    }

    /// <summary><c>setConfiguration()</c>. Returns the error script sees, or null.</summary>
    public RtcError? SetConfiguration(RtcConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (_closed)
        {
            return Closed();
        }

        if (!string.Equals(configuration.BundlePolicy, _configuration.BundlePolicy, StringComparison.Ordinal)
            || !string.Equals(configuration.RtcpMuxPolicy, _configuration.RtcpMuxPolicy, StringComparison.Ordinal)
            || (configuration.IceCandidatePoolSize != _configuration.IceCandidatePoolSize && _pendingLocal is not null | _currentLocal is not null))
        {
            return new RtcError("InvalidModificationError", "The bundle policy, RTCP mux policy and, after negotiation, the candidate pool size cannot change.");
        }

        _configuration = configuration;
        return null;
    }

    /// <summary><c>createOffer()</c>: the SDP of a new offer.</summary>
    public Result<string, RtcError> CreateOffer()
    {
        if (_closed)
        {
            return Result<string, RtcError>.Err(Closed());
        }

        List<SessionDescriptionWriter.Section> sections = (_currentLocal ?? _pendingLocal) is { Sections.Count: > 0 } negotiated
            ? negotiated.Sections
            : _channels.Count > 0 || _dataNegotiated ? [new SessionDescriptionWriter.Section("0", null)] : [];
        _lastOffer = new LocalSdp(RTCSdpType.Offer, ++_sessionVersion, sections, "actpass");
        return Result<string, RtcError>.Ok(Write(_lastOffer));
    }

    /// <summary><c>createAnswer()</c>: the SDP that answers the pending remote offer.</summary>
    public Result<string, RtcError> CreateAnswer()
    {
        if (_closed)
        {
            return Result<string, RtcError>.Err(Closed());
        }

        if (SignalingState is not (RtcSignalingState.HaveRemoteOffer or RtcSignalingState.HaveLocalPranswer) || _pendingRemote is not { } remote)
        {
            return Result<string, RtcError>.Err(new RtcError("InvalidStateError", "createAnswer() needs a remote offer."));
        }

        var sections = new List<SessionDescriptionWriter.Section>();
        var accepted = false;
        var setup = "active";
        for (var i = 0; i < remote.Parsed.Sections.Count; i++)
        {
            var section = remote.Parsed.Sections[i];
            var mid = section.Mid ?? i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!accepted && section.IsDataChannel && section.Port != 0)
            {
                accepted = true;
                setup = section.Setup == DtlsSetup.Active ? "passive" : "active";
                sections.Add(new SessionDescriptionWriter.Section(mid, null));
            }
            else
            {
                sections.Add(new SessionDescriptionWriter.Section(mid, section));
            }
        }

        _lastAnswer = new LocalSdp(RTCSdpType.Answer, ++_sessionVersion, sections, setup);
        return Result<string, RtcError>.Ok(Write(_lastAnswer));
    }

    /// <summary><c>setLocalDescription()</c>. A null <paramref name="type"/> means the implicit form.</summary>
    public RtcError? SetLocalDescription(RTCSdpType? type, string sdp)
    {
        ArgumentNullException.ThrowIfNull(sdp);
        if (_closed)
        {
            return Closed();
        }

        var kind = type ?? (SignalingState is RtcSignalingState.Stable or RtcSignalingState.HaveLocalOffer or RtcSignalingState.HaveRemotePranswer
            ? RTCSdpType.Offer
            : RTCSdpType.Answer);
        switch (kind)
        {
            case RTCSdpType.Rollback:
                if (SignalingState is not (RtcSignalingState.HaveLocalOffer or RtcSignalingState.HaveLocalPranswer))
                {
                    return new RtcError("InvalidStateError", $"Cannot roll back a local description in state {RtcStateNames.Of(SignalingState)}.");
                }

                _pendingLocal = null;
                Sctp = _lastStableSctp;
                SetSignalingState(RtcSignalingState.Stable);
                return null;
            case RTCSdpType.Offer:
                if (SignalingState is not (RtcSignalingState.Stable or RtcSignalingState.HaveLocalOffer))
                {
                    return new RtcError("InvalidStateError", $"Cannot set a local offer in state {RtcStateNames.Of(SignalingState)}.");
                }

                if (sdp.Length == 0 && _lastOffer is null)
                {
                    CreateOffer();
                }

                if (sdp.Length > 0 && (_lastOffer is null || !string.Equals(Normalize(sdp), Normalize(Write(_lastOffer)), StringComparison.Ordinal)))
                {
                    return new RtcError("InvalidModificationError", "The SDP does not match the last offer this connection created.");
                }

                if (SignalingState == RtcSignalingState.Stable)
                {
                    _lastStableSctp = Sctp;
                }

                _pendingLocal = _lastOffer;
                _loop.Post(() => _ice.SetRole(controlling: true));
                if (_pendingLocal!.DataMid is not null)
                {
                    Sctp ??= new RtcSctpTransport(_dtlsTransport);
                }

                SetIceRole(RTCIceRole.Controlling);
                _iceTransport.LocalParameters = new RtcIceParameters(_ice.LocalUfrag, _ice.LocalPassword);
                StartGathering(_pendingLocal!);
                SetSignalingState(RtcSignalingState.HaveLocalOffer);
                return null;
            default:
                if (SignalingState is not (RtcSignalingState.HaveRemoteOffer or RtcSignalingState.HaveLocalPranswer))
                {
                    return new RtcError("InvalidStateError", $"Cannot set a local answer in state {RtcStateNames.Of(SignalingState)}.");
                }

                if (sdp.Length == 0 && _lastAnswer is null)
                {
                    CreateAnswer();
                }

                if (sdp.Length > 0 && (_lastAnswer is null || !string.Equals(Normalize(sdp), Normalize(Write(_lastAnswer)), StringComparison.Ordinal)))
                {
                    return new RtcError("InvalidModificationError", "The SDP does not match the last answer this connection created.");
                }

                var answer = _lastAnswer! with { Type = kind };
                _iceTransport.LocalParameters = new RtcIceParameters(_ice.LocalUfrag, _ice.LocalPassword);
                StartGathering(answer);
                if (_pendingRemote!.DataSection is { } remoteData && answer.DataMid is not null)
                {
                    StartTransport(isDtlsClient: string.Equals(answer.Setup, "active", StringComparison.Ordinal), remoteData);
                }

                if (kind == RTCSdpType.Answer)
                {
                    _currentLocal = answer;
                    _currentRemote = _pendingRemote;
                    _pendingLocal = null;
                    _pendingRemote = null;
                    SetSignalingState(RtcSignalingState.Stable);
                }
                else
                {
                    _pendingLocal = answer;
                    SetSignalingState(RtcSignalingState.HaveLocalPranswer);
                }

                return null;
        }
    }

    /// <summary><c>setRemoteDescription()</c>.</summary>
    public RtcError? SetRemoteDescription(RTCSdpType type, string sdp)
    {
        ArgumentNullException.ThrowIfNull(sdp);
        if (_closed)
        {
            return Closed();
        }

        if (type == RTCSdpType.Rollback)
        {
            if (SignalingState is not (RtcSignalingState.HaveRemoteOffer or RtcSignalingState.HaveRemotePranswer))
            {
                return new RtcError("InvalidStateError", $"Cannot roll back a remote description in state {RtcStateNames.Of(SignalingState)}.");
            }

            _pendingRemote = null;
            Sctp = _lastStableSctp;
            SetSignalingState(RtcSignalingState.Stable);
            return null;
        }

        if (SessionDescription.Parse(sdp) is not { } parsed)
        {
            return new RtcError("OperationError", "The remote description is not valid SDP.");
        }

        var data = parsed.Sections.Find(static s => s.IsDataChannel && s.Port != 0);
        if (data is not null && (data.IceUfrag is null || data.IcePassword is null || data.Fingerprint is null))
        {
            return new RtcError("OperationError", "The data channel section has no ICE credentials or DTLS fingerprint.");
        }

        if (data is not null && _remoteUfrag is not null && !string.Equals(_remoteUfrag, data.IceUfrag, StringComparison.Ordinal))
        {
            return new RtcError("OperationError", "ICE restarts are not supported.");
        }

        var remote = new RemoteSdp(type, sdp, parsed, data);
        if (type == RTCSdpType.Offer)
        {
            if (SignalingState == RtcSignalingState.HaveLocalOffer)
            {
                // Implicit rollback of the local offer (perfect negotiation).
                _pendingLocal = null;
                Sctp = _lastStableSctp;
                SetSignalingState(RtcSignalingState.Stable);
            }

            if (SignalingState is not (RtcSignalingState.Stable or RtcSignalingState.HaveRemoteOffer))
            {
                return new RtcError("InvalidStateError", $"Cannot set a remote offer in state {RtcStateNames.Of(SignalingState)}.");
            }

            if (SignalingState == RtcSignalingState.Stable)
            {
                _lastStableSctp = Sctp;
            }

            _pendingRemote = remote;
            _loop.Post(() => _ice.SetRole(controlling: parsed.IceLite));
            if (data is not null)
            {
                Sctp ??= new RtcSctpTransport(_dtlsTransport);
            }

            SetIceRole(parsed.IceLite ? RTCIceRole.Controlling : RTCIceRole.Controlled);
            ApplyRemoteIce(remote);
            SetSignalingState(RtcSignalingState.HaveRemoteOffer);
            return null;
        }

        if (SignalingState is not (RtcSignalingState.HaveLocalOffer or RtcSignalingState.HaveRemotePranswer))
        {
            return new RtcError("InvalidStateError", $"Cannot set a remote answer in state {RtcStateNames.Of(SignalingState)}.");
        }

        ApplyRemoteIce(remote);
        var local = _pendingLocal ?? _currentLocal;
        if (data is not null && local?.DataMid is not null)
        {
            StartTransport(isDtlsClient: data.Setup == DtlsSetup.Passive, data);
        }

        if (type == RTCSdpType.Answer)
        {
            _currentRemote = remote;
            _currentLocal = _pendingLocal ?? _currentLocal;
            _pendingRemote = null;
            _pendingLocal = null;
            SetSignalingState(RtcSignalingState.Stable);
        }
        else
        {
            _pendingRemote = remote;
            SetSignalingState(RtcSignalingState.HaveRemotePranswer);
        }

        return null;
    }

    /// <summary><c>addIceCandidate()</c>. An empty <paramref name="candidate"/> marks the end of candidates.</summary>
    public RtcError? AddIceCandidate(string candidate, string? sdpMid, ushort? sdpMLineIndex, string? usernameFragment)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (_closed)
        {
            return Closed();
        }

        if ((_pendingRemote ?? _currentRemote) is not { } remote)
        {
            return new RtcError("InvalidStateError", "addIceCandidate() needs a remote description.");
        }

        MediaSection? section = null;
        if (sdpMid is not null)
        {
            section = remote.Parsed.Sections.Find(s => string.Equals(s.Mid, sdpMid, StringComparison.Ordinal));
        }
        else if (sdpMLineIndex is { } index && index < remote.Parsed.Sections.Count)
        {
            section = remote.Parsed.Sections[index];
        }

        if (candidate.Length == 0)
        {
            return null;
        }

        if (section is null)
        {
            return new RtcError("OperationError", "The candidate names no m-section of the remote description.");
        }

        if (usernameFragment is not null && !string.Equals(usernameFragment, section.IceUfrag, StringComparison.Ordinal))
        {
            return new RtcError("OperationError", "The candidate's username fragment does not match the remote description.");
        }

        var text = candidate.StartsWith("a=", StringComparison.Ordinal) ? candidate[2..] : candidate;
        if (IceCandidateLine.Parse(text) is not { } line)
        {
            return new RtcError("OperationError", "The candidate is not a valid candidate attribute.");
        }

        if (section == remote.DataSection)
        {
            _iceTransport.AddRemote(new RtcIceCandidate(text, section.Mid, sdpMLineIndex, usernameFragment ?? section.IceUfrag));
            _loop.Post(() => _ice.AddRemoteCandidate(line));
        }

        return null;
    }

    /// <summary><c>createDataChannel()</c>.</summary>
    public Result<RtcDataChannel, RtcError> CreateDataChannel(RtcDataChannelOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (_closed)
        {
            return Result<RtcDataChannel, RtcError>.Err(Closed());
        }

        if (Encoding.UTF8.GetByteCount(options.Label) > ushort.MaxValue || Encoding.UTF8.GetByteCount(options.Protocol) > ushort.MaxValue)
        {
            return Result<RtcDataChannel, RtcError>.Err(new RtcError("TypeError", "The label and protocol must each be at most 65535 bytes."));
        }

        if (options.MaxPacketLifeTime is not null && options.MaxRetransmits is not null)
        {
            return Result<RtcDataChannel, RtcError>.Err(new RtcError("TypeError", "maxPacketLifeTime and maxRetransmits cannot both be set."));
        }

        if (options.Negotiated && options.Id is null)
        {
            return Result<RtcDataChannel, RtcError>.Err(new RtcError("TypeError", "A negotiated channel needs an id."));
        }

        if (options.Id == ushort.MaxValue)
        {
            return Result<RtcDataChannel, RtcError>.Err(new RtcError("TypeError", "The id must be at most 65534."));
        }

        var channel = new RtcDataChannel(this, options);
        if (channel.Id is { } id && IdInUse(id))
        {
            return Result<RtcDataChannel, RtcError>.Err(new RtcError("OperationError", $"Data channel id {id} is in use."));
        }

        if (channel.Id is { } requested && Sctp is { State: RTCSctpTransportState.Connected, MaxChannels: { } max } && requested >= max)
        {
            return Result<RtcDataChannel, RtcError>.Err(new RtcError("OperationError", $"Data channel id {requested} is not below the {max} negotiated SCTP streams."));
        }

        if (channel.Id is null && _dtlsClient is { } client)
        {
            if (FreeId(client) is not { } free)
            {
                return Result<RtcDataChannel, RtcError>.Err(new RtcError("OperationError", "No data channel id is free."));
            }

            channel.Id = free;
        }

        _channels.Add(channel);
        if (_transportStarted && channel.Id is not null)
        {
            Register(channel);
        }

        if (!_dataNegotiated && !_negotiationNeededQueued)
        {
            _negotiationNeededQueued = true;
            Post(() =>
            {
                if (SignalingState == RtcSignalingState.Stable && !_dataNegotiated)
                {
                    _dispatch(new RtcPeerEvent.NegotiationNeeded());
                }
            });
        }

        return Result<RtcDataChannel, RtcError>.Ok(channel);
    }

    /// <summary>The stats of <c>getStats()</c> with a null selector (WebRTC §8.5): the
    /// connection, every data channel, and, once a data section is negotiated, the
    /// transport, its candidates, candidate pairs and certificates. Works after <c>close()</c>.</summary>
    public IReadOnlyList<RtcStats> GetStats()
    {
        var timestamp = (_time.GetUtcNow() - DateTimeOffset.UnixEpoch).TotalMilliseconds;
        var stats = new List<RtcStats>
        {
            new RtcPeerConnectionStats
            {
                Id = StatsId("P", "connection"),
                Timestamp = timestamp,
                DataChannelsOpened = DataChannelsOpened,
                DataChannelsClosed = DataChannelsClosed,
            },
        };
        foreach (var channel in _channels)
        {
            stats.Add(new RtcDataChannelStats
            {
                Id = StatsId("D", channel.StatsKey.ToString(CultureInfo.InvariantCulture)),
                Timestamp = timestamp,
                Label = channel.Label,
                Protocol = channel.Protocol,
                DataChannelIdentifier = channel.Id,
                State = channel.ReadyState,
                MessagesSent = channel.MessagesSent,
                BytesSent = channel.BytesSent,
                MessagesReceived = channel.MessagesReceived,
                BytesReceived = channel.BytesReceived,
            });
        }

        if (Sctp is null)
        {
            return stats;
        }

        var transportId = StatsId("T", "transport");
        var ice = _ice.Snapshot();
        var localIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var remoteIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in ice.Local)
        {
            stats.Add(CandidateStats(line, isRemote: false, transportId, timestamp, localIds));
        }

        foreach (var line in ice.Remote)
        {
            stats.Add(CandidateStats(line, isRemote: true, transportId, timestamp, remoteIds));
        }

        string? selectedId = null;
        ulong packetsSent = 0, packetsReceived = 0, bytesSent = 0, bytesReceived = 0;
        foreach (var pair in ice.Pairs)
        {
            var local = localIds.TryGetValue(pair.Local.ToString(), out var l) ? l : StatsId("I", "local " + pair.Local);
            var remote = remoteIds.TryGetValue(pair.Remote.ToString(), out var r) ? r : StatsId("I", "remote " + pair.Remote);
            var id = StatsId("CP", local + " " + remote);
            if (pair.Selected)
            {
                selectedId = id;
            }

            packetsSent += (ulong)pair.PacketsSent;
            packetsReceived += (ulong)pair.PacketsReceived;
            bytesSent += (ulong)pair.BytesSent;
            bytesReceived += (ulong)pair.BytesReceived;
            stats.Add(new RtcIceCandidatePairStats
            {
                Id = id,
                Timestamp = timestamp,
                TransportId = transportId,
                LocalCandidateId = local,
                RemoteCandidateId = remote,
                State = pair.State,
                Nominated = pair.Nominated,
                PacketsSent = (ulong)pair.PacketsSent,
                PacketsReceived = (ulong)pair.PacketsReceived,
                BytesSent = (ulong)pair.BytesSent,
                BytesReceived = (ulong)pair.BytesReceived,
                TotalRoundTripTime = pair.TotalRoundTripTime,
                CurrentRoundTripTime = pair.CurrentRoundTripTime,
                RequestsSent = (ulong)pair.RequestsSent,
                RequestsReceived = (ulong)pair.RequestsReceived,
                ResponsesSent = (ulong)pair.ResponsesSent,
                ResponsesReceived = (ulong)pair.ResponsesReceived,
            });
        }

        var localCertificate = CertificateStats(_certificate.Der, timestamp);
        stats.Add(localCertificate);
        string? remoteCertificateId = null;
        if (_dtlsTransport.RemoteCertificates is [var der, ..])
        {
            var remoteCertificate = CertificateStats(der, timestamp);
            remoteCertificateId = remoteCertificate.Id;
            stats.Add(remoteCertificate);
        }

        stats.Add(new RtcTransportStats
        {
            Id = transportId,
            Timestamp = timestamp,
            PacketsSent = packetsSent,
            PacketsReceived = packetsReceived,
            BytesSent = bytesSent,
            BytesReceived = bytesReceived,
            IceRole = _iceTransport.Role,
            IceLocalUsernameFragment = _ice.LocalUfrag,
            DtlsState = _dtlsTransport.State,
            IceState = _iceTransport.State,
            SelectedCandidatePairId = selectedId,
            LocalCertificateId = localCertificate.Id,
            RemoteCertificateId = remoteCertificateId,
            DtlsRole = _dtlsClient switch
            {
                true => "client",
                false => "server",
                null => "unknown",
            },

            // DTLS 1.2 is 0xFEFD; the only suite and group are ECDHE-ECDSA AES-128-GCM on secp256r1 (23).
            Negotiated = remoteCertificateId is null ? null : ("FEFD", "TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256", 23),
            SelectedCandidatePairChanges = (uint)ice.SelectedChanges,
        });
        return stats;
    }

    private RtcIceCandidateStats CandidateStats(IceCandidateLine line, bool isRemote, string transportId, double timestamp, Dictionary<string, string> ids)
    {
        var key = line.ToString();
        var id = StatsId("I", (isRemote ? "remote " : "local ") + key);
        ids[key] = id;
        return new RtcIceCandidateStats
        {
            Id = id,
            Timestamp = timestamp,
            IsRemote = isRemote,
            TransportId = transportId,
            Address = line.Address,
            Port = line.Port,
            Protocol = line.Protocol,
            CandidateType = line.Kind switch
            {
                IceCandidateKind.ServerReflexive => RTCIceCandidateType.Srflx,
                IceCandidateKind.PeerReflexive => RTCIceCandidateType.Prflx,
                IceCandidateKind.Relay => RTCIceCandidateType.Relay,
                _ => RTCIceCandidateType.Host,
            },
            Priority = line.Priority,
            Foundation = line.Foundation,
            RelatedAddress = line.RelatedAddress,
            RelatedPort = line.RelatedPort,
            UsernameFragment = isRemote ? line.UsernameFragment ?? _remoteUfrag : _ice.LocalUfrag,
        };
    }

    private RtcCertificateStats CertificateStats(byte[] der, double timestamp)
    {
        var fingerprint = DtlsCertificate.FormatFingerprint(SHA256.HashData(der));
        return new RtcCertificateStats
        {
            Id = StatsId("CF", fingerprint),
            Timestamp = timestamp,
            Fingerprint = fingerprint,
            FingerprintAlgorithm = "sha-256",
            Base64Certificate = Convert.ToBase64String(der),
        };
    }

    /// <summary>WebRTC §8.5: ids are stable for the same object and unpredictable,
    /// so a salted hash of an internal key, unique to this connection.</summary>
    private string StatsId(string prefix, string key) =>
        prefix + Convert.ToHexString(HMACSHA256.HashData(_statsSalt, Encoding.UTF8.GetBytes(prefix + " " + key)), 0, 8);

    /// <summary><c>close()</c>: stops every transport and channel without firing events.</summary>
    public void Close()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        SignalingState = RtcSignalingState.Closed;
        IceConnectionState = RtcIceConnectionState.Closed;
        ConnectionState = RtcPeerConnectionState.Closed;
        foreach (var channel in _channels)
        {
            channel.ReadyState = RTCDataChannelState.Closed;
        }

        if (Sctp is { } sctp)
        {
            sctp.State = RTCSctpTransportState.Closed;
        }

        _dtlsTransport.State = RTCDtlsTransportState.Closed;
        _iceTransport.State = RTCIceTransportState.Closed;

        _loop.Post(() =>
        {
            _sctp?.Close();
            _dtls?.Close();
            _ice.Close();
            _loop.Dispose();
        });
    }

    internal RtcError? Send(RtcDataChannel channel, byte[] data, bool binary)
    {
        if (channel.ReadyState != RTCDataChannelState.Open)
        {
            return new RtcError("InvalidStateError", "The data channel is not open.");
        }

        if (data.Length > _maxMessageSize)
        {
            return new RtcError("TypeError", $"The message is larger than the maximum message size of {_maxMessageSize} bytes.");
        }

        if (channel.BufferedAmount + (long)data.Length > _maxBufferSize)
        {
            return new RtcError("OperationError", $"The channel already buffers {channel.BufferedAmount} bytes, and the limit is {_maxBufferSize}.");
        }

        channel.BufferedAmount += (uint)data.Length;
        channel.MessagesSent++;
        channel.BytesSent += (ulong)data.Length;
        var stream = channel.Id!.Value;
        uint ppid = (binary, data.Length) switch
        {
            (true, 0) => 57,
            (true, _) => 53,
            (false, 0) => 56,
            _ => 51,
        };
        var payload = data.Length == 0 ? new byte[1] : data;
        _loop.Post(() =>
        {
            if (_links.TryGetValue(stream, out var link) && _sctp is { State: SctpState.Established } sctp)
            {
                sctp.Send(stream, ppid, payload, unordered: !channel.Ordered && link.Acked, countedBytes: data.Length, SctpReliability.Of(channel));
            }
        });
        return null;
    }

    internal void CloseChannel(RtcDataChannel channel)
    {
        if (channel.ReadyState is RTCDataChannelState.Closing or RTCDataChannelState.Closed)
        {
            return;
        }

        channel.ReadyState = RTCDataChannelState.Closing;
        if (_closed)
        {
            return;
        }

        var stream = channel.Id;
        _loop.Post(() =>
        {
            if (stream is { } id && _links.TryGetValue(id, out var link) && _sctp is { State: SctpState.Established } sctp)
            {
                link.Closing = true;
                sctp.ResetStream(id);
                return;
            }

            if (stream is { } unlinked)
            {
                _links.Remove(unlinked);
            }

            Post(() => FinishClose(channel, null));
        });
    }

    private void StartGathering(LocalSdp description)
    {
        if (_gatheringStarted || description.DataMid is null)
        {
            return;
        }

        _gatheringStarted = true;
        CheckProhibited();
        var servers = _configuration.StunServers();
        Post(() =>
        {
            _iceTransport.GatheringState = RTCIceGathererState.Gathering;
            _dispatch(new RtcPeerEvent.IceTransportGatheringStateChanged(_iceTransport));
            IceGatheringState = RtcIceGatheringState.Gathering;
            _dispatch(new RtcPeerEvent.IceGatheringStateChanged());
        });
        _loop.Post(() => _ice.Gather(servers));
    }

    /// <summary>WebRTC "administratively prohibited". A <c>relay</c> policy
    /// prohibits every candidate too, because Starling has no TURN client.</summary>
    private void CheckProhibited()
    {
        if (_prohibited)
        {
            return;
        }

        if (string.Equals(_configuration.IceTransportPolicy, "relay", StringComparison.Ordinal) | _allCandidatesProhibited())
        {
            _prohibited = true;
            _loop.Post(_ice.ProhibitAll);
        }
    }

    private void ApplyRemoteIce(RemoteSdp remote)
    {
        CanTrickleIceCandidates = remote.Sdp.Contains("a=ice-options:trickle", StringComparison.Ordinal);
        if (remote.DataSection is not { } data || _remoteUfrag is not null)
        {
            return;
        }

        _remoteUfrag = data.IceUfrag;
        _iceTransport.RemoteParameters = new RtcIceParameters(data.IceUfrag!, data.IcePassword!);
        CheckProhibited();
        var ufrag = data.IceUfrag!;
        var password = data.IcePassword!;
        var candidates = data.Candidates;
        _loop.Post(() =>
        {
            _ice.SetRemoteCredentials(ufrag, password);
            foreach (var candidate in candidates)
            {
                _ice.AddRemoteCandidate(candidate);
            }
        });
    }

    private void StartTransport(bool isDtlsClient, MediaSection remoteData)
    {
        if (_transportStarted)
        {
            return;
        }

        _transportStarted = true;
        _dtlsClient = isDtlsClient;
        _dataNegotiated = true;
        // WebRTC "update the data max message size"; a remote size of 0 means no limit.
        var remoteMax = remoteData.MaxMessageSize ?? DefaultRemoteMaxMessageSize;
        _maxMessageSize = remoteMax == 0 ? SendBufferSize : Math.Min(remoteMax, SendBufferSize);
        _maxBufferSize = Math.Max(remoteMax, SendBufferSize);
        if (Sctp is { } sctpTransport)
        {
            sctpTransport.MaxMessageSize = _maxMessageSize;
        }
        foreach (var channel in _channels)
        {
            if (channel.Id is null && channel.ReadyState == RTCDataChannelState.Connecting)
            {
                if (FreeId(isDtlsClient) is not { } free)
                {
                    Post(() => FinishClose(channel, new RtcFailure(RtcErrorDetail.DataChannelFailure, "No data channel id is free.")));
                    continue;
                }

                channel.Id = free;
            }

            if (channel.Id is not null)
            {
                Register(channel);
            }
        }

        var fingerprint = remoteData.Fingerprint!;
        _loop.Post(() =>
        {
            _sctp = new SctpAssociation(_loop, packet => _dtls?.Send(packet))
            {
                Established = OnSctpEstablished,
                MessageReceived = OnSctpMessage,
                IncomingStreamsReset = OnIncomingReset,
                OutgoingStreamsReset = OnOutgoingReset,
                BytesSent = OnBytesSent,
                Aborted = (cause, message) => CloseLinks(new RtcFailure(RtcErrorDetail.SctpFailure, message) { SctpCauseCode = cause }),
                ShutDown = () => CloseLinks(null),
            };
            _dtls = new DtlsConnection(_loop, _certificate, isDtlsClient, fingerprint, packet => _ice.Send(packet))
            {
                Connected = () =>
                {
                    _dtlsState = DtlsState.Connected;
                    UpdateStates();
                    _sctp.Start();
                },
                ApplicationData = packet => _sctp.HandlePacket(packet),
                Closed = () =>
                {
                    _dtlsState = DtlsState.Closed;
                    CloseLinks(null);
                    UpdateStates();
                },
                Failed = FailTransport,
            };
            if (_iceState is IceState.Connected or IceState.Disconnected)
            {
                StartDtls();
            }
        });
    }

    private void Register(RtcDataChannel channel)
    {
        if (!_registered.Add(channel))
        {
            return;
        }

        var stream = channel.Id!.Value;
        _loop.Post(() =>
        {
            var link = new ChannelLink(channel) { Acked = channel.Negotiated };
            _links[stream] = link;
            if (_sctp is { State: SctpState.Established })
            {
                OpenLink(stream, link);
            }
        });
    }

    // Loop: transport events.

    private void OnCandidateGathered(IceCandidateLine line) => Post(() =>
    {
        _localCandidates.Add(line);
        var local = _pendingLocal ?? _currentLocal;
        var candidate = new RtcIceCandidate(line.ToString(), local?.DataMid ?? "0", (ushort)(local?.DataIndex ?? 0), _ice.LocalUfrag);
        _iceTransport.AddLocal(candidate);
        _dispatch(new RtcPeerEvent.IceCandidate(candidate));
    });

    private void OnSelectedPairChanged(IceCandidateLine local, IceCandidateLine remote) => Post(() =>
    {
        var description = _pendingLocal ?? _currentLocal;
        var mid = description?.DataMid ?? "0";
        var index = (ushort)Math.Max(0, description?.DataIndex ?? 0);
        _iceTransport.SelectedCandidatePair = new RtcIceCandidatePair(
            new RtcIceCandidate(local.ToString(), mid, index, _ice.LocalUfrag),
            new RtcIceCandidate(remote.ToString(), mid, index, _remoteUfrag));
        _dispatch(new RtcPeerEvent.SelectedCandidatePairChanged(_iceTransport));
    });

    /// <summary>WebRTC §4.4.1.5: the first offer decides the role; later offers keep it.</summary>
    private void SetIceRole(RTCIceRole role)
    {
        if (_iceTransport.Role == RTCIceRole.Unknown)
        {
            _iceTransport.Role = role;
        }
    }

    private void OnGatheringComplete() => Post(OnScriptGatheringComplete);

    private void OnScriptGatheringComplete()
    {
        // WebRTC §5.6: an end-of-candidates candidate with an empty string, then
        // the gathering state change, then the legacy null candidate.
        _gatheringComplete = true;
        var local = _pendingLocal ?? _currentLocal;
        _dispatch(new RtcPeerEvent.IceCandidate(new RtcIceCandidate("", local?.DataMid ?? "0", (ushort)Math.Max(0, local?.DataIndex ?? 0), _ice.LocalUfrag)));
        _iceTransport.GatheringState = RTCIceGathererState.Complete;
        _dispatch(new RtcPeerEvent.IceTransportGatheringStateChanged(_iceTransport));
        IceGatheringState = RtcIceGatheringState.Complete;
        _dispatch(new RtcPeerEvent.IceGatheringStateChanged());
        _dispatch(new RtcPeerEvent.IceCandidate(null));
    }

    private void OnIceStateChanged(IceState state)
    {
        _iceState = state;
        if (state == IceState.Connected && _dtls is { State: DtlsState.New })
        {
            StartDtls();
        }

        UpdateStates();
    }

    private void StartDtls()
    {
        _dtlsState = DtlsState.Connecting;
        _dtls!.Start();
        foreach (var packet in _earlyPackets)
        {
            _dtls.HandleDatagram(packet);
        }

        _earlyPackets.Clear();
        UpdateStates();
    }

    private void OnIcePacket(byte[] packet)
    {
        // RFC 7983: the first byte 20 to 63 marks DTLS.
        if (packet.Length == 0 || packet[0] is < 20 or > 63)
        {
            return;
        }

        if (_dtls is { State: not DtlsState.New } dtls)
        {
            dtls.HandleDatagram(packet);
        }
        else if (_earlyPackets.Count < MaxEarlyPackets)
        {
            _earlyPackets.Add(packet);
        }
    }

    private void FailTransport(RtcFailure failure)
    {
        _dtlsFailure ??= failure;
        _dtlsState = DtlsState.Failed;
        _sctp?.Close();
        CloseLinks(new RtcFailure(RtcErrorDetail.SctpFailure, "The DTLS transport failed."));
        UpdateStates();
    }

    private void UpdateStates()
    {
        var ice = _iceState switch
        {
            IceState.Checking => RtcIceConnectionState.Checking,
            IceState.Connected => RtcIceConnectionState.Connected,
            IceState.Disconnected => RtcIceConnectionState.Disconnected,
            IceState.Failed => RtcIceConnectionState.Failed,
            IceState.Closed => RtcIceConnectionState.Closed,
            _ => RtcIceConnectionState.New,
        };

        // The connection state table of the WebRTC specification, section 4.3.3.
        RtcPeerConnectionState connection;
        if (_iceState == IceState.Failed || _dtlsState == DtlsState.Failed)
        {
            connection = RtcPeerConnectionState.Failed;
        }
        else if (_iceState == IceState.Disconnected)
        {
            connection = RtcPeerConnectionState.Disconnected;
        }
        else if (_iceState is IceState.New or IceState.Closed && _dtlsState is DtlsState.New or DtlsState.Closed)
        {
            connection = RtcPeerConnectionState.New;
        }
        else if (_iceState is IceState.New or IceState.Checking || _dtlsState is DtlsState.New or DtlsState.Connecting)
        {
            connection = RtcPeerConnectionState.Connecting;
        }
        else
        {
            connection = RtcPeerConnectionState.Connected;
        }

        var dtls = _dtlsState switch
        {
            DtlsState.Connecting => RTCDtlsTransportState.Connecting,
            DtlsState.Connected => RTCDtlsTransportState.Connected,
            DtlsState.Closed => RTCDtlsTransportState.Closed,
            DtlsState.Failed => RTCDtlsTransportState.Failed,
            _ => RTCDtlsTransportState.New,
        };
        var iceChanged = ice != _postedIce;
        var connectionChanged = connection != _postedConnection;
        var dtlsChanged = dtls != _postedDtls;
        _postedIce = ice;
        _postedConnection = connection;
        _postedDtls = dtls;
        if (!iceChanged && !connectionChanged && !dtlsChanged)
        {
            return;
        }

        var certificate = dtls == RTCDtlsTransportState.Connected ? _dtls?.RemoteCertificate : null;
        var failure = dtls == RTCDtlsTransportState.Failed ? _dtlsFailure : null;
        Post(() =>
        {
            if (dtlsChanged)
            {
                _dtlsTransport.State = dtls;
                if (certificate is not null)
                {
                    _dtlsTransport.RemoteCertificates = [certificate];
                }

                if (failure is not null)
                {
                    _dispatch(new RtcPeerEvent.DtlsError(_dtlsTransport, failure));
                }

                _dispatch(new RtcPeerEvent.DtlsStateChanged(_dtlsTransport));
            }

            if (iceChanged)
            {
                _iceTransport.State = ice switch
                {
                    RtcIceConnectionState.Checking => RTCIceTransportState.Checking,
                    RtcIceConnectionState.Connected => RTCIceTransportState.Connected,
                    RtcIceConnectionState.Completed => RTCIceTransportState.Completed,
                    RtcIceConnectionState.Disconnected => RTCIceTransportState.Disconnected,
                    RtcIceConnectionState.Failed => RTCIceTransportState.Failed,
                    RtcIceConnectionState.Closed => RTCIceTransportState.Closed,
                    _ => RTCIceTransportState.New,
                };
                _dispatch(new RtcPeerEvent.IceTransportStateChanged(_iceTransport));
                IceConnectionState = ice;
                _dispatch(new RtcPeerEvent.IceConnectionStateChanged());
            }

            if (connectionChanged)
            {
                ConnectionState = connection;
                _dispatch(new RtcPeerEvent.ConnectionStateChanged());
            }
        });
    }

    /// <summary>WebRTC "RTCSctpTransport connected procedure": the transport
    /// becomes connected before any channel opens, and a channel whose id is
    /// not below the negotiated stream count fails.</summary>
    private void OnSctpEstablished()
    {
        var maxChannels = _sctp!.NegotiatedStreams;
        Post(() =>
        {
            if (Sctp is { } transport)
            {
                transport.MaxChannels = maxChannels;
                transport.State = RTCSctpTransportState.Connected;
                _dispatch(new RtcPeerEvent.SctpStateChanged(transport));
            }
        });
        foreach (var (stream, link) in _links.ToArray())
        {
            if (stream >= maxChannels)
            {
                _links.Remove(stream);
                var channel = link.Channel;
                Post(() => FinishClose(channel, new RtcFailure(RtcErrorDetail.DataChannelFailure, $"Data channel id {stream} is not below the {maxChannels} negotiated SCTP streams.")));
                continue;
            }

            OpenLink(stream, link);
        }
    }

    private void OpenLink(ushort stream, ChannelLink link)
    {
        if (link.Opened)
        {
            return;
        }

        link.Opened = true;
        var channel = link.Channel;
        if (!channel.Negotiated)
        {
            _sctp!.Send(stream, DataChannelProtocol.Ppid, DataChannelProtocol.Open(channel), unordered: false, countedBytes: 0, SctpReliability.Full);
        }

        Post(() =>
        {
            if (channel.ReadyState == RTCDataChannelState.Connecting)
            {
                channel.ReadyState = RTCDataChannelState.Open;
                _dispatch(new RtcPeerEvent.ChannelOpen(channel));
            }
        });
    }

    private void OnSctpMessage(ushort stream, uint ppid, byte[] payload)
    {
        if (ppid == DataChannelProtocol.Ppid)
        {
            HandleControl(stream, payload);
            return;
        }

        if (!_links.TryGetValue(stream, out var link))
        {
            return;
        }

        var channel = link.Channel;
        RtcPeerEvent? message = ppid switch
        {
            51 => new RtcPeerEvent.ChannelText(channel, Encoding.UTF8.GetString(payload)),
            56 => new RtcPeerEvent.ChannelText(channel, ""),
            53 => new RtcPeerEvent.ChannelBinary(channel, payload),
            57 => new RtcPeerEvent.ChannelBinary(channel, []),
            _ => null,
        };
        if (message is null)
        {
            return;
        }

        Post(() =>
        {
            if (channel.ReadyState == RTCDataChannelState.Open)
            {
                channel.MessagesReceived++;
                // PPIDs 56 and 57 carry an empty message as one padding byte (RFC 8831 §6.6).
                channel.BytesReceived += ppid is 56 or 57 ? 0ul : (ulong)payload.Length;
                _dispatch(message);
            }
        });
    }

    private void HandleControl(ushort stream, byte[] payload)
    {
        if (payload.Length == 1 && payload[0] == DataChannelProtocol.AckType)
        {
            if (_links.TryGetValue(stream, out var acked))
            {
                acked.Acked = true;
            }

            return;
        }

        if (DataChannelProtocol.ParseOpen(payload) is not { } options || _links.ContainsKey(stream))
        {
            return;
        }

        var channel = new RtcDataChannel(this, options with { Id = stream });
        var link = new ChannelLink(channel) { Opened = true, Acked = true };
        _links[stream] = link;
        _sctp!.Send(stream, DataChannelProtocol.Ppid, [DataChannelProtocol.AckType], unordered: false, countedBytes: 0, SctpReliability.Full);
        Post(() =>
        {
            _channels.Add(channel);
            _registered.Add(channel);
            channel.ReadyState = RTCDataChannelState.Open;
            _dispatch(new RtcPeerEvent.DataChannel(channel));
            if (channel.ReadyState == RTCDataChannelState.Open)
            {
                _dispatch(new RtcPeerEvent.ChannelOpen(channel));
            }
        });
    }

    private void OnBytesSent(ushort stream, int count)
    {
        if (count == 0 || !_links.TryGetValue(stream, out var link))
        {
            return;
        }

        var channel = link.Channel;
        Post(() =>
        {
            var before = channel.BufferedAmount;
            channel.BufferedAmount = (uint)Math.Max(0, before - (long)count);
            if (before > channel.BufferedAmountLowThreshold && channel.BufferedAmount <= channel.BufferedAmountLowThreshold)
            {
                _dispatch(new RtcPeerEvent.ChannelBufferedAmountLow(channel));
            }
        });
    }

    private void OnIncomingReset(ushort[] streams)
    {
        foreach (var stream in streams)
        {
            if (!_links.TryGetValue(stream, out var link))
            {
                continue;
            }

            link.IncomingReset = true;
            if (!link.Closing)
            {
                link.Closing = true;
                var channel = link.Channel;
                Post(() =>
                {
                    if (channel.ReadyState == RTCDataChannelState.Open)
                    {
                        channel.ReadyState = RTCDataChannelState.Closing;
                        _dispatch(new RtcPeerEvent.ChannelClosing(channel));
                    }
                });
                _sctp!.ResetStream(stream);
            }

            FinishIfReset(stream, link);
        }
    }

    private void OnOutgoingReset(ushort[] streams)
    {
        foreach (var stream in streams)
        {
            if (_links.TryGetValue(stream, out var link))
            {
                link.OutgoingReset = true;
                FinishIfReset(stream, link);
            }
        }
    }

    private void FinishIfReset(ushort stream, ChannelLink link)
    {
        if (!link.IncomingReset || !link.OutgoingReset)
        {
            return;
        }

        _links.Remove(stream);
        var channel = link.Channel;
        Post(() => FinishClose(channel, null));
    }

    /// <summary>Closes every channel. With a <paramref name="failure"/>, each
    /// open channel fires <c>error</c> before <c>close</c>.</summary>
    private void CloseLinks(RtcFailure? failure)
    {
        _links.Clear();
        Post(() =>
        {
            foreach (var channel in _channels)
            {
                FinishClose(channel, failure);
            }

            if (Sctp is { State: not RTCSctpTransportState.Closed } transport)
            {
                transport.State = RTCSctpTransportState.Closed;
                _dispatch(new RtcPeerEvent.SctpStateChanged(transport));
            }
        });
    }

    // Script thread.

    /// <summary>WebRTC "announce the data channel as closed", or with a data-channel-failure,
    /// "error on creating data channels".</summary>
    private void FinishClose(RtcDataChannel channel, RtcFailure? failure)
    {
        if (channel.ReadyState == RTCDataChannelState.Closed)
        {
            return;
        }

        channel.ReadyState = RTCDataChannelState.Closed;
        if (failure is not null)
        {
            _dispatch(new RtcPeerEvent.ChannelError(channel, failure));
        }

        _dispatch(new RtcPeerEvent.ChannelClose(channel));
    }

    private void SetSignalingState(RtcSignalingState state)
    {
        if (SignalingState == state)
        {
            return;
        }

        SignalingState = state;
        _dispatch(new RtcPeerEvent.SignalingStateChanged());
    }

    private bool IdInUse(ushort id)
    {
        foreach (var channel in _channels)
        {
            if (channel.Id == id && channel.ReadyState != RTCDataChannelState.Closed)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>RFC 8832 section 6: the DTLS client uses even stream ids and the server odd ones.</summary>
    private ushort? FreeId(bool dtlsClient)
    {
        var limit = Sctp?.MaxChannels ?? ushort.MaxValue;
        for (var id = dtlsClient ? 0 : 1; id < limit; id += 2)
        {
            if (!IdInUse((ushort)id))
            {
                return (ushort)id;
            }
        }

        return null;
    }

    private void Post(Action task) => _postTask(() =>
    {
        if (!_closed)
        {
            task();
        }
    });

    private RtcSessionDescription? Describe(LocalSdp? description) =>
        description is null ? null : new RtcSessionDescription(description.Type, Write(description));

    private static RtcSessionDescription? Describe(RemoteSdp? description) =>
        description is null ? null : new RtcSessionDescription(description.Type, description.Sdp);

    private string Write(LocalSdp description) =>
        SessionDescriptionWriter.Write(_sessionId, description.Version, description.Sections, _ice.LocalUfrag, _ice.LocalPassword, _certificate.Sha256Fingerprint,
            description.Setup, _gatheringStarted ? _localCandidates : [], _gatheringComplete);

    // Applications often round-trip SDP through JSON or text areas, which can
    // change line endings; compare the lines themselves.
    private static string Normalize(string sdp) => sdp.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');

    private static RtcError Closed() => new("InvalidStateError", "The RTCPeerConnection is closed.");

    private sealed record LocalSdp(RTCSdpType Type, ulong Version, List<SessionDescriptionWriter.Section> Sections, string Setup)
    {
        public string? DataMid => Sections.Find(static s => s.Rejected is null)?.Mid;

        public int DataIndex => Sections.FindIndex(static s => s.Rejected is null);
    }

    private sealed record RemoteSdp(RTCSdpType Type, string Sdp, SessionDescription Parsed, MediaSection? DataSection);

    private sealed class ChannelLink(RtcDataChannel channel)
    {
        public RtcDataChannel Channel { get; } = channel;

        public bool Opened { get; set; }

        /// <summary>RFC 8832 section 6: ordered delivery until the remote acknowledges the open.</summary>
        public bool Acked { get; set; }

        public bool Closing { get; set; }

        public bool IncomingReset { get; set; }

        public bool OutgoingReset { get; set; }
    }
}

/// <summary>The Data Channel Establishment Protocol (RFC 8832).</summary>
internal static class DataChannelProtocol
{
    public const uint Ppid = 50;
    public const byte AckType = 0x02;
    private const byte OpenType = 0x03;

    public static byte[] Open(RtcDataChannel channel)
    {
        var label = Encoding.UTF8.GetBytes(channel.Label);
        var protocol = Encoding.UTF8.GetBytes(channel.Protocol);
        var message = new byte[12 + label.Length + protocol.Length];
        message[0] = OpenType;
        byte type = channel.MaxRetransmits is not null ? (byte)0x01 : channel.MaxPacketLifeTime is not null ? (byte)0x02 : (byte)0x00;
        if (!channel.Ordered)
        {
            type |= 0x80;
        }

        message[1] = type;
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(2), 256);
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(4), channel.MaxRetransmits ?? channel.MaxPacketLifeTime ?? 0);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(8), (ushort)label.Length);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(10), (ushort)protocol.Length);
        label.CopyTo(message, 12);
        protocol.CopyTo(message, 12 + label.Length);
        return message;
    }

    public static RtcDataChannelOptions? ParseOpen(byte[] message)
    {
        if (message.Length < 12 || message[0] != OpenType)
        {
            return null;
        }

        var type = message[1];
        var reliability = BinaryPrimitives.ReadUInt32BigEndian(message.AsSpan(4));
        var labelLength = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(8));
        var protocolLength = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(10));
        if (12 + labelLength + protocolLength > message.Length)
        {
            return null;
        }

        var limit = (ushort)Math.Min(reliability, ushort.MaxValue);
        return new RtcDataChannelOptions(Encoding.UTF8.GetString(message, 12, labelLength))
        {
            Ordered = (type & 0x80) == 0,
            MaxRetransmits = (type & 0x7F) == 0x01 ? limit : null,
            MaxPacketLifeTime = (type & 0x7F) == 0x02 ? limit : null,
            Protocol = Encoding.UTF8.GetString(message, 12 + labelLength, protocolLength),
        };
    }
}
