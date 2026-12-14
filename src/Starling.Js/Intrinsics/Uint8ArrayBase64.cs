// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>The ECMA-262 Uint8Array base64 and hex methods: <c>Uint8Array.fromBase64</c>,
/// <c>fromHex</c>, and <c>Uint8Array.prototype.toBase64</c>, <c>toHex</c>,
/// <c>setFromBase64</c>, <c>setFromHex</c>.</summary>
internal static class Uint8ArrayBase64
{
    private const string StandardAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    private const string UrlAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

    private static readonly SearchValues<char> StandardDigits = SearchValues.Create(StandardAlphabet);
    private static readonly SearchValues<char> UrlDigits = SearchValues.Create(UrlAlphabet);
    private static readonly SearchValues<char> WhitespaceAndPadding = SearchValues.Create("\t\n\f\r =");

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

    /// <summary>The outcome of FromBase64: the characters consumed,
    /// the bytes decoded, and an error message when decoding stopped on bad input.</summary>
    private readonly record struct DecodeResult(int Read, int Written, string? Error);

    /// <summary>Adds the methods to the realm's Uint8Array constructor and
    /// prototype. Runs after the typed array constructors are installed.</summary>
    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        var ctor = Uint8ArrayConstructor(realm);
        var proto = Uint8ArrayPrototype(ctor);

