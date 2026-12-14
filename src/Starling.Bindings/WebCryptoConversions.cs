// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;
using Starling.Net.Crypto;

namespace Starling.Bindings;

/// <summary>Web IDL conversions for the SubtleCrypto bridge: algorithm
/// normalization (Web Crypto §18.4.4), the JsonWebKey dictionary and the
/// script values of results.</summary>
internal static class WebCryptoConversions
{
    /// <summary>The IDL value of an <c>AlgorithmIdentifier</c> argument or member:
    /// an object, or the ToString of anything else.</summary>
    public static JsValue AlgorithmIdentifier(JsRealm realm, JsValue value) =>
        value.IsObject ? value : JsValue.String(IdlMarshal.ToDomString(realm, value));

    public static CipherParams Cipher(JsRealm realm, CryptoOperation operation, JsValue algorithm)
    {
        var (name, dictionary) = Lookup(realm, operation, algorithm);
        switch (name)
        {
            case CryptoAlgorithm.RsaOaep:
                var label = OptionalBuffer(realm, dictionary, "label");
                return new RsaOaepParams(label?.ReadBytes.ToArray());
            case CryptoAlgorithm.AesCtr:
                var counter = RequiredBuffer(realm, dictionary, "AesCtrParams", "counter");
                var length = EnforceRange(realm, IdlMarshal.RequiredMember(realm, dictionary, "AesCtrParams", "length"), byte.MaxValue);
                return new AesCtrParams(counter.ReadBytes.ToArray(), (int)length);
            case CryptoAlgorithm.AesCbc:
                return new AesCbcParams(RequiredBuffer(realm, dictionary, "AesCbcParams", "iv").ReadBytes.ToArray());
            case CryptoAlgorithm.AesGcm:
                var additionalData = OptionalBuffer(realm, dictionary, "additionalData");
                var iv = RequiredBuffer(realm, dictionary, "AesGcmParams", "iv");
                var tagLength = IdlMarshal.DictionaryMember(realm, dictionary, "tagLength");
                int? tag = tagLength.IsUndefined ? null : (int)EnforceRange(realm, tagLength, byte.MaxValue);
                return new AesGcmParams(iv.ReadBytes.ToArray(), additionalData?.ReadBytes.ToArray(), tag);
            case CryptoAlgorithm.AesKw:
                return new AesKwParams();
            default:
                throw new InvalidOperationException();
        }
    }

    public static SignatureParams Signature(JsRealm realm, CryptoOperation operation, JsValue algorithm)
    {
        var (name, dictionary) = Lookup(realm, operation, algorithm);
        return name switch
        {
            CryptoAlgorithm.Hmac => new HmacSignatureParams(),
            CryptoAlgorithm.RsassaPkcs1V15 => new RsassaPkcs1Params(),
            CryptoAlgorithm.RsaPss => new RsaPssParams(EnforceRange(realm, IdlMarshal.RequiredMember(realm, dictionary, "RsaPssParams", "saltLength"), uint.MaxValue)),
            CryptoAlgorithm.Ecdsa => new EcdsaParams(Hash(realm, RequiredHash(realm, dictionary, "EcdsaParams"))),
            _ => throw new InvalidOperationException(),
        };
    }

    public static DigestAlgorithm Digest(JsRealm realm, JsValue algorithm) =>
        CryptoAlgorithms.ToDigest(Lookup(realm, CryptoOperation.Digest, algorithm).Name);

