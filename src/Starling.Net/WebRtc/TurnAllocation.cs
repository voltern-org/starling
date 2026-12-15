// SPDX-License-Identifier: Apache-2.0
using System.Net;
using System.Net.Sockets;

namespace Starling.Net.WebRtc;

/// <summary>A TURN server over UDP from <c>RTCConfiguration.iceServers</c>. <see cref="ToString"/>
/// gives only the URL, so the credential stays out of logs.</summary>
internal sealed class TurnServer(string host, int port, string userName, string credential, string url)
{
    public string Host { get; } = host;

    public int Port { get; } = port;

    public string UserName { get; } = userName;

    public string Credential { get; } = credential;

    public string Url { get; } = url;

    public override string ToString() => Url;
}

/// <summary>
/// One TURN allocation (RFC 8656) on its own UDP socket. It authenticates with
/// the long-term credential mechanism (RFC 8489 §9.2), keeps the allocation and
/// its permissions fresh, and carries ICE traffic in Send and Data indications.
/// Every member runs on the <see cref="TransportLoop"/>.
/// </summary>
internal sealed class TurnAllocation
{
    private const uint RequestedLifetime = 600;
    private const int MaxAttempts = 5;
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RetransmitAfter = TimeSpan.FromMilliseconds(500);

    // RFC 8656 §9: a permission lasts 300 seconds, so it is renewed before then.
    private static readonly TimeSpan PermissionRefresh = TimeSpan.FromMinutes(4);

    private readonly TransportLoop _loop;
    private readonly Socket _socket;
    private readonly TurnServer _server;
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<IPAddress, long> _permissions = [];
    private ITimer? _timer;
    private string? _realm;
    private string? _nonce;
    private byte[]? _key;
    private long _refreshAt;
    private AllocationState _state = AllocationState.Allocating;

    public TurnAllocation(TransportLoop loop, Socket socket, IPEndPoint serverEndPoint, TurnServer server)
    {
        _loop = loop;
        _socket = socket;
        ServerEndPoint = serverEndPoint;
        _server = server;
    }

    public IPEndPoint ServerEndPoint { get; }

    /// <summary>The server granted the allocation: the relayed address and this side's address as the server saw it.</summary>
    public Action<IPEndPoint, IPEndPoint>? Allocated { get; set; }

    /// <summary>The server refused the allocation, such as for a wrong credential, or did not answer.</summary>
    public Action? Failed { get; set; }

    private enum AllocationState
    {
        Unknown = 0,
        Allocating = 1,
        Allocated = 2,
        Failed = 3,
        Closed = 4,
    }

    public void Start()
    {
        _timer = _loop.Time.CreateTimer(_ => _loop.Post(Tick), null, TickInterval, TickInterval);
        Request(StunMethod.Allocate, RequestedLifetime, null);
    }

    /// <summary>Relays <paramref name="packet"/> to <paramref name="peer"/>. The first datagram to a
    /// new address asks for a permission first; the server handles the two in order.</summary>
    public void Send(IPEndPoint peer, byte[] packet)
    {
        if (_state != AllocationState.Allocated)
        {
            return;
        }

        if (!_permissions.ContainsKey(peer.Address))
        {
            _permissions[peer.Address] = _loop.Time.GetTimestamp();
            Request(StunMethod.CreatePermission, null, new IPEndPoint(peer.Address, 0));
        }

        var indication = new StunMessage
        {
            Class = StunClass.Indication,
            Method = StunMethod.Send,
            TransactionId = StunMessage.NewTransactionId(),
            PeerEndPoint = peer,
            Data = packet,
        };
        SendToServer(indication.Encode(null));
    }

    /// <summary>Handles a datagram from the server. Returns the peer and the datagram of a Data indication.</summary>
    public (IPEndPoint Peer, byte[] Packet)? Receive(byte[] packet)
    {
        if (_state is AllocationState.Closed || StunMessage.Parse(packet) is not { } message)
        {
            return null;
        }

        if (message is { Class: StunClass.Indication, Method: StunMethod.Data, PeerEndPoint: { } peer, Data: { } data })
        {
            return _state == AllocationState.Allocated ? (peer, data) : null;
        }

        if (message.Class is StunClass.SuccessResponse or StunClass.ErrorResponse
            && _pending.Remove(Convert.ToHexString(message.TransactionId), out var pending))
        {
            HandleResponse(pending, message);
        }

        return null;
    }

