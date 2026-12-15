# WebRTC data channels

Starling implements WebRTC peer connections with data channels in managed .NET code. It negotiates one SCTP data channel section and connects over the standard ICE, DTLS and SCTP wire protocols. Audio and video are not supported: Starling rejects audio and video sections in a remote offer.

## Allow WebRTC for page script

WebRTC is off by default. Set `RenderOptions.WebRtc` to `WebRtcNetworkAccess.Allowed` to give page script `RTCPeerConnection`, `RTCDataChannel`, `RTCSessionDescription`, `RTCIceCandidate`, `RTCPeerConnectionIceEvent` and `RTCDataChannelEvent`. Frames use the setting of their top-level page. Without the setting the interfaces do not exist, and `RtcPeerConnection.Create` returns `NotAllowedError` and opens no socket.

Grant it only to pages you trust with these effects:

- The page learns the machine's local IP addresses from its own ICE candidates, and so does every remote peer it signals.
- The engine sends STUN and DTLS datagrams over UDP to any address the page or the remote peer names as a candidate or STUN server. Only the CSP `webrtc` directive and the port rule below restrict these datagrams.

## Page policies restrict connections

- **CSP `webrtc` directive.** A policy whose `webrtc` value is not the single keyword `'allow'` blocks connections (CSP Level 3, §4.3.1 and §6.2.1.1). A blocked connection gathers no candidates, contacts no remote candidate and reports a violation with an empty blocked URI. A report-only policy reports and does not block. `default-src` does not apply to WebRTC.
- **Bad ports.** ICE skips STUN servers and remote candidates on a port in the Fetch Standard bad-port list (§2.9), and ignores datagrams from those ports.
- **Relay policy.** `iceTransportPolicy: "relay"` prohibits every candidate, because Starling has no TURN client.

In every prohibited case, gathering still completes: the connection fires the end-of-candidates event, the `complete` gathering state and then a `null` candidate.

## Protocol support

| Layer | Standard | Starling behavior |
|---|---|---|
| Signaling | JSEP (RFC 8829), SDP (RFC 8866, RFC 8841) | Offers and answers one `UDP/DTLS/SCTP webrtc-datachannel` section with BUNDLE, trickle ICE and `max-message-size`. Rollback and implicit rollback of a local offer work. ICE restarts are rejected. |
| ICE | RFC 8445, RFC 8839, STUN (RFC 8489) | Full agent for UDP host and server-reflexive candidates. Role conflicts resolve by tie-breaker. Consent checks run every 2 seconds. The state is `disconnected` after 6 seconds without traffic and `failed` after 30 seconds. A remote candidate with a host name, such as an mDNS `.local` name, goes to the system resolver. |
| DTLS | DTLS 1.2 (RFC 6347), RFC 8827, RFC 8842 | ECDHE on P-256 with AES-128-GCM and the extended master secret. Both sides present a certificate. Each side checks the other certificate against the SDP fingerprint. The `use_srtp` extension is negotiated without SRTP keys, because some peers require it. |
| SCTP | RFC 9260 over DTLS (RFC 8261) | Fragmentation, ordered and unordered delivery, selective acknowledgments, retransmission and congestion control. Stream reset (RFC 6525) closes a channel. Partial reliability (RFC 3758) works in both directions: Starling abandons messages and sends FORWARD-TSN, and accepts FORWARD-TSN from the peer. |
| Channels | DCEP (RFC 8832), RFC 8831 | In-band and negotiated channels, the DTLS role rule for even and odd stream ids, and text, binary and empty messages. |

## Send limits

Each channel can buffer 16 MiB. `send()` throws `OperationError` when the message would take `bufferedAmount` above the limit. The largest message is the remote `max-message-size`, at most 16 MiB; a remote value of 0 leaves 16 MiB. `bufferedAmount` decreases when SCTP first transmits the data, and `bufferedamountlow` fires when it falls from above `bufferedAmountLowThreshold` to the threshold or below.

## Transport objects

`pc.sctp` is null until a description with a data channel section is set, and rollback restores the previous value. Its `transport` is the connection's single `RTCDtlsTransport`, whose `iceTransport` is the single bundled `RTCIceTransport` (component `rtp`). `sctp` becomes `connected` and fires `statechange` before any channel fires `open`. `maxChannels` is the smaller negotiated SCTP stream count, and a channel whose id is not below it fails with `data-channel-failure`. `maxMessageSize` follows the send limits below. The ICE transport reports its role, state, gathering state, candidates, ICE parameters and selected pair. A remote candidate signaled with an mDNS name keeps that name in the selected pair. A DTLS failure fires `error` on the DTLS transport with `dtls-failure`, or `fingerprint-failure` when the certificate does not match the SDP fingerprint, then `statechange`.

## Statistics

`getStats()` resolves an `RTCStatsReport` with the mandatory data channel stats of WebRTC §8.6: `peer-connection`, one `data-channel` per channel, and, once a data section is negotiated, `transport`, every `candidate-pair`, `local-candidate` and `remote-candidate`, and the local and remote `certificate`. Byte counts on `transport` and `candidate-pair` cover DTLS datagrams, not ICE checks. Round-trip times come from ICE check responses. Ids are stable for the same object and salted per connection. Stats stay available after `close()`. A `MediaStreamTrack` selector rejects with `InvalidAccessError`, because Starling negotiates no media.

## Channel errors

When the SCTP association aborts or DTLS fails, each open channel fires `error` with an `RTCErrorEvent` whose `error` is an `RTCError` with `errorDetail` `"sctp-failure"`, then `close`. `sctpCauseCode` is the first cause code in the remote ABORT, or null. A channel that gets no stream id when the transport starts fires `error` with `"data-channel-failure"`, then `close`. A graceful SCTP shutdown or a channel `close()` fires only `close`.

## Partial reliability

A channel with `maxRetransmits` abandons a message when it would need more retransmissions than the limit, so `0` sends it once. A channel with `maxPacketLifeTime` abandons a message that is still unacknowledged when the lifetime has passed since `send()`. An abandoned message counts as sent for `bufferedAmount`. A peer that does not advertise FORWARD-TSN support gets every message reliably.

## Limits

- Starling has no TURN client. A `turn:` or `turns:` server is validated and then ignored, and the `relay` transport policy gathers no candidates.
- Starling gathers no TCP candidates.
- Each connection creates a new ECDSA certificate with a 30-day lifetime.

## Code

The transport lives in `src/Starling.Net/WebRtc`. `RtcPeerConnection` holds the script-facing state. `src/Starling.Bindings/WebRtcBinding.cs` exposes it to page script. Its promise operations run in call order as tasks on the page's event loop. An open connection does not keep the page busy. A `TransportLoop` runs ICE, DTLS and SCTP on one queue per connection. The loop posts state changes and messages to the page's event loop through `ScriptTaskHost`.