    public static KeyGenParams KeyGen(JsRealm realm, JsValue algorithm)
    {
        var (name, dictionary) = Lookup(realm, CryptoOperation.GenerateKey, algorithm);
        switch (name)
        {
            case CryptoAlgorithm.RsassaPkcs1V15 or CryptoAlgorithm.RsaPss or CryptoAlgorithm.RsaOaep:
                var modulusLength = EnforceRange(realm, IdlMarshal.RequiredMember(realm, dictionary, "RsaHashedKeyGenParams", "modulusLength"), uint.MaxValue);
                var exponent = IdlMarshal.RequiredMember(realm, dictionary, "RsaHashedKeyGenParams", "publicExponent");
                if (!exponent.IsObject || exponent.AsObject is not JsTypedArray { Kind: JsTypedArrayKind.Uint8 } exponentArray
                    || exponentArray.Buffer.IsShared || exponentArray.Buffer.IsResizable)
                {
                    throw new JsThrow(realm.NewTypeError("The publicExponent member is not a Uint8Array."));
                }

                var exponentSlice = IdlMarshal.ToBufferSource(realm, exponent);
                var rsaHash = RequiredHash(realm, dictionary, "RsaHashedKeyGenParams");
                var exponentBytes = exponentSlice.ReadBytes.ToArray();
                return new RsaHashedKeyGenParams(name, modulusLength, exponentBytes, Hash(realm, rsaHash));
            case CryptoAlgorithm.Ecdsa or CryptoAlgorithm.Ecdh:
                return new EcKeyGenParams(name, IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, dictionary, "EcKeyGenParams", "namedCurve")));
            case CryptoAlgorithm.AesCtr or CryptoAlgorithm.AesCbc or CryptoAlgorithm.AesGcm or CryptoAlgorithm.AesKw:
                return new AesKeyGenParams(name, (int)EnforceRange(realm, IdlMarshal.RequiredMember(realm, dictionary, "AesKeyGenParams", "length"), ushort.MaxValue));
            case CryptoAlgorithm.Hmac:
                var hash = RequiredHash(realm, dictionary, "HmacKeyGenParams");
                var length = OptionalLength(realm, dictionary);
                return new HmacKeyGenParams(Hash(realm, hash), length);
            default:
                throw new InvalidOperationException();
        }
    }

    public static ImportParams Import(JsRealm realm, JsValue algorithm)
    {
        var (name, dictionary) = Lookup(realm, CryptoOperation.ImportKey, algorithm);
        switch (name)
        {
            case CryptoAlgorithm.RsassaPkcs1V15 or CryptoAlgorithm.RsaPss or CryptoAlgorithm.RsaOaep:
                return new RsaHashedImportParams(name, Hash(realm, RequiredHash(realm, dictionary, "RsaHashedImportParams")));
            case CryptoAlgorithm.Ecdsa or CryptoAlgorithm.Ecdh:
                return new EcKeyImportParams(name, IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, dictionary, "EcKeyImportParams", "namedCurve")));
            case CryptoAlgorithm.Hmac:
                var hash = RequiredHash(realm, dictionary, "HmacImportParams");
                var length = OptionalLength(realm, dictionary);
                return new HmacImportParams(Hash(realm, hash), length);
            default:
                return new PlainImportParams(name);
        }
    }

    public static DeriveParams Derive(JsRealm realm, JsValue algorithm)
    {
        var (name, dictionary) = Lookup(realm, CryptoOperation.DeriveBits, algorithm);
        switch (name)
        {
            case CryptoAlgorithm.Ecdh:
                var publicKey = IdlMarshal.RequiredMember(realm, dictionary, "EcdhKeyDeriveParams", "public");
                return new EcdhKeyDeriveParams(IdlMarshal.ToInterface<WebCryptoKey>(realm, publicKey, "CryptoKey"));
            case CryptoAlgorithm.Hkdf:
                var hkdfHash = RequiredHash(realm, dictionary, "HkdfParams");
                var info = RequiredBuffer(realm, dictionary, "HkdfParams", "info");
                var hkdfSalt = RequiredBuffer(realm, dictionary, "HkdfParams", "salt");
                var infoBytes = info.ReadBytes.ToArray();
                var hkdfSaltBytes = hkdfSalt.ReadBytes.ToArray();
                return new HkdfParams(Hash(realm, hkdfHash), hkdfSaltBytes, infoBytes);
            case CryptoAlgorithm.Pbkdf2:
                var pbkdf2Hash = RequiredHash(realm, dictionary, "Pbkdf2Params");
                var iterations = EnforceRange(realm, IdlMarshal.RequiredMember(realm, dictionary, "Pbkdf2Params", "iterations"), uint.MaxValue);
                var salt = RequiredBuffer(realm, dictionary, "Pbkdf2Params", "salt");
                var saltBytes = salt.ReadBytes.ToArray();
                return new Pbkdf2Params(Hash(realm, pbkdf2Hash), saltBytes, iterations);
            default:
                throw new InvalidOperationException();
        }
    }

    public static KeyLengthParams KeyLength(JsRealm realm, JsValue algorithm)
    {
        var (name, dictionary) = Lookup(realm, CryptoOperation.GetKeyLength, algorithm);
        switch (name)
        {
            case CryptoAlgorithm.Hmac:
                var hash = RequiredHash(realm, dictionary, "HmacImportParams");
                var length = OptionalLength(realm, dictionary);
                return new HmacKeyLengthParams(Hash(realm, hash), length);
            case CryptoAlgorithm.Hkdf or CryptoAlgorithm.Pbkdf2:
                return new KdfKeyLengthParams(name);
            default:
                return new AesDerivedKeyParams(name, (int)EnforceRange(realm, IdlMarshal.RequiredMember(realm, dictionary, "AesDerivedKeyParams", "length"), ushort.MaxValue));
        }
    }

    /// <summary>§18.4.4 steps up to the desired type: reads <c>name</c>, finds the
    /// registered algorithm, and returns the dictionary to read its members from
    /// (null for a string identifier, which has no other member).</summary>
    public static (CryptoAlgorithm Name, JsObject? Dictionary) Lookup(JsRealm realm, CryptoOperation operation, JsValue algorithm)
    {
        JsObject? dictionary = algorithm.IsObject ? algorithm.AsObject : null;
        var name = dictionary is null
            ? algorithm.AsString
            : IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, dictionary, "Algorithm", "name"));
        if (!CryptoAlgorithms.TryGetRegistered(operation, name, out var registered))
        {
            throw DomExceptionBinding.Throw(realm, "NotSupportedError", $"The algorithm \"{name}\" is not supported for this operation.");
        }

        if (dictionary is not null)
        {
            // Converting to the desired type reads the inherited name member again.
            IdlMarshal.ToDomString(realm, IdlMarshal.RequiredMember(realm, dictionary, "Algorithm", "name"));
        }

        return (registered, dictionary);
    }

    public static KeyFormat Format(JsRealm realm, JsValue value)
    {
        var text = IdlMarshal.ToDomString(realm, value);
        return CryptoAlgorithms.TryParseFormat(text, out var format)
            ? format
            : throw new JsThrow(realm.NewTypeError($"The value \"{text}\" is not a valid KeyFormat."));
    }

    /// <summary>A <c>sequence&lt;KeyUsage&gt;</c> as a set.</summary>
    public static KeyUsages Usages(JsRealm realm, JsValue value)
    {
        if (!value.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("The key usages are not a sequence."));
        }

        var usages = KeyUsages.None;
        var vm = realm.ActiveVm;
        var iterator = AbstractOperations.GetIterator(realm, vm, value);
        while (AbstractOperations.IteratorStep(realm, vm, ref iterator) is { } step)
        {
            var text = IdlMarshal.ToDomString(realm, AbstractOperations.IteratorValue(vm, step));
            if (!CryptoAlgorithms.TryParseUsage(text, out var usage))
            {
                throw new JsThrow(realm.NewTypeError($"The value \"{text}\" is not a valid KeyUsage."));
            }

            usages |= usage;
        }

        return usages;
    }

    /// <summary>The <c>(BufferSource or JsonWebKey)</c> union of importKey.
    /// A buffer is read later, after the other arguments convert.</summary>
    public static (IdlMarshal.BufferSlice? Buffer, JsonWebKey? Jwk) KeyDataUnion(JsRealm realm, JsValue value)
    {
        if (value.IsObject && value.AsObject is JsArrayBuffer or JsDataView or JsTypedArray)
        {
            return (IdlMarshal.ToBufferSource(realm, value), null);
        }

        return (null, ToJsonWebKey(realm, value));
    }

    /// <summary>Web IDL dictionary conversion to <c>JsonWebKey</c>, members in
    /// lexicographic order.</summary>
    public static JsonWebKey ToJsonWebKey(JsRealm realm, JsValue value)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, value, "JsonWebKey");
        return new JsonWebKey
        {
            Alg = OptionalString(realm, dictionary, "alg"),
            Crv = OptionalString(realm, dictionary, "crv"),
            D = OptionalString(realm, dictionary, "d"),
            Dp = OptionalString(realm, dictionary, "dp"),
            Dq = OptionalString(realm, dictionary, "dq"),
            E = OptionalString(realm, dictionary, "e"),
            Ext = IdlMarshal.DictionaryMember(realm, dictionary, "ext") is { IsUndefined: false } ext ? JsValue.ToBoolean(ext) : null,
            K = OptionalString(realm, dictionary, "k"),
            KeyOps = IdlMarshal.DictionaryMember(realm, dictionary, "key_ops") is { IsUndefined: false } keyOps ? StringSequence(realm, keyOps) : null,
            Kty = OptionalString(realm, dictionary, "kty"),
            N = OptionalString(realm, dictionary, "n"),
            Oth = IdlMarshal.DictionaryMember(realm, dictionary, "oth") is { IsUndefined: false } oth ? PrimeSequence(realm, oth) : null,
            P = OptionalString(realm, dictionary, "p"),
            Q = OptionalString(realm, dictionary, "q"),
            Qi = OptionalString(realm, dictionary, "qi"),
            Use = OptionalString(realm, dictionary, "use"),
            X = OptionalString(realm, dictionary, "x"),
            Y = OptionalString(realm, dictionary, "y"),
        };
    }

    /// <summary>The script object of a <c>JsonWebKey</c>, members in lexicographic order.</summary>
    public static JsValue FromJsonWebKey(JsRealm realm, JsonWebKey jwk)
    {
        var result = realm.NewOrdinaryObject();
        Put(result, "alg", jwk.Alg);
        Put(result, "crv", jwk.Crv);
        Put(result, "d", jwk.D);
        Put(result, "dp", jwk.Dp);
        Put(result, "dq", jwk.Dq);
        Put(result, "e", jwk.E);
        if (jwk.Ext is { } ext)
        {
            Data(result, "ext", JsValue.Boolean(ext));
        }

        Put(result, "k", jwk.K);
        if (jwk.KeyOps is { } keyOps)
        {
            Data(result, "key_ops", JsValue.Object(new JsArray(realm, keyOps.Select(JsValue.String).ToArray())));
        }

        Put(result, "kty", jwk.Kty);
        Put(result, "n", jwk.N);
        Put(result, "p", jwk.P);
        Put(result, "q", jwk.Q);
        Put(result, "qi", jwk.Qi);
        Put(result, "use", jwk.Use);
        Put(result, "x", jwk.X);
        Put(result, "y", jwk.Y);
        return JsValue.Object(result);
    }

    /// <summary>The script object of a key's [[algorithm]] slot (Web IDL
    /// dictionary to ECMAScript conversion).</summary>
    public static JsObject FromKeyAlgorithm(JsRealm realm, KeyAlgorithm algorithm)
    {
        var result = realm.NewOrdinaryObject();
        Data(result, "name", JsValue.String(algorithm.Name));
        switch (algorithm)
        {
            case AesKeyAlgorithm aes:
                Data(result, "length", JsValue.Number(aes.Length));
                break;
            case HmacKeyAlgorithm hmac:
                Data(result, "hash", JsValue.Object(HashObject(realm, hmac.Hash)));
                Data(result, "length", JsValue.Number(hmac.Length));
                break;
            case RsaHashedKeyAlgorithm rsa:
                Data(result, "modulusLength", JsValue.Number(rsa.ModulusLength));
                Data(result, "publicExponent", JsValue.Object(Js.Intrinsics.TypedArrayCtors.CreateUint8Array(realm, rsa.PublicExponent)));
                Data(result, "hash", JsValue.Object(HashObject(realm, rsa.Hash)));
                break;
            case EcKeyAlgorithm ec:
                Data(result, "namedCurve", JsValue.String(ec.NamedCurve));
                break;
        }

        return result;
    }

    public static JsValue NewArrayBuffer(JsRealm realm, byte[] bytes) =>
        JsValue.Object(Js.Intrinsics.ArrayBufferCtor.FromBytes(realm, bytes));

    /// <summary>[EnforceRange] conversion to an unsigned integer type whose
    /// largest value is <paramref name="max"/>.</summary>
    public static uint EnforceRange(JsRealm realm, JsValue value, uint max)
    {
        var number = AbstractOperations.ToNumber(realm, value);
        if (!double.IsFinite(number))
        {
            throw new JsThrow(realm.NewTypeError("The value is not a finite number."));
        }

        number = Math.Truncate(number);
        return number < 0 || number > max
            ? throw new JsThrow(realm.NewTypeError($"The value {number} is outside the range 0 to {max}."))
            : (uint)number;
    }

    private static DigestAlgorithm Hash(JsRealm realm, JsValue hash) => Digest(realm, hash);

    private static JsValue RequiredHash(JsRealm realm, JsObject? dictionary, string typeName) =>
        AlgorithmIdentifier(realm, IdlMarshal.RequiredMember(realm, dictionary, typeName, "hash"));

    private static uint? OptionalLength(JsRealm realm, JsObject? dictionary) =>
        IdlMarshal.DictionaryMember(realm, dictionary, "length") is { IsUndefined: false } length
            ? EnforceRange(realm, length, uint.MaxValue)
            : null;

    private static IdlMarshal.BufferSlice RequiredBuffer(JsRealm realm, JsObject? dictionary, string typeName, string member) =>
        IdlMarshal.ToBufferSource(realm, IdlMarshal.RequiredMember(realm, dictionary, typeName, member));

    private static IdlMarshal.BufferSlice? OptionalBuffer(JsRealm realm, JsObject? dictionary, string member) =>
        IdlMarshal.DictionaryMember(realm, dictionary, member) is { IsUndefined: false } value ? IdlMarshal.ToBufferSource(realm, value) : null;

    private static string? OptionalString(JsRealm realm, JsObject? dictionary, string member) =>
        IdlMarshal.DictionaryMember(realm, dictionary, member) is { IsUndefined: false } value ? IdlMarshal.ToDomString(realm, value) : null;

    private static List<string> StringSequence(JsRealm realm, JsValue value)
    {
        if (!value.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("The value is not a sequence."));
        }

        var items = new List<string>();
        var vm = realm.ActiveVm;
        var iterator = AbstractOperations.GetIterator(realm, vm, value);
        while (AbstractOperations.IteratorStep(realm, vm, ref iterator) is { } step)
        {
            items.Add(IdlMarshal.ToDomString(realm, AbstractOperations.IteratorValue(vm, step)));
        }

        return items;
    }

    private static List<RsaOtherPrimesInfo> PrimeSequence(JsRealm realm, JsValue value)
    {
        if (!value.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("The oth member is not a sequence."));
        }

        var items = new List<RsaOtherPrimesInfo>();
        var vm = realm.ActiveVm;
        var iterator = AbstractOperations.GetIterator(realm, vm, value);
        while (AbstractOperations.IteratorStep(realm, vm, ref iterator) is { } step)
        {
            var prime = IdlMarshal.ToDictionary(realm, AbstractOperations.IteratorValue(vm, step), "RsaOtherPrimesInfo");
            items.Add(new RsaOtherPrimesInfo
            {
                D = OptionalString(realm, prime, "d"),
                R = OptionalString(realm, prime, "r"),
                T = OptionalString(realm, prime, "t"),
            });
        }

        return items;
    }

    private static JsObject HashObject(JsRealm realm, DigestAlgorithm hash)
    {
        var result = realm.NewOrdinaryObject();
        Data(result, "name", JsValue.String(CryptoAlgorithms.Name(hash)));
        return result;
    }

    private static void Put(JsObject target, string name, string? value)
    {
        if (value is not null)
        {
            Data(target, name, JsValue.String(value));
        }
    }

    private static void Data(JsObject target, string name, JsValue value) =>
        target.DefineOwnProperty(name, PropertyDescriptor.Data(value, writable: true, enumerable: true, configurable: true));
}
