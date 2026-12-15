// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace Starling.Net.WebRtc;

internal enum SctpState
{
    Unknown = 0,
    Closed = 1,
    CookieWait = 2,
    CookieEchoed = 3,
    Established = 4,
    Aborted = 5,
}

/// <summary>
/// An SCTP association (RFC 9260) carried in DTLS records (RFC 8261), with
/// the extensions WebRTC data channels use: stream reconfiguration (RFC 6525)
/// to close channels and FORWARD-TSN (RFC 3758) from a peer that abandons
/// messages. Both peers send INIT and the collision rules of RFC 9260
/// section 5.2.1 settle on one association. Every member runs on the
/// <see cref="TransportLoop"/>.
/// </summary>
internal sealed class SctpAssociation
{
    private const int MaxPacket = 1150;
    private const int CommonHeader = 12;
    private const int DataHeader = 16;
    private const int MaxFragment = MaxPacket - CommonHeader - DataHeader;
    private const uint ReceiveWindow = 1024 * 1024;
    private const int MaxInitAttempts = 8;

    private const byte Data = 0;
    private const byte Init = 1;
    private const byte InitAck = 2;
    private const byte Sack = 3;
    private const byte Heartbeat = 4;
    private const byte HeartbeatAck = 5;
    private const byte Abort = 6;
    private const byte Shutdown = 7;
    private const byte ShutdownAck = 8;
    private const byte CookieEcho = 10;
    private const byte CookieAck = 11;
    private const byte ShutdownComplete = 14;
    private const byte ReConfig = 130;
    private const byte ForwardTsn = 192;

    private const ushort OutgoingResetRequest = 13;
    private const ushort ReconfigResponse = 16;
    private const uint ResultPerformed = 1;
    private const uint ResultInProgress = 6;

    private static readonly TimeSpan MinRto = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MaxRto = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan InitialRto = TimeSpan.FromSeconds(1);

    private readonly TransportLoop _loop;
    private readonly ushort _localPort;
    private readonly ushort _remotePort;
    private readonly Action<byte[]> _sendPacket;
    private readonly uint _localTag = NonZeroRandom();
    private readonly uint _initialTsn = NonZeroRandom();
    private readonly byte[] _localCookie = RandomNumberGenerator.GetBytes(32);
    private uint _peerTag;
    private byte[]? _peerCookie;
    private SctpState _state = SctpState.Closed;
    private ITimer? _initTimer;
    private int _initAttempts;
    private TimeSpan _initDelay = InitialRto;

    // Sending.
    // Ordered by TSN. Transmit sends in order and stops at the first chunk
    // that does not fit, so after the first chunk that is neither sent nor
    // abandoned nothing has been sent. Per-SACK work stays within that
    // prefix, which the congestion and receive windows bound.
    private readonly List<OutboundChunk> _outbound = [];
    private int _lifetimeChunks;
    private readonly Dictionary<ushort, ushort> _nextSsn = [];
    private uint _nextTsn;
    private long _nextMessage;
    private uint _lastCumAck;
    private bool _peerForwardTsn;
    private bool _forwardTsnDue;
    private int _cwnd = 4 * MaxPacket;
    private int _ssthresh = int.MaxValue;
    private long _peerWindow = ReceiveWindow;
    private TimeSpan _rto = InitialRto;
    private TimeSpan? _srtt;
    private TimeSpan _rttvar;
    private ITimer? _t3;

    // Receiving.
    private uint _peerCumTsn;
    private readonly HashSet<uint> _receivedAboveCum = [];
    private readonly Dictionary<uint, InboundChunk> _pending = [];
    private readonly Dictionary<ushort, ushort> _expectedSsn = [];
    private long _pendingBytes;

    // Stream reconfiguration.
    private readonly List<ushort> _resetQueue = [];
    private uint _nextRequestSeq;
    private uint _expectedPeerRequestSeq;
    private uint _lastPeerResult;
    private (uint Seq, ushort[] Streams, uint LastTsn)? _outstandingReset;
    private ITimer? _reconfigTimer;

    public SctpAssociation(TransportLoop loop, ushort localPort, ushort remotePort, Action<byte[]> sendPacket)
    {
        _loop = loop;
        _localPort = localPort;
        _remotePort = remotePort;
        _sendPacket = sendPacket;
        _nextTsn = _initialTsn;
        _nextRequestSeq = _initialTsn;
    }

    public SctpState State => _state;

    /// <summary>The smaller of the negotiated inbound and outbound stream counts, known once the peer's INIT arrives.</summary>
    public ushort NegotiatedStreams { get; private set; }

    public Action? Established { get; set; }

    /// <summary>A complete user message: stream, payload protocol identifier and payload.</summary>
    public Action<ushort, uint, byte[]>? MessageReceived { get; set; }

    /// <summary>The remote reset its outgoing side of these streams.</summary>
    public Action<ushort[]>? IncomingStreamsReset { get; set; }

    /// <summary>The remote confirmed the reset of our outgoing side of these streams.</summary>
    public Action<ushort[]>? OutgoingStreamsReset { get; set; }

