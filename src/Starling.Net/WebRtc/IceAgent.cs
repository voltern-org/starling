// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Starling.Net.WebRtc;

/// <summary>The states of RFC 8445 checking as <c>RTCIceTransportState</c> reports them.</summary>
internal enum IceState
{
    Unknown = 0,
    New = 1,
    Checking = 2,
    Connected = 3,
    Disconnected = 4,
    Failed = 5,
    Closed = 6,
}

/// <summary>A STUN server from <c>RTCConfiguration.iceServers</c>.</summary>
/// <summary>A STUN server from <c>RTCConfiguration.iceServers</c> and the URL it was configured with.</summary>
public sealed record StunServer(string Host, int Port, string Url);

/// <summary>
/// A full ICE agent (RFC 8445) for one UDP component. It gathers host and
/// server-reflexive candidates, checks candidate pairs with STUN, nominates
/// one pair and keeps consent (RFC 7675). Every member runs on the
/// <see cref="TransportLoop"/>.
/// </summary>
internal sealed class IceAgent
{
    private const int MaxCheckAttempts = 7;
    private const int MaxEarlyChecks = 32;
    private static readonly TimeSpan PacingInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ConsentInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DisconnectedAfter = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan FailedAfter = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan GatherTimeout = TimeSpan.FromSeconds(3);

    private readonly TransportLoop _loop;
    private readonly List<LocalSocket> _sockets = [];

    // Sockets of earlier ICE generations. They carry the selected pair until a restart selects a new one.
    private readonly List<LocalSocket> _retired = [];
    private readonly List<(IceCandidateLine Line, IceCandidateLine Signaled)> _remoteCandidates = [];
    private readonly List<CandidatePair> _pairs = [];
    private readonly List<IceCandidateLine> _localLines = [];

    // Guards additions to the pair and candidate lists, which the script thread reads for stats.
    private readonly Lock _statsLock = new();
    private int _selectedChanges;
    private readonly Queue<CandidatePair> _triggered = new();
    private readonly Dictionary<string, PendingServerRequest> _serverRequests = new(StringComparer.Ordinal);

