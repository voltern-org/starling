using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Starling.Common.Text;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>
/// §25.5 JSON intrinsic: <c>JSON.parse</c> (with the reviver's source-text
/// context), <c>JSON.stringify</c>, <c>JSON.rawJSON</c> and
/// <c>JSON.isRawJSON</c>.
/// </summary>
/// <remarks>
/// The parser is a recursive descent parser over the input string.
/// <c>System.Text.Json</c> is not used because its grammar differs from
/// ECMAScript JSON in edge cases such as number tokens.
/// </remarks>
public static class JsonObj
{
    /// <summary>An object with the [[IsRawJSON]] internal slot, made by
    /// <c>JSON.rawJSON</c>. <c>JSON.stringify</c> emits its text as is.</summary>
    private sealed class JsRawJson : JsObject
    {
        public JsRawJson() : base(null) { }
    }

    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);

        var json = realm.NewOrdinaryObject();

        // §25.5.2 JSON.parse (text, reviver).
        IntrinsicHelpers.DefineMethod(realm, json, "parse", 2, (thisValue, args) =>
        {
            var text = AbstractOperations.ToStringJs(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
            var reviver = args.Length > 1 ? args[1] : JsValue.Undefined;
            var parser = new JsonParser(text, realm);
            if (!AbstractOperations.IsCallable(reviver))
            {
                return parser.Parse();
            }

            var record = parser.ParseWithRecord();
            var root = realm.NewOrdinaryObject();
            root.DefineOwnProperty("",
                PropertyDescriptor.Data(record.Value, writable: true, enumerable: true, configurable: true));
            return InternalizeJsonProperty(realm, root, "", reviver, record);
        });

        // §25.5.4 JSON.stringify (value, replacer, space).
        IntrinsicHelpers.DefineMethod(realm, json, "stringify", 3, (thisValue, args) =>
        {
            var value = args.Length > 0 ? args[0] : JsValue.Undefined;
            var replacer = args.Length > 1 ? args[1] : JsValue.Undefined;
            var space = args.Length > 2 ? args[2] : JsValue.Undefined;
            return Stringify(realm, value, replacer, space);
        });

        // §25.5.3 JSON.rawJSON (text): a frozen null-prototype object whose text
        // JSON.stringify emits verbatim. Only primitive JSON values qualify.
        IntrinsicHelpers.DefineMethod(realm, json, "rawJSON", 1, (thisValue, args) =>
        {
            var text = AbstractOperations.ToStringJs(realm, args.Length > 0 ? args[0] : JsValue.Undefined);
            if (text.Length == 0 || IsJsonWhitespace(text[0]) || IsJsonWhitespace(text[^1]))
            {
                throw new JsThrow(realm.NewSyntaxError("Invalid value for JSON.rawJSON"));
            }

            if (text[0] is '{' or '[')
            {
                throw new JsThrow(realm.NewSyntaxError("JSON.rawJSON cannot create an object or array"));
            }

            new JsonParser(text, realm).Parse();
            var raw = new JsRawJson();
            raw.DefineOwnProperty("rawJSON",
                PropertyDescriptor.Data(JsValue.String(text), writable: false, enumerable: true, configurable: false));
            raw.PreventExtensions();
            return JsValue.Object(raw);
        });

        IntrinsicHelpers.DefineMethod(realm, json, "isRawJSON", 1, (thisValue, args)
            => JsValue.Boolean(args.Length > 0 && args[0].IsObject && args[0].AsObject is JsRawJson));

        // §25.5.5 JSON[%Symbol.toStringTag%] = "JSON".
        json.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("JSON"), writable: false, enumerable: false, configurable: true));

        realm.GlobalObject.DefineOwnProperty("JSON",
            PropertyDescriptor.Data(JsValue.Object(json),
                writable: true, enumerable: false, configurable: true));
    }

    private static bool IsJsonWhitespace(char c) => c is ' ' or '\t' or '\n' or '\r';

    // Parse, the reviver walk, and stringify recurse once per nesting level.
    // Each level probes the native stack so that deep input raises a RangeError
    // that script can catch; a stack overflow would end the host process.
    private static void EnsureStackForNesting(JsRealm realm)
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new JsThrow(realm.NewRangeError("Maximum call stack size exceeded"));
        }
    }

    private static long LengthOfArrayLike(JsRealm realm, JsObject obj)
        => AbstractOperations.ToLength(realm, AbstractOperations.Get(realm.ActiveVm, obj, "length"));

    private static string IndexKey(long i) => i.ToString(CultureInfo.InvariantCulture);

    // ===========================================================
    // Reviver — §25.5.2.4 InternalizeJSONProperty with its JSON Parse Record
    // ===========================================================

    /// <summary>JSON Parse Record: the value one parse node produced.</summary>
    private abstract record ParseRecord(JsValue Value);

    private sealed record PrimitiveRecord(JsValue Value, string Source) : ParseRecord(Value);

    private sealed record ArrayRecord(JsValue Value, List<ParseRecord> Elements) : ParseRecord(Value);

    private sealed record ObjectRecord(JsValue Value, Dictionary<string, ParseRecord> Entries) : ParseRecord(Value);

    private static JsValue InternalizeJsonProperty(JsRealm realm, JsObject holder, string name, JsValue reviver,
        ParseRecord? record)
    {
        EnsureStackForNesting(realm);
        var vm = realm.ActiveVm;
        var val = AbstractOperations.Get(vm, holder, name);
        var context = realm.NewOrdinaryObject();
        List<ParseRecord>? elementRecords = null;
        Dictionary<string, ParseRecord>? entryRecords = null;
        // A record applies only while the value is still the one the parser
        // produced; a reviver that replaced it loses the source text.
        if (record is not null && AbstractOperations.SameValue(record.Value, val))
        {
            switch (record)
            {
                case PrimitiveRecord primitive:
                    context.DefineOwnProperty("source",
                        PropertyDescriptor.Data(JsValue.String(primitive.Source), writable: true, enumerable: true, configurable: true));
                    break;
                case ArrayRecord array:
                    elementRecords = array.Elements;
                    break;
                case ObjectRecord obj:
                    entryRecords = obj.Entries;
                    break;
                default:
                    throw new UnreachableException($"Unknown parse record {record.GetType().Name}.");
            }
        }

        if (val.IsObject)
        {
            var obj = val.AsObject;
            if (JsArray.IsArray(val, realm))
            {
                var len = LengthOfArrayLike(realm, obj);
                for (long i = 0; i < len; i++)
                {
                    var elementRecord = elementRecords is not null && i < elementRecords.Count ? elementRecords[(int)i] : null;
                    ReviveMember(realm, obj, IndexKey(i), reviver, elementRecord);
                }
            }
            else
            {
                foreach (var key in obj.EnumerableKeys().ToArray())
                {
                    ParseRecord? entryRecord = null;
                    entryRecords?.TryGetValue(key, out entryRecord);
                    ReviveMember(realm, obj, key, reviver, entryRecord);
                }
            }
        }

        return AbstractOperations.Call(vm, reviver, JsValue.Object(holder),
            new[] { JsValue.String(name), val, JsValue.Object(context) });
    }

    private static void ReviveMember(JsRealm realm, JsObject obj, string key, JsValue reviver, ParseRecord? record)
    {
        var newElement = InternalizeJsonProperty(realm, obj, key, reviver, record);
        // Both results are ignored by the spec: [[Delete]] and
        // CreateDataProperty may return false without throwing.
        if (newElement.IsUndefined)
        {
            obj.Delete(key);
        }
        else
        {
            obj.DefineOwnProperty(key,
                PropertyDescriptor.Data(newElement, writable: true, enumerable: true, configurable: true));
        }
    }

    /// <summary>%JSON.parse% without a reviver, independent of the global
    /// <c>JSON</c> binding. Throws a SyntaxError for invalid text.</summary>
    public static JsValue ParseText(JsRealm realm, string text) => new JsonParser(text, realm).Parse();

    /// <summary>%JSON.stringify%: the JSON text, or undefined when the value
    /// has no JSON form. Throws <see cref="JsThrow"/> as the script function does.</summary>
    public static JsValue Stringify(JsRealm realm, JsValue value, JsValue replacer, JsValue space)
    {
        ArgumentNullException.ThrowIfNull(realm);
        var state = StringifyState.Create(realm, replacer, space);
        var wrapper = realm.NewOrdinaryObject();
        wrapper.DefineOwnProperty("",
            PropertyDescriptor.Data(value, writable: true, enumerable: true, configurable: true));
        var sb = new StringBuilder();
        if (!state.SerializeProperty("", wrapper, sb))
        {
            return JsValue.Undefined;
        }

        state.CheckLength(sb);
        return JsValue.String(sb.ToString());
    }

    // ===========================================================
    // Parser — RFC 8259 with the ECMAScript additions on numbers
    // ===========================================================

    private sealed class JsonParser
    {
        /// <summary>Chars that end the plain run of a string token.</summary>
        private static readonly SearchValues<char> StringStops = SearchValues.Create(
            "\"\\\u0000\u0001\u0002\u0003\u0004\u0005\u0006\u0007\u0008\u0009\u000A\u000B\u000C\u000D\u000E\u000F" +
            "\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001A\u001B\u001C\u001D\u001E\u001F");

        // Keys and short values repeat across the records of a document, so
        // each distinct short text is allocated once per parse.
        private const int MaxCachedStringLength = 32;
        private const int MaxCachedStrings = 4096;

        // An object takes its final shape at once when it has at most this
        // many members; the duplicate-key check below is quadratic in it.
        private const int MaxBulkMembers = 32;

        private readonly string _src;
        private readonly JsRealm _realm;
        private bool _withRecords;
        private int _pos;

        // Members of the containers still open, innermost last. A container
        // builds from its own range when it closes.
        private string[] _keys = new string[64];
        private JsValue[] _values = new JsValue[64];
        private int _top;

        private Dictionary<string, string>? _strings;
        private Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _stringLookup;
        private StringBuilder? _escaped;

        public JsonParser(string src, JsRealm realm)
        {
            _src = src;
            _realm = realm;
        }

        public JsValue Parse() => ParseDocument(out _);

        /// <summary>Parses and also returns the parse record that the
        /// reviver walk reads source text from.</summary>
        public ParseRecord ParseWithRecord()
        {
            _withRecords = true;
            ParseDocument(out var record);
            return Recorded(record);
        }

        private static ParseRecord Recorded(ParseRecord? record)
            => record ?? throw new UnreachableException("Parse records are on, but a value produced none.");

        // record is null exactly when records are off.
        private JsValue ParseDocument(out ParseRecord? record)
        {
            SkipWhitespace();
            var value = ParseValue(out record);
            SkipWhitespace();
            if (_pos != _src.Length)
            {
                throw Syntax("Unexpected token after JSON value");
            }

            return value;
        }

        private JsValue ParseValue(out ParseRecord? record)
        {
            SkipWhitespace();
            if (_pos >= _src.Length)
            {
                throw Syntax("Unexpected end of JSON input");
            }

            var start = _pos;
            JsValue value;
            switch (_src[_pos])
            {
                case '{':
                    return ParseObject(out record);
                case '[':
                    return ParseArray(out record);
                case '"':
                    value = JsValue.String(ParseString());
                    break;
                case 't':
                    value = Literal("true", JsValue.True);
                    break;
                case 'f':
                    value = Literal("false", JsValue.False);
                    break;
                case 'n':
                    value = Literal("null", JsValue.Null);
                    break;
                default:
                    value = ParseNumberValue();
                    break;
            }

            record = _withRecords ? new PrimitiveRecord(value, _src[start.._pos]) : null;
            return value;
        }

        private JsValue Literal(string lit, JsValue value)
        {
            if (string.CompareOrdinal(_src, _pos, lit, 0, lit.Length) != 0)
            {
                throw Syntax($"Unexpected token at position {_pos}");
            }

            _pos += lit.Length;
            return value;
        }

        private bool IsDigitAt(int i) => i < _src.Length && char.IsAsciiDigit(_src[i]);

        private JsValue ParseNumberValue()
        {
            var start = _pos;
            if (_pos < _src.Length && _src[_pos] == '-')
            {
                _pos++;
            }

            // int part: 0 OR [1-9][0-9]*
            if (!IsDigitAt(_pos))
            {
                throw Syntax(_pos < _src.Length ? $"Unexpected token '{_src[_pos]}'" : "Expected number");
            }

            if (_src[_pos] == '0')
            {
                _pos++;
            }
            else
            {
                while (IsDigitAt(_pos))
                {
                    _pos++;
                }
            }

            if (_pos < _src.Length && _src[_pos] == '.')
            {
                _pos++;
                if (!IsDigitAt(_pos))
                {
                    throw Syntax("Expected digit after decimal point");
                }

                while (IsDigitAt(_pos))
                {
                    _pos++;
                }
            }

            if (_pos < _src.Length && (_src[_pos] == 'e' || _src[_pos] == 'E'))
            {
                _pos++;
                if (_pos < _src.Length && (_src[_pos] == '+' || _src[_pos] == '-'))
                {
                    _pos++;
                }

                if (!IsDigitAt(_pos))
                {
                    throw Syntax("Expected digit in exponent");
                }

                while (IsDigitAt(_pos))
                {
                    _pos++;
                }
            }

            var lex = _src.AsSpan(start, _pos - start);
            return JsValue.Number(NumberConversion.TryParseDecimalFast(lex, out var fast)
                ? fast
                : double.Parse(lex, NumberStyles.Float, CultureInfo.InvariantCulture));
        }

        private string ParseString()
        {
            _pos++; // '"'
            var rest = _src.AsSpan(_pos);
            var stop = rest.IndexOfAny(StringStops);
            if (stop >= 0 && rest[stop] == '"')
            {
                _pos += stop + 1;
                return CachedString(rest[..stop]);
            }

            var sb = _escaped ??= new StringBuilder();
            sb.Clear();
            if (stop > 0)
            {
                sb.Append(rest[..stop]);
                _pos += stop;
            }

            while (_pos < _src.Length)
            {
                var c = _src[_pos++];
                if (c == '"')
                {
                    return sb.ToString();
                }

                if (c < 0x20)
                {
                    throw Syntax("Unescaped control character in string");
                }

                if (c != '\\')
                {
                    // Copy the plain run up to the next quote, escape or control char.
                    var run = _src.AsSpan(_pos - 1);
                    var end = run[1..].IndexOfAny(StringStops);
                    var take = end < 0 ? run.Length : end + 1;
                    sb.Append(run[..take]);
                    _pos += take - 1;
                    continue;
                }

                if (_pos >= _src.Length)
                {
                    throw Syntax("Unterminated escape in string");
                }

                var esc = _src[_pos++];
                switch (esc)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        var u = 0;
                        for (var i = 0; i < 4; i++, _pos++)
                        {
                            if (_pos >= _src.Length || !char.IsAsciiHexDigit(_src[_pos]))
                            {
                                throw Syntax("Invalid \\u escape");
                            }

                            var h = _src[_pos];
                            u = (u << 4) | (char.IsAsciiDigit(h) ? h - '0' : (h | 0x20) - 'a' + 10);
                        }

                        sb.Append((char)u);
                        break;
                    default:
                        throw Syntax($"Invalid escape '\\{esc}'");
                }
            }

            throw Syntax("Unterminated string");
        }

        private string CachedString(ReadOnlySpan<char> text)
        {
            if (text.IsEmpty)
            {
                return string.Empty;
            }

            if (text.Length > MaxCachedStringLength)
            {
                return new string(text);
            }

            if (_strings is null)
            {
                _strings = new Dictionary<string, string>(StringComparer.Ordinal);
                _stringLookup = _strings.GetAlternateLookup<ReadOnlySpan<char>>();
            }

            if (_stringLookup.TryGetValue(text, out var cached))
            {
                return cached;
            }

            var s = new string(text);
            if (_strings.Count < MaxCachedStrings)
            {
                _strings.Add(s, s);
            }

            return s;
        }

        private void PushMember(string? key, JsValue value)
        {
            if (_top == _values.Length)
            {
                Array.Resize(ref _values, _top * 2);
                Array.Resize(ref _keys, _top * 2);
            }

            _keys[_top] = key!;
            _values[_top++] = value;
        }

        private JsValue ParseArray(out ParseRecord? record)
        {
            EnsureStackForNesting(_realm);
            _pos++; // '['
            var start = _top;
            var elements = _withRecords ? new List<ParseRecord>() : null;
            SkipWhitespace();
            if (_pos < _src.Length && _src[_pos] == ']')
            {
                _pos++;
                return CloseArray(start, elements, out record);
            }

            while (true)
            {
                PushMember(null, ParseValue(out var elementRecord));
                elements?.Add(Recorded(elementRecord));
                SkipWhitespace();
                if (_pos >= _src.Length)
                {
                    throw Syntax("Unterminated array");
                }

                var c = _src[_pos++];
                if (c == ']')
                {
                    return CloseArray(start, elements, out record);
                }

                if (c != ',')
                {
                    throw Syntax($"Expected ',' or ']' but got '{c}'");
                }
            }
        }

        // No script runs while the parser builds, so creating each container
        // when it closes, rather than when it opens, is not observable.
        private JsValue CloseArray(int start, List<ParseRecord>? elements, out ParseRecord? record)
        {
            var count = _top - start;
            var arr = new JsArray(_realm, count);
            for (var i = start; i < _top; i++)
            {
                arr.Push(_values[i]);
            }

            Array.Clear(_values, start, count);
            _top = start;
            var value = JsValue.Object(arr);
            record = elements is null ? null : new ArrayRecord(value, elements);
            return value;
        }

        private JsValue ParseObject(out ParseRecord? record)
        {
            EnsureStackForNesting(_realm);
            _pos++; // '{'
            var start = _top;
            var entries = _withRecords ? new Dictionary<string, ParseRecord>(StringComparer.Ordinal) : null;
            SkipWhitespace();
            if (_pos < _src.Length && _src[_pos] == '}')
            {
                _pos++;
                return CloseObject(start, entries, out record);
            }

            while (true)
            {
                SkipWhitespace();
                if (_pos >= _src.Length || _src[_pos] != '"')
                {
                    throw Syntax("Expected '\"' (object key must be a string)");
                }

                var key = ParseString();
                SkipWhitespace();
                if (_pos >= _src.Length || _src[_pos] != ':')
                {
                    throw Syntax("Expected ':' after object key");
                }

                _pos++;
                var member = ParseValue(out var memberRecord);
                PushMember(key, member);
                if (entries is not null)
                {
                    entries[key] = Recorded(memberRecord);
                }

                SkipWhitespace();
                if (_pos >= _src.Length)
                {
                    throw Syntax("Unterminated object");
                }

                var c = _src[_pos++];
                if (c == '}')
                {
                    return CloseObject(start, entries, out record);
                }

                if (c != ',')
                {
                    throw Syntax($"Expected ',' or '}}' but got '{c}'");
                }
            }
        }

        private JsValue CloseObject(int start, Dictionary<string, ParseRecord>? entries, out ParseRecord? record)
        {
            var obj = _realm.NewOrdinaryObject();
            var count = _top - start;
            var keys = _keys.AsSpan(start, count);
            var values = _values.AsSpan(start, count);
            if (count > 0 && count <= MaxBulkMembers && AllDistinct(keys))
            {
                // The shape that count CreateDataProperty calls with these
                // distinct keys reach on a fresh object, adopted at once.
                var shape = Shape.Root;
                var slots = new JsValue[count];
                for (var i = 0; i < count; i++)
                {
                    shape = shape.Transition(keys[i], Shape.DefaultData);
                    slots[i] = values[i];
                }

                obj.AdoptShape(shape, slots);
            }
            else
            {
                for (var i = 0; i < count; i++)
                {
                    // CreateDataProperty: a later duplicate key replaces the value,
                    // and "__proto__" is an own property, not the prototype.
                    obj.DefineOwnProperty(keys[i],
                        PropertyDescriptor.Data(values[i], writable: true, enumerable: true, configurable: true));
                }
            }

            keys.Clear();
            values.Clear();
            _top = start;
            var value = JsValue.Object(obj);
            record = entries is null ? null : new ObjectRecord(value, entries);
            return value;
        }

        private static bool AllDistinct(ReadOnlySpan<string> keys)
        {
            for (var i = 1; i < keys.Length; i++)
            {
                for (var j = 0; j < i; j++)
                {
                    if (string.Equals(keys[i], keys[j], StringComparison.Ordinal))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private void SkipWhitespace()
        {
            while (_pos < _src.Length && IsJsonWhitespace(_src[_pos]))
            {
                _pos++;
            }
        }

        private JsThrow Syntax(string msg)
            => new(_realm.NewSyntaxError($"{msg} (at position {_pos})"));
    }

    // ===========================================================
    // Stringify — §25.5.4 SerializeJSONProperty / Object / Array
    // ===========================================================

    private sealed class StringifyState
    {
        private readonly JsRealm _realm;
        private readonly JsValue _replacer;              // function or Undefined
        private readonly List<string>? _propertyList;    // replacer-array allow list
        private readonly string _gap;
        private readonly HashSet<JsObject> _stack = new(ReferenceEqualityComparer.Instance);
        // Enumerable keys and slots per shape of ordinary objects, or null
        // when the shape has an array-index key, which reorders the keys.
        private readonly Dictionary<Shape, KeyPlan?> _plans = new(ReferenceEqualityComparer.Instance);
        // Indent strings are built when a level is joined, not kept for each
        // open level: a deep structure would otherwise hold gap × depth² chars.
        private int _level;

        private StringifyState(JsRealm realm, JsValue replacer, List<string>? propertyList, string gap)
        {
            _realm = realm;
            _replacer = replacer;
            _propertyList = propertyList;
            _gap = gap;
        }

        private JsVm? Vm => _realm.ActiveVm;

        public static StringifyState Create(JsRealm realm, JsValue replacer, JsValue space)
        {
            var fnReplacer = JsValue.Undefined;
            List<string>? list = null;
            if (replacer.IsObject)
            {
                if (AbstractOperations.IsCallable(replacer))
                {
                    fnReplacer = replacer;
                }
                else if (JsArray.IsArray(replacer, realm))
                {
                    list = BuildPropertyList(realm, replacer.AsObject);
                }
            }

            if (space.IsObject && space.AsObject is JsPrimitiveBox { Primitive.IsNumber: true })
            {
                space = JsValue.Number(AbstractOperations.ToNumber(realm, space));
            }
            else if (space.IsObject && space.AsObject is JsStringObject)
            {
                space = JsValue.String(AbstractOperations.ToStringJs(realm, space));
            }

            var gap = "";
            if (space.IsNumber)
            {
                var n = space.AsNumber;
                var count = double.IsNaN(n) ? 0 : (int)Math.Min(10, Math.Max(0, Math.Truncate(n)));
                gap = new string(' ', count);
            }
            else if (space.IsString)
            {
                var s = space.AsString;
                gap = s.Length <= 10 ? s : s[..10];
            }

            return new StringifyState(realm, fnReplacer, list, gap);
        }

        private static List<string> BuildPropertyList(JsRealm realm, JsObject arrLike)
        {
            var len = LengthOfArrayLike(realm, arrLike);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var list = new List<string>();
            for (long i = 0; i < len; i++)
            {
                var v = AbstractOperations.Get(realm.ActiveVm, arrLike, IndexKey(i));
                string? item = null;
                if (v.IsString)
                {
                    item = v.AsString;
                }
                else if (v.IsNumber)
                {
                    item = JsValue.ToStringValue(v);
                }
                else if (v.IsObject && (v.AsObject is JsStringObject || v.AsObject is JsPrimitiveBox { Primitive.IsNumber: true }))
                {
                    item = AbstractOperations.ToStringJs(realm, v);
                }

                if (item is not null && seen.Add(item))
                {
                    list.Add(item);
                }
            }

            return list;
        }

        /// <summary>SerializeJSONProperty(key, holder), appended to <paramref name="sb"/>.
        /// Returns false for undefined, which the caller omits or writes as <c>null</c>.
        /// One builder serves the whole call: copying each child's text into its parent
        /// made deep indented output quadratic in depth.</summary>
        public bool SerializeProperty(string key, JsObject holder, StringBuilder sb)
            => SerializeValue(key, 0, holder, AbstractOperations.Get(Vm, holder, key), sb);

        /// <summary>SerializeJSONProperty steps 2 to 12, given the value step 1
        /// read. <paramref name="key"/> is null for an array element; its key
        /// text is made from <paramref name="index"/> only when toJSON or the
        /// replacer needs it.</summary>
        private bool SerializeValue(string? key, long index, JsObject holder, JsValue value, StringBuilder sb)
        {
            if (value.IsObject || value.IsBigInt)
            {
                var toJson = value.IsObject
                    ? AbstractOperations.Get(Vm, value.AsObject, "toJSON")
                    : AbstractOperations.Get(Vm, _realm.BigIntPrototype, "toJSON", value);
                if (AbstractOperations.IsCallable(toJson))
                {
                    key ??= IndexKey(index);
                    value = AbstractOperations.Call(Vm, toJson, value, new[] { JsValue.String(key) });
                }
            }

            if (AbstractOperations.IsCallable(_replacer))
            {
                key ??= IndexKey(index);
                value = AbstractOperations.Call(Vm, _replacer, JsValue.Object(holder),
                    new[] { JsValue.String(key), value });
            }

            if (value.IsObject)
            {
                var obj = value.AsObject;
                if (obj is JsRawJson)
                {
                    sb.Append(AbstractOperations.Get(Vm, obj, "rawJSON").AsString);
                    return true;
                }

                if (obj is JsStringObject)
                {
                    value = JsValue.String(AbstractOperations.ToStringJs(_realm, value));
                }
                else if (obj is JsPrimitiveBox box)
                {
                    if (box.Primitive.IsNumber)
                    {
                        value = JsValue.Number(AbstractOperations.ToNumber(_realm, value));
                    }
                    else if (box.Primitive.IsBoolean || box.Primitive.IsBigInt)
                    {
                        value = box.Primitive;
                    }
                }
            }

            switch (value.Kind)
            {
                case JsValueKind.Null:
                    sb.Append("null");
                    return true;
                case JsValueKind.Boolean:
                    sb.Append(value.AsBool ? "true" : "false");
                    return true;
                case JsValueKind.String:
                    AppendQuoted(sb, value.AsString);
                    return true;
                case JsValueKind.Number:
                    AppendNumber(sb, value.AsNumber);
                    return true;
                case JsValueKind.BigInt:
                    throw new JsThrow(_realm.NewTypeError("Do not know how to serialize a BigInt"));
                case JsValueKind.Object when !AbstractOperations.IsCallable(value):
                    if (JsArray.IsArray(value, _realm))
                    {
                        SerializeArray(value.AsObject, sb);
                    }
                    else
                    {
                        SerializeObject(value.AsObject, sb);
                    }

                    return true;
                default:
                    return false;
            }
        }

        private void SerializeObject(JsObject obj, StringBuilder sb)
        {
            EnterContainer(obj);
            _level++;
            if (_propertyList is null && obj.GetType() == typeof(JsObject) && obj.Shape is { } shape
                && PlanFor(shape) is { } plan)
            {
                SerializeShaped(obj, shape, plan, sb);
                return;
            }

            var keys = _propertyList ?? (IEnumerable<string>)obj.EnumerableKeys().ToArray();
            sb.Append('{');
            var any = false;
            foreach (var k in keys)
            {
                var mark = sb.Length;
                AppendSeparator(sb, any);
                AppendQuoted(sb, k);
                sb.Append(_gap.Length == 0 ? ":" : ": ");
                if (SerializeProperty(k, obj, sb))
                {
                    any = true;
                    CheckLength(sb);
                }
                else
                {
                    sb.Length = mark;
                }
            }

            Close(sb, any, '}');
            _stack.Remove(obj);
            _level--;
        }

        private KeyPlan? PlanFor(Shape shape)
        {
            if (_plans.TryGetValue(shape, out var plan))
            {
                return plan;
            }

            var keys = shape.OrderedKeys();
            var props = shape.OrderedProps();
            var planKeys = new List<string>(keys.Count);
            var planSlots = new List<int>(keys.Count);
            for (var i = 0; i < keys.Count; i++)
            {
                if (JsArray.IsArrayIndex(keys[i], out _))
                {
                    _plans[shape] = null;
                    return null;
                }

                if (props[i].Enumerable)
                {
                    planKeys.Add(keys[i]);
                    planSlots.Add(props[i].Slot);
                }
            }

            plan = new KeyPlan(planKeys.ToArray(), planSlots.ToArray());
            _plans[shape] = plan;
            return plan;
        }

        /// <summary>SerializeJSONObject for an ordinary object in shape mode.
        /// The plan is the EnumerableOwnProperties snapshot of step 5. A data
        /// property's [[Get]] is its slot value while the object keeps that
        /// shape; once toJSON or the replacer changes the object, each key
        /// takes the full [[Get]].</summary>
        private void SerializeShaped(JsObject obj, Shape shape, KeyPlan plan, StringBuilder sb)
        {
            sb.Append('{');
            var any = false;
            for (var i = 0; i < plan.Keys.Length; i++)
            {
                var k = plan.Keys[i];
                var value = ReferenceEquals(obj.Shape, shape)
                    ? obj.ReadSlot(plan.Slots[i])
                    : AbstractOperations.Get(Vm, obj, k);
                var mark = sb.Length;
                AppendSeparator(sb, any);
                AppendQuoted(sb, k);
                sb.Append(_gap.Length == 0 ? ":" : ": ");
                if (SerializeValue(k, 0, obj, value, sb))
                {
                    any = true;
                    CheckLength(sb);
                }
                else
                {
                    sb.Length = mark;
                }
            }

            Close(sb, any, '}');
            _stack.Remove(obj);
            _level--;
        }

        private void SerializeArray(JsObject arr, StringBuilder sb)
        {
            EnterContainer(arr);
            _level++;
            // An array's length is an own data property, which [[Get]] returns.
            var dense = arr as JsArray;
            var len = dense is not null ? dense.LengthLong : LengthOfArrayLike(_realm, arr);
            sb.Append('[');
            for (long i = 0; i < len; i++)
            {
                AppendSeparator(sb, i > 0);
                // A plain dense slot is an own data property, which [[Get]] returns.
                var value = dense is not null && dense.TryGetDense(i, out var element)
                    ? element
                    : AbstractOperations.Get(Vm, arr, IndexKey(i));
                if (!SerializeValue(null, i, arr, value, sb))
                {
                    sb.Append("null");
                }

                CheckLength(sb);
            }

            Close(sb, len > 0, ']');
            _stack.Remove(arr);
            _level--;
        }

        private void AppendSeparator(StringBuilder sb, bool notFirst)
        {
            if (notFirst)
            {
                sb.Append(',');
            }

            if (_gap.Length > 0)
            {
                AppendIndent(sb, _level);
            }
        }

        private void Close(StringBuilder sb, bool any, char close)
        {
            if (any && _gap.Length > 0)
            {
                AppendIndent(sb, _level - 1);
            }

            sb.Append(close);
            CheckLength(sb);
        }

        private void AppendIndent(StringBuilder sb, int level)
        {
            sb.Append('\n');
            for (var i = 0; i < level; i++)
            {
                sb.Append(_gap);
            }
        }

        // The longest string the engine can hold (see JsValue). Only committed
        // text is checked: an object member whose value turns out undefined is
        // rolled back, so its tentative separator and key must not count. The
        // checks inside containers stop growth before the builder runs out of
        // memory; the caller checks the finished text, which covers a root
        // primitive.
        public void CheckLength(StringBuilder sb)
        {
            if (sb.Length > 0x3FFFFFDF)
            {
                throw new JsThrow(_realm.NewRangeError("Invalid string length"));
            }
        }

        private void EnterContainer(JsObject obj)
        {
            EnsureStackForNesting(_realm);
            if (!_stack.Add(obj))
            {
                throw new JsThrow(_realm.NewTypeError("Converting circular structure to JSON"));
            }
        }
    }

    private sealed record KeyPlan(string[] Keys, int[] Slots);

    private static void AppendNumber(StringBuilder sb, double d)
    {
        if (!double.IsFinite(d))
        {
            sb.Append("null");
            return;
        }

        Span<char> buffer = stackalloc char[EcmaNumber.MaxFormattedLength];
        sb.Append(buffer[..EcmaNumber.Format(d, buffer)]);
    }

    /// <summary>Chars that QuoteJSONString may rewrite: '"', '\\', controls
    /// and surrogates.</summary>
    private static readonly SearchValues<char> QuoteStops = CreateQuoteStops();

    private static SearchValues<char> CreateQuoteStops()
    {
        var chars = new List<char> { '"', '\\' };
        for (var c = 0; c < 0x20; c++)
        {
            chars.Add((char)c);
        }

        for (var c = 0xD800; c <= 0xDFFF; c++)
        {
            chars.Add((char)c);
        }

        return SearchValues.Create(chars.ToArray());
    }

    /// <summary>§25.5.4.3 QuoteJSONString. Lone surrogates are escaped so
    /// the output is well-formed Unicode.</summary>
    private static void AppendQuoted(StringBuilder sb, string s)
    {
        sb.Append('"');
        var i = 0;
        while (true)
        {
            var stop = s.AsSpan(i).IndexOfAny(QuoteStops);
            if (stop < 0)
            {
                sb.Append(s.AsSpan(i));
                break;
            }

            sb.Append(s.AsSpan(i, stop));
            i += stop;
            var c = s[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                    {
                        sb.Append(c).Append(s[++i]);
                    }
                    else if (c < 0x20 || char.IsSurrogate(c))
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }

            i++;
        }

        sb.Append('"');
    }
}