    /// <summary>The first transmission of user data on a stream: stream and byte count.</summary>
    public Action<ushort, int>? BytesSent { get; set; }

    /// <summary>The association ended with an error: the first SCTP cause code
    /// the remote gave, or null, and a description.</summary>
    public Action<ushort?, string>? Aborted { get; set; }

    /// <summary>The remote shut the association down gracefully.</summary>
    public Action? ShutDown { get; set; }

    public void Start()
    {
        if (_state != SctpState.Closed)
        {
            return;
        }

        _state = SctpState.CookieWait;
        SendInit();
    }

    /// <summary>Queues one user message. <paramref name="countedBytes"/> is
    /// what <see cref="BytesSent"/> reports for it once fully sent or abandoned.
    /// A peer without FORWARD-TSN support gets every message reliably.</summary>
    public void Send(ushort stream, uint ppid, byte[] payload, bool unordered, int countedBytes, SctpReliability reliability)
    {
        var message = _nextMessage++;
        var queuedAt = _loop.Time.GetTimestamp();
        ushort ssn = 0;
        if (!unordered)
        {
            ssn = _nextSsn.GetValueOrDefault(stream);
            _nextSsn[stream] = (ushort)(ssn + 1);
        }

        var offset = 0;
        do
        {
            var length = Math.Min(MaxFragment, payload.Length - offset);
            byte flags = unordered ? (byte)0x04 : (byte)0;
            if (offset == 0)
            {
                flags |= 0x02;
            }

            if (offset + length == payload.Length)
            {
                flags |= 0x01;
            }

            var counted = payload.Length == 0 ? 0 : (int)((long)countedBytes * (offset + length) / payload.Length) - (int)((long)countedBytes * offset / payload.Length);
            if (reliability is SctpReliability.Lifetime)
            {
                _lifetimeChunks++;
            }

            _outbound.Add(new OutboundChunk(_nextTsn++, stream, ssn, ppid, flags, payload.AsMemory(offset, length), counted)
            {
                Message = message,
                Reliability = reliability,
                QueuedAt = queuedAt,
            });
            offset += length;
        }
        while (offset < payload.Length);

        Transmit();
    }

    /// <summary>Resets our outgoing side of <paramref name="stream"/> after the data already queued on it.</summary>
    public void ResetStream(ushort stream)
    {
        _resetQueue.Add(stream);
        SendResetRequest();
    }

    /// <summary>Sends ABORT and stops.</summary>
    public void Close()
    {
        if (_state is SctpState.Established or SctpState.CookieEchoed or SctpState.CookieWait)
        {
            SendChunks(_peerTag, [Chunk(Abort, 0, [])]);
        }

        Stop(SctpState.Closed);
    }

