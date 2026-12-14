using System.Buffers;
using System.Text;
using Starling.RegExp;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>
/// §22.2 The RegExp constructor and §22.2.6 RegExp.prototype. Wires the parser
/// → Pike-VM pipeline behind the JS-visible <c>new RegExp(…)</c>,
/// <c>RegExp.prototype.exec</c>, <c>.test</c>, and Symbol.* protocol hooks.
/// </summary>
public static class RegExpCtor
{
    public static void Install(JsRealm realm)
    {
        System.ArgumentNullException.ThrowIfNull(realm);
        var proto = realm.RegExpPrototype;

        var ctor = new JsNativeFunction(realm, "RegExp", length: 2,
            (newTarget, args) => Construct(realm, newTarget, args),
            isConstructor: true);
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));

        var speciesGetter = new JsNativeFunction(realm, "get [Symbol.species]", 0,
            (thisV, _) => thisV, isConstructor: false);
        ctor.DefineOwnProperty(SymbolCtor.Species,
            PropertyDescriptor.Accessor(speciesGetter, null, enumerable: false, configurable: true));

        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));

        realm.RegExpBuiltinExec = IntrinsicHelpers.DefineMethod(realm, proto, "exec", 1, (thisV, args) => Exec(realm, thisV, args));
        IntrinsicHelpers.DefineMethod(realm, proto, "test", 1, (thisV, args) => Test(realm, thisV, args));
        IntrinsicHelpers.DefineMethod(realm, proto, "compile", 2, (thisV, args) => Compile(realm, thisV, args));
        IntrinsicHelpers.DefineMethod(realm, proto, "toString", 0,
            (thisV, _) => RegExpToString(realm, thisV));

        IntrinsicHelpers.DefineMethod(realm, ctor, "escape", 1, (_, args) => Escape(realm, args));

        // Annex B / legacy-RegExp-features: static accessors on %RegExp%
        // reflecting the most recent successful BUILTIN match in this realm.
        // Getters throw TypeError when the receiver is not %RegExp% itself;
        // `input`/`$_` also has a setter.
        InstallLegacyStatics(realm, ctor);

        // Flag getters
        realm.RegExpGlobalGetter = DefineFlagGetter(realm, proto, "global", RegexFlags.Global);
        DefineFlagGetter(realm, proto, "ignoreCase", RegexFlags.IgnoreCase);
        DefineFlagGetter(realm, proto, "multiline", RegexFlags.Multiline);
        DefineFlagGetter(realm, proto, "dotAll", RegexFlags.DotAll);
        realm.RegExpUnicodeGetter = DefineFlagGetter(realm, proto, "unicode", RegexFlags.Unicode);
        DefineFlagGetter(realm, proto, "unicodeSets", RegexFlags.UnicodeSets);
        DefineFlagGetter(realm, proto, "sticky", RegexFlags.Sticky);
        DefineFlagGetter(realm, proto, "hasIndices", RegexFlags.HasIndices);

        DefineGetter(realm, proto, "source", (thisV) =>
        {
            if (thisV.IsObject && thisV.AsObject is JsRegExp re)
            {
                return JsValue.String(re.Source);
            }

            if (thisV.IsObject && ReferenceEquals(thisV.AsObject, realm.RegExpPrototype))
            {
                return JsValue.String("(?:)");
            }

            throw new JsThrow(realm.NewTypeError("get RegExp.prototype.source called on non-RegExp"));
        });
        DefineGetter(realm, proto, "flags", (thisV) =>
        {
            // §22.2.6.4 — GENERIC: reads each flag property off the receiver
            // via [[Get]] (observable; works on any object), not the internal
            // slots, so a plain object with getters builds a flag string too.
            if (!thisV.IsObject)
            {
                throw new JsThrow(realm.NewTypeError("get RegExp.prototype.flags called on non-object"));
            }

            var obj = thisV.AsObject;
            var vm = realm.ActiveVm;
            Span<char> flags = stackalloc char[8];
            var count = 0;
            void Add(string prop, char ch, Span<char> destination)
            {
                if (JsValue.ToBoolean(AbstractOperations.Get(vm, obj, prop)))
                {
                    destination[count++] = ch;
                }
            }
            Add("hasIndices", 'd', flags);
            Add("global", 'g', flags);
            Add("ignoreCase", 'i', flags);
            Add("multiline", 'm', flags);
            Add("dotAll", 's', flags);
            Add("unicode", 'u', flags);
            Add("unicodeSets", 'v', flags);
            Add("sticky", 'y', flags);
            return count == 1 ? JsValue.Char(flags[0]) : JsValue.String(new string(flags[..count]));
        });

        // Symbol.match / Symbol.replace / Symbol.search / Symbol.split / Symbol.matchAll
        DefineSymbolMethod(realm, proto, SymbolCtor.Match, "[Symbol.match]", 1,
            (thisV, args) => SymbolMatch(realm, thisV, args));
        DefineSymbolMethod(realm, proto, SymbolCtor.MatchAll, "[Symbol.matchAll]", 1,
            (thisV, args) => SymbolMatchAll(realm, thisV, args));
        DefineSymbolMethod(realm, proto, SymbolCtor.Replace, "[Symbol.replace]", 2,
            (thisV, args) => SymbolReplace(realm, thisV, args));
        DefineSymbolMethod(realm, proto, SymbolCtor.Search, "[Symbol.search]", 1,
            (thisV, args) => SymbolSearch(realm, thisV, args));
        DefineSymbolMethod(realm, proto, SymbolCtor.Split, "[Symbol.split]", 2,
            (thisV, args) => SymbolSplit(realm, thisV, args));

        realm.RegExpBuiltinSymbolReplace = proto.Get(SymbolCtor.Replace).AsObject;

        realm.RegExpConstructor = ctor;
        realm.GlobalObject.DefineOwnProperty("RegExp",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
    }

    // ------------------------------------------------------------------
    //                       Constructor
    // ------------------------------------------------------------------
    /// <summary>§22.2.5.1 RegExp.escape: escapes a string so it matches
    /// itself as pattern text. The argument must already be a String — no
    /// coercion.</summary>
    private static JsValue Escape(JsRealm realm, JsValue[] args)
    {
        var v = args.Length > 0 ? args[0] : JsValue.Undefined;
        if (!v.IsString)
        {
            throw new JsThrow(realm.NewTypeError("RegExp.escape requires a string argument"));
        }

        var s = v.AsString;
        var sb = new StringBuilder(s.Length + 8);
        var i = 0;
        while (i < s.Length)
        {
            int cp = s[i];
            var units = 1;
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                cp = char.ConvertToUtf32(s[i], s[i + 1]);
                units = 2;
            }

            if (sb.Length == 0 && cp is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'))
            {
                // A leading alphanumeric is hex-escaped so the output stays
                // safe after \0, \1, or \c contexts.
                sb.Append('\\').Append('x');
                AppendHex(sb, cp, 2);
            }
            else
            {
                EncodeForRegExpEscape(sb, cp);
            }

            i += units;
        }

        return JsValue.String(sb.ToString());
    }

    private static void EncodeForRegExpEscape(StringBuilder sb, int cp)
    {
        switch (cp)
        {
            case '^' or '$' or '\\' or '.' or '*' or '+' or '?' or '(' or ')' or '[' or ']' or '{' or '}' or '|' or '/':
                sb.Append('\\').Append((char)cp);
                return;
            case 0x09: sb.Append('\\').Append('t'); return;
            case 0x0A: sb.Append('\\').Append('n'); return;
            case 0x0B: sb.Append('\\').Append('v'); return;
            case 0x0C: sb.Append('\\').Append('f'); return;
            case 0x0D: sb.Append('\\').Append('r'); return;
        }

        var needsEscape =
            cp is ',' or '-' or '=' or '<' or '>' or '#' or '&' or '!' or '%' or ':' or ';' or '@' or '~' or '\'' or '`' or '"'
            || RegexCharClass.IsWhitespace(cp)
            || RegexCharClass.IsLineTerminator(cp)
            || cp is >= 0xD800 and <= 0xDFFF;
        if (!needsEscape)
        {
            if (cp <= 0xFFFF)
            {
                sb.Append((char)cp);
            }
            else
            {
                sb.Append(char.ConvertFromUtf32(cp));
            }

            return;
        }

        if (cp <= 0xFF)
        {
            sb.Append('\\').Append('x');
            AppendHex(sb, cp, 2);
            return;
        }

        // UnicodeEscape each UTF-16 code unit.
        if (cp <= 0xFFFF)
        {
            sb.Append('\\').Append('u');
            AppendHex(sb, cp, 4);
        }
        else
        {
            var offset = cp - 0x10000;
            sb.Append('\\').Append('u');
            AppendHex(sb, 0xD800 + (offset >> 10), 4);
            sb.Append('\\').Append('u');
            AppendHex(sb, 0xDC00 + (offset & 0x3FF), 4);
        }
    }

    private static void AppendHex(StringBuilder sb, int value, int digits)
    {
        for (var shift = (digits - 1) * 4; shift >= 0; shift -= 4)
        {
            var d = (value >> shift) & 0xF;
            sb.Append((char)(d < 10 ? '0' + d : 'a' + d - 10));
        }
    }

    private static JsValue Construct(JsRealm realm, JsValue newTarget, JsValue[] args)
    {
        // §22.2.4.1 RegExp(pattern, flags) — including the "regexp-like"
        // protocol: any object whose @@match is truthy contributes its
        // observable `source`/`flags` properties, and a plain (non-new) call
        // returns the argument unchanged when its `constructor` is %RegExp%.
        var vm = realm.ActiveVm;
        var patternArg = args.Length > 0 ? args[0] : JsValue.Undefined;
        var flagsArg = args.Length > 1 ? args[1] : JsValue.Undefined;

        var isConstruct = IntrinsicHelpers.IsConstructInvocation(newTarget);
        var patternIsRegExp = IsRegExpLike(realm, patternArg);
        if (!isConstruct && patternIsRegExp && flagsArg.IsUndefined)
        {
            var patternCtor = AbstractOperations.Get(vm, patternArg.AsObject, "constructor");
            if (patternCtor.IsObject && realm.RegExpConstructor is { } rc
                && ReferenceEquals(patternCtor.AsObject, rc))
            {
                return patternArg;
            }
        }

        JsValue p;
        JsValue f;
        if (patternArg.IsObject && patternArg.AsObject is JsRegExp existing)
        {
            p = JsValue.String(existing.Source);
            f = flagsArg.IsUndefined ? JsValue.String(RegexFlagParser.ToFlagString(existing.Flags)) : flagsArg;
        }
        else if (patternIsRegExp)
        {
            p = AbstractOperations.Get(vm, patternArg.AsObject, "source");
            f = flagsArg.IsUndefined ? AbstractOperations.Get(vm, patternArg.AsObject, "flags") : flagsArg;
        }
        else
        {
            p = patternArg;
            f = flagsArg;
        }

        // §22.2.4.1 step 7 RegExpAlloc reads new.target.prototype before
        // RegExpInitialize coerces the pattern and flags.
        var instProto = IntrinsicHelpers.NewTargetPrototype(realm, newTarget, realm.RegExpPrototype, static r => r.RegExpPrototype);

        // RegExpInitialize: ToString(pattern) before ToString(flags); both
        // observable coercions run before any SyntaxError.
        var source = p.IsUndefined ? string.Empty : AbstractOperations.ToStringJs(vm, p);
        var flagsStr = f.IsUndefined ? string.Empty : AbstractOperations.ToStringJs(vm, f);
        if (!RegexFlagParser.TryParse(flagsStr, out var flags, out var err))
        {
            throw new JsThrow(realm.NewSyntaxError(err!));
        }

        CompiledRegex compiled;
        try
        {
            compiled = realm.RegexMatcherCache.GetOrCompile(source, flags);
        }
        catch (RegexSyntaxException ex)
        {
            throw new JsThrow(realm.NewSyntaxError($"Invalid regular expression: /{source}/: {ex.Message}"));
        }
        var legacyFeaturesEnabled = !isConstruct
            || (realm.RegExpConstructor is { } own && ReferenceEquals(newTarget.AsObject, own));
        var re = new JsRegExp(realm, compiled, legacyFeaturesEnabled);
        if (!ReferenceEquals(instProto, realm.RegExpPrototype))
        {
            re.SetPrototypeOf(instProto);
        }

        return JsValue.Object(re);
    }

    /// <summary>§7.2.8 IsRegExp: @@match (observable Get) decides when present;
    /// otherwise the internal matcher slot.</summary>
    private static bool IsRegExpLike(JsRealm realm, JsValue v)
    {
        if (!v.IsObject)
        {
            return false;
        }

        var matcher = AbstractOperations.Get(realm.ActiveVm, v.AsObject, JsPropertyKey.Symbol(SymbolCtor.Match));
        if (!matcher.IsUndefined)
        {
            return JsValue.ToBoolean(matcher);
        }

        return v.AsObject is JsRegExp;
    }

    // Annex B §B.2.3.1 RegExp.prototype.compile(pattern, flags) — re-initialize
    // the receiver in place (legacy web API). The receiver must be a real
    // RegExp object; a RegExp pattern argument may not be paired with explicit
    // flags.
    private static JsValue Compile(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        if (!thisV.IsObject || thisV.AsObject is not JsRegExp re)
        {
            throw new JsThrow(realm.NewTypeError("RegExp.prototype.compile called on incompatible receiver"));
        }

        if (!ReferenceEquals(re.Realm, realm) || !re.LegacyFeaturesEnabled)
        {
            throw new JsThrow(realm.NewTypeError("RegExp.prototype.compile is not available for this RegExp"));
        }

        var vm = realm.ActiveVm;
        var patternArg = args.Length > 0 ? args[0] : JsValue.Undefined;
        var flagsArg = args.Length > 1 ? args[1] : JsValue.Undefined;
        string source;
        RegexFlags flags;
        if (patternArg.IsObject && patternArg.AsObject is JsRegExp existing)
        {
            if (!flagsArg.IsUndefined)
            {
                throw new JsThrow(realm.NewTypeError("Cannot supply flags when constructing one RegExp from another"));
            }

            source = existing.Compiled.Source;
            flags = existing.Flags;
        }
        else
        {
            source = patternArg.IsUndefined ? string.Empty : AbstractOperations.ToStringJs(vm, patternArg);
            var flagsStr = flagsArg.IsUndefined ? string.Empty : AbstractOperations.ToStringJs(vm, flagsArg);
            if (!RegexFlagParser.TryParse(flagsStr, out flags, out var err))
            {
                throw new JsThrow(realm.NewSyntaxError(err!));
            }
        }

        CompiledRegex compiled;
        try
        {
            compiled = realm.RegexMatcherCache.GetOrCompile(source, flags);
        }
        catch (RegexSyntaxException ex)
        {
            throw new JsThrow(realm.NewSyntaxError($"Invalid regular expression: /{source}/: {ex.Message}"));
        }

        re.Recompile(compiled);
        SetLastIndexOrThrow(realm, re, 0);
        return thisV;
    }

    // ------------------------------------------------------------------
    //                       prototype.exec / test
    // ------------------------------------------------------------------
    private static JsValue RegExpToString(JsRealm realm, JsValue thisV)
    {
        if (!thisV.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("RegExp.prototype.toString called on non-object"));
        }

        var obj = thisV.AsObject;
        var pattern = AbstractOperations.ToStringJs(realm.ActiveVm, AbstractOperations.Get(realm.ActiveVm, obj, "source"));
        var flags = AbstractOperations.ToStringJs(realm.ActiveVm, AbstractOperations.Get(realm.ActiveVm, obj, "flags"));
        return JsValue.String("/" + pattern + "/" + flags);
    }

    internal static JsValue Exec(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        var re = RequireRegExp(realm, thisV);
        var vm = realm.ActiveVm;
        var input = args.Length > 0 ? AbstractOperations.ToStringJs(vm, args[0]) : "undefined";
        return MatchBuiltin(realm, re, input, materialize: true);
    }

    private static JsValue MatchBuiltin(JsRealm realm, JsRegExp re, string input, bool materialize)
    {
        var vm = realm.ActiveVm;

        // §22.2.7.2 step 4: lastIndex = ToLength(?Get(R, "lastIndex")) — the
        // read (and any valueOf coercion) is observable even when the regexp
        // is neither global nor sticky. The flags and matcher are read after
        // it, because that coercion can recompile R.
        var lastIndex = ToLengthObservable(realm, re.HasPristineShape ? re.ReadSlot(0) : AbstractOperations.Get(vm, re, "lastIndex"));
        var advancing = (re.Flags & (RegexFlags.Global | RegexFlags.Sticky)) != 0;
        if (!advancing)
        {
            lastIndex = 0;
        }

        if (lastIndex > input.Length)
        {
            if (advancing)
            {
                SetLastIndexOrThrow(realm, re, 0);
            }

            return JsValue.Null;
        }

        var start = (int)lastIndex;
        int bufLen = 2 * (re.Compiled.CaptureCount + 1);
        var spanBuffer = ArrayPool<int>.Shared.Rent(bufLen);
        try
        {
            if (!MatchSpans(realm, re, input, start, spanBuffer))
            {
                if (advancing)
                {
                    SetLastIndexOrThrow(realm, re, 0);
                }

                return JsValue.Null;
            }
            if (advancing)
            {
                SetLastIndexOrThrow(realm, re, spanBuffer[1]);
            }

            RecordLegacyMatch(realm, re, input, spanBuffer);
            return materialize ? JsValue.Object(BuildMatchArrayFromSpans(realm, re, input, spanBuffer)) : JsValue.Boolean(true);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(spanBuffer);
        }
    }

    /// <summary>§7.1.20 ToLength with observable coercion (valueOf/toString on
    /// an object lastIndex runs user code).</summary>
    internal static double ToLengthObservable(JsRealm realm, JsValue v)
    {
        if (!v.IsNumber)
        {
            v = AbstractOperations.ToPrimitive(realm.ActiveVm, v, "number");
        }

        var n = JsValue.ToNumber(v);
        if (double.IsNaN(n) || n <= 0)
        {
            return 0;
        }

        n = System.Math.Truncate(n);
        return System.Math.Min(n, 9007199254740991d);
    }

    /// <summary>Set(R, "lastIndex", v, true): a rejected write (e.g. the
    /// property was made non-writable) is a TypeError.</summary>
    internal static void SetLastIndexOrThrow(JsRealm realm, JsObject re, double value)
    {
        // The pristine shape holds lastIndex as a writable own data property
        // at slot 0, where Set has no observable step beyond the write.
        if (re is JsRegExp { HasPristineShape: true } pristine)
        {
            pristine.WriteSlot(0, JsValue.Number(value));
            return;
        }

        if (!AbstractOperations.Set(realm.ActiveVm, re, "lastIndex", JsValue.Number(value)))
        {
            throw new JsThrow(realm.NewTypeError("Cannot assign to read only property 'lastIndex'"));
        }
    }

    /// <summary>§7.1.4 ToNumber with observable coercion; symbols reject.</summary>
    private static double ToNumberObservable(JsRealm realm, JsValue v)
    {
        if (!v.IsNumber)
        {
            v = AbstractOperations.ToPrimitive(realm.ActiveVm, v, "number");
        }

        if (v.IsSymbol)
        {
            throw new JsThrow(realm.NewTypeError("Cannot convert a Symbol value to a number"));
        }

        return JsValue.ToNumber(v);
    }

    /// <summary>§7.1.5 ToIntegerOrInfinity clamped into int range.</summary>
    private static double ToIntegerObservable(JsRealm realm, JsValue v)
    {
        var n = ToNumberObservable(realm, v);
        if (double.IsNaN(n))
        {
            return 0;
        }

        return System.Math.Truncate(n);
    }

    /// <summary>§7.1.7 ToUint32 with observable coercion.</summary>
    private static uint ToUint32Observable(JsRealm realm, JsValue v)
    {
        var n = ToNumberObservable(realm, v);
        if (double.IsNaN(n) || double.IsInfinity(n) || n == 0)
        {
            return 0;
        }

        var i = System.Math.Truncate(n);
        var mod = i - System.Math.Floor(i / 4294967296.0) * 4294967296.0;
        return (uint)mod;
    }

    /// <summary>§7.2.10 SameValue for the lastIndex save/restore protocol
    /// (distinguishes -0 from +0; NaN equals NaN).</summary>
    private static bool SameValueJs(JsValue a, JsValue b)
    {
        if (a.IsNumber && b.IsNumber)
        {
            var da = a.AsNumber;
            var db = b.AsNumber;
            if (double.IsNaN(da) && double.IsNaN(db))
            {
                return true;
            }

            return da == db && double.IsNegative(da) == double.IsNegative(db);
        }

        return a.Equals(b);
    }

    /// <summary>§22.2.6.16 RegExp.prototype.test: any object, through RegExpExec.</summary>
    internal static JsValue Test(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        if (!thisV.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("RegExp.prototype.test called on non-object"));
        }

        var s = AbstractOperations.ToStringJs(realm.ActiveVm, args.Length > 0 ? args[0] : JsValue.Undefined);
        // test reads only exec, so the shortcut must not look up other names on
        // a prototype whose lookups are observable, such as a deferred namespace.
        if (thisV.AsObject is JsRegExp re && IsPristine(realm, re))
        {
            return JsValue.Boolean(!MatchBuiltin(realm, re, s, materialize: false).IsNull);
        }

        return JsValue.Boolean(!RegExpExec(realm, thisV.AsObject, s).IsNull);
    }

    // Public-internal helper so JsRegExpStringIterator can build per-match
    // arrays without rerouting through prototype.exec (avoids re-entering the
    // dispatcher just to construct the same object). The iterator already holds
    // a freshly-filled span buffer for the current match.
    internal static JsArray BuildMatchArrayForIterator(JsRealm realm, JsRegExp re, string input, int[] spanBuffer)
        => BuildMatchArrayFromSpans(realm, re, input, spanBuffer);

    // The backtracking matcher can exceed its stack of pending choices; a
    // script sees that as a RangeError, as in other engines.
    private static bool MatchSpans(JsRealm realm, JsRegExp re, string input, int start, Span<int> spans)
    {
        try
        {
            return re.Compiled.ExecSpans(input, start, spans);
        }
        catch (RegexBacktrackLimitException ex)
        {
            throw new JsThrow(realm.NewRangeError(ex.Message));
        }
    }

    private static RegexMatch? MatchAt(JsRealm realm, JsRegExp re, string input, int start)
    {
        try
        {
            return re.Compiled.Exec(input, start);
        }
        catch (RegexBacktrackLimitException ex)
        {
            throw new JsThrow(realm.NewRangeError(ex.Message));
        }
    }

    /// <summary>The group named <paramref name="name"/> that participated in
    /// the match, else its first group. Duplicate names live in separate
    /// alternatives, so at most one participates.</summary>
    private static int ParticipatingGroup(IReadOnlyList<string?> groupNames, int[] spanBuffer, string name, int first)
    {
        for (var g = first; g < groupNames.Count; g++)
        {
            if (spanBuffer[g * 2] >= 0 && groupNames[g] == name)
            {
                return g;
            }
        }

        return first;
    }

    private static readonly Shape MatchArrayShape = Shape.ArrayRoot
        .Transition("index", Shape.DefaultData)
        .Transition("input", Shape.DefaultData)
        .Transition("groups", Shape.DefaultData);
    private static readonly Shape IndexedMatchArrayShape = MatchArrayShape.Transition("indices", Shape.DefaultData);

    // Build the §22.2.7.2 result array from a span buffer already filled by
    // CompiledRegex.ExecSpans. spanBuffer holds (start,end) pairs for groups
    // 0..CaptureCount, with (-1,-1) for a non-participating group. Substrings
    // are cut from `input` only at the point a group's text is materialized,
    // and the d-flag indices block reads the same spans (no extra GroupSpan
    // calls, no re-exec).
    private static JsArray BuildMatchArrayFromSpans(JsRealm realm, JsRegExp re, string input, int[] spanBuffer)
    {
        int captureCount = re.Compiled.CaptureCount;
        int m0s = spanBuffer[0];
        int m0e = spanBuffer[1];
        var fullMatch = m0s < 0 ? JsValue.String(string.Empty) : JsValue.Substring(input, m0s, m0e - m0s);
        JsArray arr;
        if (captureCount == 0)
        {
            arr = new JsArray(realm, fullMatch);
        }
        else
        {
            arr = new JsArray(realm, captureCount + 1);
            arr.Push(fullMatch);
            for (var i = 1; i <= captureCount; i++)
            {
                int gs = spanBuffer[i * 2];
                int ge = spanBuffer[i * 2 + 1];
                arr.Push(gs < 0 ? JsValue.Undefined : JsValue.Substring(input, gs, ge - gs));
            }
        }

        // §22.2.7.2: groups is OrdinaryObjectCreate(null) when the pattern
        // has named groups, else undefined — but always an own property.
        JsValue groups = JsValue.Undefined;
        if (re.Compiled.NamedCaptures.Count > 0)
        {
            // The fresh array is dense, so each named entry shares the string
            // already pushed for its numbered group.
            var g = new JsObject(null);
            foreach (var (name, first) in re.Compiled.NamedCaptures)
            {
                var idx = ParticipatingGroup(re.Compiled.GroupNames, spanBuffer, name, first);
                g.DefineOwnProperty(name,
                    PropertyDescriptor.Data(arr[idx], writable: true, enumerable: true, configurable: true));
            }
            groups = JsValue.Object(g);
        }

        if ((re.Flags & RegexFlags.HasIndices) != 0)
        {
            var indicesArr = new JsArray(realm, captureCount + 1);
            // Each pair array is built once and shared with the named entry,
            // as MakeMatchIndicesIndexPairArray does.
            for (var i = 0; i <= captureCount; i++)
            {
                int gs = spanBuffer[i * 2];
                int ge = spanBuffer[i * 2 + 1];
                JsValue pairVal = JsValue.Undefined;
                if (gs >= 0)
                {
                    var pair = new JsArray(realm, 2);
                    pair.Push(JsValue.Number(gs));
                    pair.Push(JsValue.Number(ge));
                    pairVal = JsValue.Object(pair);
                }

                indicesArr.Push(pairVal);
            }

            JsObject? indexGroups = null;
            if (re.Compiled.NamedCaptures.Count > 0)
            {
                indexGroups = new JsObject(null);
                foreach (var (name, first) in re.Compiled.NamedCaptures)
                {
                    var idx = ParticipatingGroup(re.Compiled.GroupNames, spanBuffer, name, first);
                    indexGroups.DefineOwnProperty(name,
                        PropertyDescriptor.Data(indicesArr[idx],
                            writable: true, enumerable: true, configurable: true));
                }
            }

            indicesArr.DefineOwnProperty("groups",
                PropertyDescriptor.Data(indexGroups is null ? JsValue.Undefined : JsValue.Object(indexGroups),
                    writable: true, enumerable: true, configurable: true));
            arr.AdoptShape(IndexedMatchArrayShape, [JsValue.Number(m0s), JsValue.String(input), groups, JsValue.Object(indicesArr)]);
        }
        else
        {
            arr.AdoptShape(MatchArrayShape, [JsValue.Number(m0s), JsValue.String(input), groups]);
        }
        return arr;
    }

    // ------------------------------------------------------------------
    //                       Symbol.* protocols
    // ------------------------------------------------------------------
    // §22.2.6.8 RegExp.prototype [ @@match ] ( string ). Each match MUST be
    // obtained through RegExpExec(R, S) (§22.2.7.1), which honors the receiver's
    // (possibly overridden) `exec`; the global/unicode flags are read generically
    // via Get. The previous implementation re-matched through the internal
    // engine and ignored a user `exec` — core-js's DELEGATES_TO_EXEC
    // feature-detect saw that as a broken native and installed a recursing
    // @@match polyfill (jQuery↔core-js infinite recursion → RangeError).
    private static JsValue SymbolMatch(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        // Step 2: `this` must be an Object (need not be a genuine RegExp — a
        // user object whose `exec`/`global`/`unicode` we read is allowed).
        if (!thisV.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("RegExp.prototype[Symbol.match] called on non-object"));
        }

        var rx = thisV.AsObject;
        var vm = realm.ActiveVm;
        var s = AbstractOperations.ToStringJs(vm, args.Length > 0 ? args[0] : JsValue.Undefined);

        // Fast path — when rx is a genuine RegExp whose exec and flag getters
        // are still the realm built-ins, none of the generic loop's property
        // reads can run user code, so loop straight against the compiled
        // matcher. The instant anything is overridden we fall through to the
        // fully observable generic algorithm.
        // §22.2.6.8: flags is read as a STRING off the receiver (this Get runs
        // the flags accessor, which itself reads the individual flag props).
        var flags = ReadFlags(realm, rx);
        if (rx is JsRegExp fastRe && IsFastFlags(realm, fastRe, flags))
        {
            if ((fastRe.Flags & RegexFlags.Global) == 0)
            {
                return RegExpExec(realm, rx, s);
            }

            return GlobalMatchFastPath(realm, fastRe, s);
        }

        if (!flags.Contains('g'))
        {
            return RegExpExec(realm, rx, s);
        }

        bool fullUnicode = flags.Contains('u') || flags.Contains('v');
        SetLastIndexOrThrow(realm, rx, 0);
        var results = new JsArray(realm);
        while (true)
        {
            var result = RegExpExec(realm, rx, s);
            if (result.IsNull)
            {
                break;
            }

            var matchStr = AbstractOperations.ToStringJs(vm,
                AbstractOperations.Get(vm, result.AsObject, "0"));
            results.Push(JsValue.String(matchStr));
            // Step 8.b.iv: empty match → advance lastIndex so the loop terminates.
            if (matchStr.Length == 0)
            {
                var li = ToLengthObservable(realm, AbstractOperations.Get(vm, rx, "lastIndex"));
                SetLastIndexOrThrow(realm, rx, AdvanceLastIndex(s, li, fullUnicode));
            }
        }
        return results.Length == 0 ? JsValue.Null : JsValue.Object(results);
    }

    // Keep at most 64 KiB of match offsets per thread, with no script references.
    private const int MaxCachedBounds = 16 * 1024;
    [ThreadStatic] private static List<int>? t_matchBounds;

    private static List<int> RentBounds()
    {
        var bounds = t_matchBounds ?? new List<int>();
        t_matchBounds = null;
        return bounds;
    }

    private static void ReturnBounds(List<int> bounds)
    {
        if (bounds.Capacity <= MaxCachedBounds)
        {
            bounds.Clear();
            t_matchBounds = bounds;
        }
    }

    // The @@match global fast path. Mirrors Exec's lastIndex bookkeeping exactly
    // (set 0 first, advance to match end per match, empty-match AdvanceStringIndex,
    // reset to 0 on no-match, return null when zero matches). Pushes only the
    // whole-match string per iteration; the full result array is never built.
    private static JsValue GlobalMatchFastPath(JsRealm realm, JsRegExp re, string s)
    {
        bool fullUnicode = (re.Flags & RegexFlags.Unicode) != 0;
        re.LastIndex = 0;
        // No user code runs during the scan, so only the final lastIndex is
        // observable: 0 after the failed search that ends the scan, or the
        // position after the last match when the matcher throws.
        var bounds = RentBounds();
        try
        {
            re.Compiled.ExecAll(s, 0, fullUnicode, bounds);
            re.LastIndex = 0;
            if (bounds.Count == 0)
            {
                return JsValue.Null;
            }

            var results = new JsArray(realm, bounds.Count / 2);
            for (int i = 0; i < bounds.Count; i += 2)
            {
                results.Push(JsValue.Substring(s, bounds[i], bounds[i + 1] - bounds[i]));
            }

            return JsValue.Object(results);
        }
        catch (RegexBacktrackLimitException ex)
        {
            if (bounds.Count > 0)
            {
                int end = bounds[^1];
                re.LastIndex = bounds[^2] == end ? AdvanceStringIndex(s, end, fullUnicode) : end;
            }

            throw new JsThrow(realm.NewRangeError(ex.Message));
        }
        finally
        {
            ReturnBounds(bounds);
        }
    }

    // True only when re.exec resolves to the realm's built-in exec and the
    // global/unicode flag getters resolve to the realm's built-in getters —
    // i.e. nothing on re or its prototype chain shadows them. Any override
    // disqualifies the fast path so the generic RegExpExec delegation runs.
    private static string ReadFlags(JsRealm realm, JsObject rx)
    {
        var vm = realm.ActiveVm;
        return AbstractOperations.ToStringJs(vm, AbstractOperations.Get(vm, rx, "flags"));
    }

    // The fast paths use the internal flags, so the observable flags string
    // the caller already read must agree with them.
    private static bool IsFastFlags(JsRealm realm, JsRegExp re, string flags)
        => IsBuiltinExecAndFlags(realm, re)
            && string.Equals(flags, RegexFlagParser.ToFlagString(re.Flags), StringComparison.Ordinal);

    private static bool IsBuiltinExecAndFlags(JsRealm realm, JsRegExp re)
    {
        // Hot-path shortcut: a regexp that still carries the canonical
        // single-lastIndex shape owns no exec/global/unicode of its own, so
        // resolution falls straight to its prototype. If that prototype is the
        // realm's pristine RegExp.prototype with the builtin exec + flag getters
        // still in place, the guard holds without walking the chain or building a
        // descriptor per name. Anything off this path (own shadowing prop,
        // re-pointed __proto__, subclass) takes the full spec walk below.
        if (IsPristine(realm, re))
        {
            return true;
        }

        // The fast paths write lastIndex without the Set that throws when it
        // is read-only; the pristine shape above has it writable.
        return ResolvesToBuiltin(re, "exec", realm.RegExpBuiltinExec, accessor: false)
            && ResolvesToBuiltin(re, "global", realm.RegExpGlobalGetter, accessor: true)
            && ResolvesToBuiltin(re, "unicode", realm.RegExpUnicodeGetter, accessor: true)
            && re.GetOwnPropertyDescriptor("lastIndex") is { Writable: true };
    }

    private static bool IsPristine(JsRealm realm, JsRegExp re)
        => re.HasPristineShape && ReferenceEquals(re.GetPrototypeOf(), realm.RegExpPrototype)
            && ProtoBuiltinsIntact(realm);

    // exec/global/unicode on RegExp.prototype still resolve to the builtins. The
    // prototype is dictionary-mode, so each lookup is a single hash probe with no
    // descriptor build beyond the returned struct; no prototype-chain walk.
    private static bool ProtoBuiltinsIntact(JsRealm realm)
    {
        // Steady state: the structural prototype-mutation epoch is unchanged
        // since we last confirmed the builtins intact. global/unicode are
        // accessors and exec is a method on RegExp.prototype; the only ways to
        // disturb them — defineProperty, delete, or migrating the prototype —
        // all bump ProtoEpoch. The single exception is a plain value
        // reassignment of the exec data property (`RegExp.prototype.exec = f`),
        // which rewrites a dictionary slot in place without a structural change,
        // so we re-probe exec (one hash lookup) even on an epoch hit. (We can't
        // make that write bump the epoch without adding cost to the very hot
        // generic dictionary-mode Set path, which globals in eval scope hit.)
        int epoch = JsObject.ProtoEpoch;
        if (epoch == realm.RegExpGuardCachedEpoch)
        {
            return realm.RegExpGuardCachedIntact && ExecStillBuiltin(realm);
        }

        bool fresh = ComputeProtoBuiltinsIntact(realm, realm.RegExpPrototype);
        realm.RegExpGuardCachedEpoch = epoch;
        realm.RegExpGuardCachedIntact = fresh;
        return fresh;
    }

    private static bool ExecStillBuiltin(JsRealm realm)
    {
        if (realm.RegExpPrototype.DictionaryProperties is { } map)
        {
            if (!map.TryGetDataAt(realm.RegExpExecIndex, realm.RegExpExecLayout, out var exec))
            {
                var index = map.IndexOf("exec");
                if (index < 0 || !map.TryGetDataAt(index, map.Layout, out exec))
                {
                    return false;
                }

                realm.RegExpExecIndex = index;
                realm.RegExpExecLayout = map.Layout;
            }

            return exec.IsObject && ReferenceEquals(exec.AsObject, realm.RegExpBuiltinExec);
        }

        var ed = realm.RegExpPrototype.GetOwnPropertyDescriptor("exec");
        return ed is { IsAccessor: false } d && d.Value.IsObject
            && ReferenceEquals(d.Value.AsObject, realm.RegExpBuiltinExec);
    }

    private static bool ComputeProtoBuiltinsIntact(JsRealm realm, JsObject p)
    {
        if (!ExecStillBuiltin(realm))
        {
            return false;
        }

        var g = p.GetOwnPropertyDescriptor("global");
        if (g is not { IsAccessor: true } gd || !ReferenceEquals(gd.Getter, realm.RegExpGlobalGetter))
        {
            return false;
        }

        var u = p.GetOwnPropertyDescriptor("unicode");
        if (u is not { IsAccessor: true } ud || !ReferenceEquals(ud.Getter, realm.RegExpUnicodeGetter))
        {
            return false;
        }

        return true;
    }

    // Walk the own→prototype chain for `name`; the first object that owns it
    // wins. For an accessor property compare its getter to `expected`; for a
    // data property compare its value's object. Returns false if not found or
    // if it is the wrong kind, so a deleted/overridden slot fails the guard.
    private static bool ResolvesToBuiltin(JsObject start, string name, JsObject? expected, bool accessor)
    {
        if (expected is null)
        {
            return false;
        }

        for (var o = (JsObject?)start; o is not null; o = o.GetPrototypeOf())
        {
            // A proxy's traps would observe lookups that the spec path does
            // not make, so only the spec path may resolve through one.
            if (o is JsProxy)
            {
                return false;
            }

            var d = o.GetOwnPropertyDescriptor(name);
            if (d is null)
            {
                continue;
            }

            var desc = d.Value;
            if (accessor)
            {
                return desc.IsAccessor && ReferenceEquals(desc.Getter, expected);
            }

            return !desc.IsAccessor && desc.Value.IsObject && ReferenceEquals(desc.Value.AsObject, expected);
        }
        return false;
    }

    /// <summary>§22.2.7.3 AdvanceStringIndex for a ToLength index, which may
    /// lie past the end of the string.</summary>
    internal static double AdvanceLastIndex(string s, double index, bool unicode)
        => index >= s.Length ? index + 1 : AdvanceStringIndex(s, (int)index, unicode);

    // §22.2.7.3 AdvanceStringIndex — step over a full code point when the
    // `unicode` flag is set and `index` sits on a leading surrogate.
    internal static int AdvanceStringIndex(string s, int index, bool unicode)
    {
        if (!unicode || index + 1 >= s.Length)
        {
            return index + 1;
        }

        var first = s[index];
        if (first < 0xD800 || first > 0xDBFF)
        {
            return index + 1;
        }

        var second = s[index + 1];
        if (second < 0xDC00 || second > 0xDFFF)
        {
            return index + 1;
        }

        return index + 2;
    }

    // §22.2.6.9 RegExp.prototype [ @@matchAll ] ( string ). Returns a
    // RegExpStringIterator (the same iterator String.prototype.matchAll
    // builds), so delegating String#matchAll through this method preserves the
    // iterator shape (Array.isArray(...) === false) the spec mandates.
    private static JsValue SymbolMatchAll(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        // §22.2.6.9 — fully generic: any Object receiver; the matcher is
        // species-constructed from (R, flags-string) with every read
        // observable; the global TypeError belongs to String.prototype
        // .matchAll, NOT here.
        if (!thisV.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("RegExp.prototype[Symbol.matchAll] called on non-object"));
        }

        var r = thisV.AsObject;
        var vm = realm.ActiveVm;
        var s = AbstractOperations.ToStringJs(vm, args.Length > 0 ? args[0] : JsValue.Undefined);
        var species = AbstractOperations.SpeciesConstructor(realm, r, realm.RegExpConstructor!);
        var flags = AbstractOperations.ToStringJs(vm, AbstractOperations.Get(vm, r, "flags"));
        var matcherV = AbstractOperations.ConstructInRealm(realm, species, new[] { thisV, JsValue.String(flags) }, newTarget: null);

        if (!matcherV.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Constructed matcher is not an object"));
        }

        var matcher = matcherV.AsObject;
        var lastIndex = ToLengthObservable(realm, AbstractOperations.Get(vm, r, "lastIndex"));
        SetLastIndexOrThrow(realm, matcher, lastIndex);
        var global = flags.Contains('g');
        var unicode = flags.Contains('u') || flags.Contains('v');
        return JsValue.Object(new JsRegExpStringIterator(realm, matcher, s, global, unicode));
    }

    // §22.2.7.1 RegExpExec ( R, S ): read R.exec; if callable, call it and
    // require an Object-or-null result; otherwise fall back to the built-in
    // RegExp.prototype.exec. Honoring the user-visible `exec` property is what
    // lets a subclass / monkeypatched exec drive @@replace/@@match/@@split —
    // core-js feature-detects this delegation (DELEGATES_TO_EXEC) and installs
    // a recursing polyfill when it is missing.
    internal static JsValue RegExpExec(JsRealm realm, JsObject r, string s)
    {
        var vm = realm.ActiveVm;
        var exec = AbstractOperations.Get(vm, r, "exec");
        if (AbstractOperations.IsCallable(exec))
        {
            var result = AbstractOperations.Call(vm, exec, JsValue.Object(r),
                new[] { JsValue.String(s) });
            if (!result.IsObject && !result.IsNull)
            {
                throw new JsThrow(realm.NewTypeError(
                    "RegExp exec method returned something other than an Object or null"));
            }

            return result;
        }
        // Fallback: must be a real RegExp to run the built-in.
        if (r is not JsRegExp)
        {
            throw new JsThrow(realm.NewTypeError("RegExp#exec called on incompatible receiver"));
        }

        return Exec(realm, JsValue.Object(r), new[] { JsValue.String(s) });
    }

    private static JsValue SymbolReplace(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        // §22.2.6.11 RegExp.prototype[@@replace]. `this` must be an Object but
        // need not be a genuine RegExp (it can be a user object whose `exec`
        // and `global` we read), so we do not RequireRegExp here.
        if (!thisV.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("RegExp.prototype[Symbol.replace] called on non-object"));
        }

        var s = AbstractOperations.ToStringJs(realm.ActiveVm, args.Length > 0 ? args[0] : JsValue.Undefined);
        var replacement = args.Length > 1 ? args[1] : JsValue.Undefined;
        if (thisV.AsObject is JsRegExp re)
        {
            return ReplaceString(realm, re, s, replacement);
        }

        bool functional = AbstractOperations.IsCallable(replacement);
        string replStr = functional ? null! : AbstractOperations.ToStringJs(realm.ActiveVm, replacement);
        return ReplaceGeneric(realm, thisV.AsObject, s, replacement, replStr, ReadFlags(realm, thisV.AsObject));
    }

    /// <summary>Direct entry for a genuine RegExp receiver — used by @@replace
    /// and by <c>String.prototype.replace</c>'s fast path so a
    /// <c>str.replace(/re/, "...")</c> call skips the @@replace lookup, the
    /// per-call argument array, and the native Call dispatch. Takes the
    /// span-based fast path when nothing is overridden, else the generic loop.</summary>
    internal static JsValue ReplaceString(JsRealm realm, JsRegExp re, string s, JsValue replacement)
    {
        bool functional = AbstractOperations.IsCallable(replacement);
        string replStr = functional ? null! : AbstractOperations.ToStringJs(realm.ActiveVm, replacement);
        var flags = ReadFlags(realm, re);
        // A non-global replace reads lastIndex through ToLength, which runs
        // user code for a non-Number value; only the generic path does that.
        if ((re.Flags & RegexFlags.Sticky) == 0 && re.Compiled.NamedCaptures.Count == 0
            && IsFastFlags(realm, re, flags)
            && ((re.Flags & RegexFlags.Global) != 0 || re.Get("lastIndex").IsNumber))
        {
            return ReplaceFast(realm, re, s, replacement, functional, replStr);
        }
        return ReplaceGeneric(realm, re, s, replacement, replStr, flags);
    }

    // §22.2.6.11 generic path — honors a user-overridden exec or a non-RegExp
    // receiver: gathers matches via RegExpExec, then applies GetSubstitution.
    // replStr is null for a callable replacement; the caller has already
    // coerced it and read flags, in that order (§22.2.6.11 steps 6 and 7).
    private static JsValue ReplaceGeneric(JsRealm realm, JsObject rx, string s, JsValue replacement, string? replStr, string flags)
    {
        var vm = realm.ActiveVm;
        bool functional = replStr is null;
        bool global = flags.Contains('g');
        bool flagsFullUnicode = flags.Contains('u') || flags.Contains('v');
        if (global)
        {
            SetLastIndexOrThrow(realm, rx, 0);
        }

        // Step 14: gather every match through RegExpExec (which calls rx.exec).
        List<JsObject>? results = null;
        while (true)
        {
            var result = RegExpExec(realm, rx, s);
            if (result.IsNull)
            {
                break;
            }

            (results ??= new List<JsObject>(global ? 4 : 1)).Add(result.AsObject);
            if (!global)
            {
                break;
            }
            // Empty-match advance (§22.2.6.11 step 14.d.iii).
            var resObj = result.AsObject;
            var matchStr = AbstractOperations.ToStringJs(vm, AbstractOperations.Get(vm, resObj, "0"));
            if (matchStr.Length == 0)
            {
                var li = ToLengthObservable(realm, AbstractOperations.Get(vm, rx, "lastIndex"));
                SetLastIndexOrThrow(realm, rx, AdvanceLastIndex(s, li, flagsFullUnicode));
            }
        }

        if (results is null)
        {
            return JsValue.String(s);
        }

        var sb = new StringBuilder(s.Length);
        int nextSourcePosition = 0;
        foreach (var resObj in results)
        {
            // Step 14: every read off the (possibly user-built) result object
            // and every coercion is observable, in spec order.
            int nCaptures = System.Math.Max(0,
                (int)ToLengthObservable(realm, AbstractOperations.Get(vm, resObj, "length")) - 1);
            var matched = AbstractOperations.ToStringJs(vm, AbstractOperations.Get(vm, resObj, "0"));
            int matchLength = matched.Length;
            var rawIndex = ToIntegerObservable(realm, AbstractOperations.Get(vm, resObj, "index"));
            int position = (int)System.Math.Max(0, System.Math.Min(rawIndex, s.Length));
            var captures = JsVm.RentArgs(nCaptures);
            try
            {
                for (var n = 1; n <= nCaptures; n++)
                {
                    var cap = AbstractOperations.Get(vm, resObj, JsArray.IndexToString((uint)n));
                    captures[n - 1] = cap.IsUndefined ? JsValue.Undefined : JsValue.String(AbstractOperations.ToStringJs(vm, cap));
                }
                var namedCaptures = AbstractOperations.Get(vm, resObj, "groups");

                // An overridden exec can return overlapping matches. Their
                // replacers and property reads are still observable.
                var include = position >= nextSourcePosition;
                var target = include ? sb : new StringBuilder();
                if (include)
                {
                    sb.Append(s, nextSourcePosition, position - nextSourcePosition);
                    nextSourcePosition = position + matchLength;
                }

                if (functional)
                {
                    var args = JsVm.RentArgs(nCaptures + (namedCaptures.IsUndefined ? 3 : 4));
                    try
                    {
                        args[0] = JsValue.String(matched);
                        captures.CopyTo(args, 1);
                        args[nCaptures + 1] = JsValue.Number(position);
                        args[nCaptures + 2] = JsValue.String(s);
                        if (!namedCaptures.IsUndefined)
                        {
                            args[nCaptures + 3] = namedCaptures;
                        }

                        var r = AbstractOperations.Call(vm, replacement, JsValue.Undefined, args);
                        target.Append(AbstractOperations.ToStringJs(vm, r));
                    }
                    finally
                    {
                        JsVm.ReturnArgs(args);
                    }
                }
                else
                {
                    // ToObject(groups) must run even when "$<" never appears.
                    if (!namedCaptures.IsUndefined)
                    {
                        namedCaptures = JsValue.Object(AbstractOperations.ToObject(realm, namedCaptures));
                    }

                    AppendSubstitution(realm, target, replStr!, matched, s, position, captures, namedCaptures);
                }
                StringCtor.CheckLength(realm, target);
            }
            finally
            {
                JsVm.ReturnArgs(captures);
            }
        }
        if (nextSourcePosition < s.Length)
        {
            sb.Append(s, nextSourcePosition, s.Length - nextSourcePosition);
        }

        return JsValue.String(sb.ToString());
    }

    // Fast @@replace for a built-in, non-sticky RegExp with no named captures.
    // One forward scan via ExecSpans; the result is assembled in a single
    // StringBuilder with no per-match allocation (no exec-result object, no
    // captures list, no property-bag reads). Observable behavior is identical to
    // the generic loop above for this class of receiver.
    private static JsValue ReplaceFast(JsRealm realm, JsRegExp re, string s, JsValue replacement, bool functional, string? replStr)
    {
        var vm = realm.ActiveVm;
        bool global = (re.Flags & RegexFlags.Global) != 0;
        bool fullUnicode = (re.Flags & RegexFlags.Unicode) != 0;
        int captureCount = re.Compiled.CaptureCount;
        // §22.2.6.11 step 12: a global replace sets lastIndex to 0 (and the
        // built-in scan leaves it 0 after the terminal no-match). Non-global,
        // non-sticky exec never touches lastIndex. The pristine-shape case (the
        // norm: this method is only reached when the builtin guard held) writes
        // slot 0 directly, skipping the generic setter's name lookup.
        if (global)
        {
            if (re.HasPristineShape)
            {
                re.ResetLastIndexFast();
            }
            else
            {
                re.LastIndex = 0;
            }
        }

        var substitute = replStr?.Contains('$') == true;
        // Even a pattern matching every boundary fits in the cached offsets.
        // Stream longer inputs to avoid an unbounded table of matches.
        if (global && !functional && !substitute && s.Length < MaxCachedBounds / 2)
        {
            return ReplaceLiteral(realm, re, s, replStr!, fullUnicode);
        }

        var width = 2 * (captureCount + 1);
        var spans = ArrayPool<int>.Shared.Rent(width);
        try
        {
            StringBuilder? sb = null;
            var nextSourcePosition = 0;
            var pos = 0;
            var used = 0;
            while (pos <= s.Length)
            {
                // A callback can recompile the expression. Write each match
                // directly into the snapshot and call script only after the scan.
                if (spans.Length - used < width)
                {
                    var larger = ArrayPool<int>.Shared.Rent(checked(used + width));
                    spans.AsSpan(0, used).CopyTo(larger);
                    ArrayPool<int>.Shared.Return(spans);
                    spans = larger;
                }

                var match = spans.AsSpan(used, width);
                if (!MatchSpans(realm, re, s, pos, match))
                {
                    break;
                }

                int matchStart = match[0], matchEnd = match[1];
                if (functional)
                {
                    used += width;
                }
                else
                {
                    sb ??= new StringBuilder(s.Length + 16);
                    sb.Append(s, nextSourcePosition, matchStart - nextSourcePosition);
                    if (substitute)
                    {
                        AppendSubstitutionFast(realm, sb, replStr!, s, match);
                    }
                    else
                    {
                        sb.Append(replStr);
                    }
                    StringCtor.CheckLength(realm, sb);
                    nextSourcePosition = matchEnd;
                }

                if (!global)
                {
                    break;
                }

                pos = matchStart == matchEnd ? AdvanceStringIndex(s, matchEnd, fullUnicode) : matchEnd;
            }

            for (var i = 0; i < used; i += width)
            {
                var match = spans.AsSpan(i, width);
                var replacementText = CallReplaceFn(vm, replacement, s, match, captureCount);
                sb ??= new StringBuilder(s.Length + 16);
                sb.Append(s, nextSourcePosition, match[0] - nextSourcePosition);
                sb.Append(replacementText);
                StringCtor.CheckLength(realm, sb);
                nextSourcePosition = match[1];
            }

            if (sb is null)
            {
                return JsValue.String(s);
            }

            sb.Append(s, nextSourcePosition, s.Length - nextSourcePosition);
            StringCtor.CheckLength(realm, sb);
            return JsValue.String(sb.ToString());
        }
        finally
        {
            ArrayPool<int>.Shared.Return(spans);
        }
    }

    private static JsValue ReplaceLiteral(JsRealm realm, JsRegExp re, string s, string text, bool fullUnicode)
    {
        var bounds = RentBounds();
        try
        {
            re.Compiled.ExecAll(s, 0, fullUnicode, bounds);
            if (bounds.Count == 0)
            {
                return JsValue.String(s);
            }

            var length = s.Length + (long)(bounds.Count / 2) * text.Length;
            for (var i = 0; i < bounds.Count; i += 2)
            {
                length -= bounds[i + 1] - bounds[i];
            }

            if (length > JsValue.MaxStringLength)
            {
                throw new JsThrow(realm.NewRangeError("Invalid string length"));
            }

            return JsValue.String(string.Create((int)length, (s, text, bounds), static (output, state) =>
            {
                var (s, text, bounds) = state;
                var start = 0;
                for (var i = 0; i < bounds.Count; i += 2)
                {
                    var prefix = s.AsSpan(start, bounds[i] - start);
                    prefix.CopyTo(output);
                    text.CopyTo(output[prefix.Length..]);
                    output = output[(prefix.Length + text.Length)..];
                    start = bounds[i + 1];
                }
                s.AsSpan(start).CopyTo(output);
            }));
        }
        catch (RegexBacktrackLimitException ex)
        {
            throw new JsThrow(realm.NewRangeError(ex.Message));
        }
        finally
        {
            ReturnBounds(bounds);
        }
    }

    private static string CallReplaceFn(JsVm? vm, JsValue replacement, string s, ReadOnlySpan<int> spans, int captureCount)
    {
        var args = JsVm.RentArgs(captureCount + 3);
        try
        {
            for (var c = 0; c <= captureCount; c++)
            {
                int start = spans[2 * c], end = spans[2 * c + 1];
                args[c] = start < 0 ? JsValue.Undefined : JsValue.Substring(s, start, end - start);
            }
            args[captureCount + 1] = JsValue.Number(spans[0]);
            args[captureCount + 2] = JsValue.String(s);
            return AbstractOperations.ToStringJs(vm, AbstractOperations.Call(vm, replacement, JsValue.Undefined, args));
        }
        finally
        {
            JsVm.ReturnArgs(args);
        }
    }

    // §22.2.6.11.1 GetSubstitution working directly off match spans + the source
    // string (no captures list, no exec-result object). $<name> is treated as
    // literal — the fast path only runs when the regex has no named captures.
    private static void AppendSubstitutionFast(JsRealm realm, StringBuilder sb, string replacement, string str, ReadOnlySpan<int> spans)
    {
        // A token can copy at most the entire input. Measure only when
        // that upper bound can exceed the remaining string capacity.
        var remaining = JsValue.MaxStringLength - sb.Length;
        if ((long)replacement.Length * Math.Max(1, str.Length) > remaining
            && SubstituteFast(null, replacement, str, spans) > remaining)
        {
            throw new JsThrow(realm.NewRangeError("Invalid string length"));
        }

        SubstituteFast(sb, replacement, str, spans);
    }

    /// <summary>Appends the substitution to <paramref name="sb"/>, or only
    /// measures it when <paramref name="sb"/> is null. Returns its length.</summary>
    private static long SubstituteFast(StringBuilder? sb, string replacement, string str, ReadOnlySpan<int> spans)
    {
        long length = 0;
        int matchStart = spans[0], matchEnd = spans[1];
        int captureCount = spans.Length / 2 - 1;
        for (var i = 0; i < replacement.Length; i++)
        {
            if (replacement[i] != '$' || i + 1 >= replacement.Length) { Put(sb, ref length, replacement, i, 1); continue; }
            var next = replacement[i + 1];
            switch (next)
            {
                case '$': Put(sb, ref length, replacement, i, 1); i++; break;
                case '&': Put(sb, ref length, str, matchStart, matchEnd - matchStart); i++; break;
                case '`': Put(sb, ref length, str, 0, matchStart); i++; break;
                case '\'': Put(sb, ref length, str, matchEnd, str.Length - matchEnd); i++; break;
                // No named captures here, so $<name> is literal $<name> (GetSubstitution
                // §22.2.6.11.1: refReplacement is "$<" when namedCaptures is undefined).
                // Emit "$<" and let the loop copy the rest of the token verbatim — emitting
                // only "$" would drop the "<" and corrupt the replacement (e.g. "$<x>"→"$x>").
                case '<': Put(sb, ref length, replacement, i, 2); i++; break;
                default:
                    if (next >= '0' && next <= '9')
                    {
                        int n = next - '0';
                        int consumed = 1;
                        if (i + 2 < replacement.Length && replacement[i + 2] >= '0' && replacement[i + 2] <= '9')
                        {
                            var n2 = n * 10 + (replacement[i + 2] - '0');
                            if (n2 >= 1 && n2 <= captureCount) { n = n2; consumed = 2; }
                        }
                        if (n >= 1 && n <= captureCount)
                        {
                            int cs = spans[2 * n], ce = spans[2 * n + 1];
                            if (cs >= 0)
                            {
                                Put(sb, ref length, str, cs, ce - cs);
                            }

                            i += consumed;
                        }
                        else { Put(sb, ref length, replacement, i, 2); i++; }
                    }
                    else { Put(sb, ref length, replacement, i, 2); i++; }
                    break;
            }
        }

        return length;
    }

    private static void Put(StringBuilder? sb, ref long length, string source, int start, int count)
    {
        length += count;
        sb?.Append(source, start, count);
    }

    private static double ToLengthLocal(JsValue v)
    {
        var n = JsValue.ToNumber(v);
        if (double.IsNaN(n) || n <= 0)
        {
            return 0;
        }

        return System.Math.Min(System.Math.Floor(n), 9007199254740991d);
    }

    // §22.2.6.11.1 GetSubstitution — operates on the captures list + namedCaptures
    // object pulled from the exec result, per spec (not on the raw RegexMatch).
    private static void AppendSubstitution(JsRealm realm, StringBuilder sb, string replacement, string matched,
        string str, int position, ReadOnlySpan<JsValue> captures, JsValue namedCaptures)
    {
        if (!replacement.Contains('$'))
        {
            sb.Append(replacement);
            return;
        }

        var vm = realm.ActiveVm;
        int tailPos = position + matched.Length;
        int m = captures.Length;
        for (var i = 0; i < replacement.Length; i++)
        {
            if (replacement[i] != '$' || i + 1 >= replacement.Length)
            {
                sb.Append(replacement[i]);
                continue;
            }
            var next = replacement[i + 1];
            switch (next)
            {
                case '$': sb.Append('$'); i++; break;
                case '&': sb.Append(matched); i++; break;
                case '`': sb.Append(str, 0, position); i++; break;
                case '\'':
                    // A user exec can report a match that ends past the string.
                    if (tailPos < str.Length)
                    {
                        sb.Append(str, tailPos, str.Length - tailPos);
                    }

                    i++;
                    break;
                case '<':
                    {
                        // Named captures only honored when groups is not undefined
                        // (§22.2.6.11.1 step 11). Otherwise "$<" is literal —
                        // emit both chars so the '<' isn't swallowed.
                        if (namedCaptures.IsUndefined) { sb.Append('$').Append('<'); i++; break; }
                        var close = replacement.IndexOf('>', i + 2);
                        if (close < 0) { sb.Append('$').Append('<'); i++; break; }
                        var name = replacement.Substring(i + 2, close - (i + 2));
                        var cap = AbstractOperations.Get(vm, namedCaptures.AsObject, name);
                        if (!cap.IsUndefined)
                        {
                            sb.Append(AbstractOperations.ToStringJs(vm, cap));
                        }

                        i = close;
                        break;
                    }
                default:
                    if (next >= '0' && next <= '9')
                    {
                        int n = next - '0';
                        int consumed = 1;
                        if (i + 2 < replacement.Length && replacement[i + 2] >= '0' && replacement[i + 2] <= '9')
                        {
                            var n2 = n * 10 + (replacement[i + 2] - '0');
                            if (n2 >= 1 && n2 <= m) { n = n2; consumed = 2; }
                        }
                        if (n >= 1 && n <= m)
                        {
                            var cap = captures[n - 1];
                            if (!cap.IsUndefined)
                            {
                                sb.Append(JsValue.ToStringValue(cap));
                            }

                            i += consumed;
                        }
                        else
                        {
                            sb.Append('$').Append(next);
                            i++;
                        }
                    }
                    else
                    {
                        sb.Append('$').Append(next);
                        i++;
                    }
                    break;
            }

            StringCtor.CheckLength(realm, sb);
        }
    }

    private static JsValue SymbolSearch(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        // §22.2.6.12 — generic over any Object receiver: lastIndex is
        // saved/zeroed/restored through OBSERVABLE property ops and the match
        // runs through RegExpExec (honoring a user exec).
        if (!thisV.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("RegExp.prototype[Symbol.search] called on non-object"));
        }

        var vm0 = realm.ActiveVm;
        var s = AbstractOperations.ToStringJs(vm0, args.Length > 0 ? args[0] : JsValue.Undefined);
        // The fast path saves lastIndex as a number; any other value must be
        // restored as the same value, which only the generic path does.
        if (thisV.AsObject is JsRegExp fastRe && IsBuiltinExecAndFlags(realm, fastRe)
            && fastRe.Get("lastIndex").IsNumber)
        {
            var savedLastIndex = fastRe.LastIndex;
            fastRe.LastIndex = 0;
            var m = MatchAt(realm, fastRe, s, 0);
            fastRe.LastIndex = savedLastIndex;
            return JsValue.Number(m is null ? -1 : m.Start);
        }

        var rx = thisV.AsObject;
        var vm = realm.ActiveVm;
        // §22.2.6.12: save/zero/restore lastIndex with SameValue comparisons
        // (-0 must be written back over +0) and throwing Sets.
        var previous = AbstractOperations.Get(vm, rx, "lastIndex");
        if (!SameValueJs(previous, JsValue.Number(0)))
        {
            SetLastIndexOrThrow(realm, rx, 0);
        }

        var result = RegExpExec(realm, rx, s);
        var current = AbstractOperations.Get(vm, rx, "lastIndex");
        if (!SameValueJs(current, previous))
        {
            if (!AbstractOperations.Set(vm, rx, "lastIndex", previous))
            {
                throw new JsThrow(realm.NewTypeError("Cannot assign to read only property 'lastIndex'"));
            }
        }

        return result.IsNull
            ? JsValue.Number(-1)
            : AbstractOperations.Get(vm, result.AsObject, "index");
    }

    private static JsValue SymbolSplit(JsRealm realm, JsValue thisV, JsValue[] args)
    {
        if (!thisV.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("RegExp.prototype[Symbol.split] called on non-object"));
        }

        // §22.2.6.14 steps 3 and 4: S, then the species constructor.
        var s = AbstractOperations.ToStringJs(realm.ActiveVm, args.Length > 0 ? args[0] : JsValue.Undefined);
        var species = AbstractOperations.SpeciesConstructor(realm, thisV.AsObject, realm.RegExpConstructor!);

        // The fast path stands in for constructing %RegExp%. It also requires
        // a Number/undefined limit, whose ToUint32 runs no user code, and no
        // own @@match, which IsRegExp in the splitter construction reads. A
        // sticky receiver's compiled matcher is anchored, but the fast loop
        // needs a forward search; the splitter is sticky either way.
        var flags = ReadFlags(realm, thisV.AsObject);
        var limitArg = args.Length > 1 ? args[1] : JsValue.Undefined;
        if (thisV.AsObject is not JsRegExp re || !ReferenceEquals(species.AsObject, realm.RegExpConstructor)
            || (re.Flags & RegexFlags.Sticky) != 0
            || !IsFastFlags(realm, re, flags)
            || !MatchKeyIsInert(re)
            || !(limitArg.IsUndefined || limitArg.IsNumber))
        {
            return GenericSymbolSplit(realm, thisV.AsObject, s, species, flags, limitArg);
        }

        var limit = limitArg.IsUndefined ? uint.MaxValue : ToUint32Observable(realm, limitArg);
        var arr = new JsArray(realm);
        if (limit == 0)
        {
            return JsValue.Object(arr);
        }

        int captureCount = re.Compiled.CaptureCount;
        bool unicode = (re.Flags & RegexFlags.Unicode) != 0;
        int bufLen = 2 * (captureCount + 1);
        var spanBuffer = ArrayPool<int>.Shared.Rent(bufLen);
        try
        {
            if (s.Length == 0)
            {
                // Per spec, if pattern matches empty string return [], else [""].
                if (!MatchSpans(realm, re, s, 0, spanBuffer))
                {
                    arr.Push(JsValue.String(string.Empty));
                }

                return JsValue.Object(arr);
            }
            int pos = 0;
            int prev = 0;
            while (pos < s.Length)
            {
                // The spec tries positions below the length only.
                if (!MatchSpans(realm, re, s, pos, spanBuffer) || spanBuffer[0] >= s.Length)
                {
                    break;
                }

                int matchStart = spanBuffer[0], matchEnd = spanBuffer[1];
                if (matchEnd == prev)
                {
                    pos = AdvanceStringIndex(s, pos, unicode);
                    continue;
                }
                arr.Push(JsValue.Substring(s, prev, matchStart - prev));
                if (arr.Length >= limit)
                {
                    return JsValue.Object(arr);
                }
                // Push captures — substring only for participating groups.
                for (var i = 1; i <= captureCount; i++)
                {
                    int gs = spanBuffer[i * 2];
                    int ge = spanBuffer[i * 2 + 1];
                    arr.Push(gs < 0 ? JsValue.Undefined : JsValue.Substring(s, gs, ge - gs));
                    if (arr.Length >= limit)
                    {
                        return JsValue.Object(arr);
                    }
                }
                prev = matchEnd;
                pos = matchEnd;
            }
            arr.Push(JsValue.Substring(s, prev, s.Length - prev));
            return JsValue.Object(arr);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(spanBuffer);
        }
    }

    // ------------------------------------------------------------------
    //                          Helpers
    // ------------------------------------------------------------------

    /// <summary>Compile a JS pattern string with default flags. Used by
    /// String.prototype methods to coerce non-RegExp first arguments.</summary>
    public static JsRegExp Create(JsRealm realm, string source, string flags = "")
    {
        if (!RegexFlagParser.TryParse(flags, out var f, out var err))
        {
            throw new JsThrow(realm.NewSyntaxError(err!));
        }

        CompiledRegex compiled;
        try
        {
            compiled = realm.RegexMatcherCache.GetOrCompile(source, f);
        }
        catch (RegexSyntaxException ex)
        {
            throw new JsThrow(realm.NewSyntaxError($"Invalid regular expression: /{source}/: {ex.Message}"));
        }
        return new JsRegExp(realm, compiled, legacyFeaturesEnabled: true);
    }

    public static bool IsRegExp(JsValue v) => v.IsObject && v.AsObject is JsRegExp;

    /// <summary>§7.2.6 IsRegExp — the OBSERVABLE form: a @@match property that
    /// coerces truthy makes any object "a RegExp"; only when @@match is
    /// undefined does the internal slot decide.</summary>
    public static bool IsRegExpSpec(JsRealm realm, JsValue v)
    {
        if (!v.IsObject)
        {
            return false;
        }

        var matchV = AbstractOperations.Get(realm.ActiveVm, v.AsObject, JsPropertyKey.Symbol(SymbolCtor.Match));
        if (!matchV.IsUndefined)
        {
            return JsValue.ToBoolean(matchV);
        }

        return v.AsObject is JsRegExp;
    }

    /// <summary>§22.2.6.14 slow path — species-constructed sticky splitter
    /// driven entirely through RegExpExec and observable lastIndex ops, for
    /// subclassed/patched receivers. The pristine-regexp fast path stays on
    /// the compiled matcher.</summary>
    private static JsValue GenericSymbolSplit(JsRealm realm, JsObject rx, string s, JsValue species, string flags, JsValue limitArg)
    {
        var vm = realm.ActiveVm;
        // §22.2.6.14 order after S, the species constructor and the flags
        // string: splitter construction, then the limit's ToUint32.
        var newFlags = flags.Contains('y') ? flags : flags + "y";
        var unicode = flags.Contains('u') || flags.Contains('v');

        var splitterV = AbstractOperations.ConstructInRealm(realm, species,
            new[] { JsValue.Object(rx), JsValue.String(newFlags) }, newTarget: null);
        if (!splitterV.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Constructed splitter is not an object"));
        }

        var splitter = splitterV.AsObject;
        var arr = new JsArray(realm);
        var limit = limitArg.IsUndefined ? uint.MaxValue : ToUint32Observable(realm, limitArg);
        if (limit == 0)
        {
            return JsValue.Object(arr);
        }

        if (s.Length == 0)
        {
            var z0 = RegExpExec(realm, splitter, s);
            if (z0.IsNull)
            {
                arr.Push(JsValue.String(s));
            }

            return JsValue.Object(arr);
        }

        int p = 0, q = 0;
        while (q < s.Length)
        {
            SetLastIndexOrThrow(realm, splitter, q);
            var z = RegExpExec(realm, splitter, s);
            if (z.IsNull)
            {
                q = AdvanceStringIndex(s, q, unicode);
                continue;
            }

            var e = (int)System.Math.Min(
                ToLengthObservable(realm, AbstractOperations.Get(vm, splitter, "lastIndex")),
                s.Length);
            if (e == p)
            {
                q = AdvanceStringIndex(s, q, unicode);
                continue;
            }

            arr.Push(JsValue.Substring(s, p, q - p));
            if (arr.Length >= limit)
            {
                return JsValue.Object(arr);
            }

            p = e;
            var zLen = (long)ToLengthObservable(realm, AbstractOperations.Get(vm, z.AsObject, "length"));
            for (var i = 1; i < zLen; i++)
            {
                arr.Push(AbstractOperations.Get(vm, z.AsObject, i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                if (arr.Length >= limit)
                {
                    return JsValue.Object(arr);
                }
            }

            q = p;
        }

        arr.Push(JsValue.Substring(s, p, s.Length - p));
        return JsValue.Object(arr);
    }

    // Constructing the splitter runs IsRegExp, which reads @@match. Only a
    // truthy data property inherited from a non-Proxy object, or none, keeps
    // that read free of user code and the receiver treated as a RegExp. Any
    // own @@match or a Proxy on the chain leaves the read to the generic path.
    private static bool MatchKeyIsInert(JsRegExp re)
    {
        if (re.GetOwnPropertyDescriptor(SymbolCtor.Match) is not null)
        {
            return false;
        }

        for (var o = re.GetPrototypeOf(); o is not null; o = o.GetPrototypeOf())
        {
            if (o is JsProxy)
            {
                return false;
            }

            if (o.GetOwnPropertyDescriptor(SymbolCtor.Match) is { } d)
            {
                return !d.IsAccessor && JsValue.ToBoolean(d.Value);
            }
        }

        return true;
    }

    private static JsRegExp RequireRegExp(JsRealm realm, JsValue v)
    {
        if (v.IsObject && v.AsObject is JsRegExp r)
        {
            return r;
        }

        throw new JsThrow(realm.NewTypeError("Method called on non-RegExp object"));
    }

    private static JsNativeFunction DefineFlagGetter(JsRealm realm, JsObject target, string name, RegexFlags flag)
    {
        return DefineGetter(realm, target, name, (thisV) =>
        {
            if (thisV.IsObject && thisV.AsObject is JsRegExp r)
            {
                return JsValue.Boolean((r.Flags & flag) != 0);
            }

            // §22.2.6: on %RegExp.prototype% itself the getter answers
            // undefined instead of throwing.
            if (thisV.IsObject && ReferenceEquals(thisV.AsObject, realm.RegExpPrototype))
            {
                return JsValue.Undefined;
            }

            throw new JsThrow(realm.NewTypeError($"Getter '{name}' called on non-RegExp"));
        });
    }

    private static JsNativeFunction DefineGetter(JsRealm realm, JsObject target, string name, System.Func<JsValue, JsValue> body)
    {
        var fn = new JsNativeFunction(realm, "get " + name, 0, (thisV, _) => body(thisV), isConstructor: false);
        target.DefineOwnProperty(name, PropertyDescriptor.Accessor(fn, null, enumerable: false, configurable: true));
        return fn;
    }

    private static void DefineSymbolMethod(JsRealm realm, JsObject target, JsSymbol key, string name, int length, System.Func<JsValue, JsValue[], JsValue> body)
    {
        var fn = new JsNativeFunction(realm, name, length, body, isConstructor: false);
        target.DefineOwnProperty(key, PropertyDescriptor.BuiltinMethod(JsValue.Object(fn)));
    }

    // ------------------------------------------------------------------
    //        Annex B legacy static accessors (RegExp.$1, lastMatch, …)
    // ------------------------------------------------------------------

    private static void RecordLegacyMatch(JsRealm realm, JsRegExp re, string input, int[] spanBuffer)
    {
        var state = realm.LegacyRegExpMatch;
        if (state is null || ReferenceEquals(state, JsRealm.LegacyMatchState.Empty))
        {
            state = new JsRealm.LegacyMatchState();
            realm.LegacyRegExpMatch = state;
        }

        state.Record(input, spanBuffer, re.Compiled.CaptureCount);
    }

    private static void InstallLegacyStatics(JsRealm realm, JsNativeFunction ctor)
    {
        JsRealm.LegacyMatchState Require(JsValue thisV)
        {
            // Legacy semantics: the receiver must be %RegExp% of THIS realm.
            if (!thisV.IsObject || !ReferenceEquals(thisV.AsObject, ctor))
            {
                throw new JsThrow(realm.NewTypeError("RegExp legacy static accessed on incompatible receiver"));
            }

            return realm.LegacyRegExpMatch ?? JsRealm.LegacyMatchState.Empty;
        }

        void Getter(string name, Func<JsRealm.LegacyMatchState, string> read, string? alias = null)
        {
            var get = new JsNativeFunction(realm, "get " + name, 0, (thisV, _) => JsValue.String(read(Require(thisV))));
            var desc = PropertyDescriptor.Accessor(get, null);
            ctor.DefineOwnProperty(name, desc);
            if (alias is not null)
            {
                ctor.DefineOwnProperty(alias, desc);
            }
        }

        // input / $_ — read-write.
        var inputGet = new JsNativeFunction(realm, "get input", 0, (thisV, _) => JsValue.String(Require(thisV).Input));
        var inputSet = new JsNativeFunction(realm, "set input", 1, (thisV, args) =>
        {
            var st = Require(thisV);
            var v = JsValue.ToStringValue(args.Length > 0 ? args[0] : JsValue.Undefined);
            if (ReferenceEquals(st, JsRealm.LegacyMatchState.Empty))
            {
                st = new JsRealm.LegacyMatchState();
                realm.LegacyRegExpMatch = st;
            }

            st.Input = v;
            return JsValue.Undefined;
        });
        var inputDesc = PropertyDescriptor.Accessor(inputGet, inputSet);
        ctor.DefineOwnProperty("input", inputDesc);
        ctor.DefineOwnProperty("$_", inputDesc);

        Getter("lastMatch", st => SafeSlice(st.Input, st.MatchStart, st.MatchEnd), "$&");
        Getter("lastParen", st =>
        {
            for (var i = st.CaptureCount - 1; i >= 0; i--)
            {
                if (st.Capture(i) is { } c)
                {
                    return c;
                }
            }

            return "";
        }, "$+");
        Getter("leftContext", st => SafeSlice(st.Input, 0, st.MatchStart), "$`");
        Getter("rightContext", st => SafeSlice(st.Input, st.MatchEnd, st.Input.Length), "$'");
        for (var n = 1; n <= 9; n++)
        {
            var idx = n - 1;
            Getter("$" + n.ToString(System.Globalization.CultureInfo.InvariantCulture),
                st => idx < st.CaptureCount ? st.Capture(idx) ?? "" : "");
        }

        static string SafeSlice(string input, int start, int end)
        {
            if (start < 0 || end < start || end > input.Length)
            {
                return "";
            }

            return input[start..end];
        }
    }
}
