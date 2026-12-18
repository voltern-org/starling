using System.Collections.Frozen;
using System.Globalization;
using Starling.Common.Text;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>
/// Compatibility-lite ECMA-402 surface for bundles that feature-detect Intl.
/// This is intentionally small and deterministic: UTC dates, a default en-US
/// locale, and .NET globalization-backed formatting for valid locale tags.
/// </summary>
public static partial class IntlObj
{
    private const string DefaultLocale = "en-US";
    private const string DefaultCalendar = "gregory";
    private const string DefaultNumberingSystem = "latn";
    private const string DefaultTimeZone = "UTC";

    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);

        var intl = realm.NewOrdinaryObject();
        var dateTimeFormatProto = realm.NewOrdinaryObject();
        var numberFormatProto = realm.NewOrdinaryObject();
        var collatorProto = realm.NewOrdinaryObject();
        var localeProto = realm.NewOrdinaryObject();

        var fallbackSymbol = new JsSymbol("IntlLegacyConstructedSymbol");
        var dateTimeFormatCtor = CreateDateTimeFormatCtor(realm, dateTimeFormatProto, fallbackSymbol);
        var numberFormatCtor = CreateNumberFormatCtor(realm, numberFormatProto, fallbackSymbol);
        var collatorCtor = CreateCollatorCtor(realm, collatorProto);
        var localeCtor = CreateLocaleCtor(realm, localeProto);

        DefineData(intl, "DateTimeFormat", JsValue.Object(dateTimeFormatCtor));
        DefineData(intl, "NumberFormat", JsValue.Object(numberFormatCtor));
        DefineData(intl, "Collator", JsValue.Object(collatorCtor));
        InstallListFormat(realm, intl);
        InstallPluralRules(realm, intl);
        InstallRelativeTimeFormat(realm, intl);
        InstallSegmenter(realm, intl);
        InstallDisplayNames(realm, intl);
        InstallDurationFormat(realm, intl);
        DefineData(intl, "Locale", JsValue.Object(localeCtor));
        IntrinsicHelpers.DefineMethod(realm, intl, "getCanonicalLocales", 1,
            (_, args) => MakeLocaleArray(realm, ReadRequestedLocales(realm, args.Length > 0 ? args[0] : JsValue.Undefined)));
        IntrinsicHelpers.DefineMethod(realm, intl, "supportedValuesOf", 1,
            (_, args) => SupportedValuesOf(realm, args.Length > 0 ? args[0] : JsValue.Undefined));
        intl.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("Intl"), writable: false, enumerable: false, configurable: true));

        realm.GlobalObject.DefineOwnProperty("Intl",
            PropertyDescriptor.Data(JsValue.Object(intl), writable: true, enumerable: false, configurable: true));
    }

    private static JsNativeFunction CreateFormatterCtor(JsRealm realm, string name, JsObject proto,
        JsSymbol fallbackSymbol, Func<JsObject, JsValue[], JsObject> create)
    {
        JsNativeFunction? ctor = null;
        ctor = new JsNativeFunction(realm, name, 0, (receiver, args) =>
        {
            var constructing = IntrinsicHelpers.IsConstructInvocation(receiver);
            var instProto = constructing ? IntlPrototypeFor(realm, receiver, name, proto) : proto;
            var formatter = JsValue.Object(create(instProto, args));
            if (constructing || !FunctionCtor.OrdinaryHasInstance(realm, JsValue.Object(ctor!), receiver))
            {
                return formatter;
            }

            var descriptor = PropertyDescriptor.Data(formatter, writable: false, enumerable: false, configurable: false);
            if (!receiver.AsObject.DefineOwnProperty(fallbackSymbol, descriptor))
            {
                throw new JsThrow(realm.NewTypeError($"Cannot define legacy Intl.{name} formatter"));
            }

            return receiver;
        }, isConstructor: true);
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        IntrinsicHelpers.DefineMethod(realm, ctor, "supportedLocalesOf", 1,
            (_, args) => SupportedLocalesOf(realm, args, IsAvailableLocale));
        return ctor;
    }

    // Only format and resolvedOptions accept a legacy wrapper. Real slots take precedence.
    private static JsValue UnwrapFormatter<T>(JsRealm realm, JsValue receiver, JsNativeFunction ctor,
        JsSymbol fallbackSymbol) where T : JsObject
    {
        if (receiver.IsObject && receiver.AsObject is not T &&
            FunctionCtor.OrdinaryHasInstance(realm, JsValue.Object(ctor), receiver))
        {
            return AbstractOperations.Get(realm.ActiveVm, receiver.AsObject, JsPropertyKey.Symbol(fallbackSymbol));
        }

        return receiver;
    }

    private static JsNativeFunction CreateCollatorCtor(JsRealm realm, JsObject proto)
    {
        var ctor = new JsNativeFunction(realm, "Collator", 0, (newTarget, args) =>
        {
            var state = CreateCollatorState(realm, args);
            var instProto = IntlPrototypeFor(realm, newTarget, "Collator", proto);
            return JsValue.Object(CreateCollatorInstance(realm, instProto, state));
        }, isConstructor: true);
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        IntrinsicHelpers.DefineMethod(realm, ctor, "supportedLocalesOf", 1,
            (_, args) => SupportedLocalesOf(realm, args, IsAvailableLocale));
        proto.DefineOwnProperty("compare", PropertyDescriptor.Accessor(
            new JsNativeFunction(realm, "get compare", 0, (thisV, _) =>
            {
                var col = RequireCollator(realm, thisV);
                col.BoundCompare ??= new JsNativeFunction(realm, "", 2,
                    (_, args) => JsValue.Number(col.Compare(args)), isConstructor: false);
                return JsValue.Object(col.BoundCompare);
            }),
            null));
        IntrinsicHelpers.DefineMethod(realm, proto, "resolvedOptions", 0,
            (thisV, _) => RequireCollator(realm, thisV).ResolvedOptions(realm));
        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("Intl.Collator"), writable: false, enumerable: false, configurable: true));
        return ctor;
    }

    // §11.5.5/§15.5.3/§10.3.3 — format/compare are GETTERS on the prototype
    // returning a per-instance cached bound function ([[BoundFormat]] /
    // [[BoundCompare]]); instances carry no own property.
    private static IntlCollatorObject CreateCollatorInstance(JsRealm realm, JsObject proto, IntlCollatorState state)
        => new(proto, state);

    private static bool CollationSupportedFor(string lang, string co) => co switch
    {
        "standard" or "search" => false,
        "emoji" or "eor" => true,
        "phonebk" or "dict" => lang == "de",
        "pinyin" or "stroke" or "zhuyin" or "gb2312" or "big5han" => lang == "zh",
        _ => false,
    };

    /// <summary>Presence check for a -u- keyword (a bare key like "-u-kn"
    /// reads as an empty value, which ExtensionValue reports as null).</summary>
    private static bool HasUnicodeExtKey(string tag, string key)
    {
        var norm = tag.Replace('_', '-');
        var uIdx = norm.IndexOf("-u-", StringComparison.OrdinalIgnoreCase);
        var xIdx = norm.IndexOf("-x-", StringComparison.OrdinalIgnoreCase);
        if (uIdx < 0 || (xIdx >= 0 && xIdx < uIdx))
        {
            return false;
        }

        var parts = norm[(uIdx + 3)..].Split('-');
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 1)
            {
                break;
            }

            if (parts[i].Length == 2 && string.Equals(parts[i], key, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static IntlCollatorState CreateCollatorState(JsRealm realm, JsValue[] args)
    {
        var requested = ReadRequestedLocales(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
        var options = ReadOptionsObject(realm, args.Length > 1 ? args[1] : JsValue.Undefined);
        var usage = GetOptionEnum(realm, options, "usage", ["sort", "search"], "sort")!;
        _ = GetOptionEnum(realm, options, "localeMatcher", ["lookup", "best fit"], "best fit");
        var coOpt = GetOptionEnum(realm, options, "collation", null, null);
        if (coOpt is not null)
        {
            if (!IsWellFormedNumberingSystem(coOpt))
            {
                throw new JsThrow(realm.NewRangeError($"Invalid collation: \"{coOpt}\""));
            }

            coOpt = coOpt.ToLowerInvariant();
        }

        var knOpt = GetBooleanOption(realm, options, "numeric");
        var kfOpt = GetOptionEnum(realm, options, "caseFirst", ["upper", "lower", "false"], null);

        var baseName = DefaultLocale;
        string? extCo = null;
        string? extKn = null;
        string? extKf = null;
        foreach (var tag in requested)
        {
            if (!TryCreateLocale(tag, out var loc))
            {
                continue;
            }

            baseName = StripExtensions(loc.Name);
            extCo = ExtensionValue(tag, "co");
            extKf = ExtensionValue(tag, "kf");
            if (HasUnicodeExtKey(tag, "kn"))
            {
                extKn = ExtensionValue(tag, "kn") ?? "true";
            }

            break;
        }

        var dash = baseName.IndexOf('-');
        var lang = dash >= 0 ? baseName[..dash] : baseName;

        string collation;
        var reflectCo = false;
        if (coOpt is not null && CollationSupportedFor(lang, coOpt))
        {
            collation = coOpt;
            reflectCo = string.Equals(extCo, coOpt, StringComparison.Ordinal);
        }
        else if (extCo is not null && CollationSupportedFor(lang, extCo))
        {
            collation = extCo;
            reflectCo = true;
        }
        else
        {
            collation = "default";
        }

        var extKnValid = extKn is "true" or "false" ? extKn : null;
        var numeric = knOpt ?? extKnValid == "true";
        var reflectKn = extKnValid is not null
            && (knOpt is null || knOpt.Value == (extKnValid == "true"));

        var extKfValid = extKf is "upper" or "lower" or "false" ? extKf : null;
        var caseFirst = kfOpt ?? extKfValid ?? "false";
        var reflectKf = extKfValid is not null
            && (kfOpt is null || string.Equals(kfOpt, extKfValid, StringComparison.Ordinal));

        var sensitivity = GetOptionEnum(realm, options, "sensitivity", ["base", "accent", "case", "variant"], null) ?? "variant";
        var ignorePunctuation = GetBooleanOption(realm, options, "ignorePunctuation") ?? lang == "th";

        var ext = new List<string>(3);
        if (reflectCo)
        {
            ext.Add("co-" + collation);
        }

        if (reflectKf)
        {
            ext.Add("kf-" + caseFirst);
        }

        if (reflectKn)
        {
            ext.Add(numeric ? "kn" : "kn-false");
        }

        var localeName = ext.Count == 0 ? baseName : baseName + "-u-" + string.Join('-', ext);
        return new IntlCollatorState(localeName, lang, usage, sensitivity, ignorePunctuation, collation, numeric, caseFirst);
    }

    private static bool IsAvailableLocale(string tag) => TryCreateLocale(tag, out _);

    private static JsValue SupportedLocalesOf(JsRealm realm, JsValue[] args, Func<string, bool> isAvailableLocale)
    {
        var requested = ReadRequestedLocales(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
        var optionsValue = args.Length > 1 ? args[1] : JsValue.Undefined;
        if (!optionsValue.IsUndefined)
        {
            var options = AbstractOperations.ToObject(realm, optionsValue);
            _ = GetOptionEnum(realm, options, "localeMatcher", ["lookup", "best fit"], "best fit");
        }

        var supported = new List<string>(requested.Count);
        foreach (var tag in requested)
        {
            if (isAvailableLocale(tag))
            {
                supported.Add(tag);
            }
        }

        return MakeLocaleArray(realm, supported);
    }

    private static JsValue SupportedValuesOf(JsRealm realm, JsValue keyValue)
    {
        var key = AbstractOperations.ToStringJs(realm.ActiveVm, keyValue);
        IReadOnlyList<string> values = key switch
        {
            "calendar" => SupportedValues.Calendars,
            "collation" => KnownCollations,
            "currency" => SupportedValues.Currencies,
            "numberingSystem" => SupportedValues.NumberingSystems,
            "timeZone" => IntlTimeZoneData.PrimaryIdentifiers,
            "unit" => SupportedValues.Units,
            _ => throw new JsThrow(realm.NewRangeError("invalid key for Intl.supportedValuesOf"))
        };
        return MakeStringArray(realm, values);
    }

    // Initialize after the tables in the other partial class files.
    private static class SupportedValues
    {
        internal static readonly string[] Calendars = SupportedCalendars
            .Where(static c => c is not ("islamic" or "islamic-rgsa")).Order(StringComparer.Ordinal).ToArray();
        internal static readonly string[] Currencies = EnCurrencyNames.Keys.Order(StringComparer.Ordinal).ToArray();
        internal static readonly string[] NumberingSystems = NumberingSystemDigits.Keys.Order(StringComparer.Ordinal).ToArray();
        internal static readonly string[] Units = SanctionedUnits.Order(StringComparer.Ordinal).ToArray();
    }

    private static JsValue MakeLocaleArray(JsRealm realm, List<string> locales)
        => MakeStringArray(realm, locales);

    private static JsValue MakeStringArray(JsRealm realm, IReadOnlyList<string> values)
    {
        var arr = new JsArray(realm, values.Count);
        for (var i = 0; i < values.Count; i++)
        {
            arr.Push(JsValue.String(values[i]));
        }

        return JsValue.Object(arr);
    }

    /// <summary>CanonicalizeLocaleList (§9.2.1): null throws, entries must be
    /// strings or objects, structurally invalid tags are a RangeError, and
    /// Unicode extensions are preserved on the canonical names.</summary>
    private static List<string> ReadRequestedLocales(JsRealm realm, JsValue value)
    {
        var result = new List<string>();
        if (value.IsUndefined)
        {
            return result;
        }

        if (value.IsString)
        {
            result.Add(CanonicalLocale(realm, value.AsString));
            return result;
        }

        if (value.IsObject && value.AsObject is IntlLocaleObject direct)
        {
            result.Add(direct.CanonicalName);
            return result;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var obj = AbstractOperations.ToObject(realm, value);
        var length = ToLength(realm, AbstractOperations.Get(realm.ActiveVm, obj, "length"));
        for (long i = 0; i < length; i++)
        {
            var key = i.ToString(CultureInfo.InvariantCulture);
            if (!AbstractOperations.HasProperty(obj, key))
            {
                continue;
            }

            var item = AbstractOperations.Get(realm.ActiveVm, obj, key);
            if (!item.IsString && !item.IsObject)
            {
                throw new JsThrow(realm.NewTypeError("Locale list entries must be strings or objects"));
            }

            var tag = item.IsObject && item.AsObject is IntlLocaleObject lo
                ? lo.CanonicalName
                : CanonicalLocale(realm, AbstractOperations.ToStringJs(realm.ActiveVm, item));
            if (seen.Add(tag))
            {
                result.Add(tag);
            }
        }
        return result;
    }

    private static string CanonicalLocale(JsRealm realm, string requested)
    {
        if (!TryParseUnicodeLocaleId(requested, out var id))
        {
            throw new JsThrow(realm.NewRangeError($"Invalid language tag: \"{requested}\""));
        }

        CanonicalizeLocaleId(id);
        return id.ToCanonicalString();
    }

    private static bool IsStructurallyValidLanguageTag(string tag)
        => TryParseUnicodeLocaleId(tag, out _);

    private static IntlLocale ResolveLocale(JsRealm realm, JsValue value)
    {
        var requested = ReadRequestedLocales(realm, value);
        foreach (var tag in requested)
        {
            if (TryCreateLocale(tag, out var locale))
            {
                return locale;
            }
        }

        return TryCreateLocale(DefaultLocale, out var defaultLocale)
            ? defaultLocale
            : new IntlLocale(DefaultLocale, CultureInfo.InvariantCulture);
    }

    private static bool TryCreateLocale(string locale, out IntlLocale result)
    {
        result = new IntlLocale(DefaultLocale, CultureInfo.InvariantCulture);
        // BCP-47 `-u-nu-<system>` selects the numbering system; capture it
        // before the extension is stripped for CultureInfo resolution.
        var nu = "latn";
        var nuIdx = locale.IndexOf("-nu-", StringComparison.OrdinalIgnoreCase);
        if (nuIdx >= 0)
        {
            var rest = locale[(nuIdx + 4)..];
            var end = rest.IndexOf('-');
            var candidate = (end >= 0 ? rest[..end] : rest).ToLowerInvariant();
            if (NumberingSystemDigits.ContainsKey(candidate))
            {
                nu = candidate;
            }
        }

        var normalized = CanonicalLocaleName(NormalizeLocale(locale));
        if (normalized.Length == 0)
        {
            return false;
        }

        try
        {
            var culture = CultureInfo.GetCultureInfo(normalized);
            var name = string.IsNullOrEmpty(culture.Name) ? normalized : culture.Name;
            result = new IntlLocale(name, culture, nu);
            return true;
        }
        catch (CultureNotFoundException)
        {
            // Lookup matcher fallback chain: strip subtags until an available
            // locale matches ("sr-Thai-RS" -> "sr-Thai" -> "sr").
            var candidate = normalized;
            while (!IsKnownFallbackLocale(candidate))
            {
                var cut = candidate.LastIndexOf('-');
                if (cut < 0)
                {
                    return false;
                }

                candidate = candidate[..cut];
            }

            result = new IntlLocale(candidate, CultureInfo.InvariantCulture, nu);
            return true;
        }
    }

    private static string NormalizeLocale(string locale)
    {
        var trimmed = locale.Trim().Replace('_', '-');
        var extension = trimmed.IndexOf("-u-", StringComparison.OrdinalIgnoreCase);
        if (extension >= 0)
        {
            trimmed = trimmed[..extension];
        }

        return trimmed;
    }

    private static string CanonicalLocaleName(string locale)
    {
        if (locale.Length == 0)
        {
            return string.Empty;
        }

        var parts = locale.Split('-', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] = i == 0
                ? parts[i].ToLowerInvariant()
                : parts[i].Length == 2
                    ? parts[i].ToUpperInvariant()
                    : parts[i];
        }
        return string.Join('-', parts);
    }

    private static bool IsKnownFallbackLocale(string locale) => locale is
        "en" or "en-US" or "en-GB" or "en-IN" or "en-AU" or "en-CA" or
        "de" or "de-DE" or "de-AT" or "de-CH" or
        "fr" or "fr-FR" or "es" or "es-ES" or "it" or "it-IT" or
        "ja" or "ja-JP" or "ko" or "ko-KR" or
        "zh" or "zh-CN" or "zh-TW" or "zh-HK" or "zh-MO" or
        "pt" or "pt-BR" or "pt-PT" or "nl" or "nl-NL" or
        "ar" or "ar-EG" or "ar-SA" or "th" or "th-TH" or "ru" or "ru-RU" or
        "tr" or "tr-TR" or "pl" or "pl-PL" or "sv" or "sv-SE" or "sr" or "sr-RS" or
        "fa" or "gv" or "sl";

    private static bool IsRegionSubtag(ReadOnlySpan<char> value)
        => value.Length == 2 && IsAsciiLetters(value) || value.Length == 3 && IsAsciiDigits(value);

    private static bool IsAsciiLetters(ReadOnlySpan<char> value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsAsciiDigits(ReadOnlySpan<char> value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c < '0' || c > '9')
            {
                return false;
            }
        }
        return true;
    }

    private static string? GetStringOption(JsRealm realm, JsObject? options, string name, params ReadOnlySpan<string> allowed)
    {
        if (options is null)
        {
            return null;
        }

        var value = AbstractOperations.Get(realm.ActiveVm, options, name);
        if (value.IsUndefined)
        {
            return null;
        }

        var text = AbstractOperations.ToStringJs(realm.ActiveVm, value);
        if (allowed.Length == 0)
        {
            return text;
        }

        for (var i = 0; i < allowed.Length; i++)
        {
            if (string.Equals(text, allowed[i], StringComparison.Ordinal))
            {
                return text;
            }
        }

        return null;
    }

    private static bool? GetBooleanOption(JsRealm realm, JsObject? options, string name)
    {
        if (options is null)
        {
            return null;
        }

        var value = AbstractOperations.Get(realm.ActiveVm, options, name);
        return value.IsUndefined ? null : JsValue.ToBoolean(value);
    }

    private static int GetNumberOption(JsRealm realm, JsObject? options, string name, int min, int max, int fallback)
    {
        if (options is null)
        {
            return fallback;
        }

        var value = AbstractOperations.Get(realm.ActiveVm, options, name);
        if (value.IsUndefined)
        {
            return fallback;
        }

        var number = AbstractOperations.ToNumber(realm, value);
        if (double.IsNaN(number))
        {
            return fallback;
        }

        var integer = (int)Math.Truncate(number);
        return Math.Clamp(integer, min, max);
    }

    private static long ToLength(JsRealm realm, JsValue value)
    {
        var prim = AbstractOperations.ToPrimitive(realm.ActiveVm, value, "number");
        if (prim.IsSymbol)
        {
            throw new JsThrow(realm.NewTypeError("Cannot convert a Symbol value to a number"));
        }

        var number = AbstractOperations.ToNumber(realm, prim);
        if (double.IsNaN(number) || number <= 0)
        {
            return 0;
        }

        if (number >= int.MaxValue)
        {
            return int.MaxValue;
        }

        return (long)Math.Truncate(number);
    }

    private static IntlCollatorObject RequireCollator(JsRealm realm, JsValue thisV)
    {
        if (thisV.IsObject && thisV.AsObject is IntlCollatorObject obj)
        {
            return obj;
        }

        throw new JsThrow(realm.NewTypeError("Intl.Collator method called on incompatible receiver"));
    }

    /// <summary>ECMA-402 §19.1.2 step 4 — the first requested locale's
    /// language subtag (after CanonicalizeLocaleList validation), or null.</summary>
    internal static string? FirstRequestedLanguage(JsRealm realm, JsValue locales)
    {
        var requested = ReadRequestedLocales(realm, locales);
        if (requested.Count == 0)
        {
            return null;
        }

        var tag = requested[0];
        var dash = tag.IndexOf('-');
        return dash >= 0 ? tag[..dash] : tag;
    }

    private static void DefineData(JsObject obj, string name, JsValue value)
        => obj.DefineOwnProperty(name, PropertyDescriptor.Data(value, writable: true, enumerable: false, configurable: true));

    private readonly record struct IntlLocale(string Name, CultureInfo Culture, string NumberingSystem = "latn");

    // Each CLDR decimal alphabet has ten digits of equal UTF-16 width.
    private static readonly FrozenDictionary<string, string> NumberingSystemDigits = new Dictionary<string, string>
    {
        ["adlm"] = "\uD83A\uDD50\uD83A\uDD51\uD83A\uDD52\uD83A\uDD53\uD83A\uDD54\uD83A\uDD55\uD83A\uDD56\uD83A\uDD57\uD83A\uDD58\uD83A\uDD59",
        ["ahom"] = "\uD805\uDF30\uD805\uDF31\uD805\uDF32\uD805\uDF33\uD805\uDF34\uD805\uDF35\uD805\uDF36\uD805\uDF37\uD805\uDF38\uD805\uDF39",
        ["arab"] = "\u0660\u0661\u0662\u0663\u0664\u0665\u0666\u0667\u0668\u0669",
        ["arabext"] = "\u06F0\u06F1\u06F2\u06F3\u06F4\u06F5\u06F6\u06F7\u06F8\u06F9",
        ["bali"] = "\u1B50\u1B51\u1B52\u1B53\u1B54\u1B55\u1B56\u1B57\u1B58\u1B59",
        ["beng"] = "\u09E6\u09E7\u09E8\u09E9\u09EA\u09EB\u09EC\u09ED\u09EE\u09EF",
        ["bhks"] = "\uD807\uDC50\uD807\uDC51\uD807\uDC52\uD807\uDC53\uD807\uDC54\uD807\uDC55\uD807\uDC56\uD807\uDC57\uD807\uDC58\uD807\uDC59",
        ["brah"] = "\uD804\uDC66\uD804\uDC67\uD804\uDC68\uD804\uDC69\uD804\uDC6A\uD804\uDC6B\uD804\uDC6C\uD804\uDC6D\uD804\uDC6E\uD804\uDC6F",
        ["cakm"] = "\uD804\uDD36\uD804\uDD37\uD804\uDD38\uD804\uDD39\uD804\uDD3A\uD804\uDD3B\uD804\uDD3C\uD804\uDD3D\uD804\uDD3E\uD804\uDD3F",
        ["cham"] = "\uAA50\uAA51\uAA52\uAA53\uAA54\uAA55\uAA56\uAA57\uAA58\uAA59",
        ["deva"] = "\u0966\u0967\u0968\u0969\u096A\u096B\u096C\u096D\u096E\u096F",
        ["diak"] = "\uD806\uDD50\uD806\uDD51\uD806\uDD52\uD806\uDD53\uD806\uDD54\uD806\uDD55\uD806\uDD56\uD806\uDD57\uD806\uDD58\uD806\uDD59",
        ["fullwide"] = "\uFF10\uFF11\uFF12\uFF13\uFF14\uFF15\uFF16\uFF17\uFF18\uFF19",
        ["gara"] = "\uD803\uDD40\uD803\uDD41\uD803\uDD42\uD803\uDD43\uD803\uDD44\uD803\uDD45\uD803\uDD46\uD803\uDD47\uD803\uDD48\uD803\uDD49",
        ["gong"] = "\uD807\uDDA0\uD807\uDDA1\uD807\uDDA2\uD807\uDDA3\uD807\uDDA4\uD807\uDDA5\uD807\uDDA6\uD807\uDDA7\uD807\uDDA8\uD807\uDDA9",
        ["gonm"] = "\uD807\uDD50\uD807\uDD51\uD807\uDD52\uD807\uDD53\uD807\uDD54\uD807\uDD55\uD807\uDD56\uD807\uDD57\uD807\uDD58\uD807\uDD59",
        ["gujr"] = "\u0AE6\u0AE7\u0AE8\u0AE9\u0AEA\u0AEB\u0AEC\u0AED\u0AEE\u0AEF",
        ["gukh"] = "\uD818\uDD30\uD818\uDD31\uD818\uDD32\uD818\uDD33\uD818\uDD34\uD818\uDD35\uD818\uDD36\uD818\uDD37\uD818\uDD38\uD818\uDD39",
        ["guru"] = "\u0A66\u0A67\u0A68\u0A69\u0A6A\u0A6B\u0A6C\u0A6D\u0A6E\u0A6F",
        ["hanidec"] = "\u3007\u4E00\u4E8C\u4E09\u56DB\u4E94\u516D\u4E03\u516B\u4E5D",
        ["hmng"] = "\uD81A\uDF50\uD81A\uDF51\uD81A\uDF52\uD81A\uDF53\uD81A\uDF54\uD81A\uDF55\uD81A\uDF56\uD81A\uDF57\uD81A\uDF58\uD81A\uDF59",
        ["hmnp"] = "\uD838\uDD40\uD838\uDD41\uD838\uDD42\uD838\uDD43\uD838\uDD44\uD838\uDD45\uD838\uDD46\uD838\uDD47\uD838\uDD48\uD838\uDD49",
        ["java"] = "\uA9D0\uA9D1\uA9D2\uA9D3\uA9D4\uA9D5\uA9D6\uA9D7\uA9D8\uA9D9",
        ["kali"] = "\uA900\uA901\uA902\uA903\uA904\uA905\uA906\uA907\uA908\uA909",
        ["kawi"] = "\uD807\uDF50\uD807\uDF51\uD807\uDF52\uD807\uDF53\uD807\uDF54\uD807\uDF55\uD807\uDF56\uD807\uDF57\uD807\uDF58\uD807\uDF59",
        ["khmr"] = "\u17E0\u17E1\u17E2\u17E3\u17E4\u17E5\u17E6\u17E7\u17E8\u17E9",
        ["knda"] = "\u0CE6\u0CE7\u0CE8\u0CE9\u0CEA\u0CEB\u0CEC\u0CED\u0CEE\u0CEF",
        ["krai"] = "\uD81B\uDD70\uD81B\uDD71\uD81B\uDD72\uD81B\uDD73\uD81B\uDD74\uD81B\uDD75\uD81B\uDD76\uD81B\uDD77\uD81B\uDD78\uD81B\uDD79",
        ["lana"] = "\u1A80\u1A81\u1A82\u1A83\u1A84\u1A85\u1A86\u1A87\u1A88\u1A89",
        ["lanatham"] = "\u1A90\u1A91\u1A92\u1A93\u1A94\u1A95\u1A96\u1A97\u1A98\u1A99",
        ["laoo"] = "\u0ED0\u0ED1\u0ED2\u0ED3\u0ED4\u0ED5\u0ED6\u0ED7\u0ED8\u0ED9",
        ["latn"] = "\u0030\u0031\u0032\u0033\u0034\u0035\u0036\u0037\u0038\u0039",
        ["lepc"] = "\u1C40\u1C41\u1C42\u1C43\u1C44\u1C45\u1C46\u1C47\u1C48\u1C49",
        ["limb"] = "\u1946\u1947\u1948\u1949\u194A\u194B\u194C\u194D\u194E\u194F",
        ["mathbold"] = "\uD835\uDFCE\uD835\uDFCF\uD835\uDFD0\uD835\uDFD1\uD835\uDFD2\uD835\uDFD3\uD835\uDFD4\uD835\uDFD5\uD835\uDFD6\uD835\uDFD7",
        ["mathdbl"] = "\uD835\uDFD8\uD835\uDFD9\uD835\uDFDA\uD835\uDFDB\uD835\uDFDC\uD835\uDFDD\uD835\uDFDE\uD835\uDFDF\uD835\uDFE0\uD835\uDFE1",
        ["mathmono"] = "\uD835\uDFF6\uD835\uDFF7\uD835\uDFF8\uD835\uDFF9\uD835\uDFFA\uD835\uDFFB\uD835\uDFFC\uD835\uDFFD\uD835\uDFFE\uD835\uDFFF",
        ["mathsanb"] = "\uD835\uDFEC\uD835\uDFED\uD835\uDFEE\uD835\uDFEF\uD835\uDFF0\uD835\uDFF1\uD835\uDFF2\uD835\uDFF3\uD835\uDFF4\uD835\uDFF5",
        ["mathsans"] = "\uD835\uDFE2\uD835\uDFE3\uD835\uDFE4\uD835\uDFE5\uD835\uDFE6\uD835\uDFE7\uD835\uDFE8\uD835\uDFE9\uD835\uDFEA\uD835\uDFEB",
        ["mlym"] = "\u0D66\u0D67\u0D68\u0D69\u0D6A\u0D6B\u0D6C\u0D6D\u0D6E\u0D6F",
        ["modi"] = "\uD805\uDE50\uD805\uDE51\uD805\uDE52\uD805\uDE53\uD805\uDE54\uD805\uDE55\uD805\uDE56\uD805\uDE57\uD805\uDE58\uD805\uDE59",
        ["mong"] = "\u1810\u1811\u1812\u1813\u1814\u1815\u1816\u1817\u1818\u1819",
        ["mroo"] = "\uD81A\uDE60\uD81A\uDE61\uD81A\uDE62\uD81A\uDE63\uD81A\uDE64\uD81A\uDE65\uD81A\uDE66\uD81A\uDE67\uD81A\uDE68\uD81A\uDE69",
        ["mtei"] = "\uABF0\uABF1\uABF2\uABF3\uABF4\uABF5\uABF6\uABF7\uABF8\uABF9",
        ["mymr"] = "\u1040\u1041\u1042\u1043\u1044\u1045\u1046\u1047\u1048\u1049",
        ["mymrepka"] = "\uD805\uDEDA\uD805\uDEDB\uD805\uDEDC\uD805\uDEDD\uD805\uDEDE\uD805\uDEDF\uD805\uDEE0\uD805\uDEE1\uD805\uDEE2\uD805\uDEE3",
        ["mymrpao"] = "\uD805\uDED0\uD805\uDED1\uD805\uDED2\uD805\uDED3\uD805\uDED4\uD805\uDED5\uD805\uDED6\uD805\uDED7\uD805\uDED8\uD805\uDED9",
        ["mymrshan"] = "\u1090\u1091\u1092\u1093\u1094\u1095\u1096\u1097\u1098\u1099",
        ["mymrtlng"] = "\uA9F0\uA9F1\uA9F2\uA9F3\uA9F4\uA9F5\uA9F6\uA9F7\uA9F8\uA9F9",
        ["nagm"] = "\uD839\uDCF0\uD839\uDCF1\uD839\uDCF2\uD839\uDCF3\uD839\uDCF4\uD839\uDCF5\uD839\uDCF6\uD839\uDCF7\uD839\uDCF8\uD839\uDCF9",
        ["newa"] = "\uD805\uDC50\uD805\uDC51\uD805\uDC52\uD805\uDC53\uD805\uDC54\uD805\uDC55\uD805\uDC56\uD805\uDC57\uD805\uDC58\uD805\uDC59",
        ["nkoo"] = "\u07C0\u07C1\u07C2\u07C3\u07C4\u07C5\u07C6\u07C7\u07C8\u07C9",
        ["olck"] = "\u1C50\u1C51\u1C52\u1C53\u1C54\u1C55\u1C56\u1C57\u1C58\u1C59",
        ["onao"] = "\uD839\uDDF1\uD839\uDDF2\uD839\uDDF3\uD839\uDDF4\uD839\uDDF5\uD839\uDDF6\uD839\uDDF7\uD839\uDDF8\uD839\uDDF9\uD839\uDDFA",
        ["orya"] = "\u0B66\u0B67\u0B68\u0B69\u0B6A\u0B6B\u0B6C\u0B6D\u0B6E\u0B6F",
        ["osma"] = "\uD801\uDCA0\uD801\uDCA1\uD801\uDCA2\uD801\uDCA3\uD801\uDCA4\uD801\uDCA5\uD801\uDCA6\uD801\uDCA7\uD801\uDCA8\uD801\uDCA9",
        ["outlined"] = "\uD833\uDCF0\uD833\uDCF1\uD833\uDCF2\uD833\uDCF3\uD833\uDCF4\uD833\uDCF5\uD833\uDCF6\uD833\uDCF7\uD833\uDCF8\uD833\uDCF9",
        ["rohg"] = "\uD803\uDD30\uD803\uDD31\uD803\uDD32\uD803\uDD33\uD803\uDD34\uD803\uDD35\uD803\uDD36\uD803\uDD37\uD803\uDD38\uD803\uDD39",
        ["saur"] = "\uA8D0\uA8D1\uA8D2\uA8D3\uA8D4\uA8D5\uA8D6\uA8D7\uA8D8\uA8D9",
        ["segment"] = "\uD83E\uDFF0\uD83E\uDFF1\uD83E\uDFF2\uD83E\uDFF3\uD83E\uDFF4\uD83E\uDFF5\uD83E\uDFF6\uD83E\uDFF7\uD83E\uDFF8\uD83E\uDFF9",
        ["shrd"] = "\uD804\uDDD0\uD804\uDDD1\uD804\uDDD2\uD804\uDDD3\uD804\uDDD4\uD804\uDDD5\uD804\uDDD6\uD804\uDDD7\uD804\uDDD8\uD804\uDDD9",
        ["sind"] = "\uD804\uDEF0\uD804\uDEF1\uD804\uDEF2\uD804\uDEF3\uD804\uDEF4\uD804\uDEF5\uD804\uDEF6\uD804\uDEF7\uD804\uDEF8\uD804\uDEF9",
        ["sinh"] = "\u0DE6\u0DE7\u0DE8\u0DE9\u0DEA\u0DEB\u0DEC\u0DED\u0DEE\u0DEF",
        ["sora"] = "\uD804\uDCF0\uD804\uDCF1\uD804\uDCF2\uD804\uDCF3\uD804\uDCF4\uD804\uDCF5\uD804\uDCF6\uD804\uDCF7\uD804\uDCF8\uD804\uDCF9",
        ["sund"] = "\u1BB0\u1BB1\u1BB2\u1BB3\u1BB4\u1BB5\u1BB6\u1BB7\u1BB8\u1BB9",
        ["sunu"] = "\uD806\uDFF0\uD806\uDFF1\uD806\uDFF2\uD806\uDFF3\uD806\uDFF4\uD806\uDFF5\uD806\uDFF6\uD806\uDFF7\uD806\uDFF8\uD806\uDFF9",
        ["takr"] = "\uD805\uDEC0\uD805\uDEC1\uD805\uDEC2\uD805\uDEC3\uD805\uDEC4\uD805\uDEC5\uD805\uDEC6\uD805\uDEC7\uD805\uDEC8\uD805\uDEC9",
        ["talu"] = "\u19D0\u19D1\u19D2\u19D3\u19D4\u19D5\u19D6\u19D7\u19D8\u19D9",
        ["tamldec"] = "\u0BE6\u0BE7\u0BE8\u0BE9\u0BEA\u0BEB\u0BEC\u0BED\u0BEE\u0BEF",
        ["telu"] = "\u0C66\u0C67\u0C68\u0C69\u0C6A\u0C6B\u0C6C\u0C6D\u0C6E\u0C6F",
        ["thai"] = "\u0E50\u0E51\u0E52\u0E53\u0E54\u0E55\u0E56\u0E57\u0E58\u0E59",
        ["tibt"] = "\u0F20\u0F21\u0F22\u0F23\u0F24\u0F25\u0F26\u0F27\u0F28\u0F29",
        ["tirh"] = "\uD805\uDCD0\uD805\uDCD1\uD805\uDCD2\uD805\uDCD3\uD805\uDCD4\uD805\uDCD5\uD805\uDCD6\uD805\uDCD7\uD805\uDCD8\uD805\uDCD9",
        ["tnsa"] = "\uD81A\uDEC0\uD81A\uDEC1\uD81A\uDEC2\uD81A\uDEC3\uD81A\uDEC4\uD81A\uDEC5\uD81A\uDEC6\uD81A\uDEC7\uD81A\uDEC8\uD81A\uDEC9",
        ["tols"] = "\uD807\uDDE0\uD807\uDDE1\uD807\uDDE2\uD807\uDDE3\uD807\uDDE4\uD807\uDDE5\uD807\uDDE6\uD807\uDDE7\uD807\uDDE8\uD807\uDDE9",
        ["vaii"] = "\uA620\uA621\uA622\uA623\uA624\uA625\uA626\uA627\uA628\uA629",
        ["wara"] = "\uD806\uDCE0\uD806\uDCE1\uD806\uDCE2\uD806\uDCE3\uD806\uDCE4\uD806\uDCE5\uD806\uDCE6\uD806\uDCE7\uD806\uDCE8\uD806\uDCE9",
        ["wcho"] = "\uD838\uDEF0\uD838\uDEF1\uD838\uDEF2\uD838\uDEF3\uD838\uDEF4\uD838\uDEF5\uD838\uDEF6\uD838\uDEF7\uD838\uDEF8\uD838\uDEF9",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static string MapDigits(string text, string numberingSystem)
    {
        if (numberingSystem == "latn" || !NumberingSystemDigits.TryGetValue(numberingSystem, out var digits)
            || !text.AsSpan().ContainsAnyInRange('0', '9'))
        {
            return text;
        }

        return string.Create(MappedLength(text, digits), (text, digits),
            static (target, state) => WriteDigits(target, state.text, state.digits));
    }

    private static int MappedLength(string text, string digits)
    {
        int length = text.Length;
        if (digits.Length == 20)
        {
            foreach (char c in text)
            {
                if (char.IsAsciiDigit(c))
                {
                    length = checked(length + 1);
                }
            }
        }

        return length;
    }

    private static int WriteDigits(Span<char> target, ReadOnlySpan<char> text, string? digits)
    {
        if (digits is null)
        {
            text.CopyTo(target);
            return text.Length;
        }

        int pos = 0;
        foreach (var c in text)
        {
            if (!char.IsAsciiDigit(c))
            {
                target[pos++] = c;
            }
            else if (digits.Length == 10)
            {
                target[pos++] = digits[c - '0'];
            }
            else
            {
                var index = 2 * (c - '0');
                target[pos++] = digits[index];
                target[pos++] = digits[index + 1];
            }
        }

        return pos;
    }

    private sealed record IntlCollatorState(
        string LocaleName,
        string DataLanguage,
        string Usage,
        string Sensitivity,
        bool IgnorePunctuation,
        string Collation,
        bool Numeric,
        string CaseFirst);

    private sealed class IntlCollatorObject(JsObject prototype, IntlCollatorState state) : JsObject(prototype)
    {
        public JsObject? BoundCompare;
        public IntlCollatorState State { get; } = state;

        public int Compare(JsValue[] args)
        {
            var left = args.Length > 0 ? JsValue.ToStringValue(args[0]) : "undefined";
            var right = args.Length > 1 ? JsValue.ToStringValue(args[1]) : "undefined";
            return CollatorCompareStrings(State, left, right);
        }

        public JsValue ResolvedOptions(JsRealm realm)
        {
            var obj = realm.NewOrdinaryObject();
            obj.Set("locale", JsValue.String(State.LocaleName));
            obj.Set("usage", JsValue.String(State.Usage));
            obj.Set("sensitivity", JsValue.String(State.Sensitivity));
            obj.Set("ignorePunctuation", JsValue.Boolean(State.IgnorePunctuation));
            obj.Set("collation", JsValue.String(State.Collation));
            obj.Set("numeric", JsValue.Boolean(State.Numeric));
            obj.Set("caseFirst", JsValue.String(State.CaseFirst));
            return JsValue.Object(obj);
        }
    }

    /// <summary>String.prototype.localeCompare (ECMA-402 §19.1.1) — compares
    /// through a Collator built from the call's locales/options.</summary>
    internal static int CompareForLocaleCompare(JsRealm realm, string x, string y, JsValue[] args)
    {
        var ctorArgs = new JsValue[2];
        ctorArgs[0] = args.Length > 1 ? args[1] : JsValue.Undefined;
        ctorArgs[1] = args.Length > 2 ? args[2] : JsValue.Undefined;
        var state = CreateCollatorState(realm, ctorArgs);
        return CollatorCompareStrings(state, x, y);
    }

    private static bool IsCombiningMark(char c)
    {
        var cat = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c);
        return cat is System.Globalization.UnicodeCategory.NonSpacingMark
            or System.Globalization.UnicodeCategory.SpacingCombiningMark
            or System.Globalization.UnicodeCategory.EnclosingMark;
    }

    private static int CollatorCompareStrings(IntlCollatorState st, string a, string b)
    {
        if (st.IgnorePunctuation)
        {
            a = StripIgnorable(a);
            b = StripIgnorable(b);
        }

        if (st.DataLanguage == "de" && (st.Usage == "search" || st.Collation == "phonebk"))
        {
            a = ExpandGermanSearch(a);
            b = ExpandGermanSearch(b);
        }

        var da = StringNormalization.Normalize(a, compatibility: false, compose: false);
        var db = StringNormalization.Normalize(b, compatibility: false, compose: false);

        var pa = CollatorLevelKey(da, stripMarks: true, lower: true);
        var pb = CollatorLevelKey(db, stripMarks: true, lower: true);
        var r = st.Numeric ? CompareNumericAware(pa, pb) : string.CompareOrdinal(pa, pb);
        if (r != 0)
        {
            return Math.Sign(r);
        }

        if (st.Sensitivity is "accent" or "variant")
        {
            r = string.CompareOrdinal(
                CollatorLevelKey(da, stripMarks: false, lower: true),
                CollatorLevelKey(db, stripMarks: false, lower: true));
            if (r != 0)
            {
                return Math.Sign(r);
            }
        }

        if (st.Sensitivity is "case" or "variant")
        {
            var ca = CollatorLevelKey(da, stripMarks: true, lower: false);
            var cb = CollatorLevelKey(db, stripMarks: true, lower: false);
            var upperFirst = st.CaseFirst == "upper";
            var len = Math.Min(ca.Length, cb.Length);
            for (var i = 0; i < len; i++)
            {
                if (ca[i] == cb[i])
                {
                    continue;
                }

                var ua = char.IsUpper(ca[i]);
                var ub = char.IsUpper(cb[i]);
                if (ua != ub)
                {
                    var rankA = ua == upperFirst ? 0 : 1;
                    var rankB = ub == upperFirst ? 0 : 1;
                    return rankA < rankB ? -1 : 1;
                }

                return ca[i] < cb[i] ? -1 : 1;
            }

            if (ca.Length != cb.Length)
            {
                return ca.Length < cb.Length ? -1 : 1;
            }
        }

        return 0;
    }

    private static string StripIgnorable(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (!char.IsSurrogate(s[i]) && (char.IsPunctuation(s[i]) || char.IsWhiteSpace(s[i])))
            {
                continue;
            }

            sb.Append(s[i]);
        }

        return sb.ToString();
    }

    private static string ExpandGermanSearch(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length + 4);
        for (var i = 0; i < s.Length; i++)
        {
            switch (s[i])
            {
                case 'ä': sb.Append("ae"); break;
                case 'ö': sb.Append("oe"); break;
                case 'ü': sb.Append("ue"); break;
                case 'Ä': sb.Append("AE"); break;
                case 'Ö': sb.Append("OE"); break;
                case 'Ü': sb.Append("UE"); break;
                case 'ß': sb.Append("ss"); break;
                default: sb.Append(s[i]); break;
            }
        }

        return sb.ToString();
    }

    private static string CollatorLevelKey(string nfd, bool stripMarks, bool lower)
    {
        var sb = new System.Text.StringBuilder(nfd.Length);
        for (var i = 0; i < nfd.Length; i++)
        {
            var c = nfd[i];
            if (stripMarks && !char.IsSurrogate(c) && IsCombiningMark(c))
            {
                continue;
            }

            sb.Append(lower ? char.ToLowerInvariant(c) : c);
        }

        return sb.ToString();
    }

    private static int CompareNumericAware(string a, string b)
    {
        var i = 0;
        var j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[j]))
            {
                var si = i;
                var sj = j;
                while (i < a.Length && char.IsAsciiDigit(a[i]))
                {
                    i++;
                }

                while (j < b.Length && char.IsAsciiDigit(b[j]))
                {
                    j++;
                }

                var ra = a.AsSpan(si, i - si).TrimStart('0');
                var rb = b.AsSpan(sj, j - sj).TrimStart('0');
                if (ra.Length != rb.Length)
                {
                    return ra.Length < rb.Length ? -1 : 1;
                }

                var cmp = ra.CompareTo(rb, StringComparison.Ordinal);
                if (cmp != 0)
                {
                    return Math.Sign(cmp);
                }

                continue;
            }

            if (a[i] != b[j])
            {
                return a[i] < b[j] ? -1 : 1;
            }

            i++;
            j++;
        }

        return (a.Length - i).CompareTo(b.Length - j);
    }
}