    /// <summary>Releases the allocation with a zero-lifetime Refresh (RFC 8656 §7) and stops the timer.</summary>
    public void Close()
    {
        _timer?.Dispose();
        if (_state == AllocationState.Allocated)
        {
            var release = new StunMessage
            {
                Class = StunClass.Request,
                Method = StunMethod.Refresh,
                TransactionId = StunMessage.NewTransactionId(),
                Lifetime = 0,
                UserName = _server.UserName,
                Realm = _realm,
                Nonce = _nonce,
            };
            SendToServer(release.Encode(_key));
        }

        _state = AllocationState.Closed;
    }

    private void HandleResponse(Pending pending, StunMessage response)
    {
        if (response.Class == StunClass.ErrorResponse && response.ErrorCode is 401 or 438 && response.Realm is { } realm && response.Nonce is { } nonce)
        {
            // 401 without a key asks for the credential; 438 asks for a fresh nonce. A 401 to a request
            // that already carried the credential means the server rejected it.
            if (response.ErrorCode == 401 && pending.Authenticated)
            {
                Fail();
                return;
            }

            _realm = realm;
            _nonce = nonce;
            _key = StunMessage.LongTermKey(_server.UserName, realm, _server.Credential);
            Request(pending.Method, pending.Lifetime, pending.Peer);
            return;
        }

        if (_key is null || !response.HasValidIntegrity(_key))
        {
            return;
        }

        if (response.Class == StunClass.ErrorResponse)
        {
            if (pending.Method == StunMethod.Allocate)
            {
                Fail();
            }

            return;
        }

        var lifetime = TimeSpan.FromSeconds(response.Lifetime ?? RequestedLifetime);
        switch (pending.Method)
        {
            case StunMethod.Allocate when _state == AllocationState.Allocating && response.RelayedEndPoint is { } relayed && response.MappedEndPoint is { } mapped:
                _state = AllocationState.Allocated;
                _refreshAt = _loop.Time.GetTimestamp() + (long)(lifetime.TotalSeconds / 2 * _loop.Time.TimestampFrequency);
                Allocated?.Invoke(relayed, mapped);
                break;
            case StunMethod.Refresh:
                _refreshAt = _loop.Time.GetTimestamp() + (long)(lifetime.TotalSeconds / 2 * _loop.Time.TimestampFrequency);
                break;
        }
    }

    private void Tick()
    {
        if (_state is AllocationState.Closed or AllocationState.Failed)
        {
            return;
        }

        var now = _loop.Time.GetTimestamp();
        foreach (var (id, pending) in _pending.ToArray())
        {
            if (_loop.Time.GetElapsedTime(pending.LastSent, now) < RetransmitAfter * (1 << (pending.Attempts - 1)))
            {
                continue;
            }

            if (pending.Attempts >= MaxAttempts)
            {
                _pending.Remove(id);
                if (pending.Method == StunMethod.Allocate)
                {
                    Fail();
                    return;
                }

                continue;
            }

            pending.Attempts++;
            pending.LastSent = now;
            SendToServer(pending.Datagram);
        }

        if (_state != AllocationState.Allocated)
        {
            return;
        }

        if (now >= _refreshAt)
        {
            _refreshAt = long.MaxValue;
            Request(StunMethod.Refresh, RequestedLifetime, null);
        }

        foreach (var (address, requested) in _permissions.ToArray())
        {
            if (_loop.Time.GetElapsedTime(requested, now) > PermissionRefresh)
            {
                _permissions[address] = now;
                Request(StunMethod.CreatePermission, null, new IPEndPoint(address, 0));
            }
        }
    }

    private void Request(StunMethod method, uint? lifetime, IPEndPoint? peer)
    {
        var request = new StunMessage
        {
            Class = StunClass.Request,
            Method = method,
            TransactionId = StunMessage.NewTransactionId(),
            RequestUdp = method == StunMethod.Allocate,
            Lifetime = lifetime,
            PeerEndPoint = peer,
            UserName = _key is null ? null : _server.UserName,
            Realm = _realm,
            Nonce = _nonce,
        };
        var datagram = request.Encode(_key);
        _pending[Convert.ToHexString(request.TransactionId)] = new Pending(method, lifetime, peer, datagram, _key is not null)
        {
            LastSent = _loop.Time.GetTimestamp(),
        };
        SendToServer(datagram);
    }

    private void Fail()
    {
        _state = AllocationState.Failed;
        _timer?.Dispose();
        _pending.Clear();
        Failed?.Invoke();
    }

    private void SendToServer(byte[] datagram)
    {
        try
        {
            _socket.SendTo(datagram, SocketFlags.None, ServerEndPoint);
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private sealed record Pending(StunMethod Method, uint? Lifetime, IPEndPoint? Peer, byte[] Datagram, bool Authenticated)
    {
        public int Attempts { get; set; } = 1;

        public long LastSent { get; set; }
    }
}
