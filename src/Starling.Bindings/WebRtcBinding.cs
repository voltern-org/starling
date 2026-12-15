// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Hosting;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Net.WebRtc;
using Starling.Net.WebSockets;

namespace Starling.Bindings;

/// <summary>
/// Installs <c>RTCPeerConnection</c>, <c>RTCDataChannel</c> and their
/// description, candidate and event interfaces (WebRTC: Real-Time
/// Communication in Browsers) when the host allows WebRTC for the document.
/// Without that permission the interfaces do not exist.
/// </summary>
/// <remarks>
/// The promise operations run in order as tasks on the page's event loop, as
/// the specification's operations chain does. An open connection does not
/// hold the page busy.
/// </remarks>
public static class WebRtcBinding
{
    /// <summary>Installs the interfaces when <see cref="DocumentWebRtc"/> allows
    /// WebRTC for <paramref name="document"/>. Requires <see cref="WebSocketBinding"/> in the realm.</summary>
    public static void Install(JsRuntime runtime, Document document)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(document);
        if (DocumentWebRtc.For(document) != WebRtcNetworkAccess.Allowed)
        {
            return;
        }

        var realm = runtime.Realm;
        IdlInterfaces.RegisterWrapper<RtcPeerConnection>(realm, NewEventTargetWrapper);
        IdlInterfaces.RegisterWrapper<RtcDataChannel>(realm, NewEventTargetWrapper);
        IdlInterfaces.RegisterWrapper<RtcIceTransport>(realm, NewEventTargetWrapper);
        IdlInterfaces.RegisterWrapper<RtcDtlsTransport>(realm, NewEventTargetWrapper);
        IdlInterfaces.RegisterWrapper<RtcSctpTransport>(realm, NewEventTargetWrapper);
        WebRtcBindings.Install(realm);
        RtcErrorInterface.Install(realm);
        Generated.DeclarativeMembersGenerated.Install(realm, "RTCPeerConnection");
        Generated.DeclarativeMembersGenerated.Install(realm, "RTCDataChannel");
        Generated.DeclarativeMembersGenerated.Install(realm, "RTCIceTransport");
        Generated.DeclarativeMembersGenerated.Install(realm, "RTCDtlsTransport");
        Generated.DeclarativeMembersGenerated.Install(realm, "RTCSctpTransport");
        EventTargetBinding.DefineEventHandlerAccessor(realm, IdlInterfaces.ExistingPrototype(realm, "RTCDataChannel"), "message", reflectWindow: false);

        IdlInterfaces.PlatformObject NewEventTargetWrapper(JsObject prototype, object implementation)
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, implementation);
            EventTargetBinding.BindWrapper(wrapper, new InMemoryEventTarget());
            return wrapper;
        }
    }
}

/// <summary>The <c>RTCPeerConnectionIceEvent</c> interface.</summary>
internal sealed class RtcPeerConnectionIceEvent(string type, EventInit init, RtcIceCandidate? candidate, string? url) : Event(type, init)
{
    public RtcIceCandidate? Candidate { get; } = candidate;

    public string? Url { get; } = url;
}

/// <summary>The <c>RTCDataChannelEvent</c> interface.</summary>
internal sealed class RtcDataChannelEvent(string type, EventInit init, RtcDataChannel channel) : Event(type, init)
{
    public RtcDataChannel Channel { get; } = channel;
}

internal static partial class WebRtcBindings
{
    private static partial Func<RtcPeerConnection> ConstructRTCPeerConnection(JsRealm realm, JsValue[] args)
    {
        var configuration = ToConfiguration(realm, IdlMarshal.Argument(args, 0));
        return () =>
        {
            var page = WebSocketBinding.Page(realm);
            var document = page.Document;
            var documentOrigin = EnvironmentOrigins.Of(realm, document);
            var origin = documentOrigin.Serialize();
            RtcPeerConnection? connection = null;
            var created = RtcPeerConnection.Create(DocumentWebRtc.For(document), configuration, documentOrigin, page.Host, TimeProvider.System,
                () =>
                {
                    // CSP §4.3.1 "Should RTC connections be blocked for global?"
                    var verdict = EnvironmentPolicies.Of(realm, document).CheckWebRtc();
                    CspReporting.Queue(document, null, verdict.Violations);
                    return verdict.Blocked;
                },
                ev => Dispatch(realm, connection!, origin, ev));
            if (created.IsErr)
            {
                throw Failure(realm, created.Error);
            }

            connection = created.Value;
            return connection;
        };
    }

