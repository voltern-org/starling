// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Text;
using Starling.Dom;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class EncryptedMediaBindings
{
    internal static void InstallWithClearKey(JsRealm realm)
    {
        Install(realm);
        var encrypted = IdlInterfaces.DefineConstructible<MediaEncryptedEvent>(realm, "MediaEncryptedEvent", "Event", 1, args =>
        {
            var (type, init) = EventsBindings.Arguments(realm, args, "MediaEncryptedEvent", "MediaEncryptedEventInit");
            var flags = init.EventInit();
            var data = init.Get("initData");
            var bytes = data.IsNullish ? null : IdlMarshal.ToBufferSource(realm, ArrayBuffer(realm, data)).ReadBytes.ToArray();
            var format = init.String("initDataType");
            return () => new MediaEncryptedEvent(type, flags, format, bytes);
        });
        MediaEncryptedEvent Encrypted(JsValue value) => IdlMarshal.Receiver<MediaEncryptedEvent>(realm, value, "MediaEncryptedEvent", "initData");
        IdlInterfaces.Getter(realm, encrypted, "initDataType", v => JsValue.String(Encrypted(v).InitDataType));
        IdlInterfaces.Getter(realm, encrypted, "initData", IdlInterfaces.SameObject(v => Encrypted(v).InitData is { } data
            ? JsValue.Object(ArrayBufferCtor.FromBytes(realm, data)) : JsValue.Null));

        if (!IdlInterfaces.IsSecureContext(realm))
        {
            return;
        }

        var access = IdlInterfaces.Define<Configuration>(realm, "MediaKeySystemAccess", null);
        Configuration Access(JsValue value) => IdlMarshal.Receiver<Configuration>(realm, value, "MediaKeySystemAccess", "keySystem");
        IdlInterfaces.Getter(realm, access, "keySystem", value =>
        {
            Access(value);
            return JsValue.String(ClearKey);
        });
        IdlInterfaces.Operation(realm, access, "getConfiguration", 0, (value, _) => ConfigurationObject(realm, Access(value)));
        IdlInterfaces.PromiseOperation(realm, access, "createMediaKeys", 0, (value, _) =>
        {
            Access(value);
            return IdlInterfaces.Wrap(realm, new ClearKeyStore());
        });

        var keys = IdlInterfaces.Define<ClearKeyStore>(realm, "MediaKeys", null);
        IdlInterfaces.Operation(realm, keys, "createSession", 0, (value, args) =>
        {
            var store = IdlMarshal.Receiver<ClearKeyStore>(realm, value, "MediaKeys", "createSession");
            var type = IdlMarshal.Argument(args, 0);
            return (type.IsUndefined ? "temporary" : IdlMarshal.ToDomString(realm, type)) switch
            {
                "temporary" => IdlInterfaces.Wrap(realm, new Session(realm, store)),
                "persistent-license" => throw DomExceptionBinding.Throw(realm, "NotSupportedError", "Persistent licenses are not supported."),
                _ => throw new JsThrow(realm.NewTypeError("Invalid session type.")),
            };
        });
        IdlInterfaces.PromiseOperation(realm, keys, "setServerCertificate", 1, (value, args) =>
        {
            IdlMarshal.Receiver<ClearKeyStore>(realm, value, "MediaKeys", "setServerCertificate");
            IdlMarshal.ToBufferSource(realm, IdlMarshal.Argument(args, 0));
            return JsValue.False;
        });
        IdlInterfaces.PromiseOperation(realm, keys, "getStatusForPolicy", 0, (value, args) =>
        {
            IdlMarshal.Receiver<ClearKeyStore>(realm, value, "MediaKeys", "getStatusForPolicy");
            var policy = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "MediaKeysPolicy");
            IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, policy, "MediaKeysPolicy", "minHdcpVersion"));
            throw DomExceptionBinding.Throw(realm, "NotSupportedError", "Output protection is unavailable.");
        });
        InstallSession(realm);
        InstallStatuses(realm);
    }

    private static JsValue ArrayBuffer(JsRealm realm, JsValue value) =>
        value.IsObject && value.AsObject is JsArrayBuffer { IsShared: false, IsResizable: false } ? value
            : throw new JsThrow(realm.NewTypeError("Expected an ArrayBuffer."));

    private static void InstallSession(JsRealm realm)
    {
        var message = IdlInterfaces.DefineConstructible<MessageEvent>(realm, "MediaKeyMessageEvent", "Event", 2, args =>
        {
            var (type, init) = EventsBindings.Arguments(realm, args, "MediaKeyMessageEvent", "MediaKeyMessageEventInit");
            var flags = init.EventInit();
            var bytes = ArrayBuffer(realm, init.Get("message"));
            var kind = init.String("messageType");
            if (kind is not ("license-request" or "license-renewal" or "license-release" or "individualization-request"))
            {
                throw new JsThrow(realm.NewTypeError("Invalid message type."));
            }

            return () => new MessageEvent(type, flags, kind, bytes);
        });
        IdlInterfaces.Getter(realm, message, "message", v => IdlMarshal.Receiver<MessageEvent>(realm, v, "MediaKeyMessageEvent", "message").Message);
        IdlInterfaces.Getter(realm, message, "messageType", v =>
            JsValue.String(IdlMarshal.Receiver<MessageEvent>(realm, v, "MediaKeyMessageEvent", "messageType").MessageType));

        IdlInterfaces.RegisterWrapper<Session>(realm, (prototype, target) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, target);
            EventTargetBinding.BindWrapper(wrapper, target);
            return wrapper;
        });
        var session = IdlInterfaces.Define<Session>(realm, "MediaKeySession", "EventTarget");
        Session Receiver(JsValue value, string name) => IdlMarshal.Receiver<Session>(realm, value, "MediaKeySession", name);
        IdlInterfaces.Getter(realm, session, "sessionId", v => JsValue.String(Receiver(v, "sessionId").SessionId));
        IdlInterfaces.Getter(realm, session, "closed", v => JsValue.Object(Receiver(v, "closed").Closed));
        IdlInterfaces.Getter(realm, session, "keyStatuses", v => IdlInterfaces.Wrap(realm, Receiver(v, "keyStatuses").Statuses));
        IdlInterfaces.Getter(realm, session, "expiration", v =>
        {
            Receiver(v, "expiration");
            return JsValue.Number(double.NaN);
        });
        foreach (var type in (ReadOnlySpan<string>)["message", "keystatuseschange"])
        {
            IdlInterfaces.Accessor(realm, session, "on" + type, v => EventHandlers.Get(Receiver(v, type), type),
                (v, handler) => EventHandlers.Set(realm, Receiver(v, type), type, handler, onWindow: false));
        }

        IdlInterfaces.PromiseOperation(realm, session, "generateRequest", 2, (value, args) => Receiver(value, "generateRequest").Generate(
            IdlMarshal.ToDomString(realm, IdlMarshal.Argument(args, 0)), IdlMarshal.ToBufferSource(realm, IdlMarshal.Argument(args, 1)).ReadBytes));
        IdlInterfaces.PromiseOperation(realm, session, "update", 1, (value, args) => Receiver(value, "update").Update(
            IdlMarshal.ToBufferSource(realm, IdlMarshal.Argument(args, 0)).ReadBytes));
        IdlInterfaces.PromiseOperation(realm, session, "load", 1, (value, args) =>
        {
            var self = Receiver(value, "load");
            IdlMarshal.RequireArguments(realm, args, 1, "MediaKeySession", "load");
            return self.Load(IdlMarshal.ToDomString(realm, args[0]));
        });
        IdlInterfaces.PromiseOperation(realm, session, "remove", 0, (value, _) => Receiver(value, "remove").Remove());
        IdlInterfaces.PromiseOperation(realm, session, "close", 0, (value, _) => Receiver(value, "close").Close());
    }

    private static void InstallStatuses(JsRealm realm)
    {
        var map = IdlInterfaces.Define<StatusMap>(realm, "MediaKeyStatusMap", null);
        StatusMap Receiver(JsValue value, string name) => IdlMarshal.Receiver<StatusMap>(realm, value, "MediaKeyStatusMap", name);
        JsValue Buffer(string keyId) => JsValue.Object(ArrayBufferCtor.FromOwnedBytes(realm, Base64Url.DecodeFromChars(keyId)));
        var usable = JsValue.String("usable");
        IdlInterfaces.Getter(realm, map, "size", v => JsValue.Number(Receiver(v, "size").Keys.Count));
        foreach (var name in (ReadOnlySpan<string>)["has", "get"])
        {
            IdlInterfaces.Operation(realm, map, name, 1, (value, args) =>
            {
                var statuses = Receiver(value, name);
                var id = IdlMarshal.ToBufferSource(realm, IdlMarshal.Argument(args, 0)).ReadBytes;
                bool found = statuses.Keys.ContainsKey(Base64Url.EncodeToString(id));
                return name == "has" ? JsValue.Boolean(found) : found ? usable : JsValue.Undefined;
            });
        }

        foreach (var name in (ReadOnlySpan<string>)["entries", "keys", "values"])
        {
            IdlInterfaces.Operation(realm, map, name, 0, (value, _) =>
            {
                var array = new JsArray(realm);
                foreach (var id in Receiver(value, name).Keys.Keys)
                {
                    array.Push(name switch
                    {
                        "keys" => Buffer(id),
                        "values" => usable,
                        _ => JsValue.Object(new JsArray(realm, [Buffer(id), usable])),
                    });
                }

                return IteratorIntrinsics.CreateArrayIterator(realm, JsValue.Object(array), ArrayIteratorKind.Value);
            });
        }

        map.DefineOwnProperty(SymbolCtor.Iterator, PropertyDescriptor.BuiltinMethod(map.Get("entries")));
        IdlInterfaces.Operation(realm, map, "forEach", 1, (value, args) =>
        {
            var statuses = Receiver(value, "forEach");
            if (!AbstractOperations.IsCallable(IdlMarshal.Argument(args, 0)))
            {
                throw new JsThrow(realm.NewTypeError("Expected a callback."));
            }

            foreach (var id in statuses.Keys.Keys.ToArray())
            {
                AbstractOperations.Call(realm.ActiveVm, args[0], IdlMarshal.Argument(args, 1), [usable, Buffer(id), value]);
            }

            return JsValue.Undefined;
        });
    }
}
