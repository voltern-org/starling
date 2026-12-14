// SPDX-License-Identifier: Apache-2.0

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Starling.Bindings.Streams;
using Starling.Js.Runtime;
using WasmConfig = Wasmtime.Config;
using WasmEngine = Wasmtime.Engine;

namespace Starling.Bindings;

/// <summary>
/// The WebAssembly JavaScript API uses Starling.Wasm on iOS and Wasmtime by default
/// on desktop. Both backends support exception handling.
/// A module imports and exports functions, memories, tables, globals and tags.
/// Exceptions cross between wasm and script in both directions. A function whose type has a value that script cannot take still links;
/// calling it is a TypeError.
/// </summary>
public static unsafe partial class WebAssemblyBinding
{
    private static readonly Lazy<WasmEngine> SharedEngine = new(static () => new WasmEngine(CreateEngineConfig()));
    private static readonly ConditionalWeakTable<JsObject, WasmFunctionReference> WasmFunctionReferences = new();
    internal const string TableFunctionName = "wasm table function";

    private static WasmConfig CreateEngineConfig()
    {
        var config = new WasmConfig();
        return config
            .WithReferenceTypes(true)
            .WithSIMD(true)
            .WithRelaxedSIMD(enable: true, deterministic: true)
            .WithBulkMemory(true)
            .WithMultiValue(true)
            .WithExceptions(true)
            .WithMaximumStackSize(WasmExecutionStack.MaximumWasmStackSize);
    }

    public static void Install(JsRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        // Wasmtime ships no Android library. Let pages detect the missing API before use.
        if (OperatingSystem.IsAndroid())
        {
            return;
        }

        var realm = runtime.Realm;
        if (realm.GlobalObject.GetOwnPropertyDescriptor("WebAssembly") is not null)
        {
            return;
        }

        if ((OperatingSystem.IsIOS() && !OperatingSystem.IsMacCatalyst()) ||
            string.Equals(Environment.GetEnvironmentVariable("STARLING_WASM_BACKEND"), "managed", StringComparison.OrdinalIgnoreCase))
        {
            Install(runtime, new ManagedWasmState(runtime));
            return;
        }

        Install(runtime, new WasmtimeBackend(new WasmRealmState(
            SharedEngine, realm, new JsObject(realm.ObjectPrototype), new JsObject(realm.ObjectPrototype),
            new JsObject(realm.ErrorPrototype))));
    }

