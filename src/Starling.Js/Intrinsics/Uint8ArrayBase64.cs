// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using System.Text;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>The ECMA-262 Uint8Array base64 and hex methods: <c>Uint8Array.fromBase64</c>,
/// <c>fromHex</c>, and <c>Uint8Array.prototype.toBase64</c>, <c>toHex</c>,
/// <c>setFromBase64</c>, <c>setFromHex</c>.</summary>
internal static class Uint8ArrayBase64
{
    private const string StandardAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    private const string UrlAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

    private enum Base64Alphabet
    {
        Unknown = 0,
        Base64,
        Base64Url,
    }

    private enum LastChunkHandling
    {
        Unknown = 0,
        Loose,
        Strict,
        StopBeforePartial,
    }

    /// <summary>The outcome of FromBase64 or FromHex: the characters consumed,
    /// the bytes decoded, and an error message when decoding stopped on bad input.</summary>
    private readonly record struct DecodeResult(int Read, List<byte> Bytes, string? Error);

    /// <summary>Adds the methods to the realm's Uint8Array constructor and
    /// prototype. Runs after the typed array constructors are installed.</summary>
    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        var ctor = realm.GlobalObject.GetOwnPropertyDescriptor("Uint8Array")!.Value.Value.AsObject;
        var proto = ctor.GetOwnPropertyDescriptor("prototype")!.Value.Value.AsObject;
        s_prototypes.AddOrUpdate(realm, proto);

