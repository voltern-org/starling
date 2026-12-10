using System.Text;
using Starling.Js.Ast;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>
/// Spec section 20.2 — the Function intrinsic. Populates
/// <see cref="JsRealm.FunctionConstructor"/> and <see cref="JsRealm.FunctionPrototype"/>,
/// then registers the constructor on the realm's global object.
/// </summary>
/// <remarks>
/// The constructor itself, called as <c>Function(src)</c> or
/// <c>new Function(src)</c>, assembles the parameter list and body into a
/// global-scope function expression, then compiles it through the shared eval
/// path.
/// </remarks>
public static class FunctionCtor
{
    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        var funcProto = realm.FunctionPrototype;

        // ----------------------------------------------------------- Constructor
        // Spec 20.2.1 — `Function(p1, …, pN, body)` builds a function from source:
        // the last argument is the body, the rest are comma-joined into the
        // parameter list. We synthesize `(function anonymous(<params>){<body>})`,
        // compile it in global (eval) scope, and return the resulting function.
        var ctor = new JsNativeFunction(realm, "Function", 1, (newTarget, args) =>
        {
            var fn = BuildDynamicFunction(realm, args);
            // §20.2.1.1 CreateDynamicFunction uses OrdinaryCreateFromConstructor
            // for the new function's [[Prototype]]. When subclassed
            // (`class S extends Function {}`), super()'s new.target is S, so the
            // produced function is re-parented to S.prototype for instanceof.
            if (fn.IsObject)
            {
                var instProto = IntrinsicHelpers.NewTargetPrototype(realm, newTarget, funcProto,
                    static r => r.FunctionPrototype);
                if (!ReferenceEquals(instProto, funcProto))
                {
                    fn.AsObject.SetPrototypeOf(instProto);
                }
            }
            return fn;
        }, isConstructor: true);
        // The constructor inherits from its own prototype object.
        ctor.SetPrototypeOf(funcProto);
        ctor.DefineOwnProperty("length",
            PropertyDescriptor.Data(JsValue.Number(1), writable: false, enumerable: false, configurable: true));
        ctor.DefineOwnProperty("name",
            PropertyDescriptor.Data(JsValue.String("Function"), writable: false, enumerable: false, configurable: true));
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(funcProto), writable: false, enumerable: false, configurable: false));

        // Function.prototype.[[Prototype]] is already wired in JsRealm's
        // bootstrap (chain to Object.prototype). Stamp `constructor`, a length of
        // 0, a name of "" (spec 20.2.3), and the prototype methods.
        IntrinsicHelpers.BulkInstallBuiltins(realm, funcProto, new[]
        {
            new IntrinsicHelpers.BulkMember("constructor", 0, null, JsValue.Object(ctor)),
            new IntrinsicHelpers.BulkMember("length", 0, null, JsValue.Number(0), Shape.Configurable),
            new IntrinsicHelpers.BulkMember("name", 0, null, JsValue.String(""), Shape.Configurable),
            new IntrinsicHelpers.BulkMember("call", 1, (thisV, args) => ProtoCall(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("apply", 2, (thisV, args) => ProtoApply(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("bind", 1, (thisV, args) => ProtoBind(realm, thisV, args)),
            new IntrinsicHelpers.BulkMember("toString", 0, (thisV, args) => ProtoToString(realm, thisV)),
        });

        // §20.2.3 — restricted properties. %Function.prototype% has `caller`
        // and `arguments` accessors whose get AND set are %ThrowTypeError%
        // (the SAME intrinsic as a strict arguments object's `callee` poison,
        // observably — §10.2.4.1). Installed AFTER the bulk shape adopt —
        // accessors can never enter a shape.
        var throwTypeError = realm.ThrowTypeErrorIntrinsic;
        var restricted = PropertyDescriptor.Accessor(throwTypeError, throwTypeError);
        funcProto.DefineOwnProperty("caller", restricted);
        funcProto.DefineOwnProperty("arguments", restricted);

        // §20.2.3.6 Function.prototype[@@hasInstance] — non-writable,
        // non-enumerable, non-configurable; runs OrdinaryHasInstance.
        var hasInstance = new JsNativeFunction(realm, "[Symbol.hasInstance]", 1,
            (thisV, args) => JsValue.Boolean(
                OrdinaryHasInstance(realm, thisV, args.Length > 0 ? args[0] : JsValue.Undefined)),
            isConstructor: false);
        funcProto.DefineOwnProperty(SymbolCtor.HasInstance,
            PropertyDescriptor.Data(JsValue.Object(hasInstance), writable: false, enumerable: false, configurable: false));

        realm.FunctionConstructor = ctor;
        realm.GlobalObject.DefineOwnProperty("Function",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
    }

    /// <summary>Spec 20.2.1.1 CreateDynamicFunction — assemble source from the
    /// argument list (leading args = parameters, last arg = body, each pushed
    /// through the OBSERVABLE ToString in argument order) and compile it as a
    /// function expression in global scope. A malformed parameter list or body
    /// surfaces as a SyntaxError via the shared eval path.</summary>
    private static JsValue BuildDynamicFunction(JsRealm realm, JsValue[] args)
    {
        var vm = realm.ActiveVm;
        var parts = new string[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            parts[i] = AbstractOperations.ToStringJs(vm, args[i]);
        }

        var paramList = parts.Length > 1 ? string.Join(",", parts, 0, parts.Length - 1) : "";
        var body = parts.Length > 0 ? parts[^1] : "";
        realm.EnsureCanCompileFunction("function anonymous(" + paramList + "\n) {\n" + body + "\n}", args, parts);
        CheckDynamicFunctionParts(realm, "function", paramList, body);
        // The newline before ')' guards against a `//`-comment in the last
        // parameter chunk; the newline before '}' likewise guards the body.
        // §20.2.1.1.1: the function is named "anonymous", but unlike a named
        // function expression its body has no binding for that name.
        var fn = Globals.RunGlobalSource(realm, "(function (" + paramList + "\n) {\n" + body + "\n})", "<anonymous>");
        if (fn.IsObject && fn.AsObject is JsFunction compiled)
        {
            compiled.SourceText = "function anonymous(" + paramList + "\n) {\n" + body + "\n}";
            compiled.DefineOwnProperty("name",
                PropertyDescriptor.Data(JsValue.String("anonymous"), writable: false, enumerable: false, configurable: true));
        }

        return fn;
    }

    /// <summary>Compiles <paramref name="body"/> as the FunctionBody of an
    /// ordinary function with the comma-separated <paramref name="parameters"/>.
    /// Its scope is the realm's global environment, then one object environment
    /// per entry of <paramref name="scopes"/>, outermost first, each with
    /// <c>with</c> semantics (§9.1.2.3 NewObjectEnvironment with
    /// withEnvironment true, so <c>@@unscopables</c> applies). The function's
    /// <c>name</c> is <paramref name="name"/>, but its body has no binding for it.
    /// Throws a <see cref="JsThrow"/> holding a SyntaxError when the parameters
    /// or the body do not parse on their own.</summary>
    public static JsFunction CreateScopedFunction(JsRealm realm, string name, string parameters, string body,
        ReadOnlySpan<JsObject> scopes, string sourceName)
    {
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);
        CheckDynamicFunctionParts(realm, "function", parameters, body);

        // The outer function receives the scope objects as its arguments and
        // enters one `with` per object. Reading them through `arguments` keeps
        // the wrapper from adding a named binding the body could see.
        var source = new StringBuilder("(function () {\n");
        for (var i = 0; i < scopes.Length; i++)
        {
            source.Append("with (arguments[").Append(i).Append("]) ");
        }

        source.Append("return function (").Append(parameters).Append("\n) {\n").Append(body).Append("\n};\n})");
        Chunk chunk;
        try
        {
            chunk = JsCompiler.CompileForEval(new JsParser(source.ToString()).ParseProgram(), sourceName);
        }
        catch (JsParseException ex)
        {
            throw new JsThrow(realm.NewSyntaxError(ex.Message));
        }

        var scopeArgs = new JsValue[scopes.Length];
        for (var i = 0; i < scopes.Length; i++)
        {
            scopeArgs[i] = JsValue.Object(scopes[i]);
        }

        JsValue Create(JsVm vm) => AbstractOperations.Call(vm, vm.RunEval(chunk), JsValue.Undefined, scopeArgs);
        var created = realm.ActiveVm is { } active
            ? Create(active)
            : realm.OwnerRuntime?.WithActiveVm(Create)
                ?? throw new JsThrow(realm.NewTypeError("Creating a function requires an execution context"));
        var fn = (JsFunction)created.AsObject;
        fn.SourceText = "function " + name + "(" + parameters + ") {\n" + body + "\n}";
        fn.DefineOwnProperty("name",
            PropertyDescriptor.Data(JsValue.String(name), writable: false, enumerable: false, configurable: true));
        return fn;
    }

    /// <summary>§20.2.1.1.1 CreateDynamicFunction steps 18 to 23 for the
    /// function kind <paramref name="keyword"/>, such as <c>async function*</c>:
    /// the parameters and the body must each parse on their own, so a comment
    /// or template cannot span the two. Throws a SyntaxError otherwise.</summary>
    internal static void CheckDynamicFunctionParts(JsRealm realm, string keyword, string paramList, string body)
    {
        if (!IsSingleFunctionExpression("(" + keyword + " anonymous(" + paramList + "\n) {\n})")
            || !IsSingleFunctionExpression("(" + keyword + " anonymous(\n) {\n" + body + "\n})"))
        {
            throw new JsThrow(realm.NewSyntaxError("Invalid parameter list or body for the Function constructor"));
        }
    }

    private static bool IsSingleFunctionExpression(string source)
    {
        try
        {
            return new JsParser(source).ParseProgram().Body is [ExpressionStatement { Expression: FunctionExpression }];
        }
        catch (JsParseException)
        {
            return false;
        }
    }

    // ====================================================================
    //                          Prototype implementations
    // ====================================================================

    /// <summary>Spec 20.2.3.3 — Function.prototype.call(thisArg, ...args).</summary>
    private static JsValue ProtoCall(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        if (!AbstractOperations.IsCallable(thisV))
        {
            throw new JsThrow(realm.NewTypeError("Function.prototype.call called on non-callable"));
        }

        if (args.Length <= 1)
        {
            return AbstractOperations.Call(realm.ActiveVm, thisV, args.Length > 0 ? args[0] : JsValue.Undefined, []);
        }

        // The argument list lives only for this call, so it comes from the
        // VM's argument pool, like the arguments of a call opcode.
        var rest = JsVm.RentArgs(args.Length - 1);
        args.AsSpan(1).CopyTo(rest);
        var result = AbstractOperations.Call(realm.ActiveVm, thisV, args[0], rest);
        JsVm.ReturnArgs(rest);
        return result;
    }

    /// <summary>Spec 20.2.3.1 — Function.prototype.apply(thisArg, argsArray).</summary>
    private static JsValue ProtoApply(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        if (!AbstractOperations.IsCallable(thisV))
        {
            throw new JsThrow(realm.NewTypeError("Function.prototype.apply called on non-callable"));
        }

        var thisArg = args.Length > 0 ? args[0] : JsValue.Undefined;
        var argsArrayV = args.Length > 1 ? args[1] : JsValue.Undefined;
        if (argsArrayV.IsNullish)
        {
            return AbstractOperations.Call(realm.ActiveVm, thisV, thisArg, []);
        }

        // Each list is new and lives only for this call, so it goes back to
        // the VM's argument pool after.
        JsValue[] callArgs;
        if (argsArrayV.IsObject && argsArrayV.AsObject is JsArray array && array.TryGetDenseSpan(out var items))
        {
            // §7.3.20 on an array whose elements are all own data properties:
            // the `length` and element reads run no user code.
            callArgs = JsVm.RentArgs(items.Length);
            items.CopyTo(callArgs);
        }
        else
        {
            callArgs = CreateListFromArrayLike(realm, argsArrayV);
        }

        var result = AbstractOperations.Call(realm.ActiveVm, thisV, thisArg, callArgs);
        JsVm.ReturnArgs(callArgs);
        return result;
    }

    /// <summary>§7.3.20 CreateListFromArrayLike — the OBSERVABLE element walk
    /// (accessor `length`/index reads run and their throws propagate).</summary>
    internal static JsValue[] CreateListFromArrayLike(JsRealm realm, JsValue argsArrayV)
    {
        if (!argsArrayV.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("CreateListFromArrayLike called on non-object"));
        }

        var vm = realm.ActiveVm;
        var obj = argsArrayV.AsObject;
        var lenV = AbstractOperations.Get(vm, obj, "length");
        var n = lenV.IsNumber ? lenV.AsNumber : AbstractOperations.ToNumber(realm, lenV);
        if (double.IsNaN(n) || n <= 0)
        {
            return Array.Empty<JsValue>();
        }

        var len = (int)Math.Min(Math.Truncate(n), int.MaxValue);
        var callArgs = new JsValue[len];
        for (var i = 0; i < len; i++)
        {
            callArgs[i] = AbstractOperations.Get(vm, obj,
                i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        return callArgs;
    }

    /// <summary>Spec 20.2.3.2 — Function.prototype.bind(thisArg, ...boundArgs).
    /// Returns a fresh bound function whose <c>[[Prototype]]</c> is the
    /// target's <c>[[Prototype]]</c>.</summary>
    private static JsValue ProtoBind(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        if (!thisV.IsObject || !AbstractOperations.IsCallable(thisV))
        {
            throw new JsThrow(realm.NewTypeError("Function.prototype.bind called on non-callable"));
        }

        var vm = realm.ActiveVm;
        var target = thisV.AsObject;
        var boundThis = args.Length > 0 ? args[0] : JsValue.Undefined;
        var boundArgs = args.Length > 1 ? args[1..] : Array.Empty<JsValue>();
        // §10.4.1.3 step 1 — the bound function inherits from the target's
        // [[GetPrototypeOf]], which a Proxy trap may observe or throw from.
        var bound = new JsBoundFunction(target, boundThis, boundArgs, target.GetPrototypeOf());
        // §10.4.1.3 BoundFunctionCreate + §20.2.3.2 steps 4-10: `length`
        // derives from the target's own `length` only when it is Number-typed
        // (ToIntegerOrInfinity, +∞ preserved), minus the bound-argument count.
        double lengthNum = 0;
        if (target.GetOwnPropertyDescriptor("length") is not null)
        {
            var targetLenV = AbstractOperations.Get(vm, target, "length");
            if (targetLenV.IsNumber)
            {
                var t = targetLenV.AsNumber;
                if (double.IsPositiveInfinity(t))
                {
                    lengthNum = double.PositiveInfinity;
                }
                else if (!double.IsNaN(t) && !double.IsNegativeInfinity(t))
                {
                    lengthNum = Math.Max(0, Math.Truncate(t) - boundArgs.Length);
                }
            }
        }
        bound.DefineOwnProperty("length",
            PropertyDescriptor.Data(JsValue.Number(lengthNum), writable: false, enumerable: false, configurable: true));
        var targetName = AbstractOperations.Get(vm, target, "name");
        var nameStr = targetName.Kind == JsValueKind.String ? targetName.AsString : "";
        bound.DefineOwnProperty("name",
            PropertyDescriptor.Data(JsValue.String("bound " + nameStr), writable: false, enumerable: false, configurable: true));
        return JsValue.Object(bound);
    }

    /// <summary>Spec 20.2.3.5 — Function.prototype.toString. Parsed functions
    /// return their exact source slice; built-ins/bound functions return a
    /// NativeFunction-grammar string; non-callables are a TypeError.</summary>
    private static JsValue ProtoToString(JsRealm realm, JsValue thisV)
    {
        if (!thisV.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Function.prototype.toString called on non-callable"));
        }

        switch (thisV.AsObject)
        {
            case JsFunction fn:
                return JsValue.String(fn.SourceText ?? NativeFunctionText(fn.Name));
            case JsNativeFunction nat:
                return JsValue.String(NativeFunctionText(nat.Name));
            case JsBoundFunction:
                return JsValue.String("function () { [native code] }");
            case JsProxy when AbstractOperations.IsCallable(thisV):
                return JsValue.String("function () { [native code] }");
            default:
                throw new JsThrow(realm.NewTypeError("Function.prototype.toString called on non-callable"));
        }
    }

    /// <summary>Render a built-in's name into the NativeFunction grammar:
    /// `function` [get|set] PropertyName? `( ) { [ native code ] }`. A
    /// bracketed symbol name such as <c>[Symbol.split]</c> is a
    /// ComputedPropertyName and stays; other names that are not IdentifierNames
    /// are dropped.</summary>
    private static string NativeFunctionText(string name)
    {
        var accessor = "";
        if (name.StartsWith("get ", StringComparison.Ordinal))
        {
            accessor = "get ";
            name = name[4..];
        }
        else if (name.StartsWith("set ", StringComparison.Ordinal))
        {
            accessor = "set ";
            name = name[4..];
        }
        var computed = name.Length > 2 && name[0] == '[' && name[^1] == ']' && name.IndexOf(']') == name.Length - 1;
        if (!computed && !IsIdentifierName(name))
        {
            name = "";
        }

        return $"function {accessor}{name}() {{ [native code] }}";
    }

    private static bool IsIdentifierName(string name)
    {
        if (name.Length == 0)
        {
            return false;
        }

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            var ok = c == '$' || c == '_' || char.IsLetter(c) || (i > 0 && char.IsDigit(c));
            if (!ok)
            {
                return false;
            }
        }
        return true;
    }

    // ====================================================================
    //                    instanceof machinery (§10.4.6.4)
    // ====================================================================

    /// <summary>§10.4.6.4 OrdinaryHasInstance — proxy-aware prototype walk;
    /// bound functions re-dispatch instanceof against their target.</summary>
    internal static bool OrdinaryHasInstance(JsRealm realm, JsValue c, JsValue o)
    {
        if (!AbstractOperations.IsCallable(c))
        {
            return false;
        }

        if (c.AsObject is JsBoundFunction bf)
        {
            return InstanceofOperator(realm, o, JsValue.Object(bf.Target));
        }

        if (!o.IsObject)
        {
            return false;
        }

        var proto = AbstractOperations.Get(realm.ActiveVm, c.AsObject, "prototype");
        if (!proto.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Function has non-object prototype in instanceof check"));
        }

        var protoObj = proto.AsObject;
        var p = o.AsObject.GetPrototypeOf();
        while (p is not null)
        {
            if (ReferenceEquals(p, protoObj))
            {
                return true;
            }

            p = p.GetPrototypeOf();
        }
        return false;
    }

    /// <summary>§13.10.2 InstanceofOperator — @@hasInstance dispatch used by
    /// the bound-function arm of OrdinaryHasInstance.</summary>
    private static bool InstanceofOperator(JsRealm realm, JsValue o, JsValue target)
    {
        if (!target.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Right-hand side of 'instanceof' is not an object"));
        }

        var vm = realm.ActiveVm;
        var method = AbstractOperations.GetMethod(vm, target, SymbolCtor.HasInstance);
        if (!method.IsUndefined && !method.IsNull)
        {
            return JsValue.ToBoolean(AbstractOperations.Call(vm, method, target, new[] { o }));
        }

        if (!AbstractOperations.IsCallable(target))
        {
            throw new JsThrow(realm.NewTypeError("Right-hand side of 'instanceof' is not callable"));
        }

        return OrdinaryHasInstance(realm, target, o);
    }
}
