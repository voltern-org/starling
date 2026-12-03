using System.Text;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>§19.2 global functions used by browser scripts.</summary>
public static class Globals
{
    private const string UriReserved = ";/?:@&=+$,#";
    private const string UriUnescaped = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_.!~*'()";

    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        var evalFn = DefineGlobal(realm, "eval", (_, args) => PerformEval(realm, args), 1);
        // wp:M3-71 — record the genuine %eval% intrinsic so the VM's DirectEval
        // opcode can confirm the callee before applying caller-context semantics.
        realm.EvalFunction = evalFn;
        // §21.1.2.12 and §21.1.2.13: Number.parseFloat and Number.parseInt are these same objects.
        var number = realm.NumberConstructor!;
        realm.GlobalObject.DefineOwnProperty("parseInt", PropertyDescriptor.Data(number.Get("parseInt"), true, false, true));
        realm.GlobalObject.DefineOwnProperty("parseFloat", PropertyDescriptor.Data(number.Get("parseFloat"), true, false, true));
        DefineGlobal(realm, "isNaN", (_, args) => JsValue.Boolean(double.IsNaN(AbstractOperations.ToNumber(realm, args.Length > 0 ? args[0] : JsValue.Undefined))), 1);
        DefineGlobal(realm, "isFinite", (_, args) => JsValue.Boolean(double.IsFinite(AbstractOperations.ToNumber(realm, args.Length > 0 ? args[0] : JsValue.Undefined))), 1);
        DefineGlobal(realm, "escape", (_, args) => JsValue.String(EscapeLegacy(AbstractOperations.ToStringJs(realm, args.Length > 0 ? args[0] : JsValue.Undefined))), 1);
        DefineGlobal(realm, "unescape", (_, args) => JsValue.String(UnescapeLegacy(AbstractOperations.ToStringJs(realm, args.Length > 0 ? args[0] : JsValue.Undefined))), 1);
        DefineGlobal(realm, "encodeURI", (_, args) => JsValue.String(Encode(args.Length > 0 ? args[0] : JsValue.Undefined, UriReserved, realm)), 1);
        DefineGlobal(realm, "encodeURIComponent", (_, args) => JsValue.String(Encode(args.Length > 0 ? args[0] : JsValue.Undefined, string.Empty, realm)), 1);
        DefineGlobal(realm, "decodeURI", (_, args) => JsValue.String(Decode(args.Length > 0 ? args[0] : JsValue.Undefined, preserveReserved: true, realm)), 1);
        DefineGlobal(realm, "decodeURIComponent", (_, args) => JsValue.String(Decode(args.Length > 0 ? args[0] : JsValue.Undefined, preserveReserved: false, realm)), 1);
    }

    /// <summary>§19.2.1 eval — global (indirect) eval. A non-String argument is
    /// returned unchanged (step 2). A String is parsed as a Script and evaluated
    /// in the global variable environment with <c>this</c> = global; its
    /// completion value is returned. A parse failure surfaces as a SyntaxError.
    /// NOTE: this implements indirect/global eval. Direct eval that reads the
    /// caller's local bindings is a follow-up (the global path still covers
    /// top-level direct eval and all indirect eval).</summary>
    internal static JsValue PerformEval(JsRealm realm, JsValue[] args)
    {
        var x = args.Length > 0 ? args[0] : JsValue.Undefined;
        if (!x.IsString)
        {
            return x;
        }

        return RunGlobalSource(realm, x.AsString, "<eval>");
    }

    /// <summary>Parse <paramref name="source"/> as a Script, compile it in
    /// global (eval) scope, and run it on the current realm's VM, returning the
    /// completion value. Shared by <c>eval</c> and the <c>Function</c>
    /// constructor. A parse error becomes a SyntaxError.</summary>
    internal static JsValue RunGlobalSource(JsRealm realm, string source, string name)
    {
        Chunk chunk;
        try
        {
            var program = new JsParser(source).ParseProgram();
            // §19.2.1.1 and §10.2.3 — indirect eval code and dynamic functions run with
            // the running ScriptOrModule, which is the import() referrer.
            chunk = JsCompiler.CompileForEval(program, JsVm.CurrentScriptPath ?? name);
        }
        catch (JsParseException ex)
        {
            throw new JsThrow(realm.NewSyntaxError(ex.Message));
        }
        // wp:M3-83 — cross-realm execution. The common single-realm path has an
        // ActiveVm published by the running JsVm. But when this realm's `eval`
        // (or a function closing over it) is invoked from ANOTHER realm's VM —
        // the $262.createRealm() case where host code holds `other.eval` and
        // calls it while the host realm's VM is the one on the native stack —
        // THIS realm has no running execution context. Recover the realm's own
        // primary VM via its owner runtime and publish it for the eval so the
        // body resolves against THIS realm's global environment (§9.6 / §19.2.1).
        if (realm.ActiveVm is { } active)
        {
            return active.RunEval(chunk);
        }

        if (realm.OwnerRuntime is { } owner)
        {
            return owner.WithActiveVm(vm => vm.RunEval(chunk));
        }

        throw new JsThrow(realm.NewTypeError("eval requires an active execution context"));
    }

    private static string EscapeLegacy(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s)
        {
            if (IsLegacyEscapeUnescaped(c))
            {
                sb.Append(c);
            }
            else if (c <= 0xFF)
            {
                sb.Append('%');
                sb.Append(((int)c).ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
            else
            {
                sb.Append("%u");
                sb.Append(((int)c).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        return sb.ToString();
    }

    private static string UnescapeLegacy(string s)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < s.Length;)
        {
            if (s[i] == '%' && i + 5 < s.Length && s[i + 1] == 'u'
                && IsHex(s[i + 2]) && IsHex(s[i + 3])
                && IsHex(s[i + 4]) && IsHex(s[i + 5]))
            {
                var code = (HexValue(s[i + 2]) << 12)
                    | (HexValue(s[i + 3]) << 8)
                    | (HexValue(s[i + 4]) << 4)
                    | HexValue(s[i + 5]);
                sb.Append((char)code);
                i += 6;
                continue;
            }

            if (s[i] == '%' && i + 2 < s.Length && IsHex(s[i + 1]) && IsHex(s[i + 2]))
            {
                var code = (HexValue(s[i + 1]) << 4) | HexValue(s[i + 2]);
                sb.Append((char)code);
                i += 3;
                continue;
            }

            sb.Append(s[i]);
            i++;
        }
        return sb.ToString();
    }

    /// <summary>§19.2.6.5 Encode. A lone surrogate throws URIError.</summary>
    private static string Encode(JsValue value, string extraUnescaped, JsRealm realm)
    {
        var s = AbstractOperations.ToStringJs(realm, value);
        var sb = new StringBuilder(s.Length);
        Span<byte> bytes = stackalloc byte[4];
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c < 0x80 && (UriUnescaped.Contains(c, StringComparison.Ordinal) || extraUnescaped.Contains(c, StringComparison.Ordinal)))
            {
                sb.Append(c);
                continue;
            }

            int codePoint = c;
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                codePoint = char.ConvertToUtf32(c, s[++i]);
            }
            else if (char.IsSurrogate(c))
            {
                throw new JsThrow(realm.NewUriError("URI malformed"));
            }

            var count = new Rune(codePoint).EncodeToUtf8(bytes);
            for (var k = 0; k < count; k++)
            {
                sb.Append('%');
                sb.Append(bytes[k].ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return sb.ToString();
    }

    /// <summary>§19.2.6.6 Decode. decodeURI keeps the escape of a character
    /// in the reserved set or <c>#</c> as written.</summary>
    private static string Decode(JsValue value, bool preserveReserved, JsRealm realm)
    {
        var s = AbstractOperations.ToStringJs(realm, value);
        var sb = new StringBuilder(s.Length);
        Span<byte> octets = stackalloc byte[4];
        for (var i = 0; i < s.Length;)
        {
            if (s[i] != '%')
            {
                sb.Append(s[i++]);
                continue;
            }

            var start = i;
            var first = ReadOctet(s, i, realm);
            i += 3;
            if (first < 0x80)
            {
                if (preserveReserved && UriReserved.Contains((char)first, StringComparison.Ordinal))
                {
                    sb.Append(s, start, 3);
                }
                else
                {
                    sb.Append((char)first);
                }

                continue;
            }

            var n = first >= 0xF0 ? 4 : first >= 0xE0 ? 3 : first >= 0xC0 ? 2 : 1;
            if (n == 1 || first >= 0xF8)
            {
                throw new JsThrow(realm.NewUriError("URI malformed"));
            }

            octets[0] = (byte)first;
            for (var k = 1; k < n; k++)
            {
                var b = ReadOctet(s, i, realm);
                if ((b & 0xC0) != 0x80)
                {
                    throw new JsThrow(realm.NewUriError("URI malformed"));
                }

                octets[k] = (byte)b;
                i += 3;
            }

            // Rejects overlong forms, surrogate code points and values above U+10FFFF.
            if (Rune.DecodeFromUtf8(octets[..n], out var rune, out var consumed) != System.Buffers.OperationStatus.Done || consumed != n)
            {
                throw new JsThrow(realm.NewUriError("URI malformed"));
            }

            sb.Append(rune.ToString());
        }

        return sb.ToString();
    }

    private static int ReadOctet(string s, int i, JsRealm realm)
    {
        if (i + 2 >= s.Length || s[i] != '%' || !IsHex(s[i + 1]) || !IsHex(s[i + 2]))
        {
            throw new JsThrow(realm.NewUriError("URI malformed"));
        }

        return (HexValue(s[i + 1]) << 4) | HexValue(s[i + 2]);
    }

    private static bool IsLegacyEscapeUnescaped(char c)
        => char.IsAsciiLetterOrDigit(c) || c is '@' or '*' or '_' or '+' or '-' or '.' or '/';

    private static bool IsHex(char c) => char.IsAsciiHexDigit(c);
    private static int HexValue(char c) => c <= '9' ? c - '0' : (c <= 'F' ? c - 'A' + 10 : c - 'a' + 10);

    private static JsNativeFunction DefineGlobal(JsRealm realm, string name, Func<JsValue, JsValue[], JsValue> body, int length)
    {
        // Realm-aware ctor wires [[Prototype]] = realm.FunctionPrototype and
        // stamps name + length so globals like parseInt/parseFloat inherit
        // call/apply/bind from Function.prototype.
        var fn = new JsNativeFunction(realm, name, length, body, isConstructor: false);
        realm.GlobalObject.DefineOwnProperty(name, PropertyDescriptor.Data(JsValue.Object(fn), true, false, true));
        return fn;
    }
}
