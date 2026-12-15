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
- **Relay policy.** `iceTransportPolicy: "relay"` gathers only relay candidates from TURN servers. Without a usable TURN server, the connection gathers no candidates.

In every prohibited case, gathering still completes: the connection fires the end-of-candidates event, the `complete` gathering state and then a `null` candidate.

## Protocol support

| Layer | Standard | Starling behavior |
|---|---|---|
| Signaling | JSEP (RFC 9429), SDP (RFC 8866, RFC 8841) | Offers and answers one `UDP/DTLS/SCTP webrtc-datachannel` section with BUNDLE, trickle ICE and `max-message-size`. Rollback and implicit rollback of a local offer work. `restartIce()` and `createOffer({ iceRestart: true })` restart ICE, as described below. |
| ICE | RFC 8445, RFC 8839, STUN (RFC 8489) | Full agent for UDP host and server-reflexive candidates. Role conflicts resolve by tie-breaker. Consent checks run every 2 seconds. The state is `disconnected` after 6 seconds without traffic and `failed` after 30 seconds. A remote candidate with a host name, such as an mDNS `.local` name, goes to the system resolver. |
| DTLS | DTLS 1.2 (RFC 6347), RFC 8827, RFC 8842 | ECDHE on P-256 with AES-128-GCM and the extended master secret. The cipher suite is ECDHE_ECDSA or ECDHE_RSA, by the type of certificate key. Both sides present a certificate. Each side checks the other certificate against the SDP fingerprint. The `use_srtp` extension is negotiated without SRTP keys, because some peers require it. |
| SCTP | RFC 9260 over DTLS (RFC 8261) | Fragmentation, ordered and unordered delivery, selective acknowledgments, retransmission and congestion control. Stream reset (RFC 6525) closes a channel. Partial reliability (RFC 3758) works in both directions: Starling abandons messages and sends FORWARD-TSN, and accepts FORWARD-TSN from the peer. |
| Channels | DCEP (RFC 8832), RFC 8831 | In-band and negotiated channels, the DTLS role rule for even and odd stream ids, and text, binary and empty messages. |

## Send limits

Each channel can buffer 16 MiB. `send()` throws `OperationError` when the message would take `bufferedAmount` above the limit. The largest message is the remote `max-message-size`, at most 16 MiB; a remote value of 0 leaves 16 MiB. `bufferedAmount` decreases when SCTP first transmits the data, and `bufferedamountlow` fires when it falls from above `bufferedAmountLowThreshold` to the threshold or below.

## Transport objects

Starling advertises SCTP port 5000 for the first association. It sends packets to the peer's `a=sctp-port` value, independent of the UDP port. A new SCTP port replaces the association and closes its channels. Port zero closes the association without starting another one (RFC 8841 sections 5 and 9.3).

`pc.sctp` is null until a description with a data channel section is set, and rollback restores the previous value. Its `transport` is the connection's single `RTCDtlsTransport`, whose `iceTransport` is the single bundled `RTCIceTransport` (component `rtp`). `sctp` becomes `connected` and fires `statechange` before any channel fires `open`. `maxChannels` is the smaller negotiated SCTP stream count, and a channel whose id is not below it fails with `data-channel-failure`. `maxMessageSize` follows the send limits below. The ICE transport reports its role, state, gathering state, candidates, ICE parameters and selected pair. Data can flow on a valid pair before nomination, so a channel can open first. The selected pair, `selectedcandidatepairchange` and the `transport` stats' `selectedCandidatePairId` appear only once the pair is nominated (RFC 8445 section 8.1.1), so the selected pair's stats always report `nominated: true`. A remote candidate signaled with an mDNS name keeps that name in the selected pair. A DTLS failure fires `error` on the DTLS transport with `dtls-failure`, or `fingerprint-failure` when the certificate does not match the SDP fingerprint, then `statechange`.

## ICE restarts keep open channels

`restartIce()` fires `negotiationneeded`, and the next offer has new ICE credentials. `createOffer({ iceRestart: true })` does the same for one offer. An answer to a restart offer also has new credentials (JSEP, RFC 9429 section 5.3.3). This applies when `setLocalDescription()` creates the offer or answer implicitly. Each restart gathers candidates on new sockets under the new username fragment, as libwebrtc does, so a peer cannot confuse them with the previous generation's candidates.