    private static void Install<TModule, TImports>(JsRuntime runtime, IWasmBackend<TModule, TImports> state)
        where TModule : class
        where TImports : class
    {
        var realm = runtime.Realm;
        var moduleProto = new JsObject(realm.ObjectPrototype);
        var instanceProto = new JsObject(realm.ObjectPrototype);
        var memoryProto = new JsObject(realm.ObjectPrototype);
        var tableProto = new JsObject(realm.ObjectPrototype);
        var compileErrorProto = new JsObject(realm.ErrorPrototype);
        var linkErrorProto = new JsObject(realm.ErrorPrototype);
        var runtimeErrorProto = state.RuntimeErrorPrototype;

        var moduleCtor = new JsNativeFunction(realm, "Module", 1, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, "WebAssembly.Module");
            EnsureMayCompile(realm, compileErrorProto);
            var module = state.Compile(CoreWebApiBinding.BytesFromBufferSource(realm, Arg(args, 0))) switch
            {
                WasmCompileOutcome<TModule>.Compiled compiled => compiled.Module,
                WasmCompileOutcome<TModule>.Failed failed => throw new JsThrow(NewWasmError(compileErrorProto, failed.Message)),
                _ => throw new InvalidOperationException(),
            };
            var prototype = IdlInterfaces.NewTargetPrototype(realm, newTarget, "WebAssembly.Module", moduleProto);
            return JsValue.Object(new WasmModuleObject<TModule>(prototype, module));
        }, isConstructor: true);
        WireConstructor(moduleCtor, moduleProto, "Module");
        EventTargetBinding.DefineMethod(realm, moduleCtor, "imports", (_, args) =>
            JsValue.Object(state.DescribeImports(RequireModule<TModule>(realm, Arg(args, 0)))), length: 1);
        EventTargetBinding.DefineMethod(realm, moduleCtor, "exports", (_, args) =>
            JsValue.Object(state.DescribeExports(RequireModule<TModule>(realm, Arg(args, 0)))), length: 1);
        IdlInterfaces.DefineClassString(moduleProto, "WebAssembly.Module");

        var instanceCtor = new JsNativeFunction(realm, "Instance", 1, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, "WebAssembly.Instance");
            var module = RequireModule<TModule>(realm, Arg(args, 0));
            var importObject = args.Length > 1 ? args[1] : JsValue.Undefined;
            var prototype = IdlInterfaces.NewTargetPrototype(realm, newTarget, "WebAssembly.Instance", instanceProto);
            var imports = state.ReadImports(module, importObject, linkErrorProto);
            using var resource = imports as IDisposable;
            return JsValue.Object(state.Instantiate(module, imports, prototype, memoryProto, tableProto, linkErrorProto));
        }, isConstructor: true);
        WireConstructor(instanceCtor, instanceProto, "Instance");
        IdlInterfaces.DefineClassString(instanceProto, "WebAssembly.Instance");

        var memoryCtor = new JsNativeFunction(realm, "Memory", 1, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, "WebAssembly.Memory");
            var descriptor = Arg(args, 0);
            if (!descriptor.IsObject)
            {
                throw new JsThrow(realm.NewTypeError("WebAssembly.Memory requires a descriptor object"));
            }

            var obj = descriptor.AsObject;
            var initial = ToNonNegativeInt(realm, obj.Get("initial"), "initial");
            var maximum = obj.Get("maximum");
            ulong? limit = maximum.IsUndefined ? null : (ulong)ToNonNegativeInt(realm, maximum, "maximum");
            var prototype = IdlInterfaces.NewTargetPrototype(realm, newTarget, "WebAssembly.Memory", memoryProto);
            return JsValue.Object(state.CreateMemory(prototype, (ulong)initial, limit));
        }, isConstructor: true);
        WireConstructor(memoryCtor, memoryProto, "Memory");
        IdlInterfaces.DefineClassString(memoryProto, "WebAssembly.Memory");
        EventTargetBinding.DefineAccessor(realm, memoryProto, "buffer", (thisV, _) =>
            JsValue.Object(state.MemoryBuffer(thisV)));
        EventTargetBinding.DefineMethod(realm, memoryProto, "grow", (thisV, args) =>
            JsValue.Number(state.GrowMemory(thisV, (ulong)ToNonNegativeInt(realm, Arg(args, 0), "delta"))), length: 1);

        var tableCtor = new JsNativeFunction(realm, "Table", 1, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, "WebAssembly.Table");
            var descriptor = Arg(args, 0);
            if (!descriptor.IsObject)
            {
                throw new JsThrow(realm.NewTypeError("WebAssembly.Table requires a descriptor object"));
            }

            var obj = descriptor.AsObject;
            var element = JsValue.ToStringValue(obj.Get("element"));
            if (!StringComparer.Ordinal.Equals(element, "anyfunc") &&
                !StringComparer.Ordinal.Equals(element, "funcref"))
            {
                throw new JsThrow(realm.NewTypeError("WebAssembly.Table descriptor 'element' must be 'funcref'"));
            }

            var initial = (uint)ToNonNegativeInt(
                realm, obj.Get("initial"), "initial", "WebAssembly.Table descriptor");
            var maximum = obj.Get("maximum");
            var maximumElements = maximum.IsUndefined
                ? uint.MaxValue
                : (uint)ToNonNegativeInt(realm, maximum, "maximum", "WebAssembly.Table descriptor");
            var prototype = IdlInterfaces.NewTargetPrototype(realm, newTarget, "WebAssembly.Table", tableProto);
            return JsValue.Object(state.CreateTable(prototype, initial, maximumElements));
        }, isConstructor: true);
        WireConstructor(tableCtor, tableProto, "Table");
        IdlInterfaces.DefineClassString(tableProto, "WebAssembly.Table");
        EventTargetBinding.DefineAccessor(realm, tableProto, "length", (thisV, _) =>
            JsValue.Number(state.TableLength(thisV)));
        EventTargetBinding.DefineMethod(realm, tableProto, "get", (thisV, args) =>
            state.TableGet(thisV, Arg(args, 0)), length: 1);
        EventTargetBinding.DefineMethod(realm, tableProto, "set", (thisV, args) =>
        {
            state.TableSet(thisV, Arg(args, 0), Arg(args, 1));
            return JsValue.Undefined;
        }, length: 2);
        EventTargetBinding.DefineMethod(realm, tableProto, "grow", (thisV, args) =>
            JsValue.Number(state.TableGrow(thisV, Arg(args, 0), Arg(args, 1))), length: 1);

        var wasm = new JsObject(realm.ObjectPrototype);
        IdlInterfaces.DefineClassString(wasm, "WebAssembly");
        wasm.DefineOwnProperty("Module",
            PropertyDescriptor.Data(JsValue.Object(moduleCtor), writable: true, enumerable: false, configurable: true));
        wasm.DefineOwnProperty("Instance",
            PropertyDescriptor.Data(JsValue.Object(instanceCtor), writable: true, enumerable: false, configurable: true));
        wasm.DefineOwnProperty("Memory",
            PropertyDescriptor.Data(JsValue.Object(memoryCtor), writable: true, enumerable: false, configurable: true));
        wasm.DefineOwnProperty("Table",
            PropertyDescriptor.Data(JsValue.Object(tableCtor), writable: true, enumerable: false, configurable: true));

        InstallWasmErrorConstructor(realm, wasm, "CompileError", compileErrorProto);
        InstallWasmErrorConstructor(realm, wasm, "LinkError", linkErrorProto);
        InstallWasmErrorConstructor(realm, wasm, "RuntimeError", runtimeErrorProto);
        InstallGlobal(realm, wasm, state);
        WebAssemblyExceptionBinding.Install(realm, wasm, state);

        JsPromise Compile(byte[] stableBytes) =>
            CompileAsync(runtime, moduleProto, compileErrorProto, stableBytes, state.Compile);

        JsPromise InstantiateModule(WasmModuleObject<TModule> moduleObject, JsValue importObject) => InstantiateAsync(
            runtime,
            () => state.ReadImports(moduleObject.Module, importObject, linkErrorProto),
            imports => state.Instantiate(moduleObject.Module, imports, instanceProto, memoryProto, tableProto, linkErrorProto));

        EventTargetBinding.DefineMethod(realm, wasm, "compile", (_, args) =>
        {
            try
            {
                return JsValue.Object(Compile(CoreWebApiBinding.BytesFromBufferSource(realm, Arg(args, 0))));
            }
            catch (JsThrow ex)
            {
                return FetchBinding.RejectedPromise(realm, ex.Value);
            }
        }, length: 1);

        EventTargetBinding.DefineMethod(realm, wasm, "validate", (_, args) =>
        {
            try
            {
                var bytes = CoreWebApiBinding.BytesFromBufferSource(realm, Arg(args, 0));
                return JsValue.Boolean(state.Validate(bytes));
            }
            catch
            {
                return JsValue.False;
            }
        }, length: 1);

        EventTargetBinding.DefineMethod(realm, wasm, "instantiate", (_, args) =>
        {
            var importObject = args.Length > 1 ? args[1] : JsValue.Undefined;
            if (Arg(args, 0).IsObject && Arg(args, 0).AsObject is WasmModuleObject<TModule> moduleObject)
            {
                return JsValue.Object(InstantiateModule(moduleObject, importObject));
            }

            try
            {
                var promiseOfModule = Compile(CoreWebApiBinding.BytesFromBufferSource(realm, Arg(args, 0)));
                return JsValue.Object(InstantiatePromiseOfModule<TModule>(
                    realm, promiseOfModule, module => InstantiateModule(module, importObject)));
            }
            catch (JsThrow ex)
            {
                return FetchBinding.RejectedPromise(realm, ex.Value);
            }
        }, length: 1);

        EventTargetBinding.DefineMethod(realm, wasm, "compileStreaming", (_, args) =>
            StreamBytes(realm, Arg(args, 0), bytes => JsValue.Object(Compile(bytes))), length: 1);

        EventTargetBinding.DefineMethod(realm, wasm, "instantiateStreaming", (_, args) =>
        {
            var importObject = args.Length > 1 ? args[1] : JsValue.Undefined;
            var promiseOfModule = StreamPromises.ResolvedWith(
                realm, StreamBytes(realm, Arg(args, 0), bytes => JsValue.Object(Compile(bytes))));
            return JsValue.Object(InstantiatePromiseOfModule<TModule>(
                realm, promiseOfModule, module => InstantiateModule(module, importObject)));
        }, length: 1);

        realm.GlobalObject.DefineOwnProperty("WebAssembly",
            PropertyDescriptor.Data(JsValue.Object(wasm), writable: true, enumerable: false, configurable: true));
    }

    // Wrappers that Table.get creates count, as do export wrappers.
    internal static bool IsExportedFunction(JsObject value) =>
        WasmFunctionReferences.TryGetValue(value, out _) || ManagedWasmState.IsExportedFunction(value);

    private static JsValue Arg(JsValue[] args, int index)
        => index < args.Length ? args[index] : JsValue.Undefined;

    internal static void WireConstructor(JsObject ctor, JsObject proto, string name)
    {
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        ctor.DefineOwnProperty("name",
            PropertyDescriptor.Data(JsValue.String(name), writable: false, enumerable: false, configurable: true));
    }

    private static void InstallWasmErrorConstructor(
        JsRealm realm,
        JsObject wasm,
        string name,
        JsObject prototype)
    {
        var ctor = new JsNativeFunction(realm, name, 1, (newTarget, args) =>
        {
            // A WebAssembly error constructor is also callable as a function.
            var instanceProto = AbstractOperations.IsNativeConstruct(newTarget)
                ? IdlInterfaces.NewTargetPrototype(realm, newTarget, $"WebAssembly.{name}", prototype)
                : prototype;
            var instance = new JsObject(instanceProto);
            ApplyMessageAndCause(instance, args);
            return JsValue.Object(instance);
        }, isConstructor: true);

        WireConstructor(ctor, prototype, name);
        ctor.SetPrototypeOf(realm.GlobalObject.Get("Error").IsObject
            ? realm.GlobalObject.Get("Error").AsObject
            : realm.FunctionPrototype);
        prototype.DefineOwnProperty("name",
            PropertyDescriptor.Data(JsValue.String(name), writable: true, enumerable: false, configurable: true));
        prototype.DefineOwnProperty("message",
            PropertyDescriptor.Data(JsValue.String(""), writable: true, enumerable: false, configurable: true));
        wasm.DefineOwnProperty(name,
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
    }

    private static void ApplyMessageAndCause(JsObject instance, JsValue[] args)
    {
        if (args.Length > 0 && !args[0].IsUndefined)
        {
            instance.DefineOwnProperty("message",
                PropertyDescriptor.Data(
                    JsValue.String(JsValue.ToStringValue(args[0])),
                    writable: true,
                    enumerable: false,
                    configurable: true));
        }

        if (args.Length > 1 && args[1].IsObject)
        {
            var options = args[1].AsObject;
            if (options.HasOwn("cause"))
            {
                instance.DefineOwnProperty("cause",
                    PropertyDescriptor.Data(
                        options.Get("cause"),
                        writable: true,
                        enumerable: false,
                        configurable: true));
            }
        }
    }

    internal static JsValue NewWasmError(JsObject prototype, string message)
    {
        var error = new JsObject(prototype);
        error.DefineOwnProperty("message",
            PropertyDescriptor.Data(JsValue.String(message), writable: true, enumerable: false, configurable: true));
        return JsValue.Object(error);
    }

    private static bool IsValidModule(byte[] bytes)
    {
        IntPtr error;
        fixed (byte* pointer = &MemoryMarshal.GetArrayDataReference(bytes))
        {
            error = WasmtimeNative.wasmtime_module_validate(
                WasmtimeNative.EngineHandle(SharedEngine.Value), pointer, (nuint)bytes.Length);
        }

        if (error == IntPtr.Zero)
        {
            return true;
        }

        WasmtimeNative.TakeErrorMessage(error);
        return false;
    }

    private static WasmtimeMemory NewMemory(WasmRealmState state, ulong initial, ulong? maximum)
    {
        var memoryType = WasmtimeNative.NewMemoryType(initial, maximum);
        try
        {
            WasmtimeMemory memory;
            WasmtimeNative.ThrowIfError(
                WasmtimeNative.wasmtime_memory_new(state.Context, memoryType, &memory), "Creating a memory");
            return memory;
        }
        finally
        {
            WasmtimeNative.wasm_memorytype_delete(memoryType);
        }
    }

    private static WasmtimeTable NewFuncRefTable(WasmRealmState state, uint initial, uint maximum)
    {
        var limits = new WasmLimits { Minimum = initial, Maximum = maximum };
        var tableType = WasmtimeNative.wasm_tabletype_new(WasmtimeNative.NewValType(WasmValueType.FuncRef), &limits);
        try
        {
            var empty = new WasmtimeVal { Kind = WasmtimeVal.KindFuncRef };
            WasmtimeTable table;
            WasmtimeNative.ThrowIfError(
                WasmtimeNative.wasmtime_table_new(state.Context, tableType, &empty, &table), "Creating a table");
            return table;
        }
        finally
        {
            WasmtimeNative.wasm_tabletype_delete(tableType);
        }
    }

    // [WASM-JS-API] "compile a WebAssembly module" runs HostEnsureCanCompileWasmBytes first.
    private static void EnsureMayCompile(JsRealm realm, JsObject compileErrorProto)
    {
        if (!StringCompilation.AllowsWasm(realm))
        {
            throw new JsThrow(NewWasmError(compileErrorProto, RefusedCompileMessage));
        }
    }

    private static TModule RequireModule<TModule>(JsRealm realm, JsValue value) where TModule : class
    {
        if (value.IsObject && value.AsObject is WasmModuleObject<TModule> module)
        {
            return module.Module;
        }

        throw new JsThrow(realm.NewTypeError("Expected WebAssembly.Module"));
    }

    private static WasmMemoryObject RequireMemory(JsRealm realm, JsValue value)
    {
        if (value.IsObject && value.AsObject is WasmMemoryObject memory)
        {
            return memory;
        }

        throw new JsThrow(realm.NewTypeError("Expected WebAssembly.Memory"));
    }

    private static WasmTableObject RequireTable(JsRealm realm, JsValue value)
    {
        if (value.IsObject && value.AsObject is WasmTableObject table)
        {
            return table;
        }

        throw new JsThrow(realm.NewTypeError("Expected WebAssembly.Table"));
    }

    // [WASM-JS-API] Table get, set and grow throw a TypeError for an element type script
    // cannot take. Starling converts funcref elements only.
    private static WasmTableObject RequireFuncRefTable(JsRealm realm, JsValue value)
    {
        var table = RequireTable(realm, value);
        if (table.ElementType != WasmValueType.FuncRef)
        {
            throw new JsThrow(realm.NewTypeError("Starling cannot pass this WebAssembly.Table's elements to script"));
        }

        return table;
    }

    // [WASM-JS-API] "read the imports", into a linker the caller disposes.
    private static WasmtimeLinkerHandle ReadImports(
        WasmRealmState state,
        JsRealm realm,
        WasmtimeModuleHandle module,
        JsValue importObject,
        JsObject linkErrorProto)
    {
        var linker = new WasmtimeLinkerHandle(
            WasmtimeNative.wasmtime_linker_new(WasmtimeNative.EngineHandle(SharedEngine.Value)));
        try
        {
            RegisterImports(state, realm, linker, module, importObject, linkErrorProto);
            return linker;
        }
        catch
        {
            linker.Dispose();
            throw;
        }
    }

    // [WASM-JS-API] "instantiate the core of a WebAssembly module", then "initialize an instance object".
    private static WasmInstanceObject InstantiateCore(
        WasmRealmState state,
        JsRealm realm,
        JsObject instanceProto,
        JsObject memoryProto,
        JsObject tableProto,
        JsObject linkErrorProto,
        JsObject runtimeErrorProto,
        WasmtimeModuleHandle module,
        WasmtimeLinkerHandle linker)
    {
        var instance = WasmExecutionStack.Run(realm, () =>
            Instantiate(state, linker, module, linkErrorProto, runtimeErrorProto));
        var exports = BuildExports(state, realm, memoryProto, tableProto, module, instance, linker.ImportedFunctions);
        return new WasmInstanceObject(instanceProto, exports);
    }

    // Instantiation runs the start function, so it enters the store like an export call.
    private static WasmtimeInstance Instantiate(
        WasmRealmState state,
        WasmtimeLinkerHandle linker,
        WasmtimeModuleHandle module,
        JsObject linkErrorProto,
        JsObject runtimeErrorProto)
    {
        WasmtimeInstance instance;
        IntPtr trap;
        IntPtr error;
        state.EnterWasmCall();
        try
        {
            error = WasmtimeNative.wasmtime_linker_instantiate(
                linker.DangerousGetHandle(), state.Context, module.DangerousGetHandle(), &instance, &trap);
        }
        finally
        {
            state.ExitWasmCall();
        }

        GC.KeepAlive(linker);
        GC.KeepAlive(module);
        if (TakeFailureMessage(error, trap) is { } failure)
        {
            // [WASM-JS-API] "instantiate the core of a WebAssembly module": a start function
            // that throws passes its exception on, and one that traps is a RuntimeError.
            if (state.TakeCallFailure() is { } thrown)
            {
                throw new JsThrow(thrown);
            }

            throw new JsThrow(NewWasmError(trap != IntPtr.Zero ? runtimeErrorProto : linkErrorProto, failure));
        }

        return instance;
    }

    // Deletes both. Wasmtime reports a failed call through one or the other.
    private static string? TakeFailureMessage(IntPtr error, IntPtr trap)
    {
        string? message = null;
        if (error != IntPtr.Zero)
        {
            message = WasmtimeNative.TakeErrorMessage(error);
        }

        if (trap != IntPtr.Zero)
        {
            message = WasmtimeNative.TakeTrapMessage(trap);
        }

        return message;
    }

    // [WASM-JS-API] Module.imports(moduleObject).
    private static JsArray DescribeImports(JsRealm realm, WasmtimeModuleHandle module)
    {
        var descriptors = new List<JsValue>();
        WasmPointerVec imports;
        WasmtimeNative.wasmtime_module_imports(module.DangerousGetHandle(), &imports);
        try
        {
            for (nuint i = 0; i < imports.Size; i++)
            {
                var importType = imports.Data[i];
                var descriptor = new JsObject(realm.ObjectPrototype);
                DefineDescriptorMember(
                    descriptor, "module", WasmtimeNative.ReadName(WasmtimeNative.wasm_importtype_module(importType)));
                DefineDescriptorMember(
                    descriptor, "name", WasmtimeNative.ReadName(WasmtimeNative.wasm_importtype_name(importType)));
                DefineDescriptorMember(descriptor, "kind", KindName(WasmtimeNative.wasm_importtype_type(importType)));
                descriptors.Add(JsValue.Object(descriptor));
            }
        }
        finally
        {
            WasmtimeNative.wasm_importtype_vec_delete(&imports);
            GC.KeepAlive(module);
        }

        return new JsArray(realm, [.. descriptors]);
    }

    // [WASM-JS-API] Module.exports(moduleObject).
    private static JsArray DescribeExports(JsRealm realm, WasmtimeModuleHandle module)
    {
        var descriptors = new List<JsValue>();
        WasmPointerVec exports;
        WasmtimeNative.wasmtime_module_exports(module.DangerousGetHandle(), &exports);
        try
        {
            for (nuint i = 0; i < exports.Size; i++)
            {
                var exportType = exports.Data[i];
                var descriptor = new JsObject(realm.ObjectPrototype);
                DefineDescriptorMember(
                    descriptor, "name", WasmtimeNative.ReadName(WasmtimeNative.wasm_exporttype_name(exportType)));
                DefineDescriptorMember(descriptor, "kind", KindName(WasmtimeNative.wasm_exporttype_type(exportType)));
                descriptors.Add(JsValue.Object(descriptor));
            }
        }
        finally
        {
            WasmtimeNative.wasm_exporttype_vec_delete(&exports);
            GC.KeepAlive(module);
        }

        return new JsArray(realm, [.. descriptors]);
    }

    internal static void DefineDescriptorMember(JsObject descriptor, string name, string value) =>
        descriptor.DefineOwnProperty(name,
            PropertyDescriptor.Data(JsValue.String(value), writable: true, enumerable: true, configurable: true));

    // [WASM-JS-API] "string value of the extern type".
    private static string KindName(IntPtr externType) => WasmtimeNative.wasm_externtype_kind(externType) switch
    {
        WasmtimeNative.ExternTypeFunc => "function",
        WasmtimeNative.ExternTypeGlobal => "global",
        WasmtimeNative.ExternTypeTable => "table",
        WasmtimeNative.ExternTypeMemory => "memory",
        WasmtimeNative.ExternTypeTag => "tag",
        var kind => throw new InvalidOperationException($"Unknown WebAssembly extern kind {kind}."),
    };

    // [WASM-JS-API] "read the imports".
    private static void RegisterImports(
        WasmRealmState state,
        JsRealm realm,
        WasmtimeLinkerHandle linker,
        WasmtimeModuleHandle module,
        JsValue importObject,
        JsObject linkErrorProto)
    {
        WasmPointerVec imports;
        WasmtimeNative.wasmtime_module_imports(module.DangerousGetHandle(), &imports);
        try
        {
            for (nuint i = 0; i < imports.Size; i++)
            {
                var importType = imports.Data[i];
                var moduleName = WasmtimeNative.ReadName(WasmtimeNative.wasm_importtype_module(importType));
                var name = WasmtimeNative.ReadName(WasmtimeNative.wasm_importtype_name(importType));
                var externType = WasmtimeNative.wasm_importtype_type(importType);
                var value = ResolveImport(realm, importObject, moduleName, name, linkErrorProto);
                RegisterImport(state, realm, linker, moduleName, name, externType, value, linkErrorProto);
            }
        }
        finally
        {
            WasmtimeNative.wasm_importtype_vec_delete(&imports);
            GC.KeepAlive(module);
        }
    }

    private static void RegisterImport(
        WasmRealmState state,
        JsRealm realm,
        WasmtimeLinkerHandle linker,
        string moduleName,
        string name,
        IntPtr externType,
        JsValue value,
        JsObject linkErrorProto)
    {
        switch (WasmtimeNative.wasm_externtype_kind(externType))
        {
            case WasmtimeNative.ExternTypeFunc:
                if (!AbstractOperations.IsCallable(value))
                {
                    throw new JsThrow(NewWasmError(
                        linkErrorProto, $"WebAssembly import {moduleName}.{name} must be a function"));
                }

                // Link directly so Wasmtime checks the function signature before the start function runs.
                if (WasmFunctionReferences.TryGetValue(value.AsObject, out var reference) && reference.Owner == state)
                {
                    linker.ImportedFunctions.Add(value.AsObject);
                    state.Define(linker, moduleName, name,
                        new WasmtimeExtern { Kind = WasmtimeNative.ExternKindFunc, Func = reference.Function });
                    break;
                }

                linker.ImportedFunctions.Add(null);
                WasmHostImport.Define(
                    linker, state, moduleName, name, WasmtimeNative.wasm_externtype_as_functype_const(externType), value);
                break;
            case WasmtimeNative.ExternTypeGlobal:
                RegisterGlobal(state, linker, moduleName, name, externType, value, linkErrorProto);
                break;
            case WasmtimeNative.ExternTypeMemory:
                var memory = RequireImportedMemory(state, moduleName, name, externType, value, linkErrorProto);
                state.Define(linker, moduleName, name,
                    new WasmtimeExtern { Kind = WasmtimeNative.ExternKindMemory, Memory = memory.Native });
                break;
            case WasmtimeNative.ExternTypeTable:
                if (!value.IsObject || value.AsObject is not WasmTableObject table)
                {
                    throw new JsThrow(NewWasmError(linkErrorProto, $"WebAssembly import {moduleName}.{name} must be a WebAssembly.Table"));
                }

                if (!ReferenceEquals(table.Owner, state))
                {
                    throw new JsThrow(NewWasmError(
                        linkErrorProto, $"WebAssembly import {moduleName}.{name} is a WebAssembly.Table from another realm"));
                }

                state.Define(linker, moduleName, name,
                    new WasmtimeExtern { Kind = WasmtimeNative.ExternKindTable, Table = table.Native });
                break;
            case WasmtimeNative.ExternTypeTag:
                // [WASM-JS-API] "read the imports" checks only that the value is a Tag.
                // Instantiation checks its type.
                if (!value.IsObject || value.AsObject is not WasmTagObject tag)
                {
                    throw new JsThrow(NewWasmError(
                        linkErrorProto, $"WebAssembly import {moduleName}.{name} must be a WebAssembly.Tag"));
                }

                if (!state.Owns(tag))
                {
                    throw new JsThrow(NewWasmError(
                        linkErrorProto, $"WebAssembly import {moduleName}.{name} is a WebAssembly.Tag from another realm"));
                }

                state.DefineTag(linker, moduleName, name, tag);
                break;
            default:
                throw new JsThrow(NewWasmError(
                    linkErrorProto, $"Unsupported WebAssembly import {moduleName}.{name}"));
        }
    }

    internal static JsValue ResolveImport(JsRealm realm, JsValue importObject, string moduleName, string name, JsObject linkErrorProto)
    {
        if (!importObject.IsObject)
        {
            throw MissingImport(moduleName, name, linkErrorProto);
        }

        var moduleValue = AbstractOperations.Get(realm.ActiveVm, importObject.AsObject, moduleName);
        if (!moduleValue.IsObject)
        {
            throw MissingImport(moduleName, name, linkErrorProto);
        }

        return AbstractOperations.Get(realm.ActiveVm, moduleValue.AsObject, name);
    }

    private static JsThrow MissingImport(string moduleName, string name, JsObject linkErrorProto) =>
        new(NewWasmError(linkErrorProto, $"Missing WebAssembly import {moduleName}.{name}"));

    private static WasmMemoryObject RequireImportedMemory(
        WasmRealmState state,
        string moduleName,
        string name,
        IntPtr externType,
        JsValue value,
        JsObject linkErrorProto)
    {
        if (!value.IsObject || value.AsObject is not WasmMemoryObject memoryObject)
        {
            throw new JsThrow(NewWasmError(
                linkErrorProto, $"WebAssembly import {moduleName}.{name} must be a memory"));
        }

        if (!ReferenceEquals(memoryObject.Owner, state))
        {
            throw new JsThrow(NewWasmError(
                linkErrorProto, $"WebAssembly import {moduleName}.{name} is a WebAssembly.Memory from another realm"));
        }

        var minimum = WasmtimeNative.wasmtime_memorytype_minimum(WasmtimeNative.wasm_externtype_as_memorytype_const(externType));
        if (memoryObject.SizeInPages < minimum)
        {
            throw new JsThrow(NewWasmError(
                linkErrorProto, $"WebAssembly import {moduleName}.{name} memory is smaller than required"));
        }

        return memoryObject;
    }

    // [WASM-JS-API] "create an exports object", in the module's export order.
    private static JsObject BuildExports(
        WasmRealmState state,
        JsRealm realm,
        JsObject memoryProto,
        JsObject tableProto,
        WasmtimeModuleHandle module,
        WasmtimeInstance instance,
        List<JsObject?> importedFunctions)
    {
        var exports = new JsObject(realm.ObjectPrototype);
        WasmPointerVec exportTypes;
        WasmtimeNative.wasmtime_module_exports(module.DangerousGetHandle(), &exportTypes);
        try
        {
            for (nuint i = 0; i < exportTypes.Size; i++)
            {
                var exportType = exportTypes.Data[i];
                var name = WasmtimeNative.ReadName(WasmtimeNative.wasm_exporttype_name(exportType));
                var index = module.ExportFunctions.Length == 0 ? -1 : module.ExportFunctions[i];
                var imported = (uint)index < (uint)importedFunctions.Count ? importedFunctions[index] : null;
                var value = ExportValue(
                    state, memoryProto, tableProto, instance, name, WasmtimeNative.wasm_exporttype_type(exportType), imported);
                if (value is { } exported)
                {
                    exports.DefineOwnProperty(name,
                        PropertyDescriptor.Data(exported, writable: true, enumerable: true, configurable: true));
                }
            }
        }
        finally
        {
            WasmtimeNative.wasm_exporttype_vec_delete(&exportTypes);
            GC.KeepAlive(module);
        }

        return exports;
    }

    private static JsValue? ExportValue(
        WasmRealmState state,
        JsObject memoryProto,
        JsObject tableProto,
        WasmtimeInstance instance,
        string name,
        IntPtr externType,
        JsObject? imported)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        WasmtimeExtern item;
        bool found;
        fixed (byte* namePointer = &MemoryMarshal.GetArrayDataReference(nameBytes))
        {
            found = WasmtimeNative.wasmtime_instance_export_get(
                state.Context, &instance, namePointer, (nuint)nameBytes.Length, &item);
        }

        if (!found)
        {
            throw new InvalidOperationException($"The instance has no export named {name}.");
        }

        switch (item.Kind)
        {
            case WasmtimeNative.ExternKindFunc:
                var signature = WasmtimeNative.ReadSignature(WasmtimeNative.wasm_externtype_as_functype_const(externType));
                var function = item.Func;
                // A re-export can have a fresh VMFuncRef. Cache its alias for subsequent Table.get calls.
                return JsValue.Object(state.FunctionObject(function, () => imported ?? NewExportedFunction(state, function, name, signature)));
            case WasmtimeNative.ExternKindGlobal:
                return JsValue.Object(ExportGlobal(state, item.Global, externType));
            case WasmtimeNative.ExternKindMemory:
                var memory = item.Memory;
                return JsValue.Object(state.MemoryObject(memory, () => new WasmMemoryObject(memoryProto, state, memory)));
            case WasmtimeNative.ExternKindTable:
                return JsValue.Object(new WasmTableObject(tableProto, state, item.Table));
            case WasmtimeNative.ExternKindTag:
                return JsValue.Object(state.TagObjectFor(item.Tag));
            default:
                return null;
        }
    }

    private static JsObject BuildInstantiateResult(
        JsRealm realm,
        JsObject moduleWrapper,
        WasmInstanceObject instanceWrapper)
    {
        var result = new JsObject(realm.ObjectPrototype);
        result.DefineOwnProperty("module",
            PropertyDescriptor.Data(JsValue.Object(moduleWrapper), writable: true, enumerable: true, configurable: true));
        result.DefineOwnProperty("instance",
            PropertyDescriptor.Data(JsValue.Object(instanceWrapper), writable: true, enumerable: true, configurable: true));
        return result;
    }

    // [WASM-JS-API] "create a new Exported Function". The caller goes through the
    // realm's function cache, so one function has one script object.
    private static JsNativeFunction NewExportedFunction(
        WasmRealmState state,
        WasmtimeFunc function,
        string name,
        WasmFunctionSignature signature)
    {
        var reference = new WasmFunctionReference(state, function, name, signature);
        var fn = new JsNativeFunction(state.Realm, name, signature.Parameters.Length, (_, args) =>
            InvokeWasmFunction(reference, args), isConstructor: false);
        WasmFunctionReferences.Add(fn, reference);
        return fn;
    }

    private static JsValue InvokeWasmFunction(WasmFunctionReference function, JsValue[] args) =>
        WasmExecutionStack.Run(function.Owner.Realm, () => InvokeWasmFunctionCore(function, args));

    // [WASM-JS-API] "call an Exported Function".
    private static JsValue InvokeWasmFunctionCore(WasmFunctionReference function, JsValue[] args)
    {
        var state = function.Owner;
        var realm = state.Realm;
        var signature = function.Signature;
        if (!signature.ScriptCanCall)
        {
            throw new JsThrow(realm.NewTypeError(
                $"WebAssembly function {function.Name} takes or returns a type that Starling cannot pass to script"));
        }

        var parameters = new WasmtimeVal[signature.Parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            parameters[i] = ToWasmValue(realm, Arg(args, i), signature.Parameters[i]);
        }

        var results = new WasmtimeVal[signature.Results.Length];
        var native = function.Function;
        IntPtr error;
        IntPtr trap;
        state.EnterWasmCall();
        try
        {
            fixed (WasmtimeVal* parameterPointer = &MemoryMarshal.GetArrayDataReference(parameters))
            fixed (WasmtimeVal* resultPointer = &MemoryMarshal.GetArrayDataReference(results))
            {
                error = WasmtimeNative.wasmtime_func_call(
                    state.Context, &native, parameterPointer, (nuint)parameters.Length,
                    resultPointer, (nuint)results.Length, &trap);
            }
        }
        finally
        {
            state.ExitWasmCall();
        }

        var failure = TakeFailureMessage(error, trap);
        if (failure is not null)
        {
            // An exception that leaves wasm, or a value an import threw, reaches the
            // caller. A trap is a RuntimeError.
            if (state.TakeCallFailure() is { } thrown)
            {
                throw new JsThrow(thrown);
            }

            var outcome = trap != IntPtr.Zero ? "trapped" : "failed";
            throw new JsThrow(NewWasmError(
                state.RuntimeErrorPrototype, $"WebAssembly function {function.Name} {outcome}: {failure}"));
        }

        return FromWasmResults(realm, results);
    }

    private static WasmtimeVal ToWasmValue(JsRealm realm, JsValue value, WasmValueType type) => type switch
    {
        WasmValueType.I32 => new WasmtimeVal { Kind = WasmtimeVal.KindI32, I32 = ToWasmI32(realm, value) },
        WasmValueType.I64 => new WasmtimeVal { Kind = WasmtimeVal.KindI64, I64 = ToWasmI64(realm, value) },
        WasmValueType.F32 => new WasmtimeVal { Kind = WasmtimeVal.KindF32, F32Bits = BitConverter.SingleToUInt32Bits(ToWasmF32(realm, value)) },
        WasmValueType.F64 => new WasmtimeVal { Kind = WasmtimeVal.KindF64, F64Bits = BitConverter.DoubleToUInt64Bits(ToWasmF64(realm, value)) },
        _ => throw new InvalidOperationException($"Script cannot pass a WebAssembly value of type {type}."),
    };

    // [WASM-JS-API] ToWebAssemblyValue for the numeric types. Export arguments, import
    // results and WebAssembly.Exception payloads all convert through these. An object
    // runs its valueOf or Symbol.toPrimitive, which may throw.
    internal static int ToWasmI32(JsRealm realm, JsValue value) => AbstractOperations.ToInt32(realm, value);

    // ECMAScript ToBigInt64: the BigInt modulo 2^64, read as a signed value.
    internal static long ToWasmI64(JsRealm realm, JsValue value) =>
        unchecked((long)(ulong)(AbstractOperations.ToBigInt(realm, value) & ulong.MaxValue));

    internal static float ToWasmF32(JsRealm realm, JsValue value) => (float)AbstractOperations.ToNumber(realm, value);

    internal static double ToWasmF64(JsRealm realm, JsValue value) => AbstractOperations.ToNumber(realm, value);

    private static JsValue FromWasmResults(JsRealm realm, WasmtimeVal[] results)
    {
        if (results.Length == 0)
        {
            return JsValue.Undefined;
        }

        if (results.Length == 1)
        {
            return FromWasmValue(results[0]);
        }

        var array = new JsArray(realm);
        foreach (var result in results)
        {
            array.Push(FromWasmValue(result));
        }

        return JsValue.Object(array);
    }

    // [WASM-JS-API] ToJSValue for the numeric types.
    internal static JsValue FromWasmValue(WasmtimeVal value) => value.Kind switch
    {
        WasmtimeVal.KindI32 => JsValue.Number(value.I32),
        WasmtimeVal.KindI64 => JsValue.BigInt(new BigInteger(value.I64)),
        WasmtimeVal.KindF32 => JsValue.Number(BitConverter.UInt32BitsToSingle(value.F32Bits)),
        WasmtimeVal.KindF64 => JsValue.Number(BitConverter.UInt64BitsToDouble(value.F64Bits)),
        _ => throw new InvalidOperationException($"Script cannot take a WebAssembly value of kind {value.Kind}."),
    };

    private static JsValue FromTableValue(JsRealm realm, WasmTableObject table, WasmtimeVal value)
    {
        if (value.Kind != WasmtimeVal.KindFuncRef)
        {
            throw new JsThrow(realm.NewTypeError("Unsupported WebAssembly.Table value"));
        }

        if (value.FuncRef.StoreId == 0)
        {
            return JsValue.Null;
        }

        return FromFunctionReference(table.Owner, value.FuncRef);
    }

    private static JsValue FromFunctionReference(WasmRealmState owner, WasmtimeFunc function)
    {
        return JsValue.Object(owner.FunctionObject(function, () =>
            NewExportedFunction(owner, function, TableFunctionName, ReadFunctionSignature(owner, function))));
    }

    private static WasmFunctionSignature ReadFunctionSignature(WasmRealmState owner, WasmtimeFunc function)
    {
        var funcType = WasmtimeNative.wasmtime_func_type(owner.Context, &function);
        try
        {
            return WasmtimeNative.ReadSignature(funcType);
        }
        finally
        {
            WasmtimeNative.wasm_functype_delete(funcType);
        }
    }

    private static WasmtimeVal ToTableValue(JsRealm realm, WasmTableObject table, JsValue value, bool defaultToNull)
    {
        if (value.IsNull || (defaultToNull && value.IsUndefined))
        {
            return new WasmtimeVal { Kind = WasmtimeVal.KindFuncRef };
        }

        if (!value.IsObject ||
            !WasmFunctionReferences.TryGetValue(value.AsObject, out var reference))
        {
            throw new JsThrow(realm.NewTypeError("WebAssembly.Table value must be a wasm function or null"));
        }

        if (!ReferenceEquals(reference.Owner, table.Owner))
        {
            throw new JsThrow(realm.NewTypeError("WebAssembly.Table value is a wasm function from another realm"));
        }

        return new WasmtimeVal { Kind = WasmtimeVal.KindFuncRef, FuncRef = reference.Function };
    }

    internal static int ToNonNegativeInt(
        JsRealm realm,
        JsValue value,
        string name,
        string owner = "WebAssembly.Memory descriptor")
    {
        var number = JsValue.ToNumber(value);
        if (double.IsNaN(number) || number < 0 || number > int.MaxValue)
        {
            throw new JsThrow(realm.NewTypeError($"{owner} '{name}' must be a non-negative integer"));
        }

        return (int)number;
    }

    internal static uint ToTableIndex(JsRealm realm, JsValue value, ulong length)
    {
        var number = JsValue.ToNumber(value);
        if (double.IsNaN(number) ||
            number < 0 ||
            number >= length ||
            number > uint.MaxValue ||
            Math.Truncate(number) != number)
        {
            throw new JsThrow(realm.NewRangeError("WebAssembly.Table index out of bounds"));
        }

        return (uint)number;
    }

    private static JsValue StreamBytes(JsRealm realm, JsValue source, Func<byte[], JsValue> onBytes)
    {
        var sourcePromise = PromiseResolve(realm, source);
        var bytesPromise = PromiseThen(realm, sourcePromise, new JsNativeFunction(realm, "", 1, (_, args) =>
        {
            var response = Arg(args, 0);
            if (!response.IsObject)
            {
                throw new JsThrow(realm.NewTypeError("WebAssembly streaming source must resolve to a Response"));
            }

            var arrayBuffer = response.AsObject.Get("arrayBuffer");
            if (!AbstractOperations.IsCallable(arrayBuffer))
            {
                throw new JsThrow(realm.NewTypeError("WebAssembly streaming source has no arrayBuffer method"));
            }

            return AbstractOperations.Call(realm.ActiveVm, arrayBuffer, response, Array.Empty<JsValue>());
        }, isConstructor: false));

        return PromiseThen(realm, bytesPromise, new JsNativeFunction(realm, "", 1, (_, args) =>
        {
            var bytes = CoreWebApiBinding.BytesFromBufferSource(realm, Arg(args, 0));
            return onBytes(bytes);
        }, isConstructor: false));
    }

    private static JsValue PromiseResolve(JsRealm realm, JsValue value)
    {
        if (realm.PromiseConstructor is null)
        {
            throw new InvalidOperationException("Promise not installed");
        }

        var resolve = realm.PromiseConstructor.Get("resolve");
        return AbstractOperations.Call(realm.ActiveVm, resolve,
            JsValue.Object(realm.PromiseConstructor), new[] { value });
    }

    private static JsValue PromiseThen(JsRealm realm, JsValue promise, JsObject onFulfilled)
    {
        if (!promise.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Expected Promise"));
        }

        var then = promise.AsObject.Get("then");
        if (!AbstractOperations.IsCallable(then))
        {
            throw new JsThrow(realm.NewTypeError("Expected thenable Promise"));
        }

        return AbstractOperations.Call(realm.ActiveVm, then, promise,
            new[] { JsValue.Object(onFulfilled) });
    }
}