    private static partial JsValue RTCPeerConnectionCreateOffer(JsRealm realm, RtcPeerConnection self, JsValue[] args)
    {
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "RTCOfferOptions");
        var iceRestart = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, options, "iceRestart"));
        return Chain(realm, () => Description(realm, RTCSdpType.Offer, Unwrap(realm, self.CreateOffer(iceRestart))));
    }

    private static partial JsValue RTCPeerConnectionRestartIce(JsRealm realm, RtcPeerConnection self, JsObject wrapper)
    {
        self.RestartIce();
        return JsValue.Undefined;
    }

    private static partial JsValue RTCPeerConnectionCreateAnswer(JsRealm realm, RtcPeerConnection self, JsValue[] args) =>
        Chain(realm, () => Description(realm, RTCSdpType.Answer, Unwrap(realm, self.CreateAnswer())));

    private static partial JsValue RTCPeerConnectionSetLocalDescription(JsRealm realm, RtcPeerConnection self, JsValue[] args)
    {
        var init = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "RTCLocalSessionDescriptionInit");
        var sdp = DescriptionSdp(realm, init);
        var typeValue = IdlMarshal.DictionaryMember(realm, init, "type");
        RTCSdpType? type = typeValue.IsUndefined ? null : ToSdpType(realm, typeValue);
        return Chain(realm, () => Check(realm, self.SetLocalDescription(type, sdp)));
    }

    private static partial JsValue RTCPeerConnectionSetRemoteDescription(JsRealm realm, RtcPeerConnection self, JsValue[] args)
    {
        var init = IdlMarshal.ToDictionary(realm, args[0], "RTCSessionDescriptionInit");
        var sdp = DescriptionSdp(realm, init);
        var type = ToSdpType(realm, IdlMarshal.RequiredMember(realm, init, "RTCSessionDescriptionInit", "type"));
        return Chain(realm, () => Check(realm, self.SetRemoteDescription(type, sdp)));
    }

    private static partial JsValue RTCPeerConnectionAddIceCandidate(JsRealm realm, RtcPeerConnection self, JsValue[] args)
    {
        var (candidate, sdpMid, sdpMLineIndex, usernameFragment) = ToCandidateInit(realm, IdlMarshal.Argument(args, 0));
        if (candidate.Length > 0 && sdpMid is null && sdpMLineIndex is null)
        {
            throw new JsThrow(realm.NewTypeError("A candidate needs an sdpMid or an sdpMLineIndex."));
        }

        return Chain(realm, () => Check(realm, self.AddIceCandidate(candidate, sdpMid, sdpMLineIndex, usernameFragment)));
    }

    private static partial JsValue RTCPeerConnectionSignalingState(JsRealm realm, RtcPeerConnection self, JsObject wrapper) =>
        JsValue.String(RtcStateNames.Of(self.SignalingState));

    private static partial JsValue RTCPeerConnectionIceGatheringState(JsRealm realm, RtcPeerConnection self, JsObject wrapper) =>
        JsValue.String(RtcStateNames.Of(self.IceGatheringState));

    private static partial JsValue RTCPeerConnectionIceConnectionState(JsRealm realm, RtcPeerConnection self, JsObject wrapper) =>
        JsValue.String(RtcStateNames.Of(self.IceConnectionState));

    private static partial JsValue RTCPeerConnectionConnectionState(JsRealm realm, RtcPeerConnection self, JsObject wrapper) =>
        JsValue.String(RtcStateNames.Of(self.ConnectionState));

    private static partial JsValue RTCPeerConnectionCanTrickleIceCandidates(JsRealm realm, RtcPeerConnection self, JsObject wrapper) =>
        self.CanTrickleIceCandidates is { } value ? JsValue.Boolean(value) : JsValue.Null;

    private static partial JsValue RTCPeerConnectionGetConfiguration(JsRealm realm, RtcPeerConnection self, JsObject wrapper)
    {
        var configuration = self.Configuration;
        var servers = new List<JsValue>();
        foreach (var server in configuration.IceServers)
        {
            var members = new List<(string, JsValue)> { ("urls", IdlMarshal.WrapStringArray(realm, server.Urls)) };
            if (server.Username is { } username)
            {
                members.Add(("username", JsValue.String(username)));
            }

            if (server.Credential is { } credential)
            {
                members.Add(("credential", JsValue.String(credential)));
            }

            servers.Add(Dictionary(realm, members));
        }

        return Dictionary(realm,
        [
            ("iceServers", NodeBindings.MakeArray(realm, servers)),
            ("iceTransportPolicy", JsValue.String(configuration.IceTransportPolicy)),
            ("bundlePolicy", JsValue.String(configuration.BundlePolicy)),
            ("rtcpMuxPolicy", JsValue.String(configuration.RtcpMuxPolicy)),
            ("certificates", NodeBindings.MakeArray(realm, [.. configuration.Certificates.Select(certificate => IdlInterfaces.Wrap(realm, certificate))])),
            ("iceCandidatePoolSize", JsValue.Number(configuration.IceCandidatePoolSize)),
        ]);
    }

    private static partial JsValue RTCPeerConnectionStaticGenerateCertificate(JsRealm realm, JsValue[] args)
    {
        var keygenAlgorithm = WebCryptoConversions.AlgorithmIdentifier(realm, args[0]);
        var lifetime = 2_592_000_000UL;
        if (keygenAlgorithm.IsObject)
        {
            var expiration = IdlMarshal.ToDictionary(realm, keygenAlgorithm, "RTCCertificateExpiration");
            var expires = IdlMarshal.DictionaryMember(realm, expiration, "expires");
            if (!expires.IsUndefined)
            {
                lifetime = IdlMarshal.ToUnsignedLongLongEnforceRange(realm, expires);
            }
        }

        var algorithm = WebCryptoConversions.KeyGen(realm, keygenAlgorithm);
        var page = WebSocketBinding.Page(realm);
        var origin = EnvironmentOrigins.Of(realm, page.Document);
        var promise = new JsPromise(realm.PromisePrototype);
        var pending = page.Host.TrackPending();

        // RSA key generation can take a second, so it runs off the script thread.
        _ = Task.Run(() =>
        {
            var generated = RtcCertificate.Generate(algorithm, lifetime, origin, TimeProvider.System);
            page.Host.PostTask(() =>
            {
                pending.Dispose();
                if (generated.IsOk)
                {
                    PromiseCtor.Resolve(realm, promise, IdlInterfaces.Wrap(realm, generated.Value));
                }
                else
                {
                    PromiseCtor.Reject(realm, promise, Failure(realm, generated.Error).Value);
                }
            });
        }, CancellationToken.None);
        return JsValue.Object(promise);
    }

    private static partial JsValue RTCCertificateExpires(JsRealm realm, RtcCertificate self, JsObject wrapper) =>
        JsValue.Number(self.Expires);

    private static partial JsValue RTCCertificateGetFingerprints(JsRealm realm, RtcCertificate self, JsObject wrapper)
    {
        var fingerprints = new List<JsValue>();
        foreach (var (algorithm, value) in self.Fingerprints())
        {
            fingerprints.Add(Dictionary(realm, [("algorithm", JsValue.String(algorithm)), ("value", JsValue.String(value))]));
        }

        return NodeBindings.MakeArray(realm, fingerprints);
    }

    private static partial JsValue RTCPeerConnectionSetConfiguration(JsRealm realm, RtcPeerConnection self, JsValue[] args)
    {
        var configuration = ToConfiguration(realm, IdlMarshal.Argument(args, 0));
        return Check(realm, self.SetConfiguration(configuration));
    }

    private static partial JsValue RTCPeerConnectionCreateDataChannel(JsRealm realm, RtcPeerConnection self, JsValue[] args)
    {
        var label = IdlMarshal.ToUsvString(realm, args[0]);
        var init = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "RTCDataChannelInit");
        var id = OptionalEnforced(realm, IdlMarshal.DictionaryMember(realm, init, "id"), ushort.MaxValue);
        var maxPacketLifeTime = OptionalEnforced(realm, IdlMarshal.DictionaryMember(realm, init, "maxPacketLifeTime"), ushort.MaxValue);
        var maxRetransmits = OptionalEnforced(realm, IdlMarshal.DictionaryMember(realm, init, "maxRetransmits"), ushort.MaxValue);
        var negotiated = JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, init, "negotiated"));
        var orderedValue = IdlMarshal.DictionaryMember(realm, init, "ordered");
        var protocolValue = IdlMarshal.DictionaryMember(realm, init, "protocol");
        var options = new RtcDataChannelOptions(label)
        {
            Ordered = orderedValue.IsUndefined || JsValue.ToBoolean(orderedValue),
            MaxPacketLifeTime = (ushort?)maxPacketLifeTime,
            MaxRetransmits = (ushort?)maxRetransmits,
            Protocol = protocolValue.IsUndefined ? "" : IdlMarshal.ToUsvString(realm, protocolValue),
            Negotiated = negotiated,
            // WebRTC §6.1: the id is ignored unless the channel is negotiated.
            Id = negotiated ? (ushort?)id : null,
        };
        var created = self.CreateDataChannel(options);
        return created.IsOk ? IdlInterfaces.Wrap(realm, created.Value) : throw Failure(realm, created.Error);
    }

    private static partial JsValue RTCDataChannelSend(JsRealm realm, RtcDataChannel self, JsValue[] args)
    {
        var data = args[0];
        RtcError? error;
        if (IdlInterfaces.Unwrap<WebBlob>(data) is { } blob)
        {
            error = self.TrySend(blob.Bytes);
        }
        else if (data.IsObject && data.AsObject is JsArrayBuffer { IsShared: false } or JsDataView { Buffer.IsShared: false } or JsTypedArray { Buffer.IsShared: false })
        {
            error = self.TrySend(IdlMarshal.ToBufferSource(realm, data).ReadBytes.ToArray());
        }
        else
        {
            error = self.TrySend(IdlMarshal.ToUsvString(realm, data));
        }

        return Check(realm, error);
    }

    private static partial JsValue GetRTCDataChannelBufferedAmountLowThreshold(JsRealm realm, RtcDataChannel self, JsObject wrapper) =>
        JsValue.Number(self.BufferedAmountLowThreshold);

    private static partial void SetRTCDataChannelBufferedAmountLowThreshold(JsRealm realm, RtcDataChannel self, JsObject wrapper, JsValue value) =>
        self.BufferedAmountLowThreshold = unchecked((uint)IdlMarshal.ToUnsignedLongEnforceRange(realm, value));

    private static partial Func<RtcSessionDescription> ConstructRTCSessionDescription(JsRealm realm, JsValue[] args)
    {
        var init = IdlMarshal.ToDictionary(realm, args[0], "RTCSessionDescriptionInit");
        var sdp = DescriptionSdp(realm, init);
        var type = ToSdpType(realm, IdlMarshal.RequiredMember(realm, init, "RTCSessionDescriptionInit", "type"));
        return () => new RtcSessionDescription(type, sdp);
    }

    private static partial JsValue RTCSessionDescriptionToJSON(JsRealm realm, RtcSessionDescription self, JsObject wrapper) =>
        Description(realm, self.Type, self.Sdp);

    private static partial Func<RtcIceCandidate> ConstructRTCIceCandidate(JsRealm realm, JsValue[] args)
    {
        var (candidate, sdpMid, sdpMLineIndex, usernameFragment) = ToCandidateInit(realm, IdlMarshal.Argument(args, 0));
        if (sdpMid is null && sdpMLineIndex is null)
        {
            throw new JsThrow(realm.NewTypeError("An RTCIceCandidate needs an sdpMid or an sdpMLineIndex."));
        }

        return () => new RtcIceCandidate(candidate, sdpMid, sdpMLineIndex, usernameFragment);
    }

    private static partial JsValue RTCIceCandidateToJSON(JsRealm realm, RtcIceCandidate self, JsObject wrapper) =>
        Dictionary(realm,
        [
            ("candidate", JsValue.String(self.Candidate)),
            ("sdpMid", IdlMarshal.WrapString(self.SdpMid)),
            ("sdpMLineIndex", self.SdpMLineIndex is { } index ? JsValue.Number(index) : JsValue.Null),
            ("usernameFragment", IdlMarshal.WrapString(self.UsernameFragment)),
        ]);

    private static partial JsValue RTCIceCandidateComponent(JsRealm realm, RtcIceCandidate self, JsObject wrapper) =>
        Name(self.Component switch { RTCIceComponent.Rtp => "rtp", RTCIceComponent.Rtcp => "rtcp", _ => null });

    private static partial JsValue RTCIceCandidateProtocol(JsRealm realm, RtcIceCandidate self, JsObject wrapper) =>
        Name(self.Protocol switch { RTCIceProtocol.Udp => "udp", RTCIceProtocol.Tcp => "tcp", _ => null });

    private static partial JsValue RTCIceCandidateType(JsRealm realm, RtcIceCandidate self, JsObject wrapper) =>
        Name(self.Type switch
        {
            Net.WebRtc.RTCIceCandidateType.Host => "host",
            Net.WebRtc.RTCIceCandidateType.Srflx => "srflx",
            Net.WebRtc.RTCIceCandidateType.Prflx => "prflx",
            Net.WebRtc.RTCIceCandidateType.Relay => "relay",
            _ => null,
        });

    private static partial JsValue RTCIceCandidateTcpType(JsRealm realm, RtcIceCandidate self, JsObject wrapper) =>
        Name(TcpTypeName(self.TcpType));

    private static partial JsValue RTCIceCandidateRelayProtocol(JsRealm realm, RtcIceCandidate self, JsObject wrapper) =>
        Name(RelayProtocolName(self.RelayProtocol));

    private static string? TcpTypeName(RTCIceTcpCandidateType? type) => type switch
    {
        RTCIceTcpCandidateType.Active => "active",
        RTCIceTcpCandidateType.Passive => "passive",
        RTCIceTcpCandidateType.So => "so",
        _ => null,
    };

    private static string? RelayProtocolName(RTCIceServerTransportProtocol? protocol) => protocol switch
    {
        RTCIceServerTransportProtocol.Udp => "udp",
        RTCIceServerTransportProtocol.Tcp => "tcp",
        RTCIceServerTransportProtocol.Tls => "tls",
        _ => null,
    };

    private static partial Func<RtcPeerConnectionIceEvent> ConstructRTCPeerConnectionIceEvent(JsRealm realm, JsValue[] args)
    {
        var type = IdlMarshal.ToDomString(realm, args[0]);
        var init = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "RTCPeerConnectionIceEventInit");
        var eventInit = EventTargetBinding.ReadInit(init is null ? JsValue.Undefined : JsValue.Object(init));
        var candidateValue = IdlMarshal.DictionaryMember(realm, init, "candidate");
        var candidate = candidateValue.IsNullish
            ? null
            : IdlInterfaces.Unwrap<RtcIceCandidate>(candidateValue) ?? throw new JsThrow(realm.NewTypeError("candidate is not of type 'RTCIceCandidate'."));
        var urlValue = IdlMarshal.DictionaryMember(realm, init, "url");
        var url = urlValue.IsNullish ? null : IdlMarshal.ToDomString(realm, urlValue);
        return () => new RtcPeerConnectionIceEvent(type, eventInit, candidate, url);
    }

    private static partial Func<RtcDataChannelEvent> ConstructRTCDataChannelEvent(JsRealm realm, JsValue[] args)
    {
        var type = IdlMarshal.ToDomString(realm, args[0]);
        var init = IdlMarshal.ToDictionary(realm, args[1], "RTCDataChannelEventInit");
        var eventInit = EventTargetBinding.ReadInit(init is null ? JsValue.Undefined : JsValue.Object(init));
        var channel = IdlInterfaces.Unwrap<RtcDataChannel>(IdlMarshal.RequiredMember(realm, init, "RTCDataChannelEventInit", "channel"))
            ?? throw new JsThrow(realm.NewTypeError("channel is not of type 'RTCDataChannel'."));
        return () => new RtcDataChannelEvent(type, eventInit, channel);
    }

    private static partial Func<RtcErrorEvent> ConstructRTCErrorEvent(JsRealm realm, JsValue[] args)
    {
        var type = IdlMarshal.ToDomString(realm, args[0]);
        var init = IdlMarshal.ToDictionary(realm, args[1], "RTCErrorEventInit");
        var eventInit = EventTargetBinding.ReadInit(init is null ? JsValue.Undefined : JsValue.Object(init));
        var error = IdlMarshal.RequiredMember(realm, init, "RTCErrorEventInit", "error");
        if (!RtcErrorInterface.Is(error))
        {
            throw new JsThrow(realm.NewTypeError("error is not of type 'RTCError'."));
        }

        return () => new RtcErrorEvent(type, eventInit, error.AsObject);
    }

    private static partial JsValue RTCIceTransportGetLocalCandidates(JsRealm realm, RtcIceTransport self, JsObject wrapper) =>
        Candidates(realm, self.LocalCandidates);

    private static partial JsValue RTCIceTransportGetRemoteCandidates(JsRealm realm, RtcIceTransport self, JsObject wrapper) =>
        Candidates(realm, self.RemoteCandidates);

    private static partial JsValue RTCIceTransportGetSelectedCandidatePair(JsRealm realm, RtcIceTransport self, JsObject wrapper) =>
        self.SelectedCandidatePair is { } pair ? IdlInterfaces.Wrap(realm, pair) : JsValue.Null;

    private static partial JsValue RTCIceTransportGetLocalParameters(JsRealm realm, RtcIceTransport self, JsObject wrapper) =>
        Parameters(realm, self.LocalParameters);

    private static partial JsValue RTCIceTransportGetRemoteParameters(JsRealm realm, RtcIceTransport self, JsObject wrapper) =>
        Parameters(realm, self.RemoteParameters);

    private static partial JsValue RTCDtlsTransportGetRemoteCertificates(JsRealm realm, RtcDtlsTransport self, JsObject wrapper)
    {
        var buffers = new List<JsValue>(self.RemoteCertificates.Count);
        foreach (var der in self.RemoteCertificates)
        {
            buffers.Add(JsValue.Object(ArrayBufferCtor.FromBytes(realm, der)));
        }

        return NodeBindings.MakeArray(realm, buffers);
    }

    private static JsValue Candidates(JsRealm realm, IReadOnlyList<RtcIceCandidate> candidates)
    {
        var items = new List<JsValue>(candidates.Count);
        foreach (var candidate in candidates)
        {
            items.Add(IdlInterfaces.Wrap(realm, candidate));
        }

        return NodeBindings.MakeArray(realm, items);
    }

    private static JsValue Parameters(JsRealm realm, RtcIceParameters? parameters) =>
        parameters is null
            ? JsValue.Null
            : Dictionary(realm, [("usernameFragment", JsValue.String(parameters.UsernameFragment)), ("password", JsValue.String(parameters.Password))]);

    private static partial JsValue RTCPeerConnectionGetStats(JsRealm realm, RtcPeerConnection self, JsObject wrapper, Html.MediaCapture.MediaStreamTrack? selector)
    {
        if (selector is not null)
        {
            // WebRTC §8.2: data-only connections have no sender or receiver for a track.
            throw DomExceptionBinding.Throw(realm, "InvalidAccessError", "No RTCRtpSender or RTCRtpReceiver sends or receives this track.");
        }

        return Chain(realm, () => Report(realm, self.GetStats()));
    }

    private static partial void InstallRTCStatsReportMaplike(JsRealm realm, JsObject prototype)
    {
        // Web IDL §3.7.11: the iterators are Map iterators over a backing Map.
        RtcStatsReport Self(JsValue thisValue, string name) => IdlMarshal.Receiver<RtcStatsReport>(realm, thisValue, "RTCStatsReport", name);

        JsValue Iterate(JsValue thisValue, string name, MapIteratorKind kind) =>
            JsValue.Object(new JsMapIterator(realm, Self(thisValue, name).Entries, kind));

        IdlInterfaces.Getter(realm, prototype, "size", thisValue => JsValue.Number(Self(thisValue, "size").Entries.Count));
        var entries = new JsNativeFunction(realm, "entries", 0, (thisValue, _) => Iterate(thisValue, "entries", MapIteratorKind.KeyAndValue));
        prototype.DefineOwnProperty("entries", PropertyDescriptor.Data(JsValue.Object(entries), writable: true, enumerable: true, configurable: true));
        prototype.DefineOwnProperty(SymbolCtor.Iterator, PropertyDescriptor.Data(JsValue.Object(entries), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.Operation(realm, prototype, "keys", 0, (thisValue, _) => Iterate(thisValue, "keys", MapIteratorKind.Key));
        IdlInterfaces.Operation(realm, prototype, "values", 0, (thisValue, _) => Iterate(thisValue, "values", MapIteratorKind.Value));
        IdlInterfaces.Operation(realm, prototype, "forEach", 1, (thisValue, args) =>
        {
            var self = Self(thisValue, "forEach");
            var callback = IdlMarshal.Argument(args, 0);
            if (!AbstractOperations.IsCallable(callback))
            {
                throw new JsThrow(realm.NewTypeError("RTCStatsReport.forEach: the callback is not a function."));
            }

            var thisArg = IdlMarshal.Argument(args, 1);
            foreach (var (key, value) in self.Entries.LiveEntries().ToArray())
            {
                AbstractOperations.Call(realm.ActiveVm, callback, thisArg, [value, key, thisValue]);
            }

            return JsValue.Undefined;
        });
        IdlInterfaces.Operation(realm, prototype, "get", 1, (thisValue, args) =>
        {
            var self = Self(thisValue, "get");
            IdlMarshal.RequireArguments(realm, args, 1, "RTCStatsReport", "get");
            return self.Entries.Get(JsValue.String(IdlMarshal.ToDomString(realm, args[0])));
        });
        IdlInterfaces.Operation(realm, prototype, "has", 1, (thisValue, args) =>
        {
            var self = Self(thisValue, "has");
            IdlMarshal.RequireArguments(realm, args, 1, "RTCStatsReport", "has");
            return JsValue.Boolean(self.Entries.Has(JsValue.String(IdlMarshal.ToDomString(realm, args[0]))));
        });
    }

    private static JsValue Report(JsRealm realm, IReadOnlyList<RtcStats> stats)
    {
        ((JsGlobalObject)realm.GlobalObject).EnsureInstalled("Map");
        var map = new JsMap(realm);
        foreach (var entry in stats)
        {
            map.Set(JsValue.String(entry.Id), StatsObject(realm, entry));
        }

        return IdlInterfaces.Wrap(realm, new RtcStatsReport(map));
    }

    /// <summary>Converts one stats dictionary to a JS object: the <c>RTCStats</c> members,
    /// then the derived members in lexicographic order (Web IDL §3.2.18). Absent members are omitted.</summary>
    private static JsValue StatsObject(JsRealm realm, RtcStats stats)
    {
        var members = new List<(string Name, JsValue Value)>
        {
            ("id", JsValue.String(stats.Id)),
            ("timestamp", JsValue.Number(stats.Timestamp)),
            ("type", JsValue.String(stats.Type)),
        };
        switch (stats)
        {
            case RtcPeerConnectionStats connection:
                members.Add(("dataChannelsClosed", JsValue.Number(connection.DataChannelsClosed)));
                members.Add(("dataChannelsOpened", JsValue.Number(connection.DataChannelsOpened)));
                break;
            case RtcDataChannelStats channel:
                members.Add(("bytesReceived", JsValue.Number(channel.BytesReceived)));
                members.Add(("bytesSent", JsValue.Number(channel.BytesSent)));
                if (channel.DataChannelIdentifier is { } identifier)
                {
                    members.Add(("dataChannelIdentifier", JsValue.Number(identifier)));
                }

                members.Add(("label", JsValue.String(channel.Label)));
                members.Add(("messagesReceived", JsValue.Number(channel.MessagesReceived)));
                members.Add(("messagesSent", JsValue.Number(channel.MessagesSent)));
                members.Add(("protocol", JsValue.String(channel.Protocol)));
                members.Add(("state", JsValue.String(ChannelStateName(channel.State))));
                break;
            case RtcTransportStats transport:
                members.Add(("bytesReceived", JsValue.Number(transport.BytesReceived)));
                members.Add(("bytesSent", JsValue.Number(transport.BytesSent)));
                if (transport.Negotiated is { } negotiated)
                {
                    members.Add(("dtlsCipher", JsValue.String(negotiated.DtlsCipher)));
                }

                members.Add(("dtlsRole", JsValue.String(transport.DtlsRole)));
                members.Add(("dtlsState", JsValue.String(DtlsStateName(transport.DtlsState))));
                members.Add(("iceLocalUsernameFragment", JsValue.String(transport.IceLocalUsernameFragment)));
                members.Add(("iceRole", JsValue.String(IceRoleName(transport.IceRole))));
                members.Add(("iceState", JsValue.String(IceStateName(transport.IceState))));
                members.Add(("localCertificateId", JsValue.String(transport.LocalCertificateId)));
                members.Add(("packetsReceived", JsValue.Number(transport.PacketsReceived)));
                members.Add(("packetsSent", JsValue.Number(transport.PacketsSent)));
                if (transport.RemoteCertificateId is { } remoteCertificate)
                {
                    members.Add(("remoteCertificateId", JsValue.String(remoteCertificate)));
                }

                members.Add(("selectedCandidatePairChanges", JsValue.Number(transport.SelectedCandidatePairChanges)));
                if (transport.SelectedCandidatePairId is { } selected)
                {
                    members.Add(("selectedCandidatePairId", JsValue.String(selected)));
                }

                if (transport.Negotiated is { } version)
                {
                    members.Add(("tlsGroup", JsValue.Number(version.TlsGroup)));
                    members.Add(("tlsVersion", JsValue.String(version.TlsVersion)));
                }

                break;
            case RtcIceCandidatePairStats pair:
                members.Add(("bytesReceived", JsValue.Number(pair.BytesReceived)));
                members.Add(("bytesSent", JsValue.Number(pair.BytesSent)));
                if (pair.CurrentRoundTripTime is { } current)
                {
                    members.Add(("currentRoundTripTime", JsValue.Number(current)));
                }

                members.Add(("localCandidateId", JsValue.String(pair.LocalCandidateId)));
                members.Add(("nominated", JsValue.Boolean(pair.Nominated)));
                members.Add(("packetsReceived", JsValue.Number(pair.PacketsReceived)));
                members.Add(("packetsSent", JsValue.Number(pair.PacketsSent)));
                members.Add(("remoteCandidateId", JsValue.String(pair.RemoteCandidateId)));
                members.Add(("requestsReceived", JsValue.Number(pair.RequestsReceived)));
                members.Add(("requestsSent", JsValue.Number(pair.RequestsSent)));
                members.Add(("responsesReceived", JsValue.Number(pair.ResponsesReceived)));
                members.Add(("responsesSent", JsValue.Number(pair.ResponsesSent)));
                members.Add(("state", JsValue.String(pair.State)));
                members.Add(("totalRoundTripTime", JsValue.Number(pair.TotalRoundTripTime)));
                members.Add(("transportId", JsValue.String(pair.TransportId)));
                break;
            case RtcIceCandidateStats candidate:
                members.Add(("address", JsValue.String(candidate.Address)));
                members.Add(("candidateType", JsValue.String(CandidateTypeName(candidate.CandidateType))));
                members.Add(("foundation", JsValue.String(candidate.Foundation)));
                members.Add(("port", JsValue.Number(candidate.Port)));
                members.Add(("priority", JsValue.Number(candidate.Priority)));
                members.Add(("protocol", JsValue.String(candidate.Protocol)));
                if (candidate.RelatedAddress is { } relatedAddress)
                {
                    members.Add(("relatedAddress", JsValue.String(relatedAddress)));
                }

                if (candidate.RelatedPort is { } relatedPort)
                {
                    members.Add(("relatedPort", JsValue.Number(relatedPort)));
                }

                members.Add(("transportId", JsValue.String(candidate.TransportId)));
                if (candidate.UsernameFragment is { } usernameFragment)
                {
                    members.Add(("usernameFragment", JsValue.String(usernameFragment)));
                }

                if (candidate.Url is { } url)
                {
                    members.Add(("url", JsValue.String(url)));
                }

                if (RelayProtocolName(candidate.RelayProtocol) is { } relayProtocol)
                {
                    members.Add(("relayProtocol", JsValue.String(relayProtocol)));
                }

                if (TcpTypeName(candidate.TcpType) is { } tcpType)
                {
                    members.Add(("tcpType", JsValue.String(tcpType)));
                }

                break;
            case RtcCertificateStats certificate:
                members.Add(("base64Certificate", JsValue.String(certificate.Base64Certificate)));
                members.Add(("fingerprint", JsValue.String(certificate.Fingerprint)));
                members.Add(("fingerprintAlgorithm", JsValue.String(certificate.FingerprintAlgorithm)));
                break;
        }

        return Dictionary(realm, members);
    }

    private static string ChannelStateName(RTCDataChannelState state) => state switch
    {
        RTCDataChannelState.Open => "open",
        RTCDataChannelState.Closing => "closing",
        RTCDataChannelState.Closed => "closed",
        _ => "connecting",
    };

    private static string DtlsStateName(RTCDtlsTransportState state) => state switch
    {
        RTCDtlsTransportState.Connecting => "connecting",
        RTCDtlsTransportState.Connected => "connected",
        RTCDtlsTransportState.Closed => "closed",
        RTCDtlsTransportState.Failed => "failed",
        _ => "new",
    };

    private static string IceRoleName(RTCIceRole role) => role switch
    {
        RTCIceRole.Controlling => "controlling",
        RTCIceRole.Controlled => "controlled",
        _ => "unknown",
    };

    private static string IceStateName(RTCIceTransportState state) => state switch
    {
        RTCIceTransportState.Checking => "checking",
        RTCIceTransportState.Connected => "connected",
        RTCIceTransportState.Completed => "completed",
        RTCIceTransportState.Disconnected => "disconnected",
        RTCIceTransportState.Failed => "failed",
        RTCIceTransportState.Closed => "closed",
        _ => "new",
    };

    private static string CandidateTypeName(Net.WebRtc.RTCIceCandidateType type) => type switch
    {
        Net.WebRtc.RTCIceCandidateType.Srflx => "srflx",
        Net.WebRtc.RTCIceCandidateType.Prflx => "prflx",
        Net.WebRtc.RTCIceCandidateType.Relay => "relay",
        _ => "host",
    };

    private static partial JsValue RTCErrorEventError(JsRealm realm, RtcErrorEvent self, JsObject wrapper) => JsValue.Object(self.Error);

    private static void Dispatch(JsRealm realm, RtcPeerConnection connection, string origin, RtcPeerEvent ev)
    {
        switch (ev)
        {
            case RtcPeerEvent.SignalingStateChanged:
                Fire(realm, connection, new Event("signalingstatechange"));
                break;
            case RtcPeerEvent.IceGatheringStateChanged:
                Fire(realm, connection, new Event("icegatheringstatechange"));
                break;
            case RtcPeerEvent.IceConnectionStateChanged:
                Fire(realm, connection, new Event("iceconnectionstatechange"));
                break;
            case RtcPeerEvent.ConnectionStateChanged:
                Fire(realm, connection, new Event("connectionstatechange"));
                break;
            case RtcPeerEvent.NegotiationNeeded:
                Fire(realm, connection, new Event("negotiationneeded"));
                break;
            case RtcPeerEvent.IceCandidate candidate:
                Fire(realm, connection, new RtcPeerConnectionIceEvent("icecandidate", default, candidate.Candidate, candidate.Candidate?.Url));
                break;
            case RtcPeerEvent.DataChannel announced:
                Fire(realm, connection, new RtcDataChannelEvent("datachannel", default, announced.Channel));
                break;
            case RtcPeerEvent.ChannelOpen open:
                Fire(realm, open.Channel, new Event("open"));
                break;
            case RtcPeerEvent.ChannelText text:
                MessagingBinding.DispatchMessage(realm, WebSocketBinding.Target(realm, text.Channel), "message", JsValue.String(text.Data), origin, "");
                break;
            case RtcPeerEvent.ChannelBinary binary:
                var data = binary.Channel.BinaryType == BinaryType.Blob
                    ? IdlInterfaces.Wrap(realm, new WebBlob(binary.Data, ""))
                    : JsValue.Object(ArrayBufferCtor.FromBytes(realm, binary.Data));
                MessagingBinding.DispatchMessage(realm, WebSocketBinding.Target(realm, binary.Channel), "message", data, origin, "");
                break;
            case RtcPeerEvent.ChannelBufferedAmountLow low:
                Fire(realm, low.Channel, new Event("bufferedamountlow"));
                break;
            case RtcPeerEvent.ChannelClosing closing:
                Fire(realm, closing.Channel, new Event("closing"));
                break;
            case RtcPeerEvent.IceTransportStateChanged ice:
                Fire(realm, ice.Transport, new Event("statechange"));
                break;
            case RtcPeerEvent.IceTransportGatheringStateChanged gathering:
                Fire(realm, gathering.Transport, new Event("gatheringstatechange"));
                break;
            case RtcPeerEvent.SelectedCandidatePairChanged selected:
                Fire(realm, selected.Transport, new Event("selectedcandidatepairchange"));
                break;
            case RtcPeerEvent.DtlsStateChanged dtls:
                Fire(realm, dtls.Transport, new Event("statechange"));
                break;
            case RtcPeerEvent.DtlsError dtlsError:
                Fire(realm, dtlsError.Transport, new RtcErrorEvent("error", default, RtcErrorInterface.Of(realm, dtlsError.Failure)));
                break;
            case RtcPeerEvent.SctpStateChanged sctp:
                Fire(realm, sctp.Transport, new Event("statechange"));
                break;
            case RtcPeerEvent.ChannelError failed:
                Fire(realm, failed.Channel, new RtcErrorEvent("error", default, RtcErrorInterface.Of(realm, failed.Failure)));
                break;
            case RtcPeerEvent.ChannelClose close:
                Fire(realm, close.Channel, new Event("close"));
                break;
        }
    }

    private static void Fire(JsRealm realm, object implementation, Event ev) =>
        WebSocketBinding.Fire(WebSocketBinding.Target(realm, implementation), ev);

    /// <summary>Runs <paramref name="run"/> in a later task and settles the
    /// returned promise with its result, so operations run in call order.</summary>
    private static JsValue Chain(JsRealm realm, Func<JsValue> run)
    {
        var promise = new JsPromise(realm.PromisePrototype);
        WindowEventLoop.Post(realm, () =>
        {
            try
            {
                PromiseCtor.Resolve(realm, promise, run());
            }
            catch (JsThrow ex)
            {
                PromiseCtor.Reject(realm, promise, ex.Value);
            }
        });
        return JsValue.Object(promise);
    }

    private static string Unwrap(JsRealm realm, Common.Result<string, RtcError> result) =>
        result.IsOk ? result.Value : throw Failure(realm, result.Error);

    private static JsValue Check(JsRealm realm, RtcError? error) =>
        error is null ? JsValue.Undefined : throw Failure(realm, error);

    private static JsThrow Failure(JsRealm realm, RtcError error) =>
        string.Equals(error.Name, "TypeError", StringComparison.Ordinal)
            ? new JsThrow(realm.NewTypeError(error.Message))
            : DomExceptionBinding.Throw(realm, error.Name, error.Message);

    private static JsValue Description(JsRealm realm, RTCSdpType type, string sdp) =>
        Dictionary(realm, [("type", JsValue.String(SdpTypeName(type))), ("sdp", JsValue.String(sdp))]);

    private static JsValue Dictionary(JsRealm realm, List<(string Name, JsValue Value)> members)
    {
        var result = new JsObject(realm.ObjectPrototype);
        foreach (var (name, value) in members)
        {
            result.DefineOwnProperty(name, PropertyDescriptor.Data(value, writable: true, enumerable: true, configurable: true));
        }

        return JsValue.Object(result);
    }

    private static JsValue Name(string? value) => value is null ? JsValue.Null : JsValue.String(value);

    private static string DescriptionSdp(JsRealm realm, JsObject? init)
    {
        var sdp = IdlMarshal.DictionaryMember(realm, init, "sdp");
        return sdp.IsUndefined ? "" : IdlMarshal.ToDomString(realm, sdp);
    }

    private static RTCSdpType ToSdpType(JsRealm realm, JsValue value) => IdlMarshal.ToDomString(realm, value) switch
    {
        "offer" => RTCSdpType.Offer,
        "pranswer" => RTCSdpType.Pranswer,
        "answer" => RTCSdpType.Answer,
        "rollback" => RTCSdpType.Rollback,
        var other => throw new JsThrow(realm.NewTypeError($"'{other}' is not a valid value for RTCSdpType.")),
    };

    private static string SdpTypeName(RTCSdpType type) => type switch
    {
        RTCSdpType.Offer => "offer",
        RTCSdpType.Pranswer => "pranswer",
        RTCSdpType.Answer => "answer",
        _ => "rollback",
    };

    private static (string Candidate, string? SdpMid, ushort? SdpMLineIndex, string? UsernameFragment) ToCandidateInit(JsRealm realm, JsValue value)
    {
        var init = IdlMarshal.ToDictionary(realm, value, "RTCIceCandidateInit");
        var candidate = IdlMarshal.DictionaryMember(realm, init, "candidate");
        var sdpMid = IdlMarshal.DictionaryMember(realm, init, "sdpMid");
        var index = IdlMarshal.DictionaryMember(realm, init, "sdpMLineIndex");
        var ufrag = IdlMarshal.DictionaryMember(realm, init, "usernameFragment");
        return (
            candidate.IsUndefined ? "" : IdlMarshal.ToDomString(realm, candidate),
            sdpMid.IsNullish ? null : IdlMarshal.ToDomString(realm, sdpMid),
            index.IsNullish ? null : (ushort)IdlMarshal.ToUnsignedShort(realm, index),
            ufrag.IsNullish ? null : IdlMarshal.ToDomString(realm, ufrag));
    }

    private static RtcConfiguration ToConfiguration(JsRealm realm, JsValue value)
    {
        var init = IdlMarshal.ToDictionary(realm, value, "RTCConfiguration");
        var bundlePolicy = Keyword(realm, IdlMarshal.DictionaryMember(realm, init, "bundlePolicy"), "balanced", "RTCBundlePolicy", "balanced", "max-compat", "max-bundle");
        var certificatesValue = IdlMarshal.DictionaryMember(realm, init, "certificates");
        var certificates = new List<RtcCertificate>();
        if (!certificatesValue.IsUndefined)
        {
            foreach (var item in ToSequence(realm, certificatesValue, "sequence<RTCCertificate>"))
            {
                certificates.Add(IdlInterfaces.Unwrap<RtcCertificate>(item)
                    ?? throw new JsThrow(realm.NewTypeError("The value is not of type 'RTCCertificate'.")));
            }
        }

        var poolSize = OptionalEnforced(realm, IdlMarshal.DictionaryMember(realm, init, "iceCandidatePoolSize"), byte.MaxValue) ?? 0;
        var servers = new List<RtcIceServer>();
        var serversValue = IdlMarshal.DictionaryMember(realm, init, "iceServers");
        if (!serversValue.IsUndefined)
        {
            foreach (var item in ToSequence(realm, serversValue, "sequence<RTCIceServer>"))
            {
                servers.Add(ToIceServer(realm, item));
            }
        }

        var transportPolicy = Keyword(realm, IdlMarshal.DictionaryMember(realm, init, "iceTransportPolicy"), "all", "RTCIceTransportPolicy", "relay", "all");
        var muxPolicy = Keyword(realm, IdlMarshal.DictionaryMember(realm, init, "rtcpMuxPolicy"), "require", "RTCRtcpMuxPolicy", "require");
        if (RtcConfiguration.Validate(servers) is { } error)
        {
            throw Failure(realm, error);
        }

        return new RtcConfiguration
        {
            IceServers = servers,
            IceTransportPolicy = transportPolicy,
            BundlePolicy = bundlePolicy,
            RtcpMuxPolicy = muxPolicy,
            IceCandidatePoolSize = (byte)poolSize,
            Certificates = certificates,
        };
    }

    private static RtcIceServer ToIceServer(JsRealm realm, JsValue value)
    {
        var init = IdlMarshal.ToDictionary(realm, value, "RTCIceServer");
        var credential = IdlMarshal.DictionaryMember(realm, init, "credential");
        var urlsValue = IdlMarshal.RequiredMember(realm, init, "RTCIceServer", "urls");
        var username = IdlMarshal.DictionaryMember(realm, init, "username");
        List<string> urls;
        if (urlsValue.IsObject && !AbstractOperations.GetMethod(realm.ActiveVm, urlsValue, SymbolCtor.Iterator).IsNullish)
        {
            urls = [];
            foreach (var url in ToSequence(realm, urlsValue, "sequence<USVString>"))
            {
                urls.Add(IdlMarshal.ToUsvString(realm, url));
            }
        }
        else
        {
            urls = [IdlMarshal.ToUsvString(realm, urlsValue)];
        }

        return new RtcIceServer(urls)
        {
            Username = username.IsUndefined ? null : IdlMarshal.ToDomString(realm, username),
            Credential = credential.IsUndefined ? null : IdlMarshal.ToDomString(realm, credential),
        };
    }

    private static List<JsValue> ToSequence(JsRealm realm, JsValue value, string typeName)
    {
        var vm = realm.ActiveVm;
        if (!value.IsObject || AbstractOperations.GetMethod(vm, value, SymbolCtor.Iterator).IsNullish)
        {
            throw new JsThrow(realm.NewTypeError($"The value is not of type '{typeName}'."));
        }

        var items = new List<JsValue>();
        var iterator = AbstractOperations.GetIterator(realm, vm, value);
        while (AbstractOperations.IteratorStep(realm, vm, ref iterator) is { } step)
        {
            items.Add(AbstractOperations.IteratorValue(vm, step));
        }

        return items;
    }

    private static string Keyword(JsRealm realm, JsValue value, string fallback, string typeName, params string[] allowed)
    {
        if (value.IsUndefined)
        {
            return fallback;
        }

        var text = IdlMarshal.ToDomString(realm, value);
        return Array.IndexOf(allowed, text) >= 0 ? text : throw new JsThrow(realm.NewTypeError($"'{text}' is not a valid value for {typeName}."));
    }

    /// <summary>Web IDL <c>[EnforceRange]</c> for an optional unsigned integer member up to <paramref name="max"/>.</summary>
    private static int? OptionalEnforced(JsRealm realm, JsValue value, int max)
    {
        if (value.IsUndefined)
        {
            return null;
        }

        var number = AbstractOperations.ToNumber(realm, value);
        if (!double.IsFinite(number))
        {
            throw new JsThrow(realm.NewTypeError("The value is not a finite number."));
        }

        number = Math.Truncate(number);
        return number < 0 || number > max ? throw new JsThrow(realm.NewTypeError($"The value is outside the range 0 to {max}.")) : (int)number;
    }
}

/// <summary>The <c>RTCError</c> interface (WebRTC §11.1): an <c>OperationError</c>
/// <c>DOMException</c> with WebRTC details. It derives from the hand-written
/// <c>DOMException</c>, so the binding generator does not emit it.</summary>
internal static class RtcErrorInterface
{
    private const string Name = "RTCError";
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsRealm, JsObject> Prototypes = new();

    private static readonly string[] DetailTypes =
    [
        "data-channel-failure", "dtls-failure", "fingerprint-failure", "sctp-failure", "sdp-syntax-error",
        "hardware-encoder-not-available", "hardware-encoder-error",
    ];

    public static void Install(JsRealm realm)
    {
        DomExceptionBinding.Install(realm);
        var domExceptionPrototype = realm.DomExceptionPrototype!;
        var proto = new JsObject(domExceptionPrototype);
        Prototypes.AddOrUpdate(realm, proto);
        var ctor = new JsNativeFunction(realm, Name, 1, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, Name);
            var init = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "RTCErrorInit");
            var detail = IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, init, "RTCErrorInit", "errorDetail"));
            if (Array.IndexOf(DetailTypes, detail) < 0)
            {
                throw new JsThrow(realm.NewTypeError($"'{detail}' is not a valid value for RTCErrorDetailType."));
            }

            var receivedAlert = Member(init, "receivedAlert", v => (double)(uint)IdlMarshal.ToUnsignedLong(realm, v));
            var sctpCauseCode = Member(init, "sctpCauseCode", v => AbstractOperations.ToInt32(realm, v));
            var sdpLineNumber = Member(init, "sdpLineNumber", v => AbstractOperations.ToInt32(realm, v));
            var sentAlert = Member(init, "sentAlert", v => (double)(uint)IdlMarshal.ToUnsignedLong(realm, v));
            var message = args.Length > 1 && !args[1].IsUndefined ? IdlMarshal.ToDomString(realm, args[1]) : "";
            return JsValue.Object(new RtcErrorObject(IdlInterfaces.NewTargetPrototype(realm, newTarget, Name, proto), message, detail)
            {
                SdpLineNumber = sdpLineNumber,
                SctpCauseCode = sctpCauseCode,
                ReceivedAlert = receivedAlert,
                SentAlert = sentAlert,
            });
        }, isConstructor: true);
        ctor.SetPrototypeOf(domExceptionPrototype.Get("constructor").AsObject);
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String(Name), writable: false, enumerable: false, configurable: true));
        IdlInterfaces.Getter(realm, proto, "errorDetail", thisValue => JsValue.String(Receiver(thisValue, "errorDetail").ErrorDetail));
        IdlInterfaces.Getter(realm, proto, "sdpLineNumber", thisValue => Nullable(Receiver(thisValue, "sdpLineNumber").SdpLineNumber));
        IdlInterfaces.Getter(realm, proto, "sctpCauseCode", thisValue => Nullable(Receiver(thisValue, "sctpCauseCode").SctpCauseCode));
        IdlInterfaces.Getter(realm, proto, "receivedAlert", thisValue => Nullable(Receiver(thisValue, "receivedAlert").ReceivedAlert));
        IdlInterfaces.Getter(realm, proto, "sentAlert", thisValue => Nullable(Receiver(thisValue, "sentAlert").SentAlert));
        realm.GlobalObject.DefineOwnProperty(Name,
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));

        double? Member(JsObject? init, string member, Func<JsValue, double> convert)
        {
            var value = IdlMarshal.DictionaryMember(realm, init, member);
            return value.IsUndefined ? null : convert(value);
        }

        RtcErrorObject Receiver(JsValue thisValue, string member) =>
            thisValue.IsObject && thisValue.AsObject is RtcErrorObject error
                ? error
                : throw new JsThrow(realm.NewTypeError($"RTCError.{member}: illegal invocation."));

        static JsValue Nullable(double? value) => value is { } number ? JsValue.Number(number) : JsValue.Null;
    }

    /// <summary>The <c>RTCError</c> of a failed data channel or DTLS transport.</summary>
    public static JsObject Of(JsRealm realm, RtcFailure failure) =>
        new RtcErrorObject(Prototypes.TryGetValue(realm, out var proto) ? proto : realm.DomExceptionPrototype!, failure.Message,
            failure.Detail switch
            {
                RtcErrorDetail.DataChannelFailure => "data-channel-failure",
                RtcErrorDetail.DtlsFailure => "dtls-failure",
                RtcErrorDetail.FingerprintFailure => "fingerprint-failure",
                _ => "sctp-failure",
            })
        {
            SctpCauseCode = failure.SctpCauseCode,
            ReceivedAlert = failure.ReceivedAlert,
            SentAlert = failure.SentAlert,
        };

    internal static bool Is(JsValue value) => value.IsObject && value.AsObject is RtcErrorObject;

    private sealed class RtcErrorObject(JsObject prototype, string message, string errorDetail)
        : DomExceptionBinding.DomExceptionObject(prototype, "OperationError", message)
    {
        public string ErrorDetail { get; } = errorDetail;

        public double? SdpLineNumber { get; init; }

        public double? SctpCauseCode { get; init; }

        public double? ReceivedAlert { get; init; }

        public double? SentAlert { get; init; }
    }
}

/// <summary>The <c>RTCStatsReport</c> interface: a read-only map from stats id to stats object.</summary>
internal sealed class RtcStatsReport(JsMap entries)
{
    public JsMap Entries { get; } = entries;
}

/// <summary>The <c>RTCErrorEvent</c> interface. <see cref="Error"/> is the <c>RTCError</c> object.</summary>
internal sealed class RtcErrorEvent(string type, EventInit init, JsObject error) : Event(type, init)
{
    public JsObject Error { get; } = error;
}
