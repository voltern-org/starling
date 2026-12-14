using System.Buffers;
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

    private const string Hex = "0123456789ABCDEF";
    private static readonly SearchValues<char> LegacyChars = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789@*_+-./");
    private static readonly SearchValues<char> ComponentChars = SearchValues.Create(UriUnescaped);
    private static readonly SearchValues<char> UriChars = SearchValues.Create(UriUnescaped + UriReserved);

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
        DefineGlobal(realm, "escape", (_, args) => JsValue.String(Encode(args.Length > 0 ? args[0] : JsValue.Undefined, LegacyChars, realm)), 1);
        DefineGlobal(realm, "unescape", (_, args) => JsValue.String(UnescapeLegacy(AbstractOperations.ToStringJs(realm, args.Length > 0 ? args[0] : JsValue.Undefined))), 1);
        DefineGlobal(realm, "encodeURI", (_, args) => JsValue.String(Encode(args.Length > 0 ? args[0] : JsValue.Undefined, UriChars, realm)), 1);
        DefineGlobal(realm, "encodeURIComponent", (_, args) => JsValue.String(Encode(args.Length > 0 ? args[0] : JsValue.Undefined, ComponentChars, realm)), 1);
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
        var argument = args.Length > 0 ? args[0] : JsValue.Undefined;
        var x = realm.CodeForEval(argument);
        if (!x.IsString)
        {
            return x;
        }

        realm.EnsureCanCompileEval(argument, x.AsString);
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

    // Legacy escape encodes UTF-16 units. URI functions encode Unicode
    // scalars as UTF-8 and reject lone surrogates.
    private static string Encode(JsValue value, SearchValues<char> allowed, JsRealm realm)
    {
        var text = AbstractOperations.ToStringJs(realm, value);
        var first = text.AsSpan().IndexOfAnyExcept(allowed);
        if (first < 0)
        {
            return text;
        }

        var legacy = ReferenceEquals(allowed, LegacyChars);
        long length = text.Length;
        for (var i = first; i < text.Length; i++)
        {
            var c = text[i];
            if (allowed.Contains(c))
            {
                continue;
            }

            if (legacy)
            {
                length += c <= 0xFF ? 2 : 5;
            }
            else if (char.IsSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsSurrogatePair(c, text[i + 1]))
                {
                    throw new JsThrow(realm.NewUriError("URI malformed"));
                }
                length += 10;
                i++;
            }
            else
            {
                length += c <= 0x7F ? 2 : c <= 0x7FF ? 5 : 8;
            }
        }
        if (length > JsValue.MaxStringLength)
        {
            throw new JsThrow(realm.NewRangeError("Invalid string length"));
        }

        return string.Create((int)length, (text, first, allowed, legacy), static (result, state) =>
        {
            state.text.AsSpan(0, state.first).CopyTo(result);
            var next = state.first;
            Span<byte> bytes = stackalloc byte[4];
            for (var i = state.first; i < state.text.Length; i++)
            {
                var c = state.text[i];
                if (state.allowed.Contains(c))
                {
                    result[next++] = c;
                }
                else if (state.legacy || char.IsAscii(c))
                {
                    result[next++] = '%';
                    if (c > 0xFF)
                    {
                        result[next++] = 'u';
                        result[next++] = Hex[c >> 12];
                        result[next++] = Hex[(c >> 8) & 15];
                    }
                    result[next++] = Hex[(c >> 4) & 15];
                    result[next++] = Hex[c & 15];
                }
                else
                {
                    var rune = Rune.GetRuneAt(state.text, i);
                    i += rune.Utf16SequenceLength - 1;
                    var count = rune.EncodeToUtf8(bytes);
                    foreach (var b in bytes[..count])
                    {
                        result[next++] = '%';
                        result[next++] = Hex[b >> 4];
                        result[next++] = Hex[b & 15];
                    }
                }
            }
        });
    }

    private static string UnescapeLegacy(string text)
    {
        var first = text.IndexOf('%');
        if (first < 0)
        {
            return text;
        }

        var length = text.Length;
        for (var i = first; i < text.Length; i++)
        {
            var size = LegacyEscapeSize(text.AsSpan(i));
            length -= size - 1;
            i += size - 1;
        }
        return length == text.Length ? text : string.Create(length, (text, first), static (result, state) =>
        {
            state.text.AsSpan(0, state.first).CopyTo(result);
            var next = state.first;
            for (var i = state.first; i < state.text.Length;)
            {
                var input = state.text.AsSpan(i);
                var size = LegacyEscapeSize(input);
                result[next++] = size switch
                {
                    6 => (char)((HexValue(input[2]) << 12) | (HexValue(input[3]) << 8) | (HexValue(input[4]) << 4) | HexValue(input[5])),
                    3 => (char)((HexValue(input[1]) << 4) | HexValue(input[2])),
                    _ => input[0],
                };
                i += size;
            }
        });

        static int LegacyEscapeSize(ReadOnlySpan<char> s)
        {
            if (s[0] != '%' || s.Length < 3)
            {
                return 1;
            }

            if (s[1] == 'u')
            {
                return s.Length >= 6 && IsHex(s[2]) && IsHex(s[3]) && IsHex(s[4]) && IsHex(s[5]) ? 6 : 1;
            }
            return IsHex(s[1]) && IsHex(s[2]) ? 3 : 1;
        }
    }

    /// <summary>§19.2.6.6 Decode. decodeURI keeps reserved escapes as written.</summary>
    private static string Decode(JsValue value, bool preserveReserved, JsRealm realm)
    {
        var s = AbstractOperations.ToStringJs(realm, value);
        var first = s.IndexOf('%');
        if (first < 0)
        {
            return s;
        }

        // The decoded length is known only after validating each sequence.
        // Keep the untouched prefix out of the temporary buffer.
        var capacity = s.Length - first;
        char[]? rented = null;
        Span<char> decoded = capacity <= 256 ? stackalloc char[capacity] : (rented = ArrayPool<char>.Shared.Rent(capacity));
        try
        {
            var next = 0;
            Span<byte> octets = stackalloc byte[4];
            for (var i = first; i < s.Length;)
            {
                if (s[i] != '%')
                {
                    decoded[next++] = s[i++];
                    continue;
                }

                var b = ReadOctet(s, i, realm);
                if (b < 0x80)
                {
                    if (preserveReserved && UriReserved.Contains((char)b, StringComparison.Ordinal))
                    {
                        s.AsSpan(i, 3).CopyTo(decoded[next..]);
                        next += 3;
                    }
                    else
                    {
                        decoded[next++] = (char)b;
                    }
                    i += 3;
                    continue;
                }

                var n = b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : 2;
                if (b is < 0xC2 or > 0xF4)
                {
                    throw new JsThrow(realm.NewUriError("URI malformed"));
                }

                octets[0] = (byte)b;
                i += 3;
                for (var k = 1; k < n; k++)
                {
                    octets[k] = (byte)ReadOctet(s, i, realm);
                    i += 3;
                }

                if (Rune.DecodeFromUtf8(octets[..n], out var rune, out _) != OperationStatus.Done)
                {
                    throw new JsThrow(realm.NewUriError("URI malformed"));
                }
                next += rune.EncodeToUtf16(decoded[next..]);
            }
            return next == capacity ? s : string.Concat(s.AsSpan(0, first), decoded[..next]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    private static int ReadOctet(string s, int i, JsRealm realm)
    {
        if (i + 2 < s.Length && s[i] == '%')
        {
            var hi = HexValue(s[i + 1]);
            var lo = HexValue(s[i + 2]);
            if ((hi | lo) >= 0)
            {
                return (hi << 4) | lo;
            }
        }

        throw new JsThrow(realm.NewUriError("URI malformed"));
    }

    private static bool IsHex(char c) => char.IsAsciiHexDigit(c);

    private static int HexValue(char c)
    {
        var digit = c - '0';
        if ((uint)digit <= 9)
        {
            return digit;
        }

        var letter = (c | 0x20) - 'a';
        return (uint)letter <= 5 ? letter + 10 : -1;
    }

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
