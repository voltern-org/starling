// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Starling.Js.Runtime;
using Starling.Wasm;
using static Starling.Bindings.WebAssemblyBinding;

namespace Starling.Bindings;

/// <summary>Script objects belong to one realm. A compiled module contains no script state.</summary>
internal sealed partial class ManagedWasmState(JsRuntime runtime) : IWasmBackend<ModuleImage, object[]>
{
    private JsRealm Realm => runtime.Realm;
    private CancellationToken CancellationToken => runtime.AbortToken;
    public JsObject GlobalPrototype { get; } = new(runtime.Realm.ObjectPrototype);
    public JsObject RuntimeErrorPrototype { get; } = new(runtime.Realm.ErrorPrototype);
    public JsObject TagPrototype { get; } = new(runtime.Realm.ObjectPrototype);
    public JsObject ExceptionPrototype { get; } = new(runtime.Realm.ObjectPrototype);
    private int _activeThread;

    public WasmCompileOutcome<ModuleImage> Compile(byte[] bytes)
    {
        try
        {
            return new WasmCompileOutcome<ModuleImage>.Compiled(Decoder.Decode(bytes, WasmEdition.Core30));
        }
        catch (Exception ex) when (ex is WasmRuntimeException or OverflowException or ArgumentException or IndexOutOfRangeException)
        {
            return new WasmCompileOutcome<ModuleImage>.Failed(ex.Message);
        }
    }

    public bool Validate(byte[] bytes) => Compile(bytes) is WasmCompileOutcome<ModuleImage>.Compiled;

    public JsArray DescribeImports(ModuleImage module)
    {
        var descriptors = new JsValue[module.Imports.Length];
        for (var i = 0; i < descriptors.Length; i++)
        {
            var import = module.Imports[i];
            descriptors[i] = Descriptor(import.Name, import.Kind, import.Module);
        }

        return new JsArray(Realm, descriptors);
    }

    public JsArray DescribeExports(ModuleImage module)
    {
        var descriptors = new JsValue[module.Exports.Length];
        for (var i = 0; i < descriptors.Length; i++)
        {
            var export = module.Exports[i];
            descriptors[i] = Descriptor(export.Name, export.Kind);
        }

        return new JsArray(Realm, descriptors);
    }

    private JsValue Descriptor(string name, ExternalKind kind, string? module = null)
    {
        var descriptor = new JsObject(Realm.ObjectPrototype);
        if (module is not null)
        {
            DefineDescriptorMember(descriptor, "module", module);
        }

        DefineDescriptorMember(descriptor, "name", name);
        DefineDescriptorMember(descriptor, "kind", kind switch
        {
            ExternalKind.Func => "function",
            ExternalKind.Memory => "memory",
            ExternalKind.Table => "table",
            ExternalKind.Global => "global",
            ExternalKind.Tag => "tag",
            _ => throw new InvalidOperationException(),
        });
        return JsValue.Object(descriptor);
    }

    public object[] ReadImports(ModuleImage module, JsValue importObject, JsObject linkErrorProto)
    {
        var imports = new object[module.Imports.Length];
        for (var i = 0; i < imports.Length; i++)
        {
            var import = module.Imports[i];
            var value = ResolveImport(Realm, importObject, import.Module, import.Name, linkErrorProto);
            imports[i] = import.Kind switch
            {
                ExternalKind.Func when AbstractOperations.IsCallable(value) &&
                    (!WebAssemblyBinding.IsExportedFunction(value.AsObject) || GetFunctionRef(value.AsObject) is not null)
                    => ImportFunction(module, import.TypeIndex, value.AsObject),
                ExternalKind.Global => ImportGlobal(import.Global, value, linkErrorProto),
                ExternalKind.Memory => ImportMemory(value, linkErrorProto),
                ExternalKind.Table => ImportTable(value, linkErrorProto),
                ExternalKind.Tag when value.IsObject && value.AsObject is WasmTagObject tag && tag.ManagedOwner == this
                    => ImportTag(tag),
                _ => throw new JsThrow(NewWasmError(linkErrorProto,
                    $"Incompatible WebAssembly import {import.Module}.{import.Name}")),
            };
        }

        return imports;
    }

    public WasmInstanceObject Instantiate(ModuleImage module, object[] imports, JsObject instanceProto,
        JsObject memoryProto, JsObject tableProto, JsObject linkErrorProto)
    {
        using var store = new WasmStore();
        WasmInstance instance;
        try
        {
            instance = Enter(() => store.Link(module, imports, CancellationToken));
        }
        catch (UnlinkableException ex)
        {
            throw new JsThrow(NewWasmError(linkErrorProto, ex.Message));
        }

        var exports = new JsObject(Realm.ObjectPrototype);
        foreach (var export in module.Exports)
        {
            JsObject? wrapper = export.Kind switch
            {
                ExternalKind.Func => ExportFunction(instance.Funcs[export.Index], export.Name),
                ExternalKind.Global => ExportGlobal(instance.Globals[export.Index], GlobalPrototype),
                ExternalKind.Memory => ExportMemory(instance.Memories[export.Index], memoryProto),
                ExternalKind.Table => ExportTable(instance.Tables[export.Index], tableProto),
                ExternalKind.Tag => ExportTag(instance.Tags[export.Index]),
                _ => null,
            };
            if (wrapper is not null)
            {
                exports.DefineOwnProperty(export.Name, PropertyDescriptor.Data(
                    JsValue.Object(wrapper), writable: true, enumerable: true, configurable: true));
            }
        }

        return new WasmInstanceObject(instanceProto, exports);
    }

    // The interpreter uses explicit frames. Only re-entry through script needs a native stack check.
    private T Enter<T>(Func<T> action)
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new JsThrow(Realm.NewRangeError("Insufficient stack for WebAssembly"));
        }

        var current = Environment.CurrentManagedThreadId;
        var previous = Interlocked.CompareExchange(ref _activeThread, current, 0);
        if (previous != 0 && previous != current)
        {
            throw new JsThrow(Realm.NewTypeError("WebAssembly is active on another thread"));
        }

        try
        {
            return action();
        }
        catch (UncaughtException ex) when (ex.Exn is { } exception)
        {
            throw new JsThrow(Uncaught(exception));
        }
        catch (WasmRuntimeException ex) when (ex is not UnlinkableException)
        {
            throw new JsThrow(NewWasmError(RuntimeErrorPrototype, ex.Message));
        }
        finally
        {
            if (previous == 0)
            {
                Volatile.Write(ref _activeThread, 0);
            }
        }
    }
}
