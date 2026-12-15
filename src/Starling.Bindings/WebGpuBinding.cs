// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Hosting;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class WebGpuBindings
{
    private static readonly ConditionalWeakTable<WgslLanguageFeatures, JsSet> LanguageFeatureSets = new();

    // The generator has no namespace support. These are the WebGPU flag
    // namespaces with the constant values of testdata/webref/idl/webgpu.idl.
    private static readonly (string Name, (string Name, int Value)[] Constants)[] FlagNamespaces =
    [
        ("GPUBufferUsage",
        [
            ("MAP_READ", 0x0001), ("MAP_WRITE", 0x0002), ("COPY_SRC", 0x0004), ("COPY_DST", 0x0008), ("INDEX", 0x0010),
            ("VERTEX", 0x0020), ("UNIFORM", 0x0040), ("STORAGE", 0x0080), ("INDIRECT", 0x0100), ("QUERY_RESOLVE", 0x0200),
        ]),
        ("GPUMapMode", [("READ", 0x0001), ("WRITE", 0x0002)]),
        ("GPUTextureUsage",
        [
            ("COPY_SRC", 0x01), ("COPY_DST", 0x02), ("TEXTURE_BINDING", 0x04), ("STORAGE_BINDING", 0x08), ("RENDER_ATTACHMENT", 0x10),
            ("TRANSIENT_ATTACHMENT", 0x20),
        ]),
        ("GPUShaderStage", [("VERTEX", 0x1), ("FRAGMENT", 0x2), ("COMPUTE", 0x4)]),
        ("GPUColorWrite", [("RED", 0x1), ("GREEN", 0x2), ("BLUE", 0x4), ("ALPHA", 0x8), ("ALL", 0xF)]),
    ];

    /// <summary>Installs the WebGPU interfaces and flag namespaces. All of them
    /// are [SecureContext], so a non-secure realm gets none.</summary>
    internal static void InstallWithNamespaces(JsRealm realm)
    {
        Install(realm);
        if (!IdlInterfaces.IsSecureContext(realm))
        {
            return;
        }

        foreach (var (name, constants) in FlagNamespaces)
        {
            // Web IDL §3.13.1: a namespace object inherits from %Object.prototype%
            // and has its identifier as its class string.
            var ns = new JsObject(realm.ObjectPrototype);
            foreach (var (constant, value) in constants)
            {
                ns.DefineOwnProperty(constant,
                    PropertyDescriptor.Data(JsValue.Number(value), writable: false, enumerable: true, configurable: false));
            }

            ns.DefineOwnProperty(SymbolCtor.ToStringTag,
                PropertyDescriptor.Data(JsValue.String(name), writable: false, enumerable: false, configurable: true));
            realm.GlobalObject.DefineOwnProperty(name,
                PropertyDescriptor.Data(JsValue.Object(ns), writable: true, enumerable: false, configurable: true));
        }
    }

    // WebGPU §4.2 requestAdapter(): the user agent may resolve with null. Starling
    // does, since it has no adapter that meets §4.2.1 Adapter Capability Guarantees.
    private static partial JsValue GPURequestAdapter(JsRealm realm, Gpu self, JsValue[] args)
    {
        // Web IDL §3.2.17: members convert in lexicographic order, so a throwing
        // getter or an invalid powerPreference rejects the promise.
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "GPURequestAdapterOptions");
        if (IdlMarshal.DictionaryMember(realm, options, "featureLevel") is { IsUndefined: false } featureLevel)
        {
            IdlMarshal.ToDomString(realm, featureLevel);
        }

        JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, options, "forceFallbackAdapter"));
        if (IdlMarshal.DictionaryMember(realm, options, "powerPreference") is { IsUndefined: false } powerPreference
            && IdlMarshal.ToDomString(realm, powerPreference) is not ("low-power" or "high-performance") and var other)
        {
            throw new JsThrow(realm.NewTypeError($"The provided value '{other}' is not a valid enum value of type GPUPowerPreference."));
        }

        JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, options, "xrCompatible"));

        // The resolution steps run on the content timeline after the device
        // timeline answers, so the promise settles in a later task.
        var promise = new JsPromise(realm.PromisePrototype);
        WindowEventLoop.Post(realm, () => PromiseCtor.Resolve(realm, promise, JsValue.Null));
        return JsValue.Object(promise);
    }

    // WebGPU §4.2 getPreferredCanvasFormat(): Starling's canvas pixels are RGBA.
    private static partial JsValue GPUGetPreferredCanvasFormat(JsRealm realm, Gpu self, JsObject wrapper) =>
        JsValue.String("rgba8unorm");

    private static partial Func<GpuUncapturedErrorEvent> ConstructGPUUncapturedErrorEvent(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 2, "GPUUncapturedErrorEvent", "constructor");
        var type = IdlMarshal.ToDomString(realm, args[0]);
        var init = IdlMarshal.ToDictionary(realm, args[1], "GPUUncapturedErrorEventInit");
        var eventInit = init is null ? default : EventTargetBinding.ReadInit(JsValue.Object(init));
        var error = IdlMarshal.ToInterface<GpuError>(realm,
            IdlMarshal.RequiredMember(realm, init, "GPUUncapturedErrorEventInit", "error"), "GPUError");
        return () => new GpuUncapturedErrorEvent(type, eventInit, error);
    }

    // WebGPU §4.1: WGSLLanguageFeatures is a readonly setlike<DOMString>. Starling
    // supports no WGSL language extension, so every set is empty.
    private static partial void InstallWGSLLanguageFeaturesSetlike(JsRealm realm, JsObject prototype)
    {
        WgslLanguageFeatures Self(JsValue thisValue, string name) =>
            IdlMarshal.Receiver<WgslLanguageFeatures>(realm, thisValue, "WGSLLanguageFeatures", name);

        JsSet Backing(WgslLanguageFeatures set) => LanguageFeatureSets.GetValue(set, _ =>
        {
            // The Set intrinsics install on first use; the iterators need them.
            (realm.GlobalObject as JsGlobalObject)?.EnsureInstalled("Set");
            return new JsSet(realm);
        });

        IdlInterfaces.Getter(realm, prototype, "size", thisValue => JsValue.Number(Backing(Self(thisValue, "size")).Count));
        IdlInterfaces.Operation(realm, prototype, "has", 1, (thisValue, args) =>
        {
            var backing = Backing(Self(thisValue, "has"));
            IdlMarshal.RequireArguments(realm, args, 1, "WGSLLanguageFeatures", "has");
            return JsValue.Boolean(backing.Has(JsValue.String(IdlMarshal.ToDomString(realm, args[0]))));
        });
        IdlInterfaces.Operation(realm, prototype, "forEach", 1, (thisValue, args) =>
        {
            var backing = Backing(Self(thisValue, "forEach"));
            var callback = IdlMarshal.Argument(args, 0);
            if (!AbstractOperations.IsCallable(callback))
            {
                throw new JsThrow(realm.NewTypeError("Failed to execute 'forEach' on 'WGSLLanguageFeatures': parameter 1 is not a function."));
            }

            var thisArg = IdlMarshal.Argument(args, 1);
            foreach (var value in backing.LiveValues())
            {
                AbstractOperations.Call(realm.ActiveVm, callback, thisArg, [value, value, thisValue]);
            }

            return JsValue.Undefined;
        });
        IdlInterfaces.Operation(realm, prototype, "values", 0, (thisValue, _) =>
            JsValue.Object(new JsSetIterator(realm, Backing(Self(thisValue, "values")), SetIteratorKind.Value)));
        var values = prototype.Get("values");
        prototype.DefineOwnProperty("keys", PropertyDescriptor.Data(values, writable: true, enumerable: true, configurable: true));
        IdlInterfaces.Operation(realm, prototype, "entries", 0, (thisValue, _) =>
            JsValue.Object(new JsSetIterator(realm, Backing(Self(thisValue, "entries")), SetIteratorKind.KeyAndValue)));
        prototype.DefineOwnProperty(SymbolCtor.Iterator, PropertyDescriptor.Data(values, writable: true, enumerable: false, configurable: true));
    }
}