    // TURN allocations of the current gathering that the server has not granted yet.
    private readonly List<(TurnAllocation Allocation, Socket Socket)> _allocating = [];
    private readonly ulong _tieBreaker = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));
    private ITimer? _pacer;
    private ITimer? _gatherTimer;
    private string? _remoteUfrag;
    private string? _remotePassword;
    private CandidatePair? _selected;

    // The selected pair in RFC 8445 terms: the nominated pair that _selected became. Data can flow on a
    // valid pair before nomination, but only a nominated pair is reported as selected.
    private CandidatePair? _reported;

    // ICE restart (RFC 8445 §9): data stays on _selected until the new checklist nominates a pair.
    private bool _restarting;
    private CandidatePair? _restartNominee;
    private RtcIceParameters? _pendingLocal;
    private RtcIceParameters? _previousLocal;
    private bool _newGenerationValid;
    private readonly List<EarlyCheck> _earlyChecks = [];
    private int _gatherGeneration;
    private long _checkingSince;
    private long _lastReceived;
    private bool _gatheringDone;
    private IceState _state = IceState.New;

    public IceAgent(TransportLoop loop, bool controlling)
    {
        _loop = loop;
        Controlling = controlling;
        LocalUfrag = RandomIceString(16);
        LocalPassword = RandomIceString(24);
    }

    /// <summary>The credentials of the current ICE generation.</summary>
    public string LocalUfrag { get; private set; }

    public string LocalPassword { get; private set; }

    public bool Controlling { get; private set; }

    public IceState State => _state;

    /// <summary>A candidate of the gathering started by the numbered <see cref="Gather"/> call.</summary>
    public Action<IceCandidateLine, int>? CandidateGathered { get; set; }

    /// <summary>The numbered <see cref="Gather"/> call finished.</summary>
    public Action<int>? GatheringComplete { get; set; }

    public Action<IceState>? StateChanged { get; set; }

    /// <summary>A role conflict (RFC 8445 §7.3.1.1) switched the role: true for controlling.</summary>
    public Action<bool>? RoleChanged { get; set; }

    /// <summary>A nominated pair was selected: its local candidate and the remote candidate as signaled.</summary>
    public Action<IceCandidateLine, IceCandidateLine>? SelectedPairChanged { get; set; }

    /// <summary>Receives each datagram from the selected remote that is not STUN.</summary>
    public Action<byte[]>? PacketReceived { get; set; }

    /// <summary>The local and remote candidates of the selected pair.</summary>
    public (IceCandidateLine Local, IPEndPoint Remote)? SelectedPair => _selected is { } pair ? (pair.Local.Candidate, pair.Remote) : null;

    public void SetRole(bool controlling) => Controlling = controlling;

    /// <summary>WebRTC "administratively prohibited" for every candidate: the
    /// agent gathers nothing, opens no socket and connects to no remote. To
    /// the page it looks as if no address answered.</summary>
    public bool AllProhibited { get; private set; }

    public void ProhibitAll()
    {
        AllProhibited = true;
        ReleaseSockets();
        lock (_statsLock)
        {
            _pairs.Clear();
            _remoteCandidates.Clear();
        }

        _triggered.Clear();
    }

    /// <summary>Opens one socket per usable local address and reports the host
    /// candidates, then asks each STUN server for a reflexive address. A later
    /// call, for an ICE restart, opens new sockets, as libwebrtc does: a check on
    /// a new address cannot be mistaken for one of the previous generation. Each TURN
    /// server gets an allocation, whose relayed address becomes a relay candidate. With
    /// <paramref name="relayOnly"/>, the agent gathers relay candidates only.</summary>
    public void Gather(IReadOnlyList<StunServer> stunServers, IReadOnlyList<TurnServer> turnServers, bool relayOnly)
    {
        _gatherGeneration++;
        _gatheringDone = false;
        _gatherTimer?.Dispose();
        _serverRequests.Clear();
        DropAllocating();
        if (AllProhibited)
        {
            FinishGathering();
            return;
        }

        // Restart pairs the new sockets once the new remote credentials arrive.
        var restart = _sockets.Count > 0;
        _retired.AddRange(_sockets);
        _sockets.Clear();
        var addresses = relayOnly ? [] : LocalAddresses();
        foreach (var address in addresses)
        {
            Socket socket;
            try
            {
                socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                socket.Bind(new IPEndPoint(address, 0));
            }
            catch (SocketException)
            {
                continue;
            }

            var bound = (IPEndPoint)socket.LocalEndPoint!;
            var index = _sockets.Count;
            var candidate = new IceCandidateLine
            {
                Foundation = (index + 1).ToString(CultureInfo.InvariantCulture),
                Component = 1,
                Protocol = "udp",
                Priority = CandidatePriority(126, 65535 - index),
                Address = bound.Address.ToString(),
                Port = bound.Port,
                Kind = IceCandidateKind.Host,
            };
            var local = new LocalSocket(socket, candidate, null);
            _sockets.Add(local);
            _ = ReceiveAsync(socket, (from, packet) => HandlePacket(local, from, packet));
            ReportGathered(candidate);
            if (!restart)
            {
                foreach (var (remote, signaled) in _remoteCandidates)
                {
                    AddPair(local, remote, signaled);
                }
            }
        }

        QueryServers(relayOnly ? [] : stunServers, turnServers, restart);
    }

    /// <summary>Closes the sockets of a rolled-back restart offer and returns to the previous ones.</summary>
    public void RollBackGather()
    {
        if (_retired.Count == 0)
        {
            return;
        }

        DropAllocating();
        var abandoned = _sockets.ToArray();
        _sockets.Clear();
        _sockets.AddRange(_retired);
        _retired.Clear();
        lock (_statsLock)
        {
            _pairs.RemoveAll(pair => Array.IndexOf(abandoned, pair.Local) >= 0);
        }

        foreach (var local in abandoned)
        {
            local.Close();
        }
    }

    private void DropAllocating()
    {
        foreach (var (allocation, socket) in _allocating)
        {
            allocation.Close();
            socket.Dispose();
        }

        _allocating.Clear();
    }

    /// <summary>Closes the retired sockets that the selected pair does not use.</summary>
    private void CloseRetired()
    {
        for (var i = _retired.Count - 1; i >= 0; i--)
        {
            if (_retired[i] != _selected?.Local)
            {
                _retired[i].Close();
                _retired.RemoveAt(i);
            }
        }
    }

    private void QueryServers(IReadOnlyList<StunServer> stunServers, IReadOnlyList<TurnServer> turnServers, bool restart)
    {
        var queried = 0;
        foreach (var server in turnServers)
        {
            if (!Fetch.BadPorts.Contains(server.Port))
            {
                queried++;
                _ = AllocateAsync(server, _gatherGeneration, restart);
            }
        }

        foreach (var server in stunServers)
        {
            if (!Fetch.BadPorts.Contains(server.Port))
            {
                queried++;
                _ = QueryServerAsync(server);
            }
        }

        if (queried == 0)
        {
            FinishGathering();
        }
        else
        {
            _gatherTimer = _loop.Schedule(GatherTimeout, FinishGathering);
        }
    }

    public void SetRemoteCredentials(string ufrag, string password)
    {
        _remoteUfrag = ufrag;
        _remotePassword = password;
        StartChecks();
    }

    /// <summary>Answers checks for <paramref name="local"/>, the credentials of a
    /// local restart offer, before the answer arrives. Null forgets them, after a rollback.</summary>
    public void AcceptPendingLocal(RtcIceParameters? local)
    {
        _pendingLocal = local;
        _earlyChecks.Clear();
    }

    /// <summary>Restarts ICE (RFC 8445 §9) with new credentials for one or both
    /// sides. Datagrams and consent with the old credentials stay on the selected
    /// pair until the new checklist nominates a pair. A failed agent starts checking again.</summary>
    public void Restart(RtcIceParameters local, RtcIceParameters remote, IReadOnlyList<IceCandidateLine> candidates)
    {
        if (_state is IceState.Closed || AllProhibited)
        {
            return;
        }

        if (!string.Equals(local.UsernameFragment, LocalUfrag, StringComparison.Ordinal))
        {
            _previousLocal = new RtcIceParameters(LocalUfrag, LocalPassword);
        }

        List<EarlyCheck> early = local == _pendingLocal ? [.. _earlyChecks] : [];
        _earlyChecks.Clear();
        LocalUfrag = local.UsernameFragment;
        LocalPassword = local.Password;
        _pendingLocal = null;
        _remoteUfrag = remote.UsernameFragment;
        _remotePassword = remote.Password;
        _triggered.Clear();
        _restartNominee = null;
        if (_state == IceState.Failed)
        {
            _selected = null;
        }

        _restarting = _selected is not null;
        _newGenerationValid = false;
        if (!_restarting)
        {
            CloseRetired();
        }

        lock (_statsLock)
        {
            _pairs.Clear();
            _remoteCandidates.Clear();
            if (_selected is { } kept)
            {
                _remoteCandidates.Add((kept.RemoteCandidate, kept.RemoteCandidate));
            }
        }

        _checkingSince = _loop.Time.GetTimestamp();
        if (_selected is null)
        {
            SetState(IceState.Checking);
        }

        foreach (var candidate in candidates)
        {
            AddRemoteCandidate(candidate);
        }

        foreach (var check in early)
        {
            RecordCheck(check.Local, check.From, check.Priority, check.UseCandidate);
        }

        StartChecks();
    }

    public void AddRemoteCandidate(IceCandidateLine candidate) => AddRemoteCandidate(candidate, candidate);

    /// <summary>Pairs <paramref name="candidate"/>, whose address is an IP address, and reports
    /// <paramref name="signaled"/>, such as the mDNS name it was resolved from, as the remote of a selected pair.</summary>
    private void AddRemoteCandidate(IceCandidateLine candidate, IceCandidateLine signaled)
    {
        if (AllProhibited || !string.Equals(candidate.Protocol, "udp", StringComparison.Ordinal) || candidate.Component != 1
            || Fetch.BadPorts.Contains(candidate.Port))
        {
            return;
        }

        if (!IPAddress.TryParse(candidate.Address, out _))
        {
            _ = ResolveAsync(candidate);
            return;
        }

        lock (_statsLock)
        {
            _remoteCandidates.Add((candidate, signaled));
        }

        foreach (var local in _sockets)
        {
            AddPair(local, candidate, signaled);
        }

        StartChecks();
    }

    /// <summary>Sends a datagram on the selected pair. Returns false before a pair is selected.</summary>
    public bool Send(ReadOnlySpan<byte> packet)
    {
        if (_selected is not { } pair || _state is IceState.Closed or IceState.Failed)
        {
            return false;
        }

        try
        {
            if (pair.Local.Relay is { } relay)
            {
                relay.Send(pair.Remote, packet.ToArray());
            }
            else
            {
                pair.Local.Socket.SendTo(packet, SocketFlags.None, pair.Remote);
            }

            pair.PacketsSent++;
            pair.BytesSent += packet.Length;
        }
        catch (SocketException)
        {
        }

        return true;
    }

    public void Close()
    {
        // Releases the TURN allocations on the server before their sockets close.
        foreach (var local in (LocalSocket[])[.. _sockets, .. _retired])
        {
            local.Relay?.Close();
        }

        DropAllocating();
        ReleaseSockets();
        SetState(IceState.Closed);
    }

    /// <summary>Stops the timers and closes the sockets. Safe from any thread, for page teardown.</summary>
    public void ReleaseSockets()
    {
        _pacer?.Dispose();
        _gatherTimer?.Dispose();
        foreach (var local in (LocalSocket[])[.. _sockets, .. _retired])
        {
            local.Socket.Dispose();
        }
    }

    private void StartChecks()
    {
        if (_remotePassword is null || _pacer is not null || _state is IceState.Closed)
        {
            return;
        }

        _checkingSince = _loop.Time.GetTimestamp();
        if (_selected is null)
        {
            SetState(IceState.Checking);
        }

        _pacer = _loop.Time.CreateTimer(_ => _loop.Post(Tick), null, PacingInterval, PacingInterval);
    }

    private void Tick()
    {
        if (_state is IceState.Closed or IceState.Failed)
        {
            return;
        }

        var now = _loop.Time.GetTimestamp();
        if (_selected is null)
        {
            if (_loop.Time.GetElapsedTime(_checkingSince, now) > FailedAfter)
            {
                SetState(IceState.Failed);
                return;
            }

            SendNextCheck(now);
            return;
        }

        var silent = _loop.Time.GetElapsedTime(_lastReceived, now);
        // A restart that finds no new pair leaves the old one in use while it keeps consent.
        if (silent > FailedAfter)
        {
            SetState(IceState.Failed);
            return;
        }

        SetState(silent > DisconnectedAfter ? IceState.Disconnected : IceState.Connected);
        if (_restarting)
        {
            // The remote no longer accepts the old credentials, so the new checklist replaces consent checks.
            if (!SendNextCheck(now))
            {
                RecheckSucceeded(now);
            }

            return;
        }

        if (_loop.Time.GetElapsedTime(_selected.LastSent, now) > ConsentInterval
            || (Controlling && !_selected.Nominated && _loop.Time.GetElapsedTime(_selected.LastSent, now) > CheckTimeout))
        {
            SendCheck(_selected, now, nominate: Controlling && !_selected.Nominated);
        }

        // Answer the remote's checks on other pairs too, so its nomination can finish.
        if (_triggered.TryDequeue(out var triggered) && triggered != _selected)
        {
            SendCheck(triggered, now, nominate: false);
        }
    }

    /// <summary>Sends one check from the checklist. False when no pair needs one.</summary>
    private bool SendNextCheck(long now)
    {
        if (_triggered.TryDequeue(out var triggered))
        {
            SendCheck(triggered, now, nominate: false);
            return true;
        }

        CandidatePair? next = null;
        foreach (var pair in _pairs)
        {
            if (pair.State == PairState.Waiting && (next is null || PairPriority(pair) > PairPriority(next)))
            {
                next = pair;
            }
        }

        if (next is not null)
        {
            SendCheck(next, now, nominate: false);
            return true;
        }

        foreach (var pair in _pairs)
        {
            if (pair.State == PairState.InProgress && _loop.Time.GetElapsedTime(pair.LastSent, now) > CheckTimeout)
            {
                if (pair.Attempts >= MaxCheckAttempts)
                {
                    pair.State = PairState.Failed;
                    continue;
                }

                SendCheck(pair, now, nominate: pair.NominationSent);
                return true;
            }
        }

        return false;
    }

    /// <summary>During a restart, repeats the nomination, or a check on the best valid pair, until a
    /// pair is selected. A remote that got the first check before it had this side's credentials
    /// answered it but sent no triggered check, so it needs another one to nominate.</summary>
    private void RecheckSucceeded(long now)
    {
        var pair = _restartNominee;
        if (pair is null)
        {
            foreach (var candidate in _pairs)
            {
                if (candidate.State == PairState.Succeeded && (pair is null || PairPriority(candidate) > PairPriority(pair)))
                {
                    pair = candidate;
                }
            }
        }

        if (pair is not null && _loop.Time.GetElapsedTime(pair.LastSent, now) > CheckTimeout)
        {
            SendCheck(pair, now, nominate: Controlling && pair == _restartNominee);
        }
    }

    private void SendCheck(CandidatePair pair, long now, bool nominate)
    {
        if (_remoteUfrag is null || _remotePassword is null)
        {
            return;
        }

        pair.TransactionId = StunMessage.NewTransactionId();
        pair.RequestsSent++;
        pair.NominationSent = nominate;
        pair.Attempts++;
        pair.LastSent = now;
        if (pair.State == PairState.Waiting)
        {
            pair.State = PairState.InProgress;
        }

        var request = new StunMessage
        {
            Class = StunClass.Request,
            TransactionId = pair.TransactionId,
            UserName = _remoteUfrag + ":" + LocalUfrag,
            Priority = CandidatePriority(110, 65535 - _sockets.IndexOf(pair.Local)),
            UseCandidate = nominate,
            IceControlling = Controlling ? _tieBreaker : null,
            IceControlled = Controlling ? null : _tieBreaker,
        };
        SendRaw(pair.Local, pair.Remote, request.Encode(StunMessage.ShortTermKey(_remotePassword)));
    }

    private static void SendRaw(LocalSocket local, IPEndPoint remote, byte[] packet)
    {
        if (local.Relay is { } relay)
        {
            relay.Send(remote, packet);
            return;
        }

        try
        {
            local.Socket.SendTo(packet, SocketFlags.None, remote);
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Receives datagrams on <paramref name="socket"/> and runs <paramref name="handle"/> on the loop for each.</summary>
    private async Task ReceiveAsync(Socket socket, Action<IPEndPoint, byte[]> handle)
    {
        var buffer = new byte[65536];
        var any = socket.AddressFamily == AddressFamily.InterNetwork ? new IPEndPoint(IPAddress.Any, 0) : new IPEndPoint(IPAddress.IPv6Any, 0);
        while (!_loop.Stopping.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _loop.Stopping).ConfigureAwait(false);
            }
            catch (SocketException error) when (error.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
            {
                continue;
            }
            catch (Exception error) when (error is SocketException or ObjectDisposedException or OperationCanceledException)
            {
                return;
            }

            var packet = buffer.AsSpan(0, result.ReceivedBytes).ToArray();
            var from = (IPEndPoint)result.RemoteEndPoint;
            _loop.Post(() => handle(from, packet));
        }
    }

    private void HandlePacket(LocalSocket local, IPEndPoint from, byte[] packet)
    {
        if (_state is IceState.Closed)
        {
            return;
        }

        if (!StunMessage.IsStun(packet))
        {
            // The remote can start DTLS as soon as its own check succeeds, before
            // this side sees a response, so a pair that passed the remote's
            // authenticated check also carries data.
            var source = _selected is { } selected && selected.Local == local && selected.Remote.Equals(from) ? selected : FindPair(local, from);
            if (source is null || (source != _selected && source.State != PairState.Succeeded && !source.RemoteChecked))
            {
                return;
            }

            if (_selected is null)
            {
                Select(source);
            }

            _lastReceived = _loop.Time.GetTimestamp();
            source.PacketsReceived++;
            source.BytesReceived += packet.Length;
            PacketReceived?.Invoke(packet);

            return;
        }

        if (StunMessage.Parse(packet) is not { } message)
        {
            return;
        }

        switch (message.Class)
        {
            case StunClass.Request:
                HandleRequest(local, from, message);
                break;
            case StunClass.SuccessResponse or StunClass.ErrorResponse:
                HandleResponse(local, from, message);
                break;
        }
    }

    private void HandleRequest(LocalSocket local, IPEndPoint from, StunMessage request)
    {
        if (Fetch.BadPorts.Contains(from.Port))
        {
            return;
        }

        if (request.UserName is not { } userName)
        {
            return;
        }

        if (!Matches(userName, request, LocalUfrag, LocalPassword))
        {
            HandleOtherGeneration(local, from, request, userName);
            return;
        }

        // RFC 8445 section 7.3.1.1: resolve a role conflict by tie-breaker.
        if (Controlling && request.IceControlling is { } theirs)
        {
            if (_tieBreaker >= theirs)
            {
                SendRaw(local, from, new StunMessage { Class = StunClass.ErrorResponse, TransactionId = request.TransactionId, ErrorCode = 487 }.Encode(StunMessage.ShortTermKey(LocalPassword)));
                return;
            }

            SwitchRole(controlling: false);
        }
        else if (!Controlling && request.IceControlled is { } theirsControlled)
        {
            if (_tieBreaker >= theirsControlled)
            {
                SwitchRole(controlling: true);
            }
            else
            {
                SendRaw(local, from, new StunMessage { Class = StunClass.ErrorResponse, TransactionId = request.TransactionId, ErrorCode = 487 }.Encode(StunMessage.ShortTermKey(LocalPassword)));
                return;
            }
        }

        var response = new StunMessage { Class = StunClass.SuccessResponse, TransactionId = request.TransactionId, MappedEndPoint = from };
        SendRaw(local, from, response.Encode(StunMessage.ShortTermKey(LocalPassword)));
        _lastReceived = _loop.Time.GetTimestamp();
        RecordCheck(local, from, request.Priority ?? 0, request.UseCandidate);
    }

    /// <summary>A check with the credentials of the previous generation keeps consent on the old
    /// selected pair only; answering it on another path would validate a pair the new generation
    /// never checked. A check with the credentials of a pending restart offer gets an answer and,
    /// as RFC 8445 §7.3.1.4 asks before the remote credentials are known, waits for the answer.</summary>
    private void HandleOtherGeneration(LocalSocket local, IPEndPoint from, StunMessage request, string userName)
    {
        RtcIceParameters? other = null;
        if (_previousLocal is { } previous && Matches(userName, request, previous.UsernameFragment, previous.Password)
            && _selected is { } kept && kept.Local == local && kept.Remote.Equals(from) && !_newGenerationValid)
        {
            other = previous;
        }
        else if (_pendingLocal is { } pending && Matches(userName, request, pending.UsernameFragment, pending.Password))
        {
            other = pending;
            if (_earlyChecks.Count < MaxEarlyChecks)
            {
                _earlyChecks.Add(new EarlyCheck(local, from, request.Priority ?? 0, request.UseCandidate));
            }
        }

        if (other is null)
        {
            // RFC 8489 §9.2.4: a username that is not currently valid gets 401 without MESSAGE-INTEGRITY.
            SendRaw(local, from, new StunMessage { Class = StunClass.ErrorResponse, TransactionId = request.TransactionId, ErrorCode = 401 }.Encode(null));
            return;
        }

        SendRaw(local, from, new StunMessage { Class = StunClass.SuccessResponse, TransactionId = request.TransactionId, MappedEndPoint = from }.Encode(StunMessage.ShortTermKey(other.Password)));
        _lastReceived = _loop.Time.GetTimestamp();
    }

    private void RecordCheck(LocalSocket local, IPEndPoint from, uint priority, bool useCandidate)
    {
        var pair = FindPair(local, from);
        if (pair is null)
        {
            var peerReflexive = new IceCandidateLine
            {
                Foundation = "prflx",
                Component = 1,
                Protocol = "udp",
                Priority = priority,
                Address = from.Address.ToString(),
                Port = from.Port,
                Kind = IceCandidateKind.PeerReflexive,
            };
            lock (_statsLock)
            {
                _remoteCandidates.Add((peerReflexive, peerReflexive));
            }

            pair = AddPair(local, peerReflexive, peerReflexive);
        }

        if (pair is null)
        {
            return;
        }

        pair.RemoteChecked = true;
        pair.RequestsReceived++;
        pair.ResponsesSent++;
        if (useCandidate && !Controlling)
        {
            pair.Nominated = true;
            if (pair.State == PairState.Succeeded)
            {
                Select(pair);
            }
        }

        if (pair.State != PairState.Succeeded && _remotePassword is not null)
        {
            _triggered.Enqueue(pair);
        }
    }

    private void HandleResponse(LocalSocket local, IPEndPoint from, StunMessage response)
    {
        var key = Convert.ToHexString(response.TransactionId);
        if (_serverRequests.Remove(key, out var server))
        {
            HandleServerResponse(server, response);
            return;
        }

        CandidatePair? pair = null;
        foreach (var candidate in _pairs)
        {
            if (candidate.TransactionId is { } id && id.AsSpan().SequenceEqual(response.TransactionId))
            {
                pair = candidate;
                break;
            }
        }

        if (pair is null || pair.Local != local || !pair.Remote.Equals(from) || _remotePassword is null || !response.HasValidIntegrity(StunMessage.ShortTermKey(_remotePassword)))
        {
            return;
        }

        pair.TransactionId = null;
        if (response.Class == StunClass.ErrorResponse)
        {
            if (pair == _restartNominee)
            {
                _restartNominee = null;
            }

            if (response.ErrorCode == 487)
            {
                SwitchRole(!Controlling);
                pair.State = PairState.Waiting;
                pair.Attempts = 0;
                return;
            }

            pair.State = PairState.Failed;
            return;
        }

        _lastReceived = _loop.Time.GetTimestamp();
        var roundTrip = _loop.Time.GetElapsedTime(pair.LastSent).TotalSeconds;
        pair.ResponsesReceived++;
        pair.TotalRoundTripTime += roundTrip;
        pair.CurrentRoundTripTime = roundTrip;
        pair.State = PairState.Succeeded;
        _newGenerationValid |= _restarting;
        if (Controlling)
        {
            if (pair.NominationSent)
            {
                pair.Nominated = true;
                Select(pair);
            }
            else if (_selected is null || (pair == _selected && !pair.Nominated))
            {
                // Regular nomination (RFC 8445 §8.1.1): repeat the check on the first valid pair with
                // USE-CANDIDATE. The pair may already carry data, selected when the remote's DTLS
                // arrived before this check's response.
                Select(pair);
                SendCheck(pair, _loop.Time.GetTimestamp(), nominate: true);
            }
            else if (_restarting && _restartNominee is null)
            {
                _restartNominee = pair;
                SendCheck(pair, _loop.Time.GetTimestamp(), nominate: true);
            }
        }
        else if (pair.Nominated || _selected is null)
        {
            Select(pair);
        }
    }

    private static bool Matches(string userName, StunMessage request, string ufrag, string password) =>
        userName.Length > ufrag.Length && userName[ufrag.Length] == ':' && userName.StartsWith(ufrag, StringComparison.Ordinal) && request.HasValidIntegrity(StunMessage.ShortTermKey(password));

    private void Select(CandidatePair pair)
    {
        var finishedRestart = _restarting;
        if (_restarting)
        {
            _restarting = false;
            _restartNominee = null;
            _previousLocal = null;
        }

        _selected = pair;
        if (pair.Nominated && _reported != pair)
        {
            _reported = pair;
            _selectedChanges++;
            SelectedPairChanged?.Invoke(pair.Local.Candidate, pair.RemoteCandidate);
        }

        if (finishedRestart)
        {
            CloseRetired();
        }

        SetState(IceState.Connected);
    }

    private void ReportGathered(IceCandidateLine candidate)
    {
        lock (_statsLock)
        {
            if (!_localLines.Contains(candidate))
            {
                _localLines.Add(candidate);
            }
        }

        CandidateGathered?.Invoke(candidate, _gatherGeneration);
    }

    /// <summary>The candidates, pairs and counters for <c>getStats()</c>. Safe from any thread,
    /// also after the agent closed; the counters may be one datagram behind the loop.</summary>
    public IceSnapshot Snapshot()
    {
        lock (_statsLock)
        {
            var remote = new List<IceCandidateLine>(_remoteCandidates.Count);
            foreach (var (_, signaled) in _remoteCandidates)
            {
                if (!remote.Contains(signaled))
                {
                    remote.Add(signaled);
                }
            }

            var pairs = new List<IcePairSnapshot>(_pairs.Count + 1);
            List<CandidatePair> all = _reported is { } reported && !_pairs.Contains(reported) ? [.. _pairs, reported] : _pairs;
            foreach (var pair in all)
            {
                pairs.Add(new IcePairSnapshot
                {
                    Local = pair.Local.Candidate,
                    Remote = pair.RemoteCandidate,
                    State = pair.State switch
                    {
                        PairState.InProgress => "in-progress",
                        PairState.Succeeded => "succeeded",
                        PairState.Failed => "failed",
                        _ => "waiting",
                    },
                    Nominated = pair.Nominated,
                    Selected = pair == _reported,
                    PacketsSent = pair.PacketsSent,
                    PacketsReceived = pair.PacketsReceived,
                    BytesSent = pair.BytesSent,
                    BytesReceived = pair.BytesReceived,
                    RequestsSent = pair.RequestsSent,
                    RequestsReceived = pair.RequestsReceived,
                    ResponsesSent = pair.ResponsesSent,
                    ResponsesReceived = pair.ResponsesReceived,
                    TotalRoundTripTime = pair.TotalRoundTripTime,
                    CurrentRoundTripTime = pair.CurrentRoundTripTime,
                });
            }

            return new IceSnapshot([.. _localLines], remote, pairs, _selectedChanges);
        }
    }

    private void SwitchRole(bool controlling)
    {
        Controlling = controlling;
        RoleChanged?.Invoke(controlling);
    }

    private void SetState(IceState state)
    {
        if (_state == state || _state == IceState.Closed)
        {
            return;
        }

        _state = state;
        StateChanged?.Invoke(state);
    }

    private CandidatePair? FindPair(LocalSocket local, IPEndPoint remote)
    {
        foreach (var pair in _pairs)
        {
            if (pair.Local == local && pair.Remote.Equals(remote))
            {
                return pair;
            }
        }

        return null;
    }

    private CandidatePair? AddPair(LocalSocket local, IceCandidateLine remote, IceCandidateLine signaled)
    {
        if (!IPAddress.TryParse(remote.Address, out var address) || address.AddressFamily != local.Socket.AddressFamily)
        {
            return null;
        }

        var endPoint = new IPEndPoint(address, remote.Port);
        if (FindPair(local, endPoint) is { } existing)
        {
            return existing;
        }

        var pair = new CandidatePair(local, endPoint, remote.Priority, signaled);
        lock (_statsLock)
        {
            _pairs.Add(pair);
        }

        return pair;
    }

    private ulong PairPriority(CandidatePair pair)
    {
        ulong local = pair.Local.Candidate.Priority;
        ulong remote = pair.RemotePriority;
        var g = Controlling ? local : remote;
        var d = Controlling ? remote : local;
        return (Math.Min(g, d) << 32) + 2 * Math.Max(g, d) + (g > d ? 1UL : 0UL);
    }

    private async Task ResolveAsync(IceCandidateLine candidate)
    {
        IPAddress[] addresses;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_loop.Stopping);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            addresses = await Dns.GetHostAddressesAsync(candidate.Address, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is SocketException or OperationCanceledException or ArgumentException)
        {
            return;
        }

        foreach (var address in addresses)
        {
            var resolved = candidate with { Address = address.ToString() };
            _loop.Post(() => AddRemoteCandidate(resolved, candidate));
        }
    }

    private async Task QueryServerAsync(StunServer server)
    {
        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(server.Host, _loop.Stopping).ConfigureAwait(false);
        }
        catch (Exception error) when (error is SocketException or OperationCanceledException or ArgumentException)
        {
            return;
        }

        _loop.Post(() =>
        {
            foreach (var local in _sockets)
            {
                foreach (var address in addresses)
                {
                    if (address.AddressFamily != local.Socket.AddressFamily || IPAddress.IsLoopback(local.Bound.Address))
                    {
                        continue;
                    }

                    var request = new StunMessage { Class = StunClass.Request, TransactionId = StunMessage.NewTransactionId() };
                    _serverRequests[Convert.ToHexString(request.TransactionId)] = new PendingServerRequest(local, server.Url);
                    SendRaw(local, new IPEndPoint(address, server.Port), request.Encode(null));
                    break;
                }
            }
        });
    }

    private void HandleServerResponse(PendingServerRequest request, StunMessage response)
    {
        if (response.Class == StunClass.SuccessResponse && response.MappedEndPoint is { } mapped && !mapped.Equals(request.Local.Bound) && !_gatheringDone)
        {
            var local = request.Local;
            var candidate = new IceCandidateLine
            {
                Foundation = "s" + local.Candidate.Foundation,
                Component = 1,
                Protocol = "udp",
                Priority = CandidatePriority(100, 65535 - _sockets.IndexOf(local)),
                Address = mapped.Address.ToString(),
                Port = mapped.Port,
                Kind = IceCandidateKind.ServerReflexive,
                RelatedAddress = local.Candidate.Address,
                RelatedPort = local.Candidate.Port,
                ServerUrl = request.ServerUrl,
            };
            ReportGathered(candidate);
        }

        FinishWhenIdle();
    }

    private void FinishWhenIdle()
    {
        if (_serverRequests.Count == 0 && _allocating.Count == 0)
        {
            FinishGathering();
        }
    }

    /// <summary>Opens a socket for <paramref name="server"/> and allocates a relayed address. A
    /// granted allocation becomes a local candidate of the gathering numbered <paramref name="generation"/>.</summary>
    private async Task AllocateAsync(TurnServer server, int generation, bool restart)
    {
        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(server.Host, _loop.Stopping).ConfigureAwait(false);
        }
        catch (Exception error) when (error is SocketException or OperationCanceledException or ArgumentException)
        {
            return;
        }

        _loop.Post(() =>
        {
            if (generation != _gatherGeneration || _gatheringDone || addresses.Length == 0 || _state is IceState.Closed)
            {
                return;
            }

            var address = addresses[0];
            Socket socket;
            try
            {
                socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                socket.Bind(new IPEndPoint(address.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0));
            }
            catch (SocketException)
            {
                return;
            }

            var allocation = new TurnAllocation(_loop, socket, new IPEndPoint(address, server.Port), server);
            LocalSocket? relayLocal = null;
            allocation.Allocated = (relayed, mapped) =>
            {
                _allocating.RemoveAll(entry => entry.Allocation == allocation);
                var index = _sockets.Count;
                var candidate = new IceCandidateLine
                {
                    Foundation = "r" + (index + 1).ToString(CultureInfo.InvariantCulture),
                    Component = 1,
                    Protocol = "udp",
                    Priority = CandidatePriority(0, 65535 - index),
                    Address = relayed.Address.ToString(),
                    Port = relayed.Port,
                    Kind = IceCandidateKind.Relay,
                    RelatedAddress = mapped.Address.ToString(),
                    RelatedPort = mapped.Port,
                    ServerUrl = server.Url,
                };
                relayLocal = new LocalSocket(socket, candidate, allocation);
                _sockets.Add(relayLocal);
                ReportGathered(candidate);
                if (!restart)
                {
                    foreach (var (remote, signaled) in _remoteCandidates.ToArray())
                    {
                        AddPair(relayLocal, remote, signaled);
                    }

                    StartChecks();
                }

                FinishWhenIdle();
            };
            allocation.Failed = () =>
            {
                if (_allocating.RemoveAll(entry => entry.Allocation == allocation) > 0)
                {
                    socket.Dispose();
                    FinishWhenIdle();
                }
            };
            _allocating.Add((allocation, socket));
            _ = ReceiveAsync(socket, (from, packet) =>
            {
                if (!from.Equals(allocation.ServerEndPoint) || allocation.Receive(packet) is not { } relayed)
                {
                    return;
                }

                if (relayLocal is not null)
                {
                    HandlePacket(relayLocal, relayed.Peer, relayed.Packet);
                }
            });
            allocation.Start();
        });
    }

    private void FinishGathering()
    {
        if (_gatheringDone)
        {
            return;
        }

        _gatheringDone = true;
        _gatherTimer?.Dispose();
        GatheringComplete?.Invoke(_gatherGeneration);
    }

    private static List<IPAddress> LocalAddresses()
    {
        var addresses = new List<IPAddress>();
        try
        {
            foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (network.OperationalStatus != OperationalStatus.Up || network.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var unicast in network.GetIPProperties().UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily == AddressFamily.InterNetwork
                        || (address.AddressFamily == AddressFamily.InterNetworkV6 && !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal && Socket.OSSupportsIPv6))
                    {
                        addresses.Add(address);
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
        }

        if (addresses.Count == 0)
        {
            addresses.Add(IPAddress.Loopback);
        }

        return addresses;
    }

    private static uint CandidatePriority(int typePreference, int localPreference) =>
        ((uint)typePreference << 24) | ((uint)(localPreference & 0xFFFF) << 8) | 255u;

    /// <summary>Random characters from the ice-char set of RFC 8839.</summary>
    internal static string RandomIceString(int length)
    {
        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        return RandomNumberGenerator.GetString(Alphabet, length);
    }

    /// <summary>A socket and the local candidate it carries. A relay candidate sends through its TURN allocation.</summary>
    private sealed class LocalSocket(Socket socket, IceCandidateLine candidate, TurnAllocation? relay)
    {
        public Socket Socket { get; } = socket;

        public IceCandidateLine Candidate { get; } = candidate;

        public TurnAllocation? Relay { get; } = relay;

        public IPEndPoint Bound { get; } = (IPEndPoint)socket.LocalEndPoint!;

        public void Close()
        {
            Relay?.Close();
            Socket.Dispose();
        }
    }

    private enum PairState
    {
        Unknown = 0,
        Waiting = 1,
        InProgress = 2,
        Succeeded = 3,
        Failed = 4,
    }

    private sealed class CandidatePair(LocalSocket local, IPEndPoint remote, uint remotePriority, IceCandidateLine remoteCandidate)
    {
        public LocalSocket Local { get; } = local;

        public IceCandidateLine RemoteCandidate { get; } = remoteCandidate;

        public IPEndPoint Remote { get; } = remote;

        public uint RemotePriority { get; } = remotePriority;

        public PairState State { get; set; } = PairState.Waiting;

        public byte[]? TransactionId { get; set; }

        public bool NominationSent { get; set; }

        public bool Nominated { get; set; }

        /// <summary>The remote sent an authenticated check on this pair.</summary>
        public bool RemoteChecked { get; set; }

        public int Attempts { get; set; }

        public long LastSent { get; set; }

        public long PacketsSent { get; set; }

        public long PacketsReceived { get; set; }

        public long BytesSent { get; set; }

        public long BytesReceived { get; set; }

        public long RequestsSent { get; set; }

        public long RequestsReceived { get; set; }

        public long ResponsesSent { get; set; }

        public long ResponsesReceived { get; set; }

        public double TotalRoundTripTime { get; set; }

        /// <summary>Seconds; null until a check response arrives.</summary>
        public double? CurrentRoundTripTime { get; set; }
    }

    private sealed record PendingServerRequest(LocalSocket Local, string ServerUrl);

    private sealed record EarlyCheck(LocalSocket Local, IPEndPoint From, uint Priority, bool UseCandidate);
}

