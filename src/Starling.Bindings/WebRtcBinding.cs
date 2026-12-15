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
        WebRtcBindings.Install(realm);
        Generated.DeclarativeMembersGenerated.Install(realm, "RTCPeerConnection");
        Generated.DeclarativeMembersGenerated.Install(realm, "RTCDataChannel");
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
            var origin = EnvironmentOrigins.Of(realm, document).Serialize();
            RtcPeerConnection? connection = null;
            var created = RtcPeerConnection.Create(DocumentWebRtc.For(document), configuration, page.Host, TimeProvider.System,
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

    private static partial JsValue RTCPeerConnectionCreateOffer(JsRealm realm, RtcPeerConnection self, JsValue[] args) =>
        Chain(realm, () => Description(realm, RTCSdpType.Offer, Unwrap(realm, self.CreateOffer())));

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
            ("certificates", NodeBindings.MakeArray(realm, [])),
            ("iceCandidatePoolSize", JsValue.Number(configuration.IceCandidatePoolSize)),
        ]);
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
        Name(self.TcpType switch
        {
            RTCIceTcpCandidateType.Active => "active",
            RTCIceTcpCandidateType.Passive => "passive",
            RTCIceTcpCandidateType.So => "so",
            _ => null,
        });

    private static partial JsValue RTCIceCandidateRelayProtocol(JsRealm realm, RtcIceCandidate self, JsObject wrapper) =>
        Name(self.RelayProtocol switch
        {
            RTCIceServerTransportProtocol.Udp => "udp",
            RTCIceServerTransportProtocol.Tcp => "tcp",
            RTCIceServerTransportProtocol.Tls => "tls",
            _ => null,
        });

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
                Fire(realm, connection, new RtcPeerConnectionIceEvent("icecandidate", default, candidate.Candidate, null));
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
        var certificates = IdlMarshal.DictionaryMember(realm, init, "certificates");
        if (!certificates.IsUndefined && ToSequence(realm, certificates, "sequence<RTCCertificate>").Count > 0)
        {
            // No value can be an RTCCertificate, because Starling does not expose the interface.
            throw new JsThrow(realm.NewTypeError("The value is not of type 'RTCCertificate'."));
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
