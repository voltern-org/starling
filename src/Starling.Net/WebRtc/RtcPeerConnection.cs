// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Starling.Common;
using Starling.Net.Crypto;
using Starling.Url;

namespace Starling.Net.WebRtc;

/// <summary>
/// The state and transport of one <c>RTCPeerConnection</c> (WebRTC: Real-Time
/// Communication in Browsers). It negotiates one SCTP data channel section
/// with JSEP (RFC 9429) and carries the channels over ICE, DTLS and SCTP.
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
    private readonly CancellationTokenRegistration _releaseSockets;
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
    private (ushort Local, ushort Remote)? _sctpPorts;
    private bool? _dtlsClient;
    private bool _dataNegotiated;
    private bool _createdChannel;
    private bool _negotiationNeeded;

    // ICE credentials. The agent uses _agentLocal and _agentRemote until an answer applies new ones.
    private RtcIceParameters _agentLocal;
    private RtcIceParameters? _agentRemote;
    private RtcIceParameters _gatheringCredentials;
    private int _gatheringGeneration;
    private int _acceptedGeneration;
    private GatheringResult? _previousGathering;
    private readonly List<RtcIceParameters> _credentialsToReplace = [];
    private readonly List<IceCandidateLine> _pendingRemoteCandidates = [];
    private long _maxMessageSize = DefaultRemoteMaxMessageSize;
    private long _maxBufferSize = SendBufferSize;

    // Transport state, owned by the loop.
    private readonly Dictionary<ushort, ChannelLink> _links = [];
    private readonly List<byte[]> _earlyPackets = [];
    private DtlsConnection? _dtls;
    private SctpAssociation? _sctp;
    private RtcSctpTransport? _associationTransport;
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
        _certificate = configuration.Certificates.Count > 0
            ? configuration.Certificates[0].Certificate
            : DtlsCertificate.Generate(new EcKeyGenParams(CryptoAlgorithm.Ecdsa, "P-256"), time, TimeSpan.FromDays(30)).Value;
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
        _releaseSockets = host.Lifetime.Register(_ice.ReleaseSockets);
        _agentLocal = new RtcIceParameters(_ice.LocalUfrag, _ice.LocalPassword);
        _gatheringCredentials = _agentLocal;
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
    /// global?". Once it returns true, the connection gathers and connects to nothing. A configured
    /// certificate that has expired, or that another origin than <paramref name="documentOrigin"/>
    /// generated, gives <c>InvalidAccessError</c>.</summary>
    public static Result<RtcPeerConnection, RtcError> Create(WebRtcNetworkAccess access, RtcConfiguration configuration, Origin documentOrigin, ScriptTaskHost host,
        TimeProvider time, Func<bool> allCandidatesProhibited, Action<RtcPeerEvent> dispatch)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(documentOrigin);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(allCandidatesProhibited);
        ArgumentNullException.ThrowIfNull(dispatch);
        if (access != WebRtcNetworkAccess.Allowed)
        {
            return Result<RtcPeerConnection, RtcError>.Err(new RtcError("NotAllowedError", "The host has not allowed WebRTC network access."));
        }

        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        foreach (var certificate in configuration.Certificates)
        {
            if (certificate.Expires < now)
            {
                return Result<RtcPeerConnection, RtcError>.Err(new RtcError("InvalidAccessError", "A configured certificate has expired."));
            }

            if (certificate.Origin != documentOrigin)
            {
                return Result<RtcPeerConnection, RtcError>.Err(new RtcError("InvalidAccessError", "A configured certificate belongs to another origin."));
            }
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

        if (!configuration.Certificates.SequenceEqual(_configuration.Certificates, ReferenceEqualityComparer.Instance))
        {
            return new RtcError("InvalidModificationError", "The certificates cannot change.");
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

    /// <summary><c>createOffer()</c>: the SDP of a new offer. With <paramref name="iceRestart"/>, or after
    /// <see cref="RestartIce"/>, the offer has new ICE credentials once a description was negotiated.</summary>
    public Result<string, RtcError> CreateOffer(bool iceRestart)
    {
        if (_closed)
        {
            return Result<string, RtcError>.Err(Closed());
        }

        List<SessionDescriptionWriter.Section> sections = (_currentLocal ?? _pendingLocal) is { Sections.Count: > 0 } negotiated
            ? negotiated.Sections
            : _channels.Count > 0 || _dataNegotiated ? [new SessionDescriptionWriter.Section("0", null)] : [];
        var ice = _currentLocal is not null && (iceRestart || _credentialsToReplace.Count > 0)
            ? NewCredentials()
            : _currentLocal?.Ice ?? _agentLocal;
        _lastOffer = new LocalSdp(RTCSdpType.Offer, ++_sessionVersion, sections, "actpass", ice, LocalSctpPort(null));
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

        // JSEP §5.3.3: an offer with new ICE credentials restarts ICE, and the answer has new ones too.
        var remoteRestart = remote.DataSection is { } data && _agentRemote is { } agentRemote
            && !string.Equals(data.IceUfrag, agentRemote.UsernameFragment, StringComparison.Ordinal);
        var ice = remoteRestart ? NewCredentials() : _currentLocal?.Ice ?? _agentLocal;
        _lastAnswer = new LocalSdp(RTCSdpType.Answer, ++_sessionVersion, sections, setup, ice, LocalSctpPort(remote.DataSection?.SctpPort));
        return Result<string, RtcError>.Ok(Write(_lastAnswer));
    }

    // RFC 8841 §10.3: answer a change of port with a new port, and zero with zero.
    private ushort LocalSctpPort(ushort? offeredPort)
    {
        if (offeredPort == 0)
        {
            return 0;
        }

        if (_sctpPorts is not { Local: > 0 } ports)
        {
            return 5000;
        }

        if (ports.Remote == 0 || (offeredPort is not null && offeredPort != ports.Remote))
        {
            return ports.Local == ushort.MaxValue ? (ushort)5000 : (ushort)(ports.Local + 1);
        }

        return ports.Local;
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

                RollBackLocal();
                SetSignalingState(RtcSignalingState.Stable);
                UpdateNegotiationNeeded();
                return null;
            case RTCSdpType.Offer:
                if (SignalingState is not (RtcSignalingState.Stable or RtcSignalingState.HaveLocalOffer))
                {
                    return new RtcError("InvalidStateError", $"Cannot set a local offer in state {RtcStateNames.Of(SignalingState)}.");
                }

                if (sdp.Length == 0 && (_lastOffer is null || _credentialsToReplace.Contains(_lastOffer.Ice)))
                {
                    CreateOffer(iceRestart: false);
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
                _iceTransport.LocalParameters = _pendingLocal.Ice;
                if (_agentRemote is not null && _pendingLocal.Ice != _agentLocal)
                {
                    var pendingIce = _pendingLocal.Ice;
                    _loop.Post(() => _ice.AcceptPendingLocal(pendingIce));
                }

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
                _iceTransport.LocalParameters = answer.Ice;
                StartGathering(answer);
                if (_pendingRemote!.DataSection is { } remoteData && answer.DataMid is not null)
                {
                    StartTransport(isDtlsClient: string.Equals(answer.Setup, "active", StringComparison.Ordinal), answer.SctpPort, remoteData);
                }

                CommitIce(answer, _pendingRemote!);
                if (kind == RTCSdpType.Answer)
                {
                    _currentLocal = answer;
                    _currentRemote = _pendingRemote;
                    _pendingLocal = null;
                    _pendingRemote = null;
                    CompleteNegotiation();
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
            _pendingRemoteCandidates.Clear();
            Sctp = _lastStableSctp;
            SetSignalingState(RtcSignalingState.Stable);
            UpdateNegotiationNeeded();
            return null;
        }

        if (SessionDescription.Parse(sdp) is not { } parsed)
        {
            return new RtcError("OperationError", "The remote description is not valid SDP.");
        }

        var data = parsed.Sections.Find(static s => s.IsDataChannel && s.Port != 0);
        if (data is { SctpPort: null })
        {
            return new RtcError("OperationError", "The data channel section has no SCTP port.");
        }

        if (data is not null && (data.IceUfrag is null || data.IcePassword is null || data.Fingerprint is null))
        {
            return new RtcError("OperationError", "The data channel section has no ICE credentials or DTLS fingerprint.");
        }

        var remote = new RemoteSdp(type, sdp, parsed, data);
        if (type == RTCSdpType.Offer)
        {
            if (SignalingState == RtcSignalingState.HaveLocalOffer)
            {
                // Implicit rollback of the local offer (perfect negotiation).
                RollBackLocal();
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
            _lastAnswer = null;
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
            StartTransport(isDtlsClient: data.Setup == DtlsSetup.Passive, local.SctpPort, data);
        }

        if (local is not null)
        {
            CommitIce(local, remote);
        }

        if (type == RTCSdpType.Answer)
        {
            _currentRemote = remote;
            _currentLocal = _pendingLocal ?? _currentLocal;
            _pendingRemote = null;
            _pendingLocal = null;
            CompleteNegotiation();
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

        if (usernameFragment is not null && !string.Equals(usernameFragment, section.IceUfrag, StringComparison.Ordinal)
            && !string.Equals(usernameFragment, _agentRemote?.UsernameFragment, StringComparison.Ordinal))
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
            var ufrag = usernameFragment ?? section.IceUfrag;
            _iceTransport.AddRemote(new RtcIceCandidate(text, section.Mid, sdpMLineIndex, ufrag));
            if (_agentRemote is null || string.Equals(ufrag, _agentRemote.UsernameFragment, StringComparison.Ordinal))
            {
                _loop.Post(() => _ice.AddRemoteCandidate(line));
            }
            else
            {
                // A candidate of a restart offer waits for the answer that starts the new generation.
                _pendingRemoteCandidates.Add(line);
            }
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
        if (_sctpPorts is { Remote: > 0 } && channel.Id is not null)
        {
            Register(channel);
        }

        if (!_createdChannel)
        {
            _createdChannel = true;
            UpdateNegotiationNeeded();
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
            IceLocalUsernameFragment = _agentLocal.UsernameFragment,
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
            UsernameFragment = isRemote ? line.UsernameFragment ?? _agentRemote?.UsernameFragment : _agentLocal.UsernameFragment,
            Url = isRemote ? null : line.ServerUrl,
            RelayProtocol = !isRemote && line.Kind == IceCandidateKind.Relay && line.ServerUrl is not null ? RTCIceServerTransportProtocol.Udp : null,
            TcpType = line.TcpType switch
            {
                "active" => RTCIceTcpCandidateType.Active,
                "passive" => RTCIceTcpCandidateType.Passive,
                "so" => RTCIceTcpCandidateType.So,
                _ => null,
            },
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
            using var loop = _loop;
            using var releaseSockets = _releaseSockets;
            try
            {
                _sctp?.Close();
                _dtls?.Close();
            }
            finally
            {
                _ice.Close();
            }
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

    /// <summary>Starts gathering for the credentials of <paramref name="description"/>,
    /// once per set of credentials: an ICE restart gathers again (WebRTC §4.4.1.6).</summary>
    private void StartGathering(LocalSdp description)
    {
        if (description.DataMid is null || (_gatheringStarted && description.Ice == _gatheringCredentials))
        {
            return;
        }

        if (_gatheringStarted)
        {
            _previousGathering = new GatheringResult(_gatheringCredentials, [.. _localCandidates], _gatheringComplete);
        }

        _gatheringStarted = true;
        _gatheringCredentials = description.Ice;
        var generation = ++_gatheringGeneration;
        _acceptedGeneration = generation;
        _gatheringComplete = false;
        _localCandidates.Clear();
        CheckProhibited();
        var servers = _configuration.StunServers();
        var turnServers = _configuration.TurnServers();
        var relayOnly = string.Equals(_configuration.IceTransportPolicy, "relay", StringComparison.Ordinal);
        Post(() =>
        {
            if (generation != _acceptedGeneration)
            {
                return;
            }

            _iceTransport.GatheringState = RTCIceGathererState.Gathering;
            _dispatch(new RtcPeerEvent.IceTransportGatheringStateChanged(_iceTransport));
            IceGatheringState = RtcIceGatheringState.Gathering;
            _dispatch(new RtcPeerEvent.IceGatheringStateChanged());
        });
        _loop.Post(() => _ice.Gather(servers, turnServers, relayOnly));
    }

    /// <summary>WebRTC "administratively prohibited" for every candidate.</summary>
    private void CheckProhibited()
    {
        if (_prohibited)
        {
            return;
        }

        if (_allCandidatesProhibited())
        {
            _prohibited = true;
            _loop.Post(_ice.ProhibitAll);
        }
    }

    private void ApplyRemoteIce(RemoteSdp remote)
    {
        CanTrickleIceCandidates = remote.Sdp.Contains("a=ice-options:trickle", StringComparison.Ordinal);
        if (remote.DataSection is not { } data || _agentRemote is not null)
        {
            return;
        }

        _agentRemote = new RtcIceParameters(data.IceUfrag!, data.IcePassword!);
        _iceTransport.RemoteParameters = _agentRemote;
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

    private void StartTransport(bool isDtlsClient, ushort localPort, MediaSection remoteData)
    {
        var remotePort = remoteData.SctpPort!.Value;
        if (_sctpPorts == (localPort, remotePort))
        {
            return;
        }

        if (_sctpPorts is { Remote: > 0 } || remotePort == 0)
        {
            var previous = Sctp;
            var channels = _channels.ToArray();
            Post(() => FinishCloseLinks(previous, channels, null));
            _loop.Post(() =>
            {
                _sctp?.Close();
                _links.Clear();
            });
        }

        if (_sctpPorts is not null && remotePort != 0)
        {
            Sctp = new RtcSctpTransport(_dtlsTransport);
        }

        _sctpPorts = (localPort, remotePort);
        _dtlsClient ??= isDtlsClient;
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
            if (remotePort == 0 || channel.ReadyState != RTCDataChannelState.Connecting)
            {
                continue;
            }

            if (channel.Id is null)
            {
                if (FreeId(_dtlsClient.Value) is not { } free)
                {
                    Post(() => FinishClose(channel, new RtcFailure(RtcErrorDetail.DataChannelFailure, "No data channel id is free.")));
                    continue;
                }

                channel.Id = free;
            }

            Register(channel);
        }

        var fingerprint = remoteData.Fingerprint!;
        var transport = Sctp;
        _loop.Post(() =>
        {
            _associationTransport = transport;
            _sctp = remotePort == 0 ? null : new SctpAssociation(_loop, localPort, remotePort, packet => _dtls?.Send(packet))
            {
                Established = OnSctpEstablished,
                MessageReceived = OnSctpMessage,
                IncomingStreamsReset = OnIncomingReset,
                OutgoingStreamsReset = OnOutgoingReset,
                BytesSent = OnBytesSent,
                Aborted = (cause, message) => CloseLinks(new RtcFailure(RtcErrorDetail.SctpFailure, message) { SctpCauseCode = cause }),
                ShutDown = () => CloseLinks(null),
            };
            if (_dtls is not null)
            {
                if (_dtlsState == DtlsState.Connected)
                {
                    _sctp?.Start();
                }

                return;
            }

            _dtls = new DtlsConnection(_loop, _certificate, isDtlsClient, fingerprint, packet => _ice.Send(packet))
            {
                Connected = () =>
                {
                    _dtlsState = DtlsState.Connected;
                    UpdateStates();
                    _sctp?.Start();
                },
                ApplicationData = packet => _sctp?.HandlePacket(packet),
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

    private void OnCandidateGathered(IceCandidateLine line, int generation) => Post(() =>
    {
        if (generation != _acceptedGeneration)
        {
            return;
        }

        _localCandidates.Add(line);
        var local = _pendingLocal ?? _currentLocal;
        var candidate = new RtcIceCandidate(line.ToString(), local?.DataMid ?? "0", (ushort)(local?.DataIndex ?? 0), _gatheringCredentials.UsernameFragment)
        {
            ServerUrl = line.ServerUrl,
        };
        _iceTransport.AddLocal(candidate);
        _dispatch(new RtcPeerEvent.IceCandidate(candidate));
    });

    private void OnSelectedPairChanged(IceCandidateLine local, IceCandidateLine remote) => Post(() =>
    {
        var description = _pendingLocal ?? _currentLocal;
        var mid = description?.DataMid ?? "0";
        var index = (ushort)Math.Max(0, description?.DataIndex ?? 0);
        _iceTransport.SelectedCandidatePair = new RtcIceCandidatePair(
            new RtcIceCandidate(local.ToString(), mid, index, _agentLocal.UsernameFragment) { ServerUrl = local.ServerUrl },
            new RtcIceCandidate(remote.ToString(), mid, index, _agentRemote?.UsernameFragment));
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

    private void OnGatheringComplete(int generation) => Post(() => OnScriptGatheringComplete(generation));

    private void OnScriptGatheringComplete(int generation)
    {
        if (generation != _acceptedGeneration)
        {
            return;
        }

        // WebRTC §5.6: an end-of-candidates candidate with an empty string, then
        // the gathering state change, then the legacy null candidate.
        _gatheringComplete = true;
        var local = _pendingLocal ?? _currentLocal;
        _dispatch(new RtcPeerEvent.IceCandidate(new RtcIceCandidate("", local?.DataMid ?? "0", (ushort)Math.Max(0, local?.DataIndex ?? 0), _gatheringCredentials.UsernameFragment)));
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
        var transport = _associationTransport;
        Post(() =>
        {
            if (transport is not null && Sctp == transport)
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
        var transport = _associationTransport;
        Post(() =>
        {
            // SCTP ABORT and DTLS close_notify can both report the same shutdown.
            if (Sctp == transport && transport is { State: not RTCSctpTransportState.Closed })
            {
                FinishCloseLinks(transport, _channels.ToArray(), failure);
            }
        });
    }

    // Script thread.

    private void FinishCloseLinks(RtcSctpTransport? transport, RtcDataChannel[] channels, RtcFailure? failure)
    {
        foreach (var channel in channels)
        {
            FinishClose(channel, failure);
        }

        if (transport is { State: not RTCSctpTransportState.Closed })
        {
            transport.State = RTCSctpTransportState.Closed;
            _dispatch(new RtcPeerEvent.SctpStateChanged(transport));
        }
    }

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

    /// <summary><c>restartIce()</c>: the next offer gets new ICE credentials (WebRTC §4.4.1.6).</summary>
    public void RestartIce()
    {
        _credentialsToReplace.Clear();
        foreach (var description in (ReadOnlySpan<LocalSdp?>)[_currentLocal, _pendingLocal])
        {
            if (description is not null && !_credentialsToReplace.Contains(description.Ice))
            {
                _credentialsToReplace.Add(description.Ice);
            }
        }

        UpdateNegotiationNeeded();
    }

    private static RtcIceParameters NewCredentials() => new(IceAgent.RandomIceString(16), IceAgent.RandomIceString(24));

    /// <summary>Gives the agent the credentials of an applied answer. When either side's
    /// credentials changed since the agent last had them, ICE restarts.</summary>
    private void CommitIce(LocalSdp local, RemoteSdp remote)
    {
        if (_agentRemote is null || local.DataMid is null || remote.DataSection is not { } data)
        {
            return;
        }

        var remoteIce = new RtcIceParameters(data.IceUfrag!, data.IcePassword!);
        if (local.Ice == _agentLocal && remoteIce == _agentRemote)
        {
            return;
        }

        _agentLocal = local.Ice;
        _agentRemote = remoteIce;
        _iceTransport.RemoteParameters = remoteIce;
        List<IceCandidateLine> candidates = [.. data.Candidates, .. _pendingRemoteCandidates];
        _pendingRemoteCandidates.Clear();
        var localIce = local.Ice;
        _loop.Post(() => _ice.Restart(localIce, remoteIce, candidates));
    }

    /// <summary>Discards the pending local offer. A rolled-back restart offer leaves the
    /// current credentials, their candidates and their gathering state in place.</summary>
    private void RollBackLocal()
    {
        if (_pendingLocal is { } rolledBack && _currentLocal is { } current && rolledBack.Ice != current.Ice)
        {
            _iceTransport.LocalParameters = current.Ice;
            if (rolledBack.Ice == _gatheringCredentials && _previousGathering is { } previous && previous.Credentials == current.Ice)
            {
                // Ignore what the rolled-back gathering still reports, and close its sockets.
                _acceptedGeneration = 0;
                _loop.Post(_ice.RollBackGather);
                _gatheringCredentials = previous.Credentials;
                _localCandidates.Clear();
                _localCandidates.AddRange(previous.Candidates);
                _gatheringComplete = previous.Complete;
                RestoreGatheringState(previous.Complete ? RtcIceGatheringState.Complete : RtcIceGatheringState.Gathering);
            }
        }

        _pendingLocal = null;
        Sctp = _lastStableSctp;
        _loop.Post(() => _ice.AcceptPendingLocal(null));
    }

    private void RestoreGatheringState(RtcIceGatheringState state)
    {
        if (IceGatheringState == state)
        {
            return;
        }

        IceGatheringState = state;
        _iceTransport.GatheringState = state == RtcIceGatheringState.Complete ? RTCIceGathererState.Complete : RTCIceGathererState.Gathering;
        Post(() =>
        {
            _dispatch(new RtcPeerEvent.IceTransportGatheringStateChanged(_iceTransport));
            _dispatch(new RtcPeerEvent.IceGatheringStateChanged());
        });
    }

    /// <summary>The steps of setting an answer that make the signaling state stable.</summary>
    private void CompleteNegotiation()
    {
        _lastOffer = null;
        _lastAnswer = null;
        SetSignalingState(RtcSignalingState.Stable);
        if (_credentialsToReplace.Count > 0 && _currentLocal is { } current && !_credentialsToReplace.Contains(current.Ice))
        {
            _credentialsToReplace.Clear();
        }

        _negotiationNeeded = false;
        UpdateNegotiationNeeded();
    }

    /// <summary>WebRTC §4.7.3 "update the negotiation-needed flag". Operations run as
    /// separate tasks here, so the queued task sees an empty operations chain.</summary>
    private void UpdateNegotiationNeeded() => Post(() =>
    {
        if (SignalingState != RtcSignalingState.Stable)
        {
            return;
        }

        if (_credentialsToReplace.Count == 0 && !(_createdChannel && _currentLocal?.DataMid is null))
        {
            _negotiationNeeded = false;
            return;
        }

        if (_negotiationNeeded)
        {
            return;
        }

        _negotiationNeeded = true;
        _dispatch(new RtcPeerEvent.NegotiationNeeded());
    });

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
        SessionDescriptionWriter.Write(_sessionId, description.Version, description.Sections, description.Ice.UsernameFragment, description.Ice.Password,
            _certificate.Sha256Fingerprint, description.Setup, description.SctpPort, _gatheringStarted && description.Ice == _gatheringCredentials ? _localCandidates : [],
            _gatheringComplete && description.Ice == _gatheringCredentials);

    // Applications often round-trip SDP through JSON or text areas, which can
    // change line endings; compare the lines themselves.
    private static string Normalize(string sdp) => sdp.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');

    private static RtcError Closed() => new("InvalidStateError", "The RTCPeerConnection is closed.");

    private sealed record LocalSdp(RTCSdpType Type, ulong Version, List<SessionDescriptionWriter.Section> Sections, string Setup, RtcIceParameters Ice, ushort SctpPort)
    {
        public string? DataMid => Sections.Find(static s => s.Rejected is null)?.Mid;

        public int DataIndex => Sections.FindIndex(static s => s.Rejected is null);
    }

    private sealed record GatheringResult(RtcIceParameters Credentials, List<IceCandidateLine> Candidates, bool Complete);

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