        IntrinsicHelpers.DefineMethod(realm, ctor, "fromBase64", 1, (_, args) =>
        {
            var str = RequireString(realm, Arg(args, 0));
            var opts = GetOptionsObject(realm, Arg(args, 1));
            var alphabet = GetAlphabet(realm, opts);
            var lastChunk = GetLastChunkHandling(realm, opts);
            var array = Allocate(realm, proto, DecodedLength(str, lastChunk));
            var result = FromBase64(str, alphabet, lastChunk, array.Buffer.GetSpan(), int.MaxValue);
            ThrowIfError(realm, result);
            Debug.Assert(result.Written == array.Length);
            return JsValue.Object(array);
        });
        IntrinsicHelpers.DefineMethod(realm, ctor, "fromHex", 1, (_, args) =>
        {
            var str = RequireString(realm, Arg(args, 0));
            var array = Allocate(realm, proto, HexByteLength(realm, str));
            DecodeHex(realm, str, array.Buffer.GetSpan());
            return JsValue.Object(array);
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "toBase64", 0, (thisV, args) =>
        {
            var ta = ValidateUint8Array(realm, thisV);
            var opts = GetOptionsObject(realm, Arg(args, 0));
            var alphabet = GetAlphabet(realm, opts);
            var omitPadding = opts is not null && JsValue.ToBoolean(AbstractOperations.Get(realm.ActiveVm, opts, "omitPadding"));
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
            var target = into.Buffer.GetSpan(into.ByteOffset, byteLength);
            var result = FromBase64(str, alphabet, lastChunk, target, byteLength);
            // Complete chunks remain in the view when the next chunk is invalid.
            ThrowIfError(realm, result);
            return ReadWriteCounts(realm, result.Read, result.Written);
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "setFromHex", 1, (thisV, args) =>
        {
            var into = RequireMutable(realm, ValidateUint8Array(realm, thisV));
            var str = RequireString(realm, Arg(args, 0));
            var byteLength = RequireInBounds(realm, into);
            var count = Math.Min(byteLength, HexByteLength(realm, str));
            DecodeHex(realm, str.AsSpan(0, count * 2), into.Buffer.GetSpan(into.ByteOffset, count));
            return ReadWriteCounts(realm, count * 2, count);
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

    private static ReadOnlySpan<byte> GetBytes(JsRealm realm, JsTypedArray ta)
    {
        var length = RequireInBounds(realm, ta);
        var bytes = ta.Buffer.GetSpan(ta.ByteOffset, length);
        // After option getters have run, only shared storage can change under us.
        return ta.Buffer.IsShared ? bytes.ToArray() : bytes;
    }

    // No property lookup can succeed on the spec's empty null-prototype object.
    private static JsObject? GetOptionsObject(JsRealm realm, JsValue options)
    {
        if (options.IsUndefined)
        {
            return null;
        }

        return options.IsObject ? options.AsObject : throw new JsThrow(realm.NewTypeError("Options must be an object"));
    }

    private static Base64Alphabet GetAlphabet(JsRealm realm, JsObject? opts)
    {
        var alphabet = opts is null ? JsValue.Undefined : AbstractOperations.Get(realm.ActiveVm, opts, "alphabet");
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

    private static LastChunkHandling GetLastChunkHandling(JsRealm realm, JsObject? opts)
    {
        var value = opts is null ? JsValue.Undefined : AbstractOperations.Get(realm.ActiveVm, opts, "lastChunkHandling");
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

    /// <summary>A Uint8Array over an immutable ArrayBuffer that holds a copy of
    /// <paramref name="bytes"/>, the default export of a bytes module.</summary>
    internal static JsTypedArray CreateImmutable(JsRealm realm, ReadOnlySpan<byte> bytes)
    {
        var view = TypedArrayCtors.CreateUint8Array(realm, bytes);
        view.Buffer.MarkImmutable();
        return view;
    }

    // The intrinsic constructor and its prototype, never the global binding,
    // which a script can delete or replace.
    private static JsObject Uint8ArrayConstructor(JsRealm realm)
        => realm.TypedArrayConstructors[(int)JsTypedArrayKind.Uint8] ?? throw new UnreachableException();

    // A typed array constructor's "prototype" is non-writable and non-configurable.
    private static JsObject Uint8ArrayPrototype(JsObject ctor)
        => ctor.GetOwnPropertyDescriptor("prototype")!.Value.Value.AsObject;

    private static JsTypedArray Allocate(JsRealm realm, JsObject proto, int length)
    {
        var buffer = new JsArrayBuffer(realm.ArrayBufferPrototype, length);
        return new JsTypedArray(proto, JsTypedArrayKind.Uint8, buffer, 0, length, lengthTracking: false, realm);
    }

    private static JsValue ReadWriteCounts(JsRealm realm, int read, int written)
    {
        var obj = realm.NewOrdinaryObject();
        obj.DefineOwnProperty("read", PropertyDescriptor.Data(JsValue.Number(read), true, true, true));
        obj.DefineOwnProperty("written", PropertyDescriptor.Data(JsValue.Number(written), true, true, true));
        return JsValue.Object(obj);
    }

    private static string ToBase64(ReadOnlySpan<byte> bytes, Base64Alphabet alphabet, bool omitPadding)
    {
        if (alphabet == Base64Alphabet.Base64Url)
        {
            if (omitPadding || bytes.Length % 3 == 0)
            {
                return Base64Url.EncodeToString(bytes);
            }

            return string.Create(Base64.GetMaxEncodedToUtf8Length(bytes.Length), bytes, static (destination, source) =>
            {
                int written = Base64Url.EncodeToChars(source, destination);
                destination[written..].Fill('=');
            });
        }

        if (!omitPadding || bytes.Length % 3 == 0)
        {
            return Convert.ToBase64String(bytes);
        }

        return string.Create(Base64Url.GetEncodedLength(bytes.Length), bytes, static (destination, source) =>
        {
            var full = source.Length / 3 * 3;
            Convert.TryToBase64Chars(source[..full], destination, out var written);
            Span<char> last = stackalloc char[4];
            Convert.TryToBase64Chars(source[full..], last, out _);
            last[..(destination.Length - written)].CopyTo(destination[written..]);
        });
    }

    private static int SkipAsciiWhitespace(string s, int index)
    {
        while (index < s.Length && s[index] is '\t' or '\n' or '\f' or '\r' or ' ')
        {
            index++;
        }

        return index;
    }

    private static int DecodedLength(ReadOnlySpan<char> text, LastChunkHandling lastChunk)
    {
        // Count data digits only. The decoder checks their spelling and padding.
        var digits = text.Length - text.CountAny(WhitespaceAndPadding);
        var tail = digits % 4;
        var length = digits / 4 * 3;
        if (tail >= 2 && (lastChunk != LastChunkHandling.StopBeforePartial || text.Count('=') >= 4 - tail))
        {
            length += tail - 1;
        }

        return length;
    }

    private static DecodeResult FromBase64(string s, Base64Alphabet alphabet, LastChunkHandling lastChunk,
        Span<byte> destination, int maxLength)
    {
        if (maxLength == 0)
        {
            return new DecodeResult(0, 0, null);
        }

        var digits = alphabet == Base64Alphabet.Base64Url ? UrlDigits : StandardDigits;
        var characters = alphabet == Base64Alphabet.Base64Url ? UrlAlphabet : StandardAlphabet;
        var read = 0;
        var written = 0;
        var chunk = 0;
        var chunkLength = 0;
        var index = 0;
        const string BadInput = "Invalid base64 string";
        while (true)
        {
            index = SkipAsciiWhitespace(s, index);
            if (index == s.Length)
            {
                if (chunkLength == 0)
                {
                    return new DecodeResult(index, written, null);
                }

                if (lastChunk == LastChunkHandling.StopBeforePartial)
                {
                    return new DecodeResult(read, written, null);
                }

                if (lastChunk == LastChunkHandling.Strict || chunkLength == 1)
                {
                    return new DecodeResult(read, written, BadInput);
                }
                break;
            }

            var remaining = maxLength - written;
            if (chunkLength == 0 && remaining >= 3 && s.Length - index >= 4)
            {
                // Only complete, unpadded quartets use the framework decoder.
                // The JS rules for whitespace, partial writes and the tail differ.
                var length = Math.Min((s.Length - index) / 4, remaining / 3) * 4;
                var block = s.AsSpan(index, length);
                var stop = block.IndexOfAnyExcept(digits);
                if (stop >= 0)
                {
                    block = block[..(stop & ~3)];
                }

                if (!block.IsEmpty)
                {
                    int count;
                    if (alphabet == Base64Alphabet.Base64Url)
                    {
                        count = Base64Url.DecodeFromChars(block, destination[written..]);
                    }
                    else if (!Convert.TryFromBase64Chars(block, destination[written..], out count))
                    {
                        return new DecodeResult(read, written, BadInput);
                    }

                    written += count;
                    index += block.Length;
                    read = index;
                    if (written == maxLength)
                    {
                        return new DecodeResult(read, written, null);
                    }
                    continue;
                }
            }

            var c = s[index++];
            if (c == '=')
            {
                if (chunkLength < 2)
                {
                    return new DecodeResult(read, written, BadInput);
                }

                index = SkipAsciiWhitespace(s, index);
                if (chunkLength == 2)
                {
                    if (index == s.Length)
                    {
                        return new DecodeResult(read, written, lastChunk == LastChunkHandling.StopBeforePartial ? null : BadInput);
                    }

                    if (s[index] == '=')
                    {
                        index = SkipAsciiWhitespace(s, index + 1);
                    }
                }

                if (index < s.Length)
                {
                    return new DecodeResult(read, written, BadInput);
                }
                break;
            }

            var value = characters.IndexOf(c);
            if (value < 0)
            {
                return new DecodeResult(read, written, BadInput);
            }

            if ((remaining == 1 && chunkLength == 2) || (remaining == 2 && chunkLength == 3))
            {
                return new DecodeResult(read, written, null);
            }

            chunk = (chunk << 6) | value;
            if (++chunkLength == 4)
            {
                destination[written++] = (byte)(chunk >> 16);
                destination[written++] = (byte)(chunk >> 8);
                destination[written++] = (byte)chunk;
                chunkLength = 0;
                chunk = 0;
                read = index;
                if (written == maxLength)
                {
                    return new DecodeResult(read, written, null);
                }
            }
        }

        // Two or three digits remain. In strict mode their unused bits must be zero.
        if (lastChunk == LastChunkHandling.Strict && (chunk & (chunkLength == 2 ? 15 : 3)) != 0)
        {
            return new DecodeResult(read, written, BadInput);
        }

        chunk <<= (4 - chunkLength) * 6;
        destination[written++] = (byte)(chunk >> 16);
        if (chunkLength == 3)
        {
            destination[written++] = (byte)(chunk >> 8);
        }

        return new DecodeResult(s.Length, written, null);
    }

    private static int HexByteLength(JsRealm realm, string hex)
    {
        // Odd input is an error even when the destination is empty or would fill first.
        if (hex.Length % 2 != 0)
        {
            throw new JsThrow(realm.NewSyntaxError("Hex string must have an even length"));
        }

        return hex.Length / 2;
    }

    private static void DecodeHex(JsRealm realm, ReadOnlySpan<char> hex, Span<byte> destination)
    {
        // The span decoder leaves all complete pairs before an invalid character in the destination.
        if (Convert.FromHexString(hex, destination, out _, out _) != OperationStatus.Done)
        {
            throw new JsThrow(realm.NewSyntaxError("Invalid hex string"));
        }
    }
}
