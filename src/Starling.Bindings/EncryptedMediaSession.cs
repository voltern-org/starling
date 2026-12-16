// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Dom.Media;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal sealed record ClearKeyRequest(List<string> Kids, string Type);
internal sealed record ClearKeyIds(List<string?>? Kids);
internal sealed record ClearKeyLicense(List<ClearKeyJwk?>? Keys, JsonElement Type);
internal sealed record ClearKeyJwk(string? Kty, string? Kid, string? K);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ClearKeyIds))]
[JsonSerializable(typeof(ClearKeyRequest))]
[JsonSerializable(typeof(ClearKeyLicense))]
internal sealed partial class ClearKeyJson : JsonSerializerContext;

internal static partial class EncryptedMediaBindings
{
    private sealed class StatusMap
    {
        internal Dictionary<string, byte[]> Keys { get; } = new(StringComparer.Ordinal);
    }

    private sealed class MessageEvent(string type, EventInit init, string messageType, JsValue message) : Event(type, init)
    {
        internal string MessageType { get; } = messageType;
        internal JsValue Message { get; } = message;
    }

    private enum SessionState
    {
        Uninitialized,
        Initializing,
        Callable,
        Closed,
    }

    private sealed class Session(JsRealm realm, ClearKeyStore store) : EventTarget
    {
        private SessionState _state;
        internal string SessionId { get; private set; } = "";
        internal JsPromise Closed { get; } = new(realm.PromisePrototype);
        internal StatusMap Statuses { get; } = new();

        internal JsValue Generate(string type, ReadOnlySpan<byte> data)
        {
            Begin();
            if (type.Length == 0 || data.IsEmpty)
            {
                throw new JsThrow(realm.NewTypeError("Initialization data and type must not be empty."));
            }

            List<string> ids;
            try
            {
                ids = type switch
                {
                    "keyids" => ParseKeyIds(data),
                    "cenc" => CencFile.CommonKeyIds(data.ToArray()),
                    _ => [],
                };
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or OverflowException)
            {
                throw new JsThrow(realm.NewTypeError("Invalid Clear Key initialization data."));
            }

            if (ids.Count == 0)
            {
                throw DomExceptionBinding.Throw(realm, "NotSupportedError", "Unsupported initialization data.");
            }

            var request = JsonSerializer.SerializeToUtf8Bytes(new ClearKeyRequest(ids, "temporary"), ClearKeyJson.Default.ClearKeyRequest);
            SessionId = Guid.NewGuid().ToString("N");
            _state = SessionState.Callable;
            PopoverBindings.QueueTask(realm, () => DispatchEvent(new MessageEvent("message", default, "license-request",
                JsValue.Object(ArrayBufferCtor.FromOwnedBytes(realm, request)))
            { IsTrusted = true }));
            return JsValue.Undefined;
        }

        private void Begin()
        {
            if (_state != SessionState.Uninitialized)
            {
                throw DomExceptionBinding.Throw(realm, "InvalidStateError", "Session already initialized.");
            }

            _state = SessionState.Initializing;
        }

        internal JsValue Load(string sessionId)
        {
            Begin();
            throw new JsThrow(realm.NewTypeError("Temporary sessions cannot be loaded."));
        }

        private static List<string> ParseKeyIds(ReadOnlySpan<byte> data)
        {
            var init = JsonSerializer.Deserialize(data, ClearKeyJson.Default.ClearKeyIds);
            if (init?.Kids is not { Count: > 0 } kids)
            {
                throw new InvalidDataException();
            }

            List<string> ids = [];
            foreach (var kid in kids)
            {
                ids.Add(Base64Url.EncodeToString(Decode(kid)));
            }

            return ids;
        }

        private static byte[] Decode(string? value)
        {
            if (value is not { Length: > 0 } || !Base64Url.IsValid(value))
            {
                throw new InvalidDataException();
            }

            var decoded = Base64Url.DecodeFromChars(value);
            if (Base64Url.EncodeToString(decoded) != value)
            {
                throw new InvalidDataException();
            }

            return decoded;
        }

        private void RequireCallable()
        {
            if (_state != SessionState.Callable)
            {
                throw DomExceptionBinding.Throw(realm, "InvalidStateError", "Session is not callable.");
            }
        }

        internal JsValue Update(ReadOnlySpan<byte> data)
        {
            RequireCallable();
            var pending = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            try
            {
                var license = JsonSerializer.Deserialize(data, ClearKeyJson.Default.ClearKeyLicense);
                if (license?.Keys is not { Count: > 0 } keys || (license.Type.ValueKind != JsonValueKind.Undefined
                    && (license.Type.ValueKind != JsonValueKind.String || !license.Type.ValueEquals("temporary"))))
                {
                    throw new InvalidDataException();
                }

                foreach (var key in keys)
                {
                    if (key?.Kty != "oct" || Decode(key.K) is not { Length: 16 } material
                        || !pending.TryAdd(Base64Url.EncodeToString(Decode(key.Kid)), material))
                    {
                        throw new InvalidDataException();
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                throw new JsThrow(realm.NewTypeError("Expected a temporary Clear Key JWK Set."));
            }

            int previous = Statuses.Keys.Count;
            if (previous == 0)
            {
                store.Sessions.Add(Statuses.Keys);
            }

            foreach (var (keyId, value) in pending)
            {
                Statuses.Keys[keyId] = value;
            }

            store.NotifyAvailable();
            if (previous != Statuses.Keys.Count)
            {
                StatusesChanged();
            }

            return JsValue.Undefined;
        }

        private void StatusesChanged() => PopoverBindings.QueueTask(realm,
            () => DispatchEvent(new Event("keystatuseschange") { IsTrusted = true }));

        internal JsValue Remove()
        {
            RequireCallable();
            if (store.Sessions.Remove(Statuses.Keys))
            {
                Statuses.Keys.Clear();
                StatusesChanged();
            }

            return JsValue.Undefined;
        }

        internal JsValue Close()
        {
            if (_state != SessionState.Closed)
            {
                Remove();
                _state = SessionState.Closed;
                PromiseCtor.Resolve(realm, Closed, JsValue.String("closed-by-application"));
            }

            return JsValue.Undefined;
        }
    }
}