/// <summary>The ICE agent's candidates and pairs at one moment, for <c>getStats()</c>.</summary>
internal sealed record IceSnapshot(IReadOnlyList<IceCandidateLine> Local, IReadOnlyList<IceCandidateLine> Remote, IReadOnlyList<IcePairSnapshot> Pairs, int SelectedChanges);

/// <summary>One candidate pair and its counters. Data counters exclude STUN.</summary>
internal sealed record IcePairSnapshot
{
    public required IceCandidateLine Local { get; init; }

    /// <summary>The remote candidate as signaled, such as an mDNS name.</summary>
    public required IceCandidateLine Remote { get; init; }

    /// <summary>The <c>RTCStatsIceCandidatePairState</c> string.</summary>
    public required string State { get; init; }

    public required bool Nominated { get; init; }

    public required bool Selected { get; init; }

    public required long PacketsSent { get; init; }

    public required long PacketsReceived { get; init; }

    public required long BytesSent { get; init; }

    public required long BytesReceived { get; init; }

    public required long RequestsSent { get; init; }

    public required long RequestsReceived { get; init; }

    public required long ResponsesSent { get; init; }

    public required long ResponsesReceived { get; init; }

    public required double TotalRoundTripTime { get; init; }

    public required double? CurrentRoundTripTime { get; init; }
}