The new checks start when the answer is applied. Until the new checklist nominates a pair, data keeps using the old selected pair. The remote's consent checks with the old credentials get answers on that pair only, and only until a check of the new generation succeeds. After that, and on any other path, they get a 401 error response (STUN, RFC 8489 section 9.2.4), so the remote stops treating the old pair as a reason to leave new pairs unchecked. Checks that arrive with the credentials of a pending restart offer get answers, and they become triggered checks when the answer is applied (RFC 8445 section 7.3.1.4). While no new pair is selected, Starling repeats a check on its best valid pair every 500 ms so that the remote can nominate it. The DTLS and SCTP association, the channels and the ICE roles do not change, so open channels deliver messages before, during and after the restart. A restart that finds no new pair leaves the old pair in use while it keeps consent. When the new pair is selected, Starling closes the old sockets. A restart after `failed` starts checking again.

A rollback of a restart offer keeps the old credentials, candidates and sockets, and `negotiationneeded` fires again until an answer completes the restart. Candidates for a restart offer from the peer wait for that offer's answer.

## Statistics

`getStats()` resolves an `RTCStatsReport` with the mandatory data channel stats of WebRTC §8.6: `peer-connection`, one `data-channel` per channel, and, once a data section is negotiated, `transport`, every `candidate-pair`, `local-candidate` and `remote-candidate`, and the local and remote `certificate`. Byte counts on `transport` and `candidate-pair` cover DTLS datagrams, not ICE checks. Round-trip times come from ICE check responses. Ids are stable for the same object and salted per connection. Stats stay available after `close()`. A `MediaStreamTrack` selector rejects with `InvalidAccessError`, because Starling negotiates no media.

## TURN relays over UDP

Each `turn:` URL in `iceServers` gets a TURN allocation (RFC 8656) over UDP, whose relayed address becomes a `relay` candidate. Starling authenticates with the long-term credential mechanism of RFC 8489 §9.2, refreshes the allocation and its permissions, and sends ICE checks and DTLS through Send and Data indications. It releases the allocation when the connection closes. A server that rejects the credential or does not answer gives no candidate, and gathering completes without it. The username and credential do not appear in `RtcIceServer.ToString()`.

A local relay candidate reports the `turn:` URL it came from as `url` and `udp` as `relayProtocol`, and a local server-reflexive candidate reports its `stun:` URL. The `icecandidate` event's `url` matches. The `local-candidate` stats carry the same `url` and `relayProtocol`, and `remote-candidate` stats carry neither.

## Certificates can be generated and reused

`RTCPeerConnection.generateCertificate()` resolves an `RTCCertificate` for ECDSA on P-256, or for RSASSA-PKCS1-v1_5 with SHA-256, the exponent 65537 and a 1024 to 8192 bit modulus. Other algorithms reject with `NotSupportedError`. Key generation runs off the script thread. The lifetime is 30 days, or the `expires` member in milliseconds, capped at 365 days. `getFingerprints()` returns one SHA-256 fingerprint in lowercase hex.

The first entry of `RTCConfiguration.certificates` authenticates the DTLS association, and its fingerprint goes in the SDP. The constructor throws `InvalidAccessError` for an expired certificate or one from another origin. `setConfiguration()` throws `InvalidModificationError` unless the list holds the same objects in the same order. `getConfiguration()` returns those objects. With an empty list, the connection generates an ECDSA certificate with a 30-day lifetime, which `getConfiguration()` does not list.

## Channel errors

When the SCTP association aborts or DTLS fails, each open channel fires `error` with an `RTCErrorEvent` whose `error` is an `RTCError` with `errorDetail` `"sctp-failure"`, then `close`. `sctpCauseCode` is the first cause code in the remote ABORT, or null. A channel that gets no stream id when the transport starts fires `error` with `"data-channel-failure"`, then `close`. A graceful SCTP shutdown or a channel `close()` fires only `close`.

## Partial reliability

A channel with `maxRetransmits` abandons a message when it would need more retransmissions than the limit, so `0` sends it once. A channel with `maxPacketLifeTime` abandons a message that is still unacknowledged when the lifetime has passed since `send()`. An abandoned message counts as sent for `bufferedAmount`. A peer that does not advertise FORWARD-TSN support gets every message reliably.

## Limits

- TURN runs over UDP only. A `turns:` URL or `?transport=tcp` is validated and then ignored. Starling does not use TURN channels (ChannelBind), so every relayed datagram carries a Send or Data indication header of 36 bytes or more.
- The password is used as the long-term credential without SASLprep (RFC 8265), so a password with characters that SASLprep changes does not authenticate.
- Starling gathers no TCP candidates.
- An `RTCCertificate` cannot be stored or posted, because structured clone does not support it.

## Code

The transport lives in `src/Starling.Net/WebRtc`. `RtcPeerConnection` holds the script-facing state. `src/Starling.Bindings/WebRtcBinding.cs` exposes it to page script. Its promise operations run in call order as tasks on the page's event loop. An open connection does not keep the page busy. A `TransportLoop` runs ICE, DTLS and SCTP on one queue per connection. The loop posts state changes and messages to the page's event loop through `ScriptTaskHost`.