    public void HandlePacket(byte[] packet)
    {
        if (packet.Length < CommonHeader + 4 || _state is SctpState.Aborted
            || BinaryPrimitives.ReadUInt16BigEndian(packet) != _remotePort
            || BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2)) != _localPort)
        {
            return;
        }

        var checksum = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8), 0);
        if (Crc32C(packet) != checksum)
        {
            return;
        }

        var tag = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(4));
        var sawData = false;
        var offset = CommonHeader;
        while (offset + 4 <= packet.Length)
        {
            var type = packet[offset];
            var flags = packet[offset + 1];
            var length = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(offset + 2));
            if (length < 4 || offset + length > packet.Length)
            {
                return;
            }

            var value = packet.AsSpan(offset + 4, length - 4).ToArray();
            offset += (length + 3) & ~3;
            if (type == Init)
            {
                if (tag == 0)
                {
                    HandleInit(value);
                }

                continue;
            }

            if (tag != _localTag && !(type == Abort && (flags & 1) != 0 && tag == _peerTag))
            {
                return;
            }

            switch (type)
            {
                case InitAck:
                    HandleInitAck(value);
                    break;
                case CookieEcho:
                    HandleCookieEcho(value);
                    break;
                case CookieAck when _state == SctpState.CookieEchoed:
                    SetEstablished();
                    break;
                case Data when _state == SctpState.Established:
                    HandleData(flags, value);
                    sawData = true;
                    break;
                case Sack when _state == SctpState.Established:
                    HandleSack(value);
                    break;
                case Heartbeat:
                    SendChunks(_peerTag, [Chunk(HeartbeatAck, 0, value)]);
                    break;
                case Abort:
                    Stop(SctpState.Aborted);
                    // RFC 9260 §3.3.7: the error causes follow the chunk header.
                    ushort? cause = value.Length >= 4 ? BinaryPrimitives.ReadUInt16BigEndian(value) : null;
                    Aborted?.Invoke(cause, "The remote aborted the SCTP association.");
                    return;
                case Shutdown:
                    SendChunks(_peerTag, [Chunk(ShutdownAck, 0, [])]);
                    break;
                case ShutdownAck:
                    SendChunks(_peerTag, [Chunk(ShutdownComplete, 0, [])]);
                    Stop(SctpState.Closed);
                    ShutDown?.Invoke();
                    return;
                case ShutdownComplete:
                    Stop(SctpState.Closed);
                    ShutDown?.Invoke();
                    return;
                case ReConfig when _state == SctpState.Established:
                    HandleReconfig(value);
                    break;
                case ForwardTsn when _state == SctpState.Established:
                    HandleForwardTsn(value);
                    sawData = true;
                    break;
            }
        }

        if (sawData)
        {
            SendSack();
        }
    }

    private void SendInit()
    {
        var value = InitParameters(withCookie: false);
        SendChunks(0, [Chunk(Init, 0, value)]);
        _initTimer?.Dispose();
        _initTimer = _loop.Schedule(_initDelay, RetransmitHandshake);
    }

    private void RetransmitHandshake()
    {
        if (_state is not (SctpState.CookieWait or SctpState.CookieEchoed))
        {
            return;
        }

        if (++_initAttempts > MaxInitAttempts)
        {
            Stop(SctpState.Aborted);
            Aborted?.Invoke(null, "The SCTP association did not start.");
            return;
        }

        _initDelay = TimeSpan.FromTicks(Math.Min(_initDelay.Ticks * 2, MaxRto.Ticks));
        if (_state == SctpState.CookieWait)
        {
            SendInit();
        }
        else
        {
            SendChunks(_peerTag, [Chunk(CookieEcho, 0, _peerCookie!)]);
            _initTimer = _loop.Schedule(_initDelay, RetransmitHandshake);
        }
    }

    private byte[] InitParameters(bool withCookie)
    {
        var value = new List<byte>();
        AddUInt32(value, _localTag);
        AddUInt32(value, ReceiveWindow);
        AddUInt16(value, ushort.MaxValue);
        AddUInt16(value, ushort.MaxValue);
        AddUInt32(value, _initialTsn);
        if (withCookie)
        {
            AddParameter(value, 7, _localCookie);
        }

        AddParameter(value, 0xC000, []);
        AddParameter(value, 0x8008, [ReConfig, ForwardTsn]);
        return value.ToArray();
    }

    private void HandleInit(byte[] value)
    {
        if (value.Length < 16 || _state is SctpState.Established)
        {
            return;
        }

        ReadPeerInit(value);
        SendChunks(_peerTag, [Chunk(InitAck, 0, InitParameters(withCookie: true))]);
    }

    private void HandleInitAck(byte[] value)
    {
        if (value.Length < 16 || _state != SctpState.CookieWait)
        {
            return;
        }

        ReadPeerInit(value);
        var offset = 16;
        while (offset + 4 <= value.Length)
        {
            var type = BinaryPrimitives.ReadUInt16BigEndian(value.AsSpan(offset));
            var length = BinaryPrimitives.ReadUInt16BigEndian(value.AsSpan(offset + 2));
            if (length < 4 || offset + length > value.Length)
            {
                break;
            }

            if (type == 7)
            {
                _peerCookie = value.AsSpan(offset + 4, length - 4).ToArray();
            }

            offset += (length + 3) & ~3;
        }

        if (_peerCookie is null)
        {
            return;
        }

        _state = SctpState.CookieEchoed;
        _initAttempts = 0;
        _initDelay = InitialRto;
        _initTimer?.Dispose();
        SendChunks(_peerTag, [Chunk(CookieEcho, 0, _peerCookie)]);
        _initTimer = _loop.Schedule(_initDelay, RetransmitHandshake);
    }

    private void ReadPeerInit(byte[] value)
    {
        _peerTag = BinaryPrimitives.ReadUInt32BigEndian(value);
        _peerWindow = BinaryPrimitives.ReadUInt32BigEndian(value.AsSpan(4));
        var peerInitialTsn = BinaryPrimitives.ReadUInt32BigEndian(value.AsSpan(12));

        // RFC 9260 §5.1.1: each direction gets the smaller of the sender's
        // outbound and the receiver's inbound count. Starling offers 65535 both ways.
        NegotiatedStreams = Math.Min(BinaryPrimitives.ReadUInt16BigEndian(value.AsSpan(8)), BinaryPrimitives.ReadUInt16BigEndian(value.AsSpan(10)));
        _peerCumTsn = peerInitialTsn - 1;
        _expectedPeerRequestSeq = peerInitialTsn;
        _lastCumAck = _initialTsn - 1;
        var offset = 16;
        while (offset + 4 <= value.Length)
        {
            var type = BinaryPrimitives.ReadUInt16BigEndian(value.AsSpan(offset));
            var length = BinaryPrimitives.ReadUInt16BigEndian(value.AsSpan(offset + 2));
            if (length < 4 || offset + length > value.Length)
            {
                break;
            }

            if (type == 0xC000 || (type == 0x8008 && value.AsSpan(offset + 4, length - 4).Contains(ForwardTsn)))
            {
                _peerForwardTsn = true;
            }

            offset += (length + 3) & ~3;
        }
    }

    private void HandleCookieEcho(byte[] cookie)
    {
        if (!CryptographicOperations.FixedTimeEquals(cookie, _localCookie))
        {
            return;
        }

        SendChunks(_peerTag, [Chunk(CookieAck, 0, [])]);
        SetEstablished();
    }

    private void SetEstablished()
    {
        if (_state == SctpState.Established)
        {
            return;
        }

        _state = SctpState.Established;
        _initTimer?.Dispose();
        Established?.Invoke();
        Transmit();
    }

    private void HandleData(byte flags, byte[] value)
    {
        if (value.Length < 12)
        {
            return;
        }

        var tsn = BinaryPrimitives.ReadUInt32BigEndian(value);
        if (!After(tsn, _peerCumTsn) || _receivedAboveCum.Contains(tsn))
        {
            return;
        }

        var payload = value.AsSpan(12).ToArray();
        if (_pendingBytes + payload.Length > ReceiveWindow)
        {
            // Drop without acknowledging, so the peer retransmits when the window opens.
            return;
        }

        _receivedAboveCum.Add(tsn);
        while (_receivedAboveCum.Remove(_peerCumTsn + 1))
        {
            _peerCumTsn++;
        }

        var stream = BinaryPrimitives.ReadUInt16BigEndian(value.AsSpan(4));
        var ssn = BinaryPrimitives.ReadUInt16BigEndian(value.AsSpan(6));
        var ppid = BinaryPrimitives.ReadUInt32BigEndian(value.AsSpan(8));
        _pending[tsn] = new InboundChunk(tsn, stream, ssn, ppid, flags, payload);
        _pendingBytes += payload.Length;
        Deliver();
    }

    /// <summary>Delivers each complete message: unordered ones at once, ordered ones in SSN order per stream.</summary>
    private void Deliver()
    {
        var progress = true;
        while (progress)
        {
            progress = false;
            foreach (var chunk in _pending.Values)
            {
                if ((chunk.Flags & 0x02) == 0)
                {
                    continue;
                }

                var unordered = (chunk.Flags & 0x04) != 0;
                if (!unordered && chunk.Ssn != _expectedSsn.GetValueOrDefault(chunk.Stream))
                {
                    continue;
                }

                if (CollectMessage(chunk) is not { } parts)
                {
                    continue;
                }

                var size = 0;
                foreach (var part in parts)
                {
                    size += part.Payload.Length;
                    _pending.Remove(part.Tsn);
                }

                var message = new byte[size];
                var offset = 0;
                foreach (var part in parts)
                {
                    part.Payload.CopyTo(message, offset);
                    offset += part.Payload.Length;
                }

                _pendingBytes -= size;
                if (!unordered)
                {
                    _expectedSsn[chunk.Stream] = (ushort)(chunk.Ssn + 1);
                }

                MessageReceived?.Invoke(chunk.Stream, chunk.Ppid, message);
                progress = true;
                break;
            }
        }
    }

    private List<InboundChunk>? CollectMessage(InboundChunk first)
    {
        var parts = new List<InboundChunk> { first };
        var current = first;
        while ((current.Flags & 0x01) == 0)
        {
            if (!_pending.TryGetValue(current.Tsn + 1, out var next) || next.Stream != first.Stream || (next.Flags & 0x02) != 0)
            {
                return null;
            }

            parts.Add(next);
            current = next;
        }

        return parts;
    }

    private void HandleForwardTsn(byte[] value)
    {
        if (value.Length < 4)
        {
            return;
        }

        var newCum = BinaryPrimitives.ReadUInt32BigEndian(value);
        if (!After(newCum, _peerCumTsn))
        {
            return;
        }

        foreach (var tsn in _receivedAboveCum.ToArray())
        {
            if (!After(tsn, newCum))
            {
                _receivedAboveCum.Remove(tsn);
            }
        }

        foreach (var chunk in _pending.Values.ToArray())
        {
            if (!After(chunk.Tsn, newCum))
            {
                _pending.Remove(chunk.Tsn);
                _pendingBytes -= chunk.Payload.Length;
            }
        }

        _peerCumTsn = newCum;
        while (_receivedAboveCum.Remove(_peerCumTsn + 1))
        {
            _peerCumTsn++;
        }

        for (var offset = 4; offset + 4 <= value.Length; offset += 4)
        {
            var stream = BinaryPrimitives.ReadUInt16BigEndian(value.AsSpan(offset));
            var ssn = BinaryPrimitives.ReadUInt16BigEndian(value.AsSpan(offset + 2));
            var expected = _expectedSsn.GetValueOrDefault(stream);
            if ((short)(ushort)(ssn + 1 - expected) > 0)
            {
                _expectedSsn[stream] = (ushort)(ssn + 1);
            }
        }

        Deliver();
    }

    private void SendSack()
    {
        var offsets = new List<uint>(_receivedAboveCum.Count);
        foreach (var tsn in _receivedAboveCum)
        {
            offsets.Add(tsn - _peerCumTsn);
        }

        offsets.Sort();
        var gaps = new List<(ushort Start, ushort End)>();
        foreach (var offset in offsets)
        {
            if (offset > ushort.MaxValue)
            {
                break;
            }

            if (gaps.Count > 0 && gaps[^1].End + 1 == offset)
            {
                gaps[^1] = (gaps[^1].Start, (ushort)offset);
            }
            else
            {
                gaps.Add(((ushort)offset, (ushort)offset));
            }
        }

        var value = new List<byte>();
        AddUInt32(value, _peerCumTsn);
        AddUInt32(value, (uint)Math.Max(0, ReceiveWindow - _pendingBytes));
        AddUInt16(value, (ushort)gaps.Count);
        AddUInt16(value, 0);
        foreach (var (start, end) in gaps)
        {
            AddUInt16(value, start);
            AddUInt16(value, end);
        }

        SendChunks(_peerTag, [Chunk(Sack, 0, value.ToArray())]);
    }

    private void HandleSack(byte[] value)
    {
        if (value.Length < 12)
        {
            return;
        }

        var cumAck = BinaryPrimitives.ReadUInt32BigEndian(value);
        var window = BinaryPrimitives.ReadUInt32BigEndian(value.AsSpan(4));
        if (After(cumAck, _lastCumAck))
        {
            _lastCumAck = cumAck;
        }

        var gapCount = BinaryPrimitives.ReadUInt16BigEndian(value.AsSpan(8));
        var now = _loop.Time.GetTimestamp();
        var acked = 0;
        var covered = 0;
        while (covered < _outbound.Count && !After(_outbound[covered].Tsn, cumAck))
        {
            var chunk = _outbound[covered++];
            if (chunk.Sent && chunk.Transmissions == 1)
            {
                UpdateRtt(_loop.Time.GetElapsedTime(chunk.SentAt, now));
            }

            if (chunk.Sent && !chunk.GapAcked && !chunk.Abandoned)
            {
                acked += chunk.Payload.Length;
            }

            if (chunk.Reliability is SctpReliability.Lifetime)
            {
                _lifetimeChunks--;
            }
        }

        // The cumulative ack also covers abandoned chunks that were never sent.
        _outbound.RemoveRange(0, covered);
        var sentEnd = SentEnd();

        uint highestGapAck = cumAck;
        for (var g = 0; g < gapCount && 12 + 4 * g + 4 <= value.Length; g++)
        {
            var start = cumAck + BinaryPrimitives.ReadUInt16BigEndian(value.AsSpan(12 + 4 * g));
            var end = cumAck + BinaryPrimitives.ReadUInt16BigEndian(value.AsSpan(14 + 4 * g));
            for (var i = 0; i < sentEnd; i++)
            {
                var chunk = _outbound[i];
                if (chunk.Sent && !After(start, chunk.Tsn) && !After(chunk.Tsn, end) && !chunk.GapAcked)
                {
                    chunk.GapAcked = true;
                    acked += chunk.Payload.Length;
                }
            }

            if (After(end, highestGapAck))
            {
                highestGapAck = end;
            }
        }

        var fastRetransmit = false;
        for (var i = 0; i < sentEnd; i++)
        {
            var chunk = _outbound[i];
            if (chunk.Sent && !chunk.GapAcked && !chunk.Abandoned && !chunk.NeedsRetransmit && After(highestGapAck, chunk.Tsn) && ++chunk.MissingReports == 3)
            {
                chunk.NeedsRetransmit = true;
                fastRetransmit = true;
            }
        }

        if (fastRetransmit)
        {
            _ssthresh = Math.Max(_cwnd / 2, 4 * MaxPacket);
            _cwnd = _ssthresh;
        }
        else if (acked > 0)
        {
            _cwnd += _cwnd <= _ssthresh ? Math.Min(acked, MaxPacket) : Math.Max(1, MaxPacket * MaxPacket / _cwnd);
        }

        _peerWindow = window - FlightSize();
        _t3?.Dispose();
        _t3 = null;
        _forwardTsnDue = true;
        Transmit();
    }

    private void UpdateRtt(TimeSpan sample)
    {
        if (_srtt is not { } srtt)
        {
            _srtt = sample;
            _rttvar = sample / 2;
        }
        else
        {
            _rttvar = (_rttvar * 3 / 4) + ((srtt - sample).Duration() / 4);
            _srtt = (srtt * 7 / 8) + (sample / 8);
        }

        var rto = _srtt.Value + (_rttvar * 4);
        _rto = rto < MinRto ? MinRto : rto > MaxRto ? MaxRto : rto;
    }

    /// <summary>The index of the first chunk that is neither sent nor abandoned.</summary>
    private int SentEnd()
    {
        var end = 0;
        while (end < _outbound.Count && (_outbound[end].Sent || _outbound[end].Abandoned))
        {
            end++;
        }

        return end;
    }

    private int FlightSize()
    {
        var size = 0;
        var sentEnd = SentEnd();
        for (var i = 0; i < sentEnd; i++)
        {
            var chunk = _outbound[i];
            if (chunk.Sent && !chunk.GapAcked && !chunk.Abandoned && !chunk.NeedsRetransmit)
            {
                size += chunk.Payload.Length;
            }
        }

        return size;
    }

    private void Transmit()
    {
        if (_state != SctpState.Established)
        {
            return;
        }

        var now = _loop.Time.GetTimestamp();
        AbandonExpired(now);
        var flight = FlightSize();
        var bundle = new List<byte[]>();
        var bundleSize = CommonHeader;
        if (_forwardTsnDue && ForwardTsnChunk() is { } forward)
        {
            bundle.Add(forward);
            bundleSize += (forward.Length + 3) & ~3;
        }

        _forwardTsnDue = false;
        foreach (var chunk in _outbound)
        {
            var retransmit = chunk.NeedsRetransmit;
            if (chunk.Abandoned || (chunk.Sent && !retransmit))
            {
                continue;
            }

            var size = DataHeader + chunk.Payload.Length;
            if (!retransmit && flight > 0 && (flight + size > _cwnd || flight + size > _peerWindow))
            {
                break;
            }

            if (bundleSize + ((size + 3) & ~3) > MaxPacket)
            {
                SendChunks(_peerTag, bundle);
                bundle = [];
                bundleSize = CommonHeader;
            }

            bundle.Add(DataChunk(chunk));
            bundleSize += (size + 3) & ~3;
            if (!chunk.Sent)
            {
                BytesSent?.Invoke(chunk.Stream, chunk.CountedBytes);
            }

            chunk.Sent = true;
            chunk.NeedsRetransmit = false;
            chunk.MissingReports = 0;
            chunk.SentAt = now;
            chunk.Transmissions++;
            flight += chunk.Payload.Length;
        }

        if (bundle.Count > 0)
        {
            SendChunks(_peerTag, bundle);
        }

        // Abandoned chunks keep the timer running until the peer's cumulative
        // ack passes them, so a lost FORWARD-TSN is sent again.
        if (_t3 is null && HasUnackedSentOrAbandoned())
        {
            _t3 = _loop.Schedule(_rto, OnRetransmitTimeout);
        }

        SendResetRequest();
    }

    private bool HasUnackedSentOrAbandoned()
    {
        var sentEnd = SentEnd();
        for (var i = 0; i < sentEnd; i++)
        {
            if (!_outbound[i].GapAcked)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>RFC 3758 §3.5 A1 to A3 with the WebRTC policies of RFC 8831 §6.6:
    /// a message past its lifetime, or due a retransmission beyond its limit,
    /// is abandoned with all its fragments.</summary>
    private void AbandonExpired(long now)
    {
        if (!_peerForwardTsn)
        {
            return;
        }

        // Only a lifetime can expire a chunk that was never sent.
        var end = _lifetimeChunks > 0 ? _outbound.Count : SentEnd();
        for (var i = 0; i < end; i++)
        {
            var chunk = _outbound[i];
            if (chunk.Abandoned || chunk.GapAcked || (chunk.Sent && !chunk.NeedsRetransmit))
            {
                continue;
            }

            var expired = chunk.Reliability switch
            {
                SctpReliability.Retransmits retransmits => chunk.Transmissions > retransmits.Limit,
                SctpReliability.Lifetime lifetime => _loop.Time.GetElapsedTime(chunk.QueuedAt, now) > lifetime.Limit,
                _ => false,
            };
            if (expired)
            {
                Abandon(chunk.Message);
                _forwardTsnDue = true;
            }
        }
    }

    private void Abandon(long message)
    {
        foreach (var chunk in _outbound)
        {
            if (chunk.Message != message || chunk.Abandoned)
            {
                continue;
            }

            if (!chunk.Sent)
            {
                BytesSent?.Invoke(chunk.Stream, chunk.CountedBytes);
            }

            chunk.Abandoned = true;
            chunk.NeedsRetransmit = false;
        }
    }

    /// <summary>RFC 3758 §3.5 C1 to C4: a FORWARD-TSN chunk that moves the peer's
    /// cumulative TSN over the leading abandoned chunks, or null when none lead.</summary>
    private byte[]? ForwardTsnChunk()
    {
        uint? advance = null;
        var streams = new Dictionary<ushort, ushort>();
        foreach (var chunk in _outbound)
        {
            if (!After(chunk.Tsn, _lastCumAck))
            {
                continue;
            }

            if (!chunk.Abandoned)
            {
                break;
            }

            advance = chunk.Tsn;
            if ((chunk.Flags & 0x04) == 0)
            {
                streams[chunk.Stream] = chunk.Ssn;
            }
        }

        if (advance is not { } newCum)
        {
            return null;
        }

        var value = new List<byte>(4 + 4 * streams.Count);
        AddUInt32(value, newCum);
        foreach (var (stream, ssn) in streams)
        {
            AddUInt16(value, stream);
            AddUInt16(value, ssn);
        }

        return Chunk(ForwardTsn, 0, value.ToArray());
    }

    private void OnRetransmitTimeout()
    {
        _t3 = null;
        if (_state != SctpState.Established)
        {
            return;
        }

        _ssthresh = Math.Max(_cwnd / 2, 4 * MaxPacket);
        _cwnd = MaxPacket;
        _rto = TimeSpan.FromTicks(Math.Min(_rto.Ticks * 2, MaxRto.Ticks));
        var sentEnd = SentEnd();
        for (var i = 0; i < sentEnd; i++)
        {
            var chunk = _outbound[i];
            if (chunk.Sent && !chunk.GapAcked && !chunk.Abandoned)
            {
                chunk.NeedsRetransmit = true;
            }
        }

        _forwardTsnDue = true;
        Transmit();
    }

    private static byte[] DataChunk(OutboundChunk chunk)
    {
        var value = new byte[12 + chunk.Payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(value, chunk.Tsn);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(4), chunk.Stream);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(6), chunk.Ssn);
        BinaryPrimitives.WriteUInt32BigEndian(value.AsSpan(8), chunk.Ppid);
        chunk.Payload.Span.CopyTo(value.AsSpan(12));
        return Chunk(Data, chunk.Flags, value);
    }

    private void SendResetRequest()
    {
        if (_state != SctpState.Established || _outstandingReset is not null || _resetQueue.Count == 0)
        {
            return;
        }

        var streams = _resetQueue.ToArray();
        _resetQueue.Clear();
        _outstandingReset = (_nextRequestSeq++, streams, _nextTsn - 1);
        SendOutstandingReset();
    }

    private void SendOutstandingReset()
    {
        if (_outstandingReset is not { } request)
        {
            return;
        }

        var parameter = new List<byte>();
        AddUInt32(parameter, request.Seq);
        AddUInt32(parameter, _expectedPeerRequestSeq - 1);
        AddUInt32(parameter, request.LastTsn);
        foreach (var stream in request.Streams)
        {
            AddUInt16(parameter, stream);
        }

        var value = new List<byte>();
        AddParameter(value, OutgoingResetRequest, parameter.ToArray());
        SendChunks(_peerTag, [Chunk(ReConfig, 0, value.ToArray())]);
        _reconfigTimer?.Dispose();
        _reconfigTimer = _loop.Schedule(_rto, SendOutstandingReset);
    }

    private void HandleReconfig(byte[] value)
    {
        var offset = 0;
        while (offset + 4 <= value.Length)
        {
            var type = BinaryPrimitives.ReadUInt16BigEndian(value.AsSpan(offset));
            var length = BinaryPrimitives.ReadUInt16BigEndian(value.AsSpan(offset + 2));
            if (length < 4 || offset + length > value.Length)
            {
                return;
            }

            var parameter = value.AsSpan(offset + 4, length - 4);
            offset += (length + 3) & ~3;
            if (type == OutgoingResetRequest && parameter.Length >= 12)
            {
                HandlePeerResetRequest(parameter);
            }
            else if (type == ReconfigResponse && parameter.Length >= 8)
            {
                HandleResetResponse(BinaryPrimitives.ReadUInt32BigEndian(parameter), BinaryPrimitives.ReadUInt32BigEndian(parameter[4..]));
            }
            else if (type is 14 or 15 or 17 or 18 && parameter.Length >= 4)
            {
                // Incoming, SSN/TSN and add-stream requests: data channels never need them.
                SendResetResponse(BinaryPrimitives.ReadUInt32BigEndian(parameter), 2);
            }
        }
    }

    private void HandlePeerResetRequest(ReadOnlySpan<byte> parameter)
    {
        var seq = BinaryPrimitives.ReadUInt32BigEndian(parameter);
        var lastTsn = BinaryPrimitives.ReadUInt32BigEndian(parameter[8..]);
        if (seq == _expectedPeerRequestSeq - 1)
        {
            SendResetResponse(seq, _lastPeerResult);
            return;
        }

        if (seq != _expectedPeerRequestSeq)
        {
            SendResetResponse(seq, 5);
            return;
        }

        if (After(lastTsn, _peerCumTsn))
        {
            // Data sent before the reset is still missing; the peer asks again.
            SendResetResponse(seq, ResultInProgress);
            return;
        }

        var streams = new ushort[(parameter.Length - 12) / 2];
        for (var i = 0; i < streams.Length; i++)
        {
            streams[i] = BinaryPrimitives.ReadUInt16BigEndian(parameter[(12 + 2 * i)..]);
            _expectedSsn.Remove(streams[i]);
        }

        _expectedPeerRequestSeq++;
        _lastPeerResult = ResultPerformed;
        SendResetResponse(seq, ResultPerformed);
        IncomingStreamsReset?.Invoke(streams);
    }

    private void SendResetResponse(uint seq, uint result)
    {
        var parameter = new List<byte>();
        AddUInt32(parameter, seq);
        AddUInt32(parameter, result);
        var value = new List<byte>();
        AddParameter(value, ReconfigResponse, parameter.ToArray());
        SendChunks(_peerTag, [Chunk(ReConfig, 0, value.ToArray())]);
    }

    private void HandleResetResponse(uint seq, uint result)
    {
        if (_outstandingReset is not { } request || request.Seq != seq)
        {
            return;
        }

        if (result == ResultInProgress)
        {
            return;
        }

        _reconfigTimer?.Dispose();
        _outstandingReset = null;
        foreach (var stream in request.Streams)
        {
            _nextSsn.Remove(stream);
        }

        OutgoingStreamsReset?.Invoke(request.Streams);
        SendResetRequest();
    }

    private void SendChunks(uint tag, List<byte[]> chunks)
    {
        var size = CommonHeader;
        foreach (var chunk in chunks)
        {
            size += (chunk.Length + 3) & ~3;
        }

        var packet = new byte[size];
        BinaryPrimitives.WriteUInt16BigEndian(packet, _localPort);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), _remotePort);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), tag);
        var offset = CommonHeader;
        foreach (var chunk in chunks)
        {
            chunk.CopyTo(packet, offset);
            offset += (chunk.Length + 3) & ~3;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8), Crc32C(packet));
        _sendPacket(packet);
    }

    private void Stop(SctpState state)
    {
        _state = state;
        _initTimer?.Dispose();
        _t3?.Dispose();
        _reconfigTimer?.Dispose();
    }

    private static byte[] Chunk(byte type, byte flags, ReadOnlySpan<byte> value)
    {
        var chunk = new byte[4 + value.Length];
        chunk[0] = type;
        chunk[1] = flags;
        BinaryPrimitives.WriteUInt16BigEndian(chunk.AsSpan(2), (ushort)chunk.Length);
        value.CopyTo(chunk.AsSpan(4));
        return chunk;
    }

    /// <summary>Serial number comparison (RFC 1982): whether <paramref name="a"/> comes after <paramref name="b"/>.</summary>
    private static bool After(uint a, uint b) => (int)(a - b) > 0;

    private static uint NonZeroRandom()
    {
        uint value;
        do
        {
            value = BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
        }
        while (value == 0);

        return value;
    }

    /// <summary>CRC-32C (RFC 9260 appendix A).</summary>
    internal static uint Crc32C(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc = BitOperations.Crc32C(crc, b);
        }

        return ~crc;
    }

    private static void AddParameter(List<byte> list, ushort type, ReadOnlySpan<byte> value)
    {
        AddUInt16(list, type);
        AddUInt16(list, (ushort)(4 + value.Length));
        list.AddRange(value);
        while (list.Count % 4 != 0)
        {
            list.Add(0);
        }
    }

    private static void AddUInt16(List<byte> list, ushort value)
    {
        list.Add((byte)(value >> 8));
        list.Add((byte)value);
    }

    private static void AddUInt32(List<byte> list, uint value)
    {
        AddUInt16(list, (ushort)(value >> 16));
        AddUInt16(list, (ushort)value);
    }

    private sealed class OutboundChunk(uint tsn, ushort stream, ushort ssn, uint ppid, byte flags, ReadOnlyMemory<byte> payload, int countedBytes)
    {
        public uint Tsn { get; } = tsn;

        public ushort Stream { get; } = stream;

        public ushort Ssn { get; } = ssn;

        public uint Ppid { get; } = ppid;

        public byte Flags { get; } = flags;

        public ReadOnlyMemory<byte> Payload { get; } = payload;

        public int CountedBytes { get; } = countedBytes;

        /// <summary>Numbers the user message, so every fragment of an abandoned message is abandoned.</summary>
        public required long Message { get; init; }

        public required SctpReliability Reliability { get; init; }

        public required long QueuedAt { get; init; }

        public bool Abandoned { get; set; }

        public bool Sent { get; set; }

        public bool GapAcked { get; set; }

        public bool NeedsRetransmit { get; set; }

        public int MissingReports { get; set; }

        public int Transmissions { get; set; }

        public long SentAt { get; set; }
    }

    private sealed record InboundChunk(uint Tsn, ushort Stream, ushort Ssn, uint Ppid, byte Flags, byte[] Payload);
}

/// <summary>When SCTP may abandon a user message (RFC 3758, RFC 8831 §6.6).</summary>
internal abstract record SctpReliability
{
    public static readonly SctpReliability Full = new Reliable();

    private SctpReliability()
    {
    }

    public static SctpReliability Of(RtcDataChannel channel) =>
        channel.MaxRetransmits is { } retransmits ? new Retransmits(retransmits)
        : channel.MaxPacketLifeTime is { } lifetime ? new Lifetime(TimeSpan.FromMilliseconds(lifetime))
        : Full;

    /// <summary>Retransmits until the peer acknowledges the message.</summary>
    public sealed record Reliable : SctpReliability;

    /// <summary>Sends the message at most <see cref="Limit"/> more times after the first transmission.</summary>
    public sealed record Retransmits(ushort Limit) : SctpReliability;

    /// <summary>Abandons the message once <see cref="Limit"/> has passed since <c>send()</c>.</summary>
    public sealed record Lifetime(TimeSpan Limit) : SctpReliability;
}