internal sealed class WasmModuleObject<TModule>(JsObject? prototype, TModule module) : JsObject(prototype) where TModule : class
{
    public TModule Module { get; } = module;
}

internal sealed class WasmInstanceObject : JsObject
{
    public WasmInstanceObject(JsObject? prototype, JsObject exports) : base(prototype)
    {
        DefineOwnProperty("exports",
            PropertyDescriptor.Data(JsValue.Object(exports), writable: false, enumerable: true, configurable: true));
    }
}

/// <summary>A memory in <see cref="Owner"/>'s store. Every native call uses that store.</summary>
internal sealed unsafe class WasmMemoryObject : JsObject
{
    private WasmtimeMemory _native;
    private JsArrayBuffer? _buffer;

    public WasmMemoryObject(JsObject? prototype, WasmRealmState owner, WasmtimeMemory native) : base(prototype)
    {
        Owner = owner;
        _native = native;
    }

    public WasmRealmState Owner { get; }

    public WasmtimeMemory Native => _native;

    public ulong SizeInPages
    {
        get
        {
            fixed (WasmtimeMemory* memory = &_native)
            {
                return WasmtimeNative.wasmtime_memory_size(Owner.Context, memory);
            }
        }
    }

    public int ByteLength
    {
        get
        {
            fixed (WasmtimeMemory* memory = &_native)
            {
                return checked((int)WasmtimeNative.wasmtime_memory_data_size(Owner.Context, memory));
            }
        }
    }

