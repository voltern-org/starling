using System.Text;
using Starling.Js.Runtime;

namespace Starling.Bindings;

public static class CoreWebApiBinding
{
    public static void Install(JsRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var realm = runtime.Realm;
        if (realm.GlobalObject.GetOwnPropertyDescriptor("URL") is not null)
        {
            return;
        }

        UrlSearchParamsBindings.Install(realm);
        WebUrlBindings.Install(realm);
        WebDataBindings.Install(realm);
        TextCodecBindings.Install(realm);
        AbortBinding.Install(realm);
        StreamsBindings.InstallStreams(realm);
        InstallBase64(realm);
        InstallStructuredClone(realm);
    }

    private static void InstallBase64(JsRealm realm)
    {
        EventTargetBinding.DefineMethod(realm, realm.GlobalObject, "btoa", (_, args) => JsValue.String(
            Common.Encoding.BinaryBase64.Encode(ArgString(args, 0)) ?? throw DomExceptionBinding.Throw(realm, "InvalidCharacterError", "String contains an invalid character")), 1);
        EventTargetBinding.DefineMethod(realm, realm.GlobalObject, "atob", (_, args) => JsValue.String(
            Common.Encoding.BinaryBase64.Decode(ArgString(args, 0)) ?? throw DomExceptionBinding.Throw(realm, "InvalidCharacterError", "The string to be decoded is not correctly encoded")), 1);
    }

    private static void InstallStructuredClone(JsRealm realm)
    {
        EventTargetBinding.DefineMethod(realm, realm.GlobalObject, "structuredClone", (receiver, args) =>
        {
            // [HTML] Deserialize in the global object's relevant realm. A
            // method borrowed from another same-origin window still serializes
            // in the realm where the method was created.
            var target = realm;
            if (!receiver.IsNullish && (!receiver.IsObject || !ReferenceEquals(receiver.AsObject, realm.GlobalObject)))
            {
                if (!receiver.IsObject || WindowBinding.RealmOfWindow(receiver.AsObject) is not { } window ||
                    WindowBinding.RealmOfWindow(realm.GlobalObject) is null || !WindowProxies.SameOrigin(realm, window))
                {
                    throw new JsThrow(realm.NewTypeError("Illegal invocation of structuredClone."));
                }
                target = window;
            }
            IdlMarshal.RequireArguments(realm, args, 1, "WindowOrWorkerGlobalScope", "structuredClone");
            var transfer = MessagingBinding.ReadTransferOptions(realm, IdlMarshal.Argument(args, 1));
            if (transfer.Count == 0)
            {
                return StructuredClone.Deserialize(target, StructuredClone.Serialize(realm, args[0]));
            }

            var message = MessagingBinding.Serialize(realm, args[0], transfer, source: null, sameAgentCluster: true);
            return StructuredClone.Deserialize(target, message.Data, MessagingBinding.Adopt(target, message.Ports));
        }, 1);
    }

    internal static Func<byte[]> PrepareBlobParts(JsRealm realm, JsValue parts)
    {
        if (!parts.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Expected a sequence of Blob parts"));
        }

        var readers = new List<Func<byte[]>>();
        var vm = realm.ActiveVm;
        var iterator = AbstractOperations.GetIterator(realm, vm, parts);
        while (AbstractOperations.IteratorStep(realm, vm, ref iterator) is { } step)
        {
            var value = AbstractOperations.IteratorValue(vm, step);
            try
            {
                readers.Add(PrepareBlobPart(realm, value));
            }
            catch (JsThrow)
            {
                AbstractOperations.IteratorClose(vm, iterator, isThrowing: true);
                throw;
            }
        }

        return () =>
        {
            using var stream = new MemoryStream();
            foreach (var read in readers)
            {
                stream.Write(read());
            }
            return stream.ToArray();
        };
    }

    internal static Func<byte[]> PrepareBlobPart(JsRealm realm, JsValue value)
    {
        if (IdlInterfaces.Unwrap<Net.WebBlob>(value) is { } blob)
        {
            return blob.Bytes.ToArray;
        }

        if (value.IsObject && value.AsObject is JsArrayBuffer or JsTypedArray or JsDataView)
        {
            var slice = IdlMarshal.ToBufferSource(realm, value);
            return () => slice.Bytes.ToArray();
        }

        string text = IdlMarshal.ToUsvString(realm, value);
        return () => Encoding.UTF8.GetBytes(text);
    }

    internal static byte[] BytesFromBufferSource(JsRealm realm, JsValue value)
    {
        if (!value.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Expected BufferSource"));
        }

        if (value.AsObject is JsArrayBuffer ab)
        {
            return ab.GetSpan().ToArray();
        }

        if (value.AsObject is JsTypedArray ta)
        {
            return ta.Buffer.GetSpan(ta.ByteOffset, ta.ByteLength).ToArray();
        }

        throw new JsThrow(realm.NewTypeError("Expected BufferSource"));
    }

    private static string ArgString(JsValue[] args, int index)
        => args.Length > index ? JsValue.ToStringValue(args[index]) : "";
}