        IntrinsicHelpers.DefineMethod(realm, ctor, "fromBase64", 1, (_, args) =>
        {
            var str = RequireString(realm, Arg(args, 0));
            var opts = GetOptionsObject(realm, Arg(args, 1));
            var alphabet = GetAlphabet(realm, opts);
            var lastChunk = GetLastChunkHandling(realm, opts);
            var result = FromBase64(str, alphabet, lastChunk, int.MaxValue);
            ThrowIfError(realm, result);
            return JsValue.Object(Allocate(realm, proto, result.Bytes));
        });
        IntrinsicHelpers.DefineMethod(realm, ctor, "fromHex", 1, (_, args) =>
        {
            var str = RequireString(realm, Arg(args, 0));
            var result = FromHex(str, int.MaxValue);
            ThrowIfError(realm, result);
            return JsValue.Object(Allocate(realm, proto, result.Bytes));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toBase64", 0, (thisV, args) =>
        {
            var ta = ValidateUint8Array(realm, thisV);
            var opts = GetOptionsObject(realm, Arg(args, 0));
            var alphabet = GetAlphabet(realm, opts);
            var omitPadding = JsValue.ToBoolean(AbstractOperations.Get(realm.ActiveVm, opts, "omitPadding"));
            var bytes = GetBytes(realm, ta);
            return JsValue.String(ToBase64(bytes, alphabet, omitPadding));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toHex", 0, (thisV, _) =>
        {
            var bytes = GetBytes(realm, ValidateUint8Array(realm, thisV));
            return JsValue.String(Convert.ToHexStringLower(bytes));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "setFromBase64", 1, (thisV, args) =>
        {
            var into = RequireMutable(realm, ValidateUint8Array(realm, thisV));
            var str = RequireString(realm, Arg(args, 0));
            var opts = GetOptionsObject(realm, Arg(args, 1));
            var alphabet = GetAlphabet(realm, opts);
            var lastChunk = GetLastChunkHandling(realm, opts);
            var byteLength = RequireInBounds(realm, into);
            var result = FromBase64(str, alphabet, lastChunk, byteLength);
            return SetBytes(realm, into, result);
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "setFromHex", 1, (thisV, args) =>
        {
            var into = RequireMutable(realm, ValidateUint8Array(realm, thisV));
            var str = RequireString(realm, Arg(args, 0));
            var byteLength = RequireInBounds(realm, into);
            var result = FromHex(str, byteLength);
            return SetBytes(realm, into, result);
        });
    }

    private static JsValue Arg(JsValue[] args, int i) => i < args.Length ? args[i] : JsValue.Undefined;

    private static string RequireString(JsRealm realm, JsValue value)
        => value.IsString ? value.AsString : throw new JsThrow(realm.NewTypeError("Argument must be a string"));

    private static JsTypedArray ValidateUint8Array(JsRealm realm, JsValue value)
        => value.IsObject && value.AsObject is JsTypedArray { Kind: JsTypedArrayKind.Uint8 } ta
            ? ta
            : throw new JsThrow(realm.NewTypeError("Receiver must be a Uint8Array"));

    private static JsTypedArray RequireMutable(JsRealm realm, JsTypedArray ta)
        => ta.Buffer.IsImmutable
            ? throw new JsThrow(realm.NewTypeError("Cannot write to an immutable ArrayBuffer"))
            : ta;

    private static int RequireInBounds(JsRealm realm, JsTypedArray ta)
        => ta.IsOutOfBounds
            ? throw new JsThrow(realm.NewTypeError("Uint8Array is detached or out of bounds"))
            : ta.Length;

    /// <summary>The spec's GetUint8ArrayBytes: a copy of the viewed bytes.</summary>
    private static byte[] GetBytes(JsRealm realm, JsTypedArray ta)
    {
        var length = RequireInBounds(realm, ta);
        return ta.Buffer.GetSpan(ta.ByteOffset, length).ToArray();
    }

    /// <summary>GetOptionsObject: undefined gives an empty null-prototype object.</summary>
    private static JsObject GetOptionsObject(JsRealm realm, JsValue options)
    {
        if (options.IsUndefined)
        {
            return new JsObject(null);
        }

        return options.IsObject ? options.AsObject : throw new JsThrow(realm.NewTypeError("Options must be an object"));
    }

    private static Base64Alphabet GetAlphabet(JsRealm realm, JsObject opts)
    {
        var alphabet = AbstractOperations.Get(realm.ActiveVm, opts, "alphabet");
        if (alphabet.IsUndefined)
        {
            return Base64Alphabet.Base64;
        }

        if (alphabet.IsString)
        {
            switch (alphabet.AsString)
            {
                case "base64":
                    return Base64Alphabet.Base64;
                case "base64url":
                    return Base64Alphabet.Base64Url;
            }
        }

        throw new JsThrow(realm.NewTypeError("alphabet must be \"base64\" or \"base64url\""));
    }

    private static LastChunkHandling GetLastChunkHandling(JsRealm realm, JsObject opts)
    {
        var value = AbstractOperations.Get(realm.ActiveVm, opts, "lastChunkHandling");
        if (value.IsUndefined)
        {
            return LastChunkHandling.Loose;
        }

        if (value.IsString)
        {
            switch (value.AsString)
            {
                case "loose":
                    return LastChunkHandling.Loose;
                case "strict":
                    return LastChunkHandling.Strict;
                case "stop-before-partial":
                    return LastChunkHandling.StopBeforePartial;
            }
        }

        throw new JsThrow(realm.NewTypeError("lastChunkHandling must be \"loose\", \"strict\" or \"stop-before-partial\""));
    }

    private static void ThrowIfError(JsRealm realm, DecodeResult result)
    {
        if (result.Error is not null)
        {
            throw new JsThrow(realm.NewSyntaxError(result.Error));
        }
    }

    /// <summary>%Uint8Array.prototype% of each realm, recorded at install so a
    /// script that replaces the global cannot change it.</summary>
    private static readonly ConditionalWeakTable<JsRealm, JsObject> s_prototypes = new();

    private static readonly string[] s_bufferGlobals = ["Uint8Array", "ArrayBuffer", "DataView"];

    /// <summary>A Uint8Array over an immutable ArrayBuffer that holds a copy of
    /// <paramref name="bytes"/>, the default export of a bytes module.</summary>
    internal static JsTypedArray CreateImmutable(JsRealm realm, ReadOnlySpan<byte> bytes)
    {
        // The buffer intrinsics install on first use of any of their globals;
        // reading one runs that install, after which Install has recorded the
        // prototype. A script can delete the globals before first use.
        if (!s_prototypes.TryGetValue(realm, out var proto))
        {
            foreach (var name in s_bufferGlobals)
            {
                _ = realm.GlobalObject.GetOwnPropertyDescriptor(name);
            }

            if (!s_prototypes.TryGetValue(realm, out proto))
            {
                throw new JsThrow(realm.NewTypeError("Uint8Array is not available in this realm"));
            }
        }

        var buffer = new JsArrayBuffer(realm.ArrayBufferPrototype, bytes.Length);
        bytes.CopyTo(buffer.GetSpan());
        buffer.MarkImmutable();
        return new JsTypedArray(proto, JsTypedArrayKind.Uint8, buffer, 0, bytes.Length, lengthTracking: false, realm);
    }

    private static JsTypedArray Allocate(JsRealm realm, JsObject proto, List<byte> bytes)
    {
        var buffer = new JsArrayBuffer(realm.ArrayBufferPrototype, bytes.Count);
        bytes.CopyTo(buffer.GetSpan());
        return new JsTypedArray(proto, JsTypedArrayKind.Uint8, buffer, 0, bytes.Count, lengthTracking: false, realm);
    }

    /// <summary>Writes the decoded bytes, then throws a decode error, so a
    /// partial result stays in the target as the spec requires.</summary>
    private static JsValue SetBytes(JsRealm realm, JsTypedArray into, DecodeResult result)
    {
        var target = into.Buffer.GetSpan(into.ByteOffset, result.Bytes.Count);
        for (var i = 0; i < result.Bytes.Count; i++)
        {
            target[i] = result.Bytes[i];
        }

        ThrowIfError(realm, result);
        var obj = realm.NewOrdinaryObject();
        obj.DefineOwnProperty("read", PropertyDescriptor.Data(JsValue.Number(result.Read), true, true, true));
        obj.DefineOwnProperty("written", PropertyDescriptor.Data(JsValue.Number(result.Bytes.Count), true, true, true));
        return JsValue.Object(obj);
    }

    private static string Characters(Base64Alphabet alphabet)
        => alphabet == Base64Alphabet.Base64Url ? UrlAlphabet : StandardAlphabet;

    private static string ToBase64(byte[] bytes, Base64Alphabet alphabetKind, bool omitPadding)
    {
        var alphabet = Characters(alphabetKind);
        var sb = new StringBuilder(((bytes.Length + 2) / 3) * 4);
        var i = 0;
        for (; i + 2 < bytes.Length; i += 3)
        {
            var n = (bytes[i] << 16) | (bytes[i + 1] << 8) | bytes[i + 2];
            sb.Append(alphabet[(n >> 18) & 63]).Append(alphabet[(n >> 12) & 63]).Append(alphabet[(n >> 6) & 63]).Append(alphabet[n & 63]);
        }

        var rest = bytes.Length - i;
        if (rest == 1)
        {
            var n = bytes[i] << 16;
            sb.Append(alphabet[(n >> 18) & 63]).Append(alphabet[(n >> 12) & 63]);
            if (!omitPadding)
            {
                sb.Append("==");
            }
        }
        else if (rest == 2)
        {
            var n = (bytes[i] << 16) | (bytes[i + 1] << 8);
            sb.Append(alphabet[(n >> 18) & 63]).Append(alphabet[(n >> 12) & 63]).Append(alphabet[(n >> 6) & 63]);
            if (!omitPadding)
            {
                sb.Append('=');
            }
        }

        return sb.ToString();
    }

    private static int SkipAsciiWhitespace(string s, int index)
    {
        while (index < s.Length && s[index] is '\t' or '\n' or '\f' or '\r' or ' ')
        {
            index++;
        }

        return index;
    }

    /// <summary>DecodeBase64Chunk and DecodeFinalBase64Chunk. Returns false when
    /// <paramref name="throwOnExtraBits"/> is set and the padding bits are not zero.</summary>
    private static bool DecodeChunk(int[] chunk, int chunkLength, bool throwOnExtraBits, List<byte> output)
    {
        var n = 0;
        for (var i = 0; i < 4; i++)
        {
            n = (n << 6) | (i < chunkLength ? chunk[i] : 0);
        }

        var b0 = (byte)(n >> 16);
        var b1 = (byte)(n >> 8);
        var b2 = (byte)n;
        switch (chunkLength)
        {
            case 2:
                if (throwOnExtraBits && b1 != 0)
                {
                    return false;
                }

                output.Add(b0);
                return true;
            case 3:
                if (throwOnExtraBits && b2 != 0)
                {
                    return false;
                }

                output.Add(b0);
                output.Add(b1);
                return true;
            default:
                output.Add(b0);
                output.Add(b1);
                output.Add(b2);
                return true;
        }
    }

    private static DecodeResult FromBase64(string s, Base64Alphabet alphabet, LastChunkHandling lastChunk, int maxLength)
    {
        var bytes = new List<byte>();
        if (maxLength == 0)
        {
            return new DecodeResult(0, bytes, null);
        }

        var read = 0;
        var chunk = new int[4];
        var chunkLength = 0;
        var index = 0;
        var length = s.Length;
        const string BadInput = "Invalid base64 string";
        while (true)
        {
            index = SkipAsciiWhitespace(s, index);
            if (index == length)
            {
                if (chunkLength > 0)
                {
                    if (lastChunk == LastChunkHandling.StopBeforePartial)
                    {
                        return new DecodeResult(read, bytes, null);
                    }

                    if (lastChunk == LastChunkHandling.Strict || chunkLength == 1)
                    {
                        return new DecodeResult(read, bytes, BadInput);
                    }

                    DecodeChunk(chunk, chunkLength, throwOnExtraBits: false, bytes);
                }

                return new DecodeResult(length, bytes, null);
            }

            var c = s[index];
            index++;
            if (c == '=')
            {
                if (chunkLength < 2)
                {
                    return new DecodeResult(read, bytes, BadInput);
                }

                index = SkipAsciiWhitespace(s, index);
                if (chunkLength == 2)
                {
                    if (index == length)
                    {
                        return lastChunk == LastChunkHandling.StopBeforePartial
                            ? new DecodeResult(read, bytes, null)
                            : new DecodeResult(read, bytes, BadInput);
                    }

                    if (s[index] == '=')
                    {
                        index = SkipAsciiWhitespace(s, index + 1);
                    }
                }

                if (index < length)
                {
                    return new DecodeResult(read, bytes, BadInput);
                }

                if (!DecodeChunk(chunk, chunkLength, lastChunk == LastChunkHandling.Strict, bytes))
                {
                    return new DecodeResult(read, bytes, BadInput);
                }

                return new DecodeResult(length, bytes, null);
            }

            var value = Characters(alphabet).IndexOf(c, StringComparison.Ordinal);
            if (value < 0)
            {
                return new DecodeResult(read, bytes, BadInput);
            }

            var remaining = maxLength - bytes.Count;
            if ((remaining == 1 && chunkLength == 2) || (remaining == 2 && chunkLength == 3))
            {
                return new DecodeResult(read, bytes, null);
            }

            chunk[chunkLength++] = value;
            if (chunkLength == 4)
            {
                DecodeChunk(chunk, 4, throwOnExtraBits: false, bytes);
                chunkLength = 0;
                read = index;
                if (bytes.Count == maxLength)
                {
                    return new DecodeResult(read, bytes, null);
                }
            }
        }
    }

    private static DecodeResult FromHex(string s, int maxLength)
    {
        var bytes = new List<byte>();
        if (s.Length % 2 != 0)
        {
            return new DecodeResult(0, bytes, "Hex string must have an even length");
        }

        var read = 0;
        while (read < s.Length && bytes.Count < maxLength)
        {
            var hi = HexValue(s[read]);
            var lo = HexValue(s[read + 1]);
            if (hi < 0 || lo < 0)
            {
                return new DecodeResult(read, bytes, "Invalid hex string");
            }

            read += 2;
            bytes.Add((byte)((hi << 4) | lo));
        }

        return new DecodeResult(read, bytes, null);
    }

    private static int HexValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };
}