    // Growing may move the memory, so each read asks for the current base and length.
    public Span<byte> Bytes
    {
        get
        {
            fixed (WasmtimeMemory* memory = &_native)
            {
                var context = Owner.Context;
                var length = checked((int)WasmtimeNative.wasmtime_memory_data_size(context, memory));
                return new Span<byte>(WasmtimeNative.wasmtime_memory_data(context, memory), length);
            }
        }
    }

    /// <summary>[WASM-JS-API] [[BufferObject]]: a fixed-length buffer over the whole memory
    /// as it was at the last refresh.</summary>
    public JsArrayBuffer Buffer
    {
        get
        {
            _buffer ??= NewBuffer();
            return _buffer;
        }
    }

    /// <summary>[WASM-JS-API] "grow the memory buffer": grows by <paramref name="delta"/>
    /// pages, refreshes the buffer even for 0 pages, and returns the old size in pages.</summary>
    /// <exception cref="JsThrow">A RangeError: the memory cannot grow that far.</exception>
    public ulong Grow(ulong delta)
    {
        ulong previous;
        IntPtr error;
        fixed (WasmtimeMemory* memory = &_native)
        {
            error = WasmtimeNative.wasmtime_memory_grow(Owner.Context, memory, delta, &previous);
        }

        if (error != IntPtr.Zero)
        {
            throw new JsThrow(Owner.Realm.NewRangeError(
                $"WebAssembly.Memory could not grow: {WasmtimeNative.TakeErrorMessage(error)}"));
        }

        Refresh();
        return previous;
    }

