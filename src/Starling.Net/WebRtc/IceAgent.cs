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
public sealed record StunServer(string Host, int Port);

/// <summary>
/// A full ICE agent (RFC 8445) for one UDP component. It gathers host and
/// server-reflexive candidates, checks candidate pairs with STUN, nominates
/// one pair and keeps consent (RFC 7675). Every member runs on the
/// <see cref="TransportLoop"/>.
/// </summary>
internal sealed class IceAgent
{
    private const int MaxCheckAttempts = 7;
    private static readonly TimeSpan PacingInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ConsentInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DisconnectedAfter = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan FailedAfter = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan GatherTimeout = TimeSpan.FromSeconds(3);

    private readonly TransportLoop _loop;
    private readonly List<LocalSocket> _sockets = [];
    private readonly List<(IceCandidateLine Line, IceCandidateLine Signaled)> _remoteCandidates = [];
    private readonly List<CandidatePair> _pairs = [];
    private readonly List<IceCandidateLine> _localLines = [];

    // Guards additions to the pair and candidate lists, which the script thread reads for stats.
    private readonly Lock _statsLock = new();
    private int _selectedChanges;
    private readonly Queue<CandidatePair> _triggered = new();
    private readonly Dictionary<string, PendingServerRequest> _serverRequests = new(StringComparer.Ordinal);
    private readonly ulong _tieBreaker = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));
    private ITimer? _pacer;
    private ITimer? _gatherTimer;
    private string? _remoteUfrag;
    private string? _remotePassword;
    private CandidatePair? _selected;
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

    public string LocalUfrag { get; }

    public string LocalPassword { get; }

    public bool Controlling { get; private set; }

    public IceState State => _state;

    public Action<IceCandidateLine>? CandidateGathered { get; set; }

    public Action? GatheringComplete { get; set; }

    public Action<IceState>? StateChanged { get; set; }

    /// <summary>A role conflict (RFC 8445 §7.3.1.1) switched the role: true for controlling.</summary>
    public Action<bool>? RoleChanged { get; set; }

    /// <summary>A new pair was selected: its local candidate and the remote candidate as signaled.</summary>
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
    /// candidates, then asks each STUN server for a reflexive address.</summary>
    public void Gather(IReadOnlyList<StunServer> stunServers)
    {
        if (AllProhibited)
        {
            FinishGathering();
            return;
        }

        var addresses = LocalAddresses();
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
            var local = new LocalSocket(socket, candidate);
            _sockets.Add(local);
            _ = ReceiveAsync(local);
            ReportGathered(candidate);
            foreach (var (remote, signaled) in _remoteCandidates)
            {
                AddPair(local, remote, signaled);
            }
        }

        var queried = 0;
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
            pair.Local.Socket.SendTo(packet, SocketFlags.None, pair.Remote);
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
        ReleaseSockets();
        SetState(IceState.Closed);
    }

    /// <summary>Stops the timers and closes the sockets. Safe from any thread, for page teardown.</summary>
    public void ReleaseSockets()
    {
        _pacer?.Dispose();
        _gatherTimer?.Dispose();
        foreach (var local in _sockets.ToArray())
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
        SetState(IceState.Checking);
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
        if (silent > FailedAfter)
        {
            SetState(IceState.Failed);
            return;
        }

        SetState(silent > DisconnectedAfter ? IceState.Disconnected : IceState.Connected);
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

    private void SendNextCheck(long now)
    {
        if (_triggered.TryDequeue(out var triggered))
        {
            SendCheck(triggered, now, nominate: false);
            return;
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
            return;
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

                SendCheck(pair, now, nominate: false);
                return;
            }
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
        SendRaw(pair.Local, pair.Remote, request.Encode(_remotePassword));
    }

    private static void SendRaw(LocalSocket local, IPEndPoint remote, byte[] packet)
    {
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

    private async Task ReceiveAsync(LocalSocket local)
    {
        var buffer = new byte[65536];
        var any = local.Socket.AddressFamily == AddressFamily.InterNetwork ? new IPEndPoint(IPAddress.Any, 0) : new IPEndPoint(IPAddress.IPv6Any, 0);
        while (!_loop.Stopping.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await local.Socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _loop.Stopping).ConfigureAwait(false);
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
            _loop.Post(() => HandlePacket(local, from, packet));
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
            if (source is null || (source.State != PairState.Succeeded && !source.RemoteChecked))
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

        var expectedPrefix = LocalUfrag + ":";
        if (request.UserName is not { } userName || !userName.StartsWith(expectedPrefix, StringComparison.Ordinal) || !request.HasValidIntegrity(LocalPassword))
        {
            return;
        }

        // RFC 8445 section 7.3.1.1: resolve a role conflict by tie-breaker.
        if (Controlling && request.IceControlling is { } theirs)
        {
            if (_tieBreaker >= theirs)
            {
                SendRaw(local, from, new StunMessage { Class = StunClass.ErrorResponse, TransactionId = request.TransactionId, ErrorCode = 487 }.Encode(LocalPassword));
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
                SendRaw(local, from, new StunMessage { Class = StunClass.ErrorResponse, TransactionId = request.TransactionId, ErrorCode = 487 }.Encode(LocalPassword));
                return;
            }
        }

        var response = new StunMessage { Class = StunClass.SuccessResponse, TransactionId = request.TransactionId, MappedEndPoint = from };
        SendRaw(local, from, response.Encode(LocalPassword));
        _lastReceived = _loop.Time.GetTimestamp();

        var pair = FindPair(local, from);
        if (pair is null)
        {
            var peerReflexive = new IceCandidateLine
            {
                Foundation = "prflx",
                Component = 1,
                Protocol = "udp",
                Priority = request.Priority ?? 0,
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
        if (request.UseCandidate && !Controlling)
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

        if (pair is null || pair.Local != local || !pair.Remote.Equals(from) || _remotePassword is null || !response.HasValidIntegrity(_remotePassword))
        {
            return;
        }

        pair.TransactionId = null;
        if (response.Class == StunClass.ErrorResponse)
        {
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
        if (Controlling)
        {
            if (pair.NominationSent)
            {
                pair.Nominated = true;
                Select(pair);
            }
            else if (_selected is null)
            {
                // Regular nomination: repeat the check on the first valid pair with USE-CANDIDATE.
                Select(pair);
                SendCheck(pair, _loop.Time.GetTimestamp(), nominate: true);
            }
        }
        else if (pair.Nominated || _selected is null)
        {
            Select(pair);
        }
    }

    private void Select(CandidatePair pair)
    {
        if (_selected != pair)
        {
            _selected = pair;
            _selectedChanges++;
            SelectedPairChanged?.Invoke(pair.Local.Candidate, pair.RemoteCandidate);
        }

        SetState(IceState.Connected);
    }

    private void ReportGathered(IceCandidateLine candidate)
    {
        lock (_statsLock)
        {
            _localLines.Add(candidate);
        }

        CandidateGathered?.Invoke(candidate);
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

            var pairs = new List<IcePairSnapshot>(_pairs.Count);
            foreach (var pair in _pairs)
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
                    Selected = pair == _selected,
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
                    _serverRequests[Convert.ToHexString(request.TransactionId)] = new PendingServerRequest(local);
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
            };
            ReportGathered(candidate);
        }

        if (_serverRequests.Count == 0)
        {
            FinishGathering();
        }
    }

    private void FinishGathering()
    {
        if (_gatheringDone)
        {
            return;
        }

        _gatheringDone = true;
        _gatherTimer?.Dispose();
        GatheringComplete?.Invoke();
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

    private sealed class LocalSocket(Socket socket, IceCandidateLine candidate)
    {
        public Socket Socket { get; } = socket;

        public IceCandidateLine Candidate { get; } = candidate;

        public IPEndPoint Bound { get; } = (IPEndPoint)socket.LocalEndPoint!;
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

    private sealed record PendingServerRequest(LocalSocket Local);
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
