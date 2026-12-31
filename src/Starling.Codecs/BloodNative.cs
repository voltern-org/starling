// SPDX-License-Identifier: Apache-2.0
#if STARLING_BLOOD_ENGINE
using System.Runtime.InteropServices;

namespace Starling.Codecs;

// Blood slices carry the element count immediately after the pointer.
// Zero is reserved for a trapped call. The caller can retry in managed code.
internal static partial class BloodNative
{
    private const string Library = "starling_engine";
    private static volatile bool s_available = true;

    [LibraryImport(Library, EntryPoint = "starling_css_math_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int EvaluateMath(int function, ReadOnlySpan<double> values, nuint count, Span<double> result, nuint length);

    internal static double? CssMath(int function, ReadOnlySpan<double> values)
    {
        try
        {
            double result = double.NaN;
            return s_available && !values.IsEmpty
                && EvaluateMath(function, values, (nuint)values.Length, new Span<double>(ref result), 1) == 1
                && !double.IsNaN(result) ? result : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_bidi_first_strong")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int FirstStrong(ReadOnlySpan<ushort> text, nuint length, ReadOnlySpan<int> changes, nuint count);

    internal static int? BidiFirstStrong(ReadOnlySpan<char> text, ReadOnlySpan<int> changes)
    {
        try
        {
            var result = s_available && !text.IsEmpty && !changes.IsEmpty
                ? FirstStrong(MemoryMarshal.Cast<char, ushort>(text), (nuint)text.Length, changes, (nuint)changes.Length) : 0;
            return result is >= 1 and <= 3 ? result : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_justify_steps")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int JustificationSteps(ReadOnlySpan<int> units, nuint length, Span<int> steps, nuint count,
        ReadOnlySpan<int> changes, nuint changeCount);

    internal static int? JustifySteps(ReadOnlySpan<int> units, Span<int> steps, ReadOnlySpan<int> changes)
    {
        try
        {
            var result = s_available && !units.IsEmpty && !changes.IsEmpty && units.Length == steps.Length
                ? JustificationSteps(units, (nuint)units.Length, steps, (nuint)steps.Length, changes, (nuint)changes.Length) : 0;
            return result > 0 ? result - 1 : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_font_adjust")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int FontAdjust(Span<double> values, nuint length, int mode);

    internal static bool TryCssFontAdjust(Span<double> values, int mode)
    {
        try
        {
            return s_available && !values.IsEmpty && FontAdjust(values, (nuint)values.Length, mode) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_supports_condition")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int SupportsCondition(ReadOnlySpan<byte> kinds, nuint length);

    internal static bool? CssSupportsCondition(ReadOnlySpan<byte> kinds)
    {
        try
        {
            return s_available && !kinds.IsEmpty ? Predicate(SupportsCondition(kinds, (nuint)kinds.Length)) : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_joining_edges")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ReadJoiningEdges(ReadOnlySpan<ushort> text, nuint length, ReadOnlySpan<int> changes, nuint count);

    internal static int? JoiningEdges(ReadOnlySpan<char> text, ReadOnlySpan<int> changes)
    {
        try
        {
            var result = s_available && !text.IsEmpty && !changes.IsEmpty
                ? ReadJoiningEdges(MemoryMarshal.Cast<char, ushort>(text), (nuint)text.Length, changes, (nuint)changes.Length) : 0;
            return result > 0 ? result - 1 : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_font_language")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int FontLanguage(ReadOnlySpan<ushort> tag, nuint length, ReadOnlySpan<ushort> rows, nuint tableLength);

    internal static int CssFontLanguage(ReadOnlySpan<char> tag, ReadOnlySpan<char> rows)
    {
        try
        {
            return s_available && !tag.IsEmpty && !rows.IsEmpty
                ? FontLanguage(MemoryMarshal.Cast<char, ushort>(tag), (nuint)tag.Length,
                    MemoryMarshal.Cast<char, ushort>(rows), (nuint)rows.Length) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_shape_breaks")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ShapeBreaks(ReadOnlySpan<int> clusters, nuint glyphs, Span<int> offsets, nuint count, int rtl);

    internal static bool? MapShapeBreaks(ReadOnlySpan<int> clusters, Span<int> offsets, bool rtl)
    {
        try
        {
            return s_available && !clusters.IsEmpty && !offsets.IsEmpty
                ? Predicate(ShapeBreaks(clusters, (nuint)clusters.Length, offsets, (nuint)offsets.Length, rtl ? 1 : 0)) : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_opentype_tag")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int OpenTypeTag(ReadOnlySpan<ushort> tag, nuint length, int language);

    internal static int CssOpenTypeTag(ReadOnlySpan<char> tag, int language)
    {
        try
        {
            return s_available && !tag.IsEmpty
                ? OpenTypeTag(MemoryMarshal.Cast<char, ushort>(tag), (nuint)tag.Length, language) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_quote_step")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial long AdvanceQuote(int depth, int action, int pairs);

    internal static (int Depth, int Index)? QuoteStep(int depth, int action, int pairs)
    {
        try
        {
            var result = s_available ? AdvanceQuote(depth, action, pairs) : 0;
            return result == 0 ? null : ((int)(result >> 32), (int)(result & uint.MaxValue) - 2);
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_quote_language")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int FindQuotationMarks(ReadOnlySpan<ushort> language, nuint languageLength,
        ReadOnlySpan<ushort> rows, nuint tableLength, int width);

    internal static int? QuoteLanguage(ReadOnlySpan<char> language, ReadOnlySpan<char> rows, int width)
    {
        try
        {
            var result = s_available && !language.IsEmpty && !rows.IsEmpty
                ? FindQuotationMarks(MemoryMarshal.Cast<char, ushort>(language), (nuint)language.Length,
                    MemoryMarshal.Cast<char, ushort>(rows), (nuint)rows.Length, width) : 0;
            return result switch { 0 => null, < 0 => -1, _ => result - 1 };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_font_features")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial long FontFeatures(ReadOnlySpan<ushort> name, nuint length);

    internal static long CssFontFeatures(ReadOnlySpan<char> name)
    {
        try
        {
            return s_available && !name.IsEmpty
                ? FontFeatures(MemoryMarshal.Cast<char, ushort>(name), (nuint)name.Length) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_text_decoration")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int TextDecoration(ReadOnlySpan<ushort> name, nuint length);

    internal static int CssTextDecoration(ReadOnlySpan<char> name)
    {
        try
        {
            return s_available && !name.IsEmpty
                ? TextDecoration(MemoryMarshal.Cast<char, ushort>(name), (nuint)name.Length) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_animation_sample_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int AnimationSample(Span<double> values, nuint length, int operation);

    internal static bool TryAnimationSample(Span<double> values, int operation)
    {
        try
        {
            return s_available && !values.IsEmpty && AnimationSample(values, (nuint)values.Length, operation) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_font_variant")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int FontVariant(ReadOnlySpan<ushort> name, nuint length);

    internal static int CssFontVariant(ReadOnlySpan<char> name)
    {
        try
        {
            return s_available && !name.IsEmpty
                ? FontVariant(MemoryMarshal.Cast<char, ushort>(name), (nuint)name.Length) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_trim_edge")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int TrimTextEdge(ReadOnlySpan<ushort> text, nuint length, int reverse, int mode);

    internal static (int Count, bool Continues)? TrimEdge(ReadOnlySpan<char> text, bool reverse, int mode)
    {
        try
        {
            var result = s_available && !text.IsEmpty
                ? TrimTextEdge(MemoryMarshal.Cast<char, ushort>(text), (nuint)text.Length, reverse ? 1 : 0, mode) : 0;
            return result == 0 ? null : (Math.Abs(result) - 1, result < 0);
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_flex_baselines_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int FlexBaselines(Span<double> items, nuint length);

    internal static bool TryFlexBaselines(Span<double> items)
    {
        try
        {
            return s_available && !items.IsEmpty && FlexBaselines(items, (nuint)items.Length) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_flex_prepare_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int FlexPrepare(Span<double> items, nuint length, double wrapLimit, double gap);

    internal static bool TryFlexPrepare(Span<double> items, double wrapLimit, double gap)
    {
        try
        {
            return s_available && !items.IsEmpty && FlexPrepare(items, (nuint)items.Length, wrapLimit, gap) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_flex_lengths_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int FlexLengths(Span<double> items, nuint length, double mainSize, double gapTotal);

    internal static bool TryFlexLengths(Span<double> items, double mainSize, double gapTotal)
    {
        try
        {
            return s_available && !items.IsEmpty && FlexLengths(items, (nuint)items.Length, mainSize, gapTotal) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_grid_auto_repeat_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int AutoRepeat(ReadOnlySpan<double> body, nuint length, ReadOnlySpan<double> measured,
        nuint measuredLength, double space, double gap, int minimum, int limit);

    internal static int? GridAutoRepeat(ReadOnlySpan<double> body, ReadOnlySpan<double> measured,
        double space, double gap, bool minimum, int limit)
    {
        try
        {
            var count = !s_available || body.IsEmpty ? 0 : AutoRepeat(body, (nuint)body.Length,
                measured.IsEmpty ? body : measured, (nuint)measured.Length, space, gap, minimum ? 1 : 0, limit);
            return count > 0 && count <= limit ? count : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_grid_distribute_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int GridDistribute(Span<double> sizes, nuint sizeCount, ReadOnlySpan<double> limits,
        nuint limitCount, Span<double> factors, nuint factorCount, double free);

    internal static bool TryGridDistribute(Span<double> sizes, ReadOnlySpan<double> limits, Span<double> factors, double free)
    {
        try
        {
            return s_available && !sizes.IsEmpty && sizes.Length == limits.Length && sizes.Length == factors.Length
                && GridDistribute(sizes, (nuint)sizes.Length, limits, (nuint)limits.Length, factors, (nuint)factors.Length, free) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_grid_lane_start_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int LaneStart(ReadOnlySpan<double> ends, nuint length, int span, int cursor, int reverse, double tolerance);

    internal static int? GridLaneStart(ReadOnlySpan<double> ends, int span, int cursor, bool reverse, double tolerance)
    {
        try
        {
            var start = s_available && !ends.IsEmpty
                ? LaneStart(ends, (nuint)ends.Length, span, cursor, reverse ? 1 : 0, tolerance) : 0;
            return start > 0 && start <= ends.Length ? start - 1 : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_pseudo_properties")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int PseudoProperties(ReadOnlySpan<ushort> property, nuint length);

    internal static int CssPseudoProperties(ReadOnlySpan<char> property)
    {
        try
        {
            return s_available && !property.IsEmpty
                ? PseudoProperties(MemoryMarshal.Cast<char, ushort>(property), (nuint)property.Length) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_language_valid")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int IsLanguage(ReadOnlySpan<ushort> tag, nuint length);

    internal static bool? LanguageValid(ReadOnlySpan<char> tag)
    {
        try
        {
            return s_available && !tag.IsEmpty
                ? Predicate(IsLanguage(MemoryMarshal.Cast<char, ushort>(tag), (nuint)tag.Length)) : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_language_matches")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int MatchLanguage(ReadOnlySpan<ushort> range, nuint rangeLength, ReadOnlySpan<ushort> tag, nuint tagLength);

    internal static bool? LanguageMatches(ReadOnlySpan<char> range, ReadOnlySpan<char> tag)
    {
        try
        {
            return s_available && !range.IsEmpty && !tag.IsEmpty
                ? Predicate(MatchLanguage(MemoryMarshal.Cast<char, ushort>(range), (nuint)range.Length,
                    MemoryMarshal.Cast<char, ushort>(tag), (nuint)tag.Length)) : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_attribute_value")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int MatchAttribute(ReadOnlySpan<ushort> actual, nuint actualLength,
        ReadOnlySpan<ushort> expected, nuint expectedLength, int operation, int fold);

    internal static bool? AttributeValue(ReadOnlySpan<char> actual, ReadOnlySpan<char> expected, int operation, bool fold)
    {
        try
        {
            return s_available && !actual.IsEmpty && !expected.IsEmpty
                ? Predicate(MatchAttribute(MemoryMarshal.Cast<char, ushort>(actual), (nuint)actual.Length,
                    MemoryMarshal.Cast<char, ushort>(expected), (nuint)expected.Length, operation, fold ? 1 : 0)) : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_class_prefix")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int MatchPrefix(ReadOnlySpan<ushort> classes, nuint classesLength,
        ReadOnlySpan<ushort> prefix, nuint prefixLength, int quirks);

    internal static bool? ClassPrefix(ReadOnlySpan<char> classes, ReadOnlySpan<char> prefix, bool quirks)
    {
        try
        {
            return s_available && !classes.IsEmpty && !prefix.IsEmpty
                ? Predicate(MatchPrefix(MemoryMarshal.Cast<char, ushort>(classes), (nuint)classes.Length,
                    MemoryMarshal.Cast<char, ushort>(prefix), (nuint)prefix.Length, quirks ? 1 : 0)) : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_selector_integer")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial long ParseSelectorInteger(ReadOnlySpan<ushort> digits, nuint length, int html);

    internal static long? SelectorInteger(ReadOnlySpan<char> digits, bool html)
    {
        try
        {
            var encoded = s_available && !digits.IsEmpty
                ? ParseSelectorInteger(MemoryMarshal.Cast<char, ushort>(digits), (nuint)digits.Length, html ? 1 : 0) : 0;
            return encoded switch { 0 => null, < 0 => -1, _ => encoded - 1 };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_named_pseudo")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int MatchNamedPseudo(ReadOnlySpan<byte> tokens, nuint length, int allowClasses);

    internal static bool? NamedPseudo(ReadOnlySpan<byte> tokens, bool allowClasses)
    {
        try
        {
            return s_available && !tokens.IsEmpty
                ? Predicate(MatchNamedPseudo(tokens, (nuint)tokens.Length, allowClasses ? 1 : 0)) : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_layer_names")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int LayerNames(ReadOnlySpan<byte> kinds, nuint length, int mode);

    internal static int CssLayerNames(ReadOnlySpan<byte> kinds, int mode)
    {
        try
        {
            return s_available && !kinds.IsEmpty ? LayerNames(kinds, (nuint)kinds.Length, mode) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_declaration_recovery")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int DeclarationRecovery(ReadOnlySpan<byte> kinds, nuint length, int mode);

    internal static int CssDeclarationRecovery(ReadOnlySpan<byte> kinds, int mode)
    {
        try
        {
            return s_available && !kinds.IsEmpty ? DeclarationRecovery(kinds, (nuint)kinds.Length, mode) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    private static bool? Predicate(int result) => result switch { 1 => true, 2 => false, _ => null };

    private static bool LoadFailure(Exception ex)
    {
        if (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            s_available = false;
            return true;
        }
        return false;
    }
}
#endif