    /// <summary>[WASM-JS-API] the steps after a memory.grow instruction. Wasmtime reports no
    /// instruction, so this runs each time wasm returns control to script and refreshes the
    /// buffer when the memory's size changed. A memory.grow of 0 pages goes unseen.</summary>
    public void RefreshAfterWasm()
    {
        if (_buffer is not null && _buffer.ByteLength != ByteLength)
        {
            Refresh();
        }
    }

    // [WASM-JS-API] "refresh the Memory buffer" for a fixed-length buffer. A buffer that
    // script has not read yet has nothing to detach, and the next read makes it new.
    private void Refresh()
    {
        _buffer?.Detach();
        _buffer = null;
    }

    private JsArrayBuffer NewBuffer() =>
        JsArrayBuffer.Wrap(Owner.Realm.ArrayBufferPrototype, new WasmMemoryBufferStorage(this, ByteLength));
}

/// <summary>The bytes of a memory up to <see cref="ByteLength"/>, its size when the buffer
/// was made. A memory never shrinks, so the range stays valid as the memory grows.</summary>
internal sealed class WasmMemoryBufferStorage(WasmMemoryObject memory, int byteLength) : IJsArrayBufferStorage
{
    public int ByteLength => byteLength;

    public Span<byte> GetSpan() => memory.Bytes[..byteLength];
}

