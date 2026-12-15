// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Starling.Net.WebRtc;

internal enum DtlsState
{
    Unknown = 0,
    New = 1,
    Connecting = 2,
    Connected = 3,
    Closed = 4,
    Failed = 5,
}

/// <summary>
/// DTLS 1.2 (RFC 6347) over the ICE datagrams of one peer connection, as
/// WebRTC uses it (RFC 8827): both sides present certificates and each checks
/// the other's against the SDP fingerprint. It negotiates ECDHE on P-256 with
/// AES-128-GCM (RFC 5289) and the extended master secret (RFC 7627). Every
/// member runs on the <see cref="TransportLoop"/>.
/// </summary>
internal sealed class DtlsConnection
{
    private const ushort Version12 = 0xFEFD;
    private const ushort EcdheEcdsaAes128Gcm = 0xC02B;
    private const ushort EcdheRsaAes128Gcm = 0xC02F;
    private const ushort Secp256r1 = 23;

    // RFC 5764 use_srtp. Some WebRTC endpoints fail a DTLS association that
    // does not negotiate it, even with no media to protect.
    private const ushort UseSrtp = 0x000E;
    private const ushort SrtpAes128CmSha1_80 = 0x0001;
    private const ushort SrtpAeadAes128Gcm = 0x0007;
    private const int MaxDatagram = 1200;
    private const int RecordHeader = 13;
    private const int HandshakeHeader = 12;
    private const byte ChangeCipherSpec = 20;
    private const byte Alert = 21;
    private const byte HandshakeFailureAlert = 40;
    private const byte Handshake = 22;
    private const byte ApplicationDataType = 23;
    private static readonly TimeSpan InitialRetransmit = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxRetransmit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);

    private static readonly ushort[] SignatureSchemes = [0x0403, 0x0804, 0x0401];

    private readonly TransportLoop _loop;
    private readonly DtlsCertificate _certificate;
    private readonly Func<byte[], bool> _sendDatagram;
    private readonly DtlsFingerprint _expected;
    private readonly MemoryStream _transcript = new();
    private readonly Dictionary<ushort, Reassembly> _incoming = [];
    private readonly ECDiffieHellman _ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _localRandom = NewRandom();
    private byte[] _clientRandom = [];
    private byte[] _serverRandom = [];
    private byte[]? _clientHello;
    private byte[] _cookie = [];
    private int? _helloVerifySeq;
    private ushort _sendSeq;
    private ushort _receiveSeq;
    private ushort _currentWireSeq;
    private readonly ulong[] _writeSeq = new ulong[2];
    private ushort _writeEpoch;
    private ushort _readEpoch;
    private AesGcm? _writeCipher;
    private AesGcm? _readCipher;
    private byte[] _writeIv = [];
    private byte[] _readIv = [];
    private byte[]? _pendingReadKey;
    private byte[]? _masterSecret;
    private bool _extendedMasterSecret;
    private ushort? _srtpProfile;
    private AsymmetricAlgorithm? _peerKey;
    private bool _peerCertificateSeen;
    private byte[]? _peerPublicPoint;
    private List<(byte Type, ushort Epoch, byte[] Payload)> _flight = [];
    private ITimer? _retransmitTimer;
    private ITimer? _deadline;
    private TimeSpan _retransmitDelay = InitialRetransmit;
    private DtlsState _state = DtlsState.New;

    public DtlsConnection(TransportLoop loop, DtlsCertificate certificate, bool isClient, DtlsFingerprint expected, Func<byte[], bool> sendDatagram)
    {
        _loop = loop;
        _certificate = certificate;
        IsClient = isClient;
        _expected = expected;
        _sendDatagram = sendDatagram;
    }

    public bool IsClient { get; }

    public DtlsState State => _state;

    /// <summary>The DER certificate the remote presented, once the handshake checked it.</summary>
    public byte[]? RemoteCertificate { get; private set; }

    public Action? Connected { get; set; }

    public Action<byte[]>? ApplicationData { get; set; }

    /// <summary>The remote sent close_notify.</summary>
    public Action? Closed { get; set; }

    public Action<RtcFailure>? Failed { get; set; }

    public void Start()
    {
        if (_state != DtlsState.New)
        {
            return;
        }

        _state = DtlsState.Connecting;
        _deadline = _loop.Schedule(HandshakeTimeout, () =>
        {
            if (_state == DtlsState.Connecting)
            {
                Fail("The DTLS handshake timed out.");
            }
        });
        if (IsClient)
        {
            SendClientHello();
        }
    }

    public void Send(ReadOnlySpan<byte> data)
    {
        if (_state != DtlsState.Connected)
        {
            return;
        }

        _sendDatagram(EncodeRecord(ApplicationDataType, 1, data));
    }

    /// <summary>Sends close_notify and stops.</summary>
    public void Close()
    {
        if (_state == DtlsState.Connected)
        {
            _sendDatagram(EncodeRecord(Alert, _writeEpoch, [1, 0]));
        }

        Stop(DtlsState.Closed);
    }

    public void HandleDatagram(byte[] datagram)
    {
        if (_state is DtlsState.Closed or DtlsState.Failed)
        {
            return;
        }

        var resent = false;
        var offset = 0;
        while (offset + RecordHeader <= datagram.Length)
        {
            var type = datagram[offset];
            var epoch = BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(offset + 3));
            var length = BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(offset + 11));
            if (offset + RecordHeader + length > datagram.Length || datagram[offset + 1] != 0xFE)
            {
                return;
            }

            var header = datagram.AsSpan(offset, RecordHeader);
            var fragment = datagram.AsSpan(offset + RecordHeader, length);
            offset += RecordHeader + length;
            if (epoch != _readEpoch)
            {
                // An old-epoch handshake record is a retransmission of the
                // remote's previous flight: it has not seen our reply.
                if (epoch < _readEpoch && type == Handshake && !resent)
                {
                    resent = true;
                    Retransmit();
                }

                continue;
            }

            byte[] plain;
            if (epoch == 0)
            {
                plain = fragment.ToArray();
            }
            else if (Decrypt(header, fragment) is { } decrypted)
            {
                plain = decrypted;
            }
            else
            {
                continue;
            }

            switch (type)
            {
                case ChangeCipherSpec:
                    if (_readCipher is null && _masterSecret is not null)
                    {
                        ActivateReadKeys();
                    }

                    break;
                case Alert when plain.Length >= 2:
                    HandleAlert(plain[0], plain[1]);
                    if (_state is DtlsState.Closed or DtlsState.Failed)
                    {
                        return;
                    }

                    break;
                case Handshake:
                    if (HandleHandshakeRecord(plain) && !resent)
                    {
                        resent = true;
                        Retransmit();
                    }

                    if (_state is DtlsState.Closed or DtlsState.Failed)
                    {
                        return;
                    }

                    break;
                case ApplicationDataType when _state == DtlsState.Connected:
                    ApplicationData?.Invoke(plain);
                    break;
            }
        }
    }

    private void HandleAlert(byte level, byte description)
    {
        if (description == 0)
        {
            Stop(DtlsState.Closed);
            Closed?.Invoke();
        }
        else if (level == 2)
        {
            Fail(new RtcFailure(RtcErrorDetail.DtlsFailure, $"The remote sent DTLS alert {description}.") { ReceivedAlert = description });
        }
    }

    /// <summary>Adds the handshake fragments of one record. Returns true when
    /// a fragment repeats a message already processed.</summary>
    private bool HandleHandshakeRecord(byte[] record)
    {
        var old = false;
        var offset = 0;
        while (offset + HandshakeHeader <= record.Length)
        {
            var type = record[offset];
            var length = ReadUInt24(record, offset + 1);
            var seq = BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(offset + 4));
            var fragmentOffset = ReadUInt24(record, offset + 6);
            var fragmentLength = ReadUInt24(record, offset + 9);
            var start = offset + HandshakeHeader;
            if (start + fragmentLength > record.Length || fragmentOffset + fragmentLength > length || length > 1 << 16)
            {
                Fail("A DTLS handshake fragment is malformed.");
                return false;
            }

            offset = start + fragmentLength;
            var wireSeq = seq;
            if (_helloVerifySeq is { } hvr && seq == hvr && type != 3)
            {
                seq = _receiveSeq;
            }

            if (seq < _receiveSeq)
            {
                old = true;
                continue;
            }

            if (!_incoming.TryGetValue(seq, out var message))
            {
                message = new Reassembly(type, length, wireSeq);
                _incoming[seq] = message;
            }

            if (message.Type != type || message.Body.Length != length)
            {
                continue;
            }

            record.AsSpan(start, fragmentLength).CopyTo(message.Body.AsSpan(fragmentOffset));
            message.Received.AsSpan(fragmentOffset, fragmentLength).Fill(true);
        }

        while (_incoming.TryGetValue(_receiveSeq, out var next) && next.IsComplete && _state == DtlsState.Connecting)
        {
            _incoming.Remove(_receiveSeq);
            _receiveSeq++;
            _currentWireSeq = next.WireSeq;
            ProcessMessage(next.Type, next.Body);
        }

        return old;
    }

    private void ProcessMessage(byte type, byte[] body)
    {
        StopRetransmit();
        if (IsClient)
        {
            ProcessAsClient(type, body);
        }
        else
        {
            ProcessAsServer(type, body);
        }
    }

    private void ProcessAsClient(byte type, byte[] body)
    {
        switch (type)
        {
            case 3:
                // HelloVerifyRequest: repeat ClientHello with the cookie. Neither message enters the transcript.
                var cookieLength = body.Length > 2 ? body[2] : 0;
                _cookie = body.AsSpan(3, Math.Min(cookieLength, body.Length - 3)).ToArray();
                _helloVerifySeq = _receiveSeq - 1;
                _incoming.Clear();
                SendClientHello();
                break;
            case 2:
                _helloVerifySeq = null;
                AppendTranscript(_clientHello!);
                AppendTranscriptMessage(type, body);
                if (!ParseServerHello(body))
                {
                    Fail("The DTLS ServerHello is not acceptable.");
                }

                break;
            case 11:
                AppendTranscriptMessage(type, body);
                ReadPeerCertificate(body);
                break;
            case 12:
                AppendTranscriptMessage(type, body);
                ReadServerKeyExchange(body);
                break;
            case 13:
                AppendTranscriptMessage(type, body);
                break;
            case 14:
                AppendTranscriptMessage(type, body);
                SendClientFinishedFlight();
                break;
            case 20:
                if (!VerifyFinished(body, "server finished"))
                {
                    Fail("The DTLS server Finished message does not verify.");
                    return;
                }

                _flight = [];
                SetConnected();
                break;
            default:
                Fail($"Unexpected DTLS handshake message {type}.");
                break;
        }
    }

    private void ProcessAsServer(byte type, byte[] body)
    {
        switch (type)
        {
            case 1:
                AppendTranscriptMessage(type, body);
                if (!ParseClientHello(body))
                {
                    Fail("The DTLS ClientHello offers no supported cipher suite.");
                    return;
                }

                SendServerFlight();
                break;
            case 11:
                AppendTranscriptMessage(type, body);
                ReadPeerCertificate(body);
                break;
            case 16:
                AppendTranscriptMessage(type, body);
                if (body.Length < 1 || body[0] + 1 > body.Length)
                {
                    Fail("The DTLS ClientKeyExchange is malformed.");
                    return;
                }

                _peerPublicPoint = body.AsSpan(1, body[0]).ToArray();
                DeriveKeys();
                break;
            case 15:
                if (!VerifyCertificateVerify(body))
                {
                    Fail("The DTLS CertificateVerify signature does not verify.");
                    return;
                }

                AppendTranscriptMessage(type, body);
                break;
            case 20:
                if (_masterSecret is null || !_peerCertificateSeen || !VerifyFinished(body, "client finished"))
                {
                    Fail("The DTLS client Finished message does not verify.");
                    return;
                }

                AppendTranscriptMessage(type, body);
                var finished = Prf(_masterSecret, "server finished", SHA256.HashData(_transcript.ToArray()), 12);
                _flight = [];
                QueueChangeCipherSpec();
                QueueHandshake(20, finished);
                SendFlight(retransmitOnTimer: false);
                SetConnected();
                break;
            default:
                Fail($"Unexpected DTLS handshake message {type}.");
                break;
        }
    }

    private void SendClientHello()
    {
        _clientRandom = _localRandom;
        var body = new List<byte>();
        WriteUInt16(body, Version12);
        body.AddRange(_clientRandom);
        body.Add(0);
        body.Add((byte)_cookie.Length);
        body.AddRange(_cookie);
        WriteUInt16(body, 4);
        WriteUInt16(body, EcdheEcdsaAes128Gcm);
        WriteUInt16(body, EcdheRsaAes128Gcm);
        body.Add(1);
        body.Add(0);

        var extensions = new List<byte>();
        WriteExtension(extensions, 0x000A, [0, 2, 0, (byte)Secp256r1]);
        WriteExtension(extensions, 0x000B, [1, 0]);
        var schemes = new List<byte>();
        WriteUInt16(schemes, (ushort)(SignatureSchemes.Length * 2));
        foreach (var scheme in SignatureSchemes)
        {
            WriteUInt16(schemes, scheme);
        }

        WriteExtension(extensions, 0x000D, schemes.ToArray());
        WriteExtension(extensions, 0x0017, []);
        WriteExtension(extensions, 0xFF01, [0]);
        WriteExtension(extensions, UseSrtp, [0, 4, 0, (byte)SrtpAeadAes128Gcm, 0, (byte)SrtpAes128CmSha1_80, 0]);
        WriteUInt16(body, (ushort)extensions.Count);
        body.AddRange(extensions);

        _flight = [];
        _clientHello = QueueHandshake(1, body.ToArray(), addToTranscript: false);
        SendFlight(retransmitOnTimer: true);
    }

    private bool ParseServerHello(byte[] body)
    {
        var reader = new Reader(body);
        reader.Skip(2);
        _serverRandom = reader.Bytes(32);
        reader.Skip(reader.Byte());
        var suite = reader.UInt16();
        reader.Skip(1);
        if (suite is not (EcdheEcdsaAes128Gcm or EcdheRsaAes128Gcm) || !reader.Ok)
        {
            return false;
        }

        foreach (var (extension, _) in ReadExtensions(ref reader))
        {
            if (extension == 0x0017)
            {
                _extendedMasterSecret = true;
            }
        }

        return reader.Ok;
    }

    private bool ParseClientHello(byte[] body)
    {
        var reader = new Reader(body);
        reader.Skip(2);
        _clientRandom = reader.Bytes(32);
        reader.Skip(reader.Byte());
        reader.Skip(reader.Byte());
        var suitesLength = reader.UInt16();
        var offersSuite = false;
        for (var i = 0; i + 1 < suitesLength; i += 2)
        {
            offersSuite |= reader.UInt16() == LocalSuite;
        }

        reader.Skip(reader.Byte());
        foreach (var (extension, data) in ReadExtensions(ref reader))
        {
            if (extension == 0x0017)
            {
                _extendedMasterSecret = true;
            }
            else if (extension == UseSrtp)
            {
                _srtpProfile = ChooseSrtpProfile(data);
            }
        }

        return offersSuite && reader.Ok;
    }

    private void SendServerFlight()
    {
        _serverRandom = _localRandom;
        var hello = new List<byte>();
        WriteUInt16(hello, Version12);
        hello.AddRange(_serverRandom);
        hello.Add(0);
        WriteUInt16(hello, LocalSuite);
        hello.Add(0);
        var extensions = new List<byte>();
        if (_extendedMasterSecret)
        {
            WriteExtension(extensions, 0x0017, []);
        }

        WriteExtension(extensions, 0xFF01, [0]);
        WriteExtension(extensions, 0x000B, [1, 0]);
        if (_srtpProfile is { } profile)
        {
            WriteExtension(extensions, UseSrtp, [0, 2, (byte)(profile >> 8), (byte)profile, 0]);
        }

        WriteUInt16(hello, (ushort)extensions.Count);
        hello.AddRange(extensions);

        _flight = [];
        QueueHandshake(2, hello.ToArray());
        QueueHandshake(11, CertificateBody());

        var parameters = EcdhParameters();
        var signed = Concat(_clientRandom, _serverRandom, parameters);
        var (keyExchangeScheme, signature) = _certificate.Sign(signed);
        var keyExchange = new List<byte>(parameters);
        WriteUInt16(keyExchange, keyExchangeScheme);
        WriteUInt16(keyExchange, (ushort)signature.Length);
        keyExchange.AddRange(signature);
        QueueHandshake(12, keyExchange.ToArray());

        var request = new List<byte> { 2, 64, 1 };
        WriteUInt16(request, (ushort)(SignatureSchemes.Length * 2));
        foreach (var scheme in SignatureSchemes)
        {
            WriteUInt16(request, scheme);
        }

        WriteUInt16(request, 0);
        QueueHandshake(13, request.ToArray());
        QueueHandshake(14, []);
        SendFlight(retransmitOnTimer: true);
    }

    private void SendClientFinishedFlight()
    {
        if (!_peerCertificateSeen || _peerPublicPoint is null)
        {
            Fail("The DTLS server did not authenticate its key exchange.");
            return;
        }

        _flight = [];
        QueueHandshake(11, CertificateBody());
        var point = LocalPublicPoint();
        QueueHandshake(16, [(byte)point.Length, .. point]);
        DeriveKeys();

        var (scheme, signature) = _certificate.Sign(_transcript.ToArray());
        var verify = new List<byte>();
        WriteUInt16(verify, scheme);
        WriteUInt16(verify, (ushort)signature.Length);
        verify.AddRange(signature);
        QueueHandshake(15, verify.ToArray());

        QueueChangeCipherSpec();
        var finished = Prf(_masterSecret!, "client finished", SHA256.HashData(_transcript.ToArray()), 12);
        QueueHandshake(20, finished);
        SendFlight(retransmitOnTimer: true);
    }

    private void ReadPeerCertificate(byte[] body)
    {
        var reader = new Reader(body);
        var total = reader.UInt24();
        if (total == 0 || !reader.Ok)
        {
            Fail("The remote sent no DTLS certificate.");
            return;
        }

        var der = reader.Bytes(reader.UInt24());
        if (!reader.Ok || !_expected.Matches(der))
        {
            Fail(new RtcFailure(RtcErrorDetail.FingerprintFailure, "The remote DTLS certificate does not match the SDP fingerprint."));
            return;
        }

        try
        {
            using var certificate = X509CertificateLoader.LoadCertificate(der);
            _peerKey = (AsymmetricAlgorithm?)certificate.GetECDsaPublicKey() ?? certificate.GetRSAPublicKey();
        }
        catch (CryptographicException)
        {
            _peerKey = null;
        }

        if (_peerKey is null)
        {
            Fail("The remote DTLS certificate has an unsupported key.");
            return;
        }

        RemoteCertificate = der;
        _peerCertificateSeen = true;
    }

    private void ReadServerKeyExchange(byte[] body)
    {
        var reader = new Reader(body);
        var curveType = reader.Byte();
        var curve = reader.UInt16();
        var point = reader.Bytes(reader.Byte());
        var parametersLength = reader.Position;
        var scheme = reader.UInt16();
        var signature = reader.Bytes(reader.UInt16());
        if (!reader.Ok || curveType != 3 || curve != Secp256r1)
        {
            Fail("The DTLS server chose an unsupported key exchange.");
            return;
        }

        var signed = Concat(_clientRandom, _serverRandom, body.AsSpan(0, parametersLength).ToArray());
        if (!VerifySignature(scheme, signed, signature))
        {
            Fail("The DTLS ServerKeyExchange signature does not verify.");
            return;
        }

        _peerPublicPoint = point;
    }

    private bool VerifyCertificateVerify(byte[] body)
    {
        var reader = new Reader(body);
        var scheme = reader.UInt16();
        var signature = reader.Bytes(reader.UInt16());
        return reader.Ok && _peerCertificateSeen && VerifySignature(scheme, _transcript.ToArray(), signature);
    }

    private bool VerifySignature(ushort scheme, byte[] data, byte[] signature)
    {
        try
        {
            return (scheme, _peerKey) switch
            {
                (0x0403, ECDsa ecdsa) => ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence),
                (0x0503, ECDsa ecdsa) => ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA384, DSASignatureFormat.Rfc3279DerSequence),
                (0x0401, RSA rsa) => rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
                (0x0804, RSA rsa) => rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss),
                _ => false,
            };
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private bool VerifyFinished(byte[] body, string label)
    {
        if (_masterSecret is null)
        {
            return false;
        }

        var expected = Prf(_masterSecret, label, SHA256.HashData(_transcript.ToArray()), 12);
        var matches = CryptographicOperations.FixedTimeEquals(expected, body);
        if (matches && IsClient)
        {
            AppendTranscriptMessage(20, body);
        }

        return matches;
    }

    private void DeriveKeys()
    {
        if (_peerPublicPoint is not { Length: 65 } point || point[0] != 4)
        {
            Fail("The DTLS key exchange point is not an uncompressed P-256 point.");
            return;
        }

        byte[] preMaster;
        try
        {
            using var peer = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = point[1..33], Y = point[33..] },
            });
            preMaster = _ecdh.DeriveRawSecretAgreement(peer.PublicKey);
        }
        catch (CryptographicException)
        {
            Fail("The DTLS key exchange point is not on the curve.");
            return;
        }

        _masterSecret = _extendedMasterSecret
            ? Prf(preMaster, "extended master secret", SHA256.HashData(_transcript.ToArray()), 48)
            : Prf(preMaster, "master secret", Concat(_clientRandom, _serverRandom), 48);
        var keys = Prf(_masterSecret, "key expansion", Concat(_serverRandom, _clientRandom), 40);
        var clientKey = keys[..16];
        var serverKey = keys[16..32];
        var clientIv = keys[32..36];
        var serverIv = keys[36..40];
        _writeCipher = new AesGcm(IsClient ? clientKey : serverKey, 16);
        _writeIv = IsClient ? clientIv : serverIv;
        _pendingReadKey = IsClient ? serverKey : clientKey;
        _readIv = IsClient ? serverIv : clientIv;
    }

    private void ActivateReadKeys()
    {
        _readCipher = new AesGcm(_pendingReadKey!, 16);
        _readEpoch = 1;
    }

    private void SetConnected()
    {
        _state = DtlsState.Connected;
        _deadline?.Dispose();
        Connected?.Invoke();
    }

    private void Fail(string reason) => Fail(new RtcFailure(RtcErrorDetail.DtlsFailure, reason));

    private void Fail(RtcFailure failure)
    {
        if (_state is DtlsState.Failed or DtlsState.Closed)
        {
            return;
        }

        if (_state == DtlsState.Connecting || _state == DtlsState.Connected)
        {
            // handshake_failure (40) as a fatal alert, best effort.
            _sendDatagram(EncodeRecord(Alert, _writeEpoch, [2, HandshakeFailureAlert]));
            failure = failure with { SentAlert = HandshakeFailureAlert };
        }

        Stop(DtlsState.Failed);
        Failed?.Invoke(failure);
    }

    private void Stop(DtlsState state)
    {
        _state = state;
        StopRetransmit();
        _deadline?.Dispose();
    }

    private byte[] CertificateBody()
    {
        var der = _certificate.Der;
        var body = new List<byte>();
        WriteUInt24(body, der.Length + 3);
        WriteUInt24(body, der.Length);
        body.AddRange(der);
        return body.ToArray();
    }

    private byte[] EcdhParameters()
    {
        var point = LocalPublicPoint();
        return [3, 0, (byte)Secp256r1, (byte)point.Length, .. point];
    }

    private byte[] LocalPublicPoint()
    {
        var parameters = _ecdh.ExportParameters(false);
        return [4, .. parameters.Q.X!, .. parameters.Q.Y!];
    }

    /// <summary>Adds a handshake message to the current flight and returns its full encoding.</summary>
    private byte[] QueueHandshake(byte type, byte[] body, bool addToTranscript = true)
    {
        var message = new byte[HandshakeHeader + body.Length];
        message[0] = type;
        WriteUInt24(message, 1, body.Length);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(4), _sendSeq++);
        WriteUInt24(message, 9, body.Length);
        body.CopyTo(message, HandshakeHeader);
        if (addToTranscript)
        {
            AppendTranscript(message);
        }

        _flight.Add((Handshake, _writeEpoch, message));
        return message;
    }

    private void QueueChangeCipherSpec()
    {
        _flight.Add((ChangeCipherSpec, _writeEpoch, [1]));
        _writeEpoch = 1;
    }

    private void SendFlight(bool retransmitOnTimer)
    {
        TransmitFlight();
        StopRetransmit();
        _retransmitDelay = InitialRetransmit;
        if (retransmitOnTimer)
        {
            ArmRetransmit();
        }
    }

    private void ArmRetransmit() =>
        _retransmitTimer = _loop.Schedule(_retransmitDelay, () =>
        {
            if (_state != DtlsState.Connecting || _flight.Count == 0)
            {
                return;
            }

            TransmitFlight();
            _retransmitDelay = TimeSpan.FromTicks(Math.Min(_retransmitDelay.Ticks * 2, MaxRetransmit.Ticks));
            ArmRetransmit();
        });

    private void StopRetransmit()
    {
        _retransmitTimer?.Dispose();
        _retransmitTimer = null;
    }

    private void Retransmit()
    {
        if (_flight.Count > 0)
        {
            TransmitFlight();
        }
    }

    private void TransmitFlight()
    {
        var datagram = new List<byte>(MaxDatagram);
        foreach (var (type, epoch, payload) in _flight)
        {
            if (type != Handshake)
            {
                AddRecord(datagram, EncodeRecord(type, epoch, payload));
                continue;
            }

            // Split a handshake message into fragments that fit the datagram budget.
            var bodyLength = payload.Length - HandshakeHeader;
            var maxFragment = MaxDatagram - RecordHeader - HandshakeHeader - 64;
            var fragmentOffset = 0;
            do
            {
                var fragmentLength = Math.Min(maxFragment, bodyLength - fragmentOffset);
                var fragment = new byte[HandshakeHeader + fragmentLength];
                payload.AsSpan(0, 6).CopyTo(fragment);
                WriteUInt24(fragment, 6, fragmentOffset);
                WriteUInt24(fragment, 9, fragmentLength);
                payload.AsSpan(HandshakeHeader + fragmentOffset, fragmentLength).CopyTo(fragment.AsSpan(HandshakeHeader));
                AddRecord(datagram, EncodeRecord(Handshake, epoch, fragment));
                fragmentOffset += fragmentLength;
            }
            while (fragmentOffset < bodyLength);
        }

        if (datagram.Count > 0)
        {
            _sendDatagram(datagram.ToArray());
        }

        void AddRecord(List<byte> current, byte[] record)
        {
            if (current.Count > 0 && current.Count + record.Length > MaxDatagram)
            {
                _sendDatagram(current.ToArray());
                current.Clear();
            }

            current.AddRange(record);
        }
    }

    private byte[] EncodeRecord(byte type, ushort epoch, ReadOnlySpan<byte> payload)
    {
        var seq = _writeSeq[epoch]++;
        Span<byte> header = stackalloc byte[RecordHeader];
        header[0] = type;
        BinaryPrimitives.WriteUInt16BigEndian(header[1..], Version12);
        BinaryPrimitives.WriteUInt16BigEndian(header[3..], epoch);
        WriteUInt48(header[5..], seq);
        if (epoch == 0)
        {
            var plain = new byte[RecordHeader + payload.Length];
            BinaryPrimitives.WriteUInt16BigEndian(header[11..], (ushort)payload.Length);
            header.CopyTo(plain);
            payload.CopyTo(plain.AsSpan(RecordHeader));
            return plain;
        }

        // RFC 5288: an 8-byte explicit nonce, here the epoch and sequence number, then ciphertext and tag.
        var record = new byte[RecordHeader + 8 + payload.Length + 16];
        BinaryPrimitives.WriteUInt16BigEndian(header[11..], (ushort)(8 + payload.Length + 16));
        header.CopyTo(record);
        header.Slice(3, 8).CopyTo(record.AsSpan(RecordHeader));
        Span<byte> nonce = stackalloc byte[12];
        _writeIv.CopyTo(nonce);
        header.Slice(3, 8).CopyTo(nonce[4..]);
        Span<byte> aad = stackalloc byte[13];
        header[3..11].CopyTo(aad);
        aad[8] = type;
        BinaryPrimitives.WriteUInt16BigEndian(aad[9..], Version12);
        BinaryPrimitives.WriteUInt16BigEndian(aad[11..], (ushort)payload.Length);
        _writeCipher!.Encrypt(nonce, payload, record.AsSpan(RecordHeader + 8, payload.Length), record.AsSpan(RecordHeader + 8 + payload.Length, 16), aad);
        return record;
    }

    private byte[]? Decrypt(ReadOnlySpan<byte> header, ReadOnlySpan<byte> fragment)
    {
        if (_readCipher is null || fragment.Length < 8 + 16)
        {
            return null;
        }

        var plainLength = fragment.Length - 8 - 16;
        Span<byte> nonce = stackalloc byte[12];
        _readIv.CopyTo(nonce);
        fragment[..8].CopyTo(nonce[4..]);
        Span<byte> aad = stackalloc byte[13];
        header[3..11].CopyTo(aad);
        aad[8] = header[0];
        header.Slice(1, 2).CopyTo(aad[9..]);
        BinaryPrimitives.WriteUInt16BigEndian(aad[11..], (ushort)plainLength);
        var plain = new byte[plainLength];
        try
        {
            _readCipher.Decrypt(nonce, fragment.Slice(8, plainLength), fragment[^16..], plain, aad);
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }

        return plain;
    }

    private void AppendTranscript(byte[] message) => _transcript.Write(message);

    private void AppendTranscriptMessage(byte type, byte[] body)
    {
        var header = new byte[HandshakeHeader];
        header[0] = type;
        WriteUInt24(header, 1, body.Length);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4), _currentWireSeq);
        WriteUInt24(header, 9, body.Length);
        _transcript.Write(header);
        _transcript.Write(body);
    }

    /// <summary>The TLS 1.2 PRF with SHA-256 (RFC 5246 section 5).</summary>
    internal static byte[] Prf(byte[] secret, string label, byte[] seed, int length)
    {
        var labelSeed = Concat(Encoding.ASCII.GetBytes(label), seed);
        var output = new byte[length];
        var a = labelSeed;
        var written = 0;
        while (written < length)
        {
            a = HMACSHA256.HashData(secret, a);
            var block = HMACSHA256.HashData(secret, Concat(a, labelSeed));
            var count = Math.Min(block.Length, length - written);
            block.AsSpan(0, count).CopyTo(output.AsSpan(written));
            written += count;
        }

        return output;
    }

    /// <summary>The first profile in the client's use_srtp list that this side also offers.</summary>
    private static ushort? ChooseSrtpProfile(byte[] data)
    {
        if (data.Length < 2)
        {
            return null;
        }

        var length = BinaryPrimitives.ReadUInt16BigEndian(data);
        for (var offset = 2; offset + 1 < 2 + length && offset + 1 < data.Length; offset += 2)
        {
            var profile = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));
            if (profile is SrtpAeadAes128Gcm or SrtpAes128CmSha1_80)
            {
                return profile;
            }
        }

        return null;
    }

    private static List<(ushort Type, byte[] Data)> ReadExtensions(ref Reader reader)
    {
        var list = new List<(ushort, byte[])>();
        if (reader.Remaining < 2)
        {
            return list;
        }

        var length = reader.UInt16();
        var end = reader.Position + length;
        while (reader.Ok && reader.Position + 4 <= end)
        {
            var type = reader.UInt16();
            list.Add((type, reader.Bytes(reader.UInt16())));
        }

        return list;
    }

    // As the server, the suite must match the key that signs the key exchange.
    private ushort LocalSuite => _certificate.IsRsa ? EcdheRsaAes128Gcm : EcdheEcdsaAes128Gcm;

    private static byte[] NewRandom()
    {
        var random = RandomNumberGenerator.GetBytes(32);
        BinaryPrimitives.WriteUInt32BigEndian(random, (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        return random;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var length = 0;
        foreach (var part in parts)
        {
            length += part.Length;
        }

        var result = new byte[length];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }

        return result;
    }

    private static void WriteExtension(List<byte> list, ushort type, byte[] data)
    {
        WriteUInt16(list, type);
        WriteUInt16(list, (ushort)data.Length);
        list.AddRange(data);
    }

    private static void WriteUInt16(List<byte> list, ushort value)
    {
        list.Add((byte)(value >> 8));
        list.Add((byte)value);
    }

    private static void WriteUInt24(List<byte> list, int value)
    {
        list.Add((byte)(value >> 16));
        list.Add((byte)(value >> 8));
        list.Add((byte)value);
    }

    private static void WriteUInt24(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 16);
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)value;
    }

    private static void WriteUInt48(Span<byte> buffer, ulong value)
    {
        for (var i = 0; i < 6; i++)
        {
            buffer[i] = (byte)(value >> (8 * (5 - i)));
        }
    }

    private static int ReadUInt24(byte[] buffer, int offset) => (buffer[offset] << 16) | (buffer[offset + 1] << 8) | buffer[offset + 2];

    private sealed class Reassembly(byte type, int length, ushort wireSeq)
    {
        public byte Type { get; } = type;

        public ushort WireSeq { get; } = wireSeq;

        public byte[] Body { get; } = new byte[length];

        public bool[] Received { get; } = new bool[length];

        public bool IsComplete => Array.IndexOf(Received, false) < 0;
    }

    /// <summary>Reads big-endian fields. A read past the end sets <see cref="Ok"/> to false and returns zeros.</summary>
    private struct Reader(byte[] data)
    {
        private readonly byte[] _data = data;

        public int Position { get; private set; }

        public bool Ok { get; private set; } = true;

        public readonly int Remaining => _data.Length - Position;

        public byte Byte() => Take(1) ? _data[Position - 1] : (byte)0;

        public ushort UInt16() => Take(2) ? BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(Position - 2)) : (ushort)0;

        public int UInt24() => Take(3) ? ReadUInt24(_data, Position - 3) : 0;

        public byte[] Bytes(int count) => Take(count) ? _data.AsSpan(Position - count, count).ToArray() : [];

        public void Skip(int count) => Take(count);

        private bool Take(int count)
        {
            if (!Ok || count < 0 || Position + count > _data.Length)
            {
                Ok = false;
                return false;
            }

            Position += count;
            return true;
        }
    }
}