/// <summary>A table in <see cref="Owner"/>'s store. Every native call uses that store.</summary>
internal sealed unsafe class WasmTableObject : JsObject
{
    private WasmtimeTable _native;

    public WasmTableObject(JsObject? prototype, WasmRealmState owner, WasmtimeTable native) : base(prototype)
    {
        Owner = owner;
        _native = native;
        fixed (WasmtimeTable* table = &_native)
        {
            var tableType = WasmtimeNative.wasmtime_table_type(owner.Context, table);
            try
            {
                ElementType = WasmtimeNative.ClassifyValType(WasmtimeNative.wasm_tabletype_element(tableType));
            }
            finally
            {
                WasmtimeNative.wasm_tabletype_delete(tableType);
            }
        }
    }

    public WasmRealmState Owner { get; }

    public WasmtimeTable Native => _native;

    public WasmValueType ElementType { get; }

    public ulong Size
    {
        get
        {
            fixed (WasmtimeTable* table = &_native)
            {
                return WasmtimeNative.wasmtime_table_size(Owner.Context, table);
            }
        }
    }

    /// <summary>The element at <paramref name="index"/>, which the caller has checked against <see cref="Size"/>.</summary>
    public WasmtimeVal Get(ulong index)
    {
        WasmtimeVal value;
        fixed (WasmtimeTable* table = &_native)
        {
            if (!WasmtimeNative.wasmtime_table_get(Owner.Context, table, index, &value))
            {
                throw new InvalidOperationException($"The table has no element {index}.");
            }
        }

        return value;
    }

    /// <summary>Stores <paramref name="value"/>, which this store owns.</summary>
    public void Set(ulong index, WasmtimeVal value)
    {
        fixed (WasmtimeTable* table = &_native)
        {
            WasmtimeNative.ThrowIfError(
                WasmtimeNative.wasmtime_table_set(Owner.Context, table, index, &value), "Setting a table element");
        }
    }

    /// <summary>Grows by <paramref name="delta"/> elements of <paramref name="initial"/> and returns the old size.</summary>
    public ulong Grow(ulong delta, WasmtimeVal initial)
    {
        ulong previous;
        fixed (WasmtimeTable* table = &_native)
        {
            var error = WasmtimeNative.wasmtime_table_grow(Owner.Context, table, delta, &initial, &previous);
            if (error != IntPtr.Zero)
            {
                throw new JsThrow(Owner.Realm.NewRangeError(
                    $"WebAssembly.Table could not grow: {WasmtimeNative.TakeErrorMessage(error)}"));
            }
        }

        return previous;
    }
}

/// <summary>An Exported Function: a function in <see cref="Owner"/>'s store and its type.</summary>
internal sealed record WasmFunctionReference(
    WasmRealmState Owner, WasmtimeFunc Function, string Name, WasmFunctionSignature Signature);
