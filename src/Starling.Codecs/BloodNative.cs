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

    [LibraryImport(Library, EntryPoint = "starling_table_collapse_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int TableCollapse(Span<double> data, nuint length, double gap);

    internal static bool TryTableCollapse(Span<double> data, double gap)
    {
        try
        {
            return s_available && !data.IsEmpty && data.Length % 3 == 0
                && double.IsFinite(gap) && gap >= 0
                && TableCollapse(data, (nuint)data.Length, gap) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_control_advance")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlControlAdvance(Span<double> metrics, nuint length, int columns);

    internal static bool TryHtmlControlAdvance(Span<double> metrics, int columns)
    {
        try
        {
            return s_available && metrics.Length == 4
                && HtmlControlAdvance(metrics, (nuint)metrics.Length, columns) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_table_widths_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int TableWidths(Span<double> data, nuint length, double available, int fixedLayout);

    internal static bool TryTableWidths(Span<double> data, double available, bool fixedLayout)
    {
        try
        {
            return s_available && !data.IsEmpty && data.Length % 5 == 0
                && double.IsFinite(available) && available >= 0
                && TableWidths(data, (nuint)data.Length, available, fixedLayout ? 1 : 0) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_table_tracks_i32")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int TableTracks(Span<int> edges, nuint length, int declared);

    internal static int? TableTrackMap(Span<int> edges, int declared)
    {
        if (!s_available || edges.Length < 2 || (uint)declared >= (uint)edges.Length)
        {
            return null;
        }

        try
        {
            var count = TableTracks(edges, (nuint)edges.Length, declared);
            return count > 0 ? count : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_form_action")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlFormAction(ReadOnlySpan<ushort> name, nuint length, int flags);

    internal static int HtmlFormAction(ReadOnlySpan<char> name, int flags)
    {
        try
        {
            return s_available && !name.IsEmpty
                ? HtmlFormAction(MemoryMarshal.Cast<char, ushort>(name), (nuint)name.Length, flags) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_table_rows_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int TableRows(Span<double> data, nuint length, double available, int mode);

    internal static bool TryTableRows(Span<double> data, double available, int mode)
    {
        try
        {
            return s_available && !data.IsEmpty && data.Length % 3 == 0 && mode is >= 1 and <= 3
                && double.IsFinite(available) && available >= 0
                && TableRows(data, (nuint)data.Length, available, mode) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_autocomplete")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlAutocomplete(ReadOnlySpan<byte> tokens, nuint length, int anchor);

    internal static int HtmlAutocomplete(ReadOnlySpan<byte> tokens, int anchor)
    {
        try
        {
            return s_available && !tokens.IsEmpty ? HtmlAutocomplete(tokens, (nuint)tokens.Length, anchor) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_markup_action")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int MarkupAction(int operation, int flags);

    internal static int HtmlMarkupAction(int operation, int flags)
    {
        try
        {
            return s_available ? MarkupAction(operation, flags) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_nearest_pixels")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int NearestPixels(ReadOnlySpan<uint> source, nuint pixels, Span<uint> target,
        nuint targetLength, ReadOnlySpan<int> geometry, nuint dimensions);

    internal static bool? NearestPixels(ReadOnlySpan<uint> source, Span<uint> target, ReadOnlySpan<int> geometry)
    {
        if (!s_available || source.IsEmpty || target.IsEmpty || geometry.Length < 8 || source.Overlaps(target)
            || geometry.Overlaps(MemoryMarshal.Cast<uint, int>(target)))
        {
            return null;
        }

        try
        {
            return NearestPixels(source, (nuint)source.Length, target, (nuint)target.Length, geometry, (nuint)geometry.Length) switch
            {
                1 => true,
                2 => false,
                _ => null,
            };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_gauge")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlGauge(Span<double> values, nuint length, int mode);

    internal static bool TryHtmlGauge(Span<double> values, int mode)
    {
        try
        {
            return s_available && values.Length >= 8
                && HtmlGauge(values, (nuint)values.Length, mode) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_navigation")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlNavigation(ReadOnlySpan<ushort> current, nuint currentLength,
        ReadOnlySpan<ushort> target, nuint targetLength, int options);

    internal static int? HtmlNavigation(ReadOnlySpan<char> current, ReadOnlySpan<char> target, int options)
    {
        if (!s_available)
        {
            return null;
        }

        try
        {
            var plan = HtmlNavigation(MemoryMarshal.Cast<char, ushort>(current), (nuint)current.Length,
                MemoryMarshal.Cast<char, ushort>(target), (nuint)target.Length, options);
            return plan is >= 1 and <= 63 ? plan : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_object_fit")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ObjectFit(int flags, Span<double> metrics, nuint length);

    internal static bool? ObjectFit(int flags, Span<double> metrics)
    {
        if (!s_available || metrics.Length < 10)
        {
            return null;
        }
        try
        {
            return ObjectFit(flags, metrics, (nuint)metrics.Length) switch
            {
                1 => true,
                2 => false,
                _ => null,
            };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_canvas_font_table_u8")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CanvasFontTable(ReadOnlySpan<byte> table, nuint byteLength, Span<double> result, nuint length);

    internal static bool TryCanvasFontTable(ReadOnlySpan<byte> table, Span<double> result)
    {
        try
        {
            return s_available && !table.IsEmpty && result.Length == 3 && !table.Overlaps(MemoryMarshal.AsBytes(result))
                && CanvasFontTable(table, (nuint)table.Length, result, (nuint)result.Length) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_link_header")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int LinkHeader(ReadOnlySpan<ushort> input, nuint inputLength, Span<int> parts, nuint partsLength);

    internal static int? LinkHeader(ReadOnlySpan<char> input, Span<int> parts)
    {
        if (!s_available)
        {
            return null;
        }

        try
        {
            var used = LinkHeader(MemoryMarshal.Cast<char, ushort>(input), (nuint)input.Length, parts, (nuint)parts.Length) - 1;
            return (uint)used <= (uint)parts.Length && used % 4 == 0 ? used : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_canvas_baselines_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CanvasBaselines(ReadOnlySpan<double> data, nuint inputLength, Span<double> result, nuint length);

    internal static bool TryCanvasBaselines(ReadOnlySpan<double> data, Span<double> result)
    {
        try
        {
            return s_available && data.Length == 10 && result.Length == 6 && !data.Overlaps(result)
                && CanvasBaselines(data, (nuint)data.Length, result, (nuint)result.Length) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_input_geometry")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlInputGeometry(Span<double> values, nuint length, int flags);

    internal static bool TryHtmlInputGeometry(Span<double> values, int flags)
    {
        try
        {
            return s_available && values.Length == 8
                && HtmlInputGeometry(values, (nuint)values.Length, flags) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_range_position")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlRangePosition(Span<double> values, nuint length, int operation);

    internal static bool TryHtmlRangePosition(Span<double> values, int operation)
    {
        try
        {
            return s_available && values.Length == 6
                && HtmlRangePosition(values, (nuint)values.Length, operation) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_selection_order_i32")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int SelectionOrder(ReadOnlySpan<int> left, nuint leftLength, ReadOnlySpan<int> right, nuint rightLength);

    internal static int? SelectionOrder(ReadOnlySpan<int> left, ReadOnlySpan<int> right)
    {
        if (!s_available || left.IsEmpty || right.IsEmpty)
        {
            return null;
        }
        try
        {
            return SelectionOrder(left, (nuint)left.Length, right, (nuint)right.Length) switch
            {
                -1 => -1,
                1 => 1,
                2 => 0,
                _ => null,
            };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_calc_order_i32")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CalcOrder(ReadOnlySpan<int> keys, nuint length, Span<int> order, nuint count);

    internal static bool TryCalcOrder(ReadOnlySpan<int> keys, Span<int> order)
    {
        if (!s_available || keys.IsEmpty || keys.Length != order.Length || keys.Overlaps(order))
        {
            return false;
        }
        try
        {
            return CalcOrder(keys, (nuint)keys.Length, order, (nuint)order.Length) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_email_address")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlEmailAddress(ReadOnlySpan<ushort> name, nuint length);

    internal static int HtmlEmailAddress(ReadOnlySpan<char> name)
    {
        try
        {
            return s_available && !name.IsEmpty
                ? HtmlEmailAddress(MemoryMarshal.Cast<char, ushort>(name), (nuint)name.Length) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_fullscreen_exit")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int FullscreenExit(Span<int> chain, nuint length, int flags);

    internal static bool? FullscreenExit(Span<int> chain, int flags)
    {
        if (!s_available || chain.IsEmpty)
        {
            return null;
        }
        try
        {
            return FullscreenExit(chain, (nuint)chain.Length, flags) switch
            {
                1 => true,
                2 => false,
                _ => null,
            };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_canvas_language_utf16")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CanvasLanguage(ReadOnlySpan<ushort> language, nuint length,
        ReadOnlySpan<ushort> rows, nuint rowsLength);

    internal static int CanvasLanguage(ReadOnlySpan<char> language, ReadOnlySpan<char> rows)
    {
        if (!s_available || language.IsEmpty || rows.IsEmpty || rows.Length % 14 != 0)
        {
            return 0;
        }
        try
        {
            return CanvasLanguage(MemoryMarshal.Cast<char, ushort>(language), (nuint)language.Length,
                MemoryMarshal.Cast<char, ushort>(rows), (nuint)rows.Length);
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_number_edit")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlNumberEdit(ReadOnlySpan<ushort> name, nuint length);

    internal static int HtmlNumberEdit(ReadOnlySpan<char> name)
    {
        try
        {
            return s_available && !name.IsEmpty
                ? HtmlNumberEdit(MemoryMarshal.Cast<char, ushort>(name), (nuint)name.Length) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_close_watcher")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlCloseWatcher(int action, Span<int> state, nuint length);

    internal static bool? HtmlCloseWatcher(int action, Span<int> state)
    {
        if (!s_available || state.Length < 4)
        {
            return null;
        }
        try
        {
            return HtmlCloseWatcher(action, state, (nuint)state.Length) switch
            {
                1 => true,
                2 => false,
                _ => null,
            };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_canvas_text_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CanvasText(ReadOnlySpan<double> glyphs, nuint glyphLength,
        double wordSpacing, Span<double> result, nuint resultLength);

    internal static bool TryCanvasText(ReadOnlySpan<double> glyphs, double wordSpacing, Span<double> result)
    {
        if (!s_available || glyphs.IsEmpty || glyphs.Length % 6 != 0
            || result.Length != glyphs.Length / 6 + 5 || glyphs.Overlaps(result))
        {
            return false;
        }
        try
        {
            return CanvasText(glyphs, (nuint)glyphs.Length, wordSpacing, result, (nuint)result.Length) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_image_source_set_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ImageSourceSet(Span<double> values, nuint length);

    internal static int? ImageSourceSet(Span<double> values)
    {
        if (!s_available || values.Length < 8 || (values.Length - 5) % 3 != 0)
        {
            return null;
        }
        try
        {
            var index = ImageSourceSet(values, (nuint)values.Length);
            return index > 0 && index <= (values.Length - 5) / 3 ? index : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_selection")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial long HtmlSelectionNative(int length, int start, int end, int operation);

    internal static long HtmlSelection(int length, int start, int end, int operation)
    {
        try
        {
            return s_available ? HtmlSelectionNative(length, start, end, operation) : -1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return -1;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_switch")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlSwitch(Span<double> values, nuint length, int operation);

    internal static bool TryHtmlSwitch(Span<double> values, int operation)
    {
        if (!s_available || values.Length < 5)
        {
            return false;
        }
        try
        {
            return HtmlSwitch(values, (nuint)values.Length, operation) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_anchor_scroll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int AnchorScroll(int flags, Span<double> metrics, nuint length);

    internal static bool? AnchorScroll(int flags, Span<double> metrics)
    {
        if (!s_available || metrics.Length < 8)
        {
            return null;
        }
        try
        {
            return AnchorScroll(flags, metrics, (nuint)metrics.Length) switch
            {
                1 => true,
                2 => false,
                _ => null,
            };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_prescan")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlPrescan(ReadOnlySpan<byte> input, nuint length, int offset, Span<int> result, nuint capacity);

    internal static int HtmlPrescan(ReadOnlySpan<byte> input, int offset, Span<int> result)
    {
        if (!s_available || (uint)offset > (uint)input.Length || result.Length < 4)
        {
            return 0;
        }
        try
        {
            return HtmlPrescan(input, (nuint)input.Length, offset, result, (nuint)result.Length);
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_input_color")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlInputColor(Span<double> rgba, nuint length, int flags);

    internal static bool TryHtmlInputColor(Span<double> rgba, int flags)
    {
        if (!s_available || rgba.Length < 4)
        {
            return false;
        }
        try
        {
            return HtmlInputColor(rgba, (nuint)rgba.Length, flags) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_parser_form")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlParserForm(ReadOnlySpan<ushort> name, nuint length, int flags);

    internal static int HtmlParserForm(ReadOnlySpan<char> name, int flags)
    {
        try
        {
            return s_available && !name.IsEmpty
                ? HtmlParserForm(MemoryMarshal.Cast<char, ushort>(name), (nuint)name.Length, flags) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_anchor_try")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int AnchorTry(int flags, Span<double> metrics, nuint length);

    internal static bool? AnchorTry(int flags, Span<double> metrics)
    {
        if (!s_available || metrics.Length < 12)
        {
            return null;
        }
        try
        {
            return AnchorTry(flags, metrics, (nuint)metrics.Length) switch
            {
                1 => true,
                2 => false,
                _ => null,
            };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_anchor_flip")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int AnchorFlip(ReadOnlySpan<byte> kinds, nuint length, int flags);

    internal static int? AnchorFlip(ReadOnlySpan<byte> kinds, int flags)
    {
        try
        {
            var result = s_available && !kinds.IsEmpty ? AnchorFlip(kinds, (nuint)kinds.Length, flags) : 0;
            return result == 0 ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_doctype")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlDoctype(ReadOnlySpan<ushort> publicId, nuint publicLength,
        ReadOnlySpan<ushort> systemId, nuint systemLength, ReadOnlySpan<byte> prefixes, nuint length, int force);

    internal static int HtmlDoctype(ReadOnlySpan<char> publicId, ReadOnlySpan<char> systemId, ReadOnlySpan<byte> prefixes, bool force)
    {
        if (!s_available || prefixes.IsEmpty)
        {
            return 0;
        }
        try
        {
            // Keep the slice pointers valid even for missing identifiers.
            var pub = MemoryMarshal.Cast<char, ushort>(publicId.IsEmpty ? " " : publicId);
            var sys = MemoryMarshal.Cast<char, ushort>(systemId.IsEmpty ? " " : systemId);
            return HtmlDoctype(pub, (nuint)publicId.Length, sys, (nuint)systemId.Length,
                prefixes, (nuint)prefixes.Length, force ? 1 : 0);
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_anchor_area_syntax")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int AnchorAreaSyntax(ReadOnlySpan<ushort> first, nuint firstLength,
        ReadOnlySpan<ushort> second, nuint secondLength, int computed);

    internal static int? AnchorAreaSyntax(ReadOnlySpan<char> first, ReadOnlySpan<char> second, bool computed)
    {
        if (!s_available || first.IsEmpty || second.IsEmpty)
        {
            return null;
        }
        try
        {
            var result = AnchorAreaSyntax(MemoryMarshal.Cast<char, ushort>(first), (nuint)first.Length,
                MemoryMarshal.Cast<char, ushort>(second), (nuint)second.Length, computed ? 1 : 0);
            return result == 0 ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_canvas_flatten_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CanvasFlatten(ReadOnlySpan<double> values, nuint inputLength, Span<double> output, nuint length);

    internal static int? CanvasFlatten(ReadOnlySpan<double> values, Span<double> output)
    {
        if (!s_available || values.Length is not (8 or 9) || output.IsEmpty || output.Length % 2 != 0 || values.Overlaps(output))
        {
            return null;
        }
        try
        {
            var result = CanvasFlatten(values, (nuint)values.Length, output, (nuint)output.Length);
            return result != 0 ? result : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_custom_name")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlCustomNameNative(ReadOnlySpan<ushort> name, nuint length);

    internal static int HtmlCustomName(ReadOnlySpan<char> name)
    {
        try
        {
            return s_available && !name.IsEmpty
                ? HtmlCustomNameNative(MemoryMarshal.Cast<char, ushort>(name), (nuint)name.Length) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_canvas_stroke_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CanvasStroke(ReadOnlySpan<double> values, nuint inputLength, Span<double> output, nuint length);

    internal static int? CanvasStroke(ReadOnlySpan<double> values, Span<double> output)
    {
        if (!s_available || values.Length < 9 || values.Length % 2 == 0 || output.IsEmpty || values.Overlaps(output))
        {
            return null;
        }
        try
        {
            var result = CanvasStroke(values, (nuint)values.Length, output, (nuint)output.Length);
            return result != 0 ? result : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_canvas_arc_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CanvasArc(ReadOnlySpan<double> values, nuint inputLength, Span<double> output, nuint length);

    internal static int? CanvasArc(ReadOnlySpan<double> values, Span<double> output)
    {
        if (!s_available || values.Length != 8 || output.Length != 26 || values.Overlaps(output))
        {
            return null;
        }
        try
        {
            var result = CanvasArc(values, (nuint)values.Length, output, (nuint)output.Length);
            return result is >= 1 and <= 5 ? result : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_canvas_round_rect_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CanvasRoundRect(ReadOnlySpan<double> values, nuint inputLength, Span<double> points, nuint length);

    internal static bool TryCanvasRoundRect(ReadOnlySpan<double> values, Span<double> points)
    {
        if (!s_available || values.Length != 12 || points.Length != 34 || values.Overlaps(points))
        {
            return false;
        }
        try
        {
            return CanvasRoundRect(values, (nuint)values.Length, points, (nuint)points.Length) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_input_state")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int InputState(ReadOnlySpan<ushort> name, nuint length);

    internal static int HtmlInputState(ReadOnlySpan<char> name)
    {
        try
        {
            return s_available && !name.IsEmpty
                ? InputState(MemoryMarshal.Cast<char, ushort>(name), (nuint)name.Length) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_anchor_syntax")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int AnchorSyntax(ReadOnlySpan<ushort> input, nuint length, int mode);

    internal static int AnchorSyntax(ReadOnlySpan<char> input, int mode)
    {
        try
        {
            return s_available && !input.IsEmpty
                ? AnchorSyntax(MemoryMarshal.Cast<char, ushort>(input), (nuint)input.Length, mode) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_anchor_area")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int AnchorArea(ReadOnlySpan<ushort> first, nuint length, ReadOnlySpan<ushort> second, nuint nextLength,
        int flags, Span<double> sizes, nuint count);

    internal static bool? AnchorArea(ReadOnlySpan<char> first, ReadOnlySpan<char> second, int flags, Span<double> sizes)
    {
        if (!s_available || first.IsEmpty || second.IsEmpty || sizes.Length < 8)
        {
            return null;
        }
        try
        {
            return AnchorArea(MemoryMarshal.Cast<char, ushort>(first), (nuint)first.Length,
                MemoryMarshal.Cast<char, ushort>(second), (nuint)second.Length, flags, sizes, (nuint)sizes.Length) switch
            {
                1 => true,
                2 => false,
                _ => null,
            };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_anchor_query")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int AnchorQuery(ReadOnlySpan<ushort> position, nuint length, int flags, Span<double> sizes, nuint count);

    internal static bool? AnchorQuery(ReadOnlySpan<char> position, int flags, Span<double> sizes)
    {
        if (!s_available || position.IsEmpty || sizes.Length < 5)
        {
            return null;
        }
        try
        {
            return AnchorQuery(MemoryMarshal.Cast<char, ushort>(position), (nuint)position.Length, flags, sizes, (nuint)sizes.Length) switch
            {
                1 => true,
                2 => false,
                _ => null,
            };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_image_orientation_u8")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ImageOrientation(ReadOnlySpan<byte> input, nuint length, int encoding);

    internal static int? ImageOrientation(ReadOnlySpan<byte> input, int encoding)
    {
        try
        {
            var result = s_available && !input.IsEmpty && encoding is >= 1 and <= 3
                ? ImageOrientation(input, (nuint)input.Length, encoding) : 0;
            return result is >= 1 and <= 8 ? result : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_orient_image_u8")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int OrientImage(ReadOnlySpan<byte> input, nuint length, Span<byte> output, nuint capacity,
        int width, int height, int stride, int orientation);

    internal static bool TryOrientImage(ReadOnlySpan<byte> input, Span<byte> output, int width, int height, int stride, int orientation)
    {
        if (!s_available || width < 1 || height < 1 || stride is not (4 or 8) || orientation is < 1 or > 8
            || input.Length != output.Length || input.Length % stride != 0 || (long)width * height != input.Length / stride
            || input.Overlaps(output))
        {
            return false;
        }
        try
        {
            return OrientImage(input, (nuint)input.Length, output, (nuint)output.Length, width, height, stride, orientation) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_integer_u16")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlInteger(ReadOnlySpan<ushort> text, nuint length, Span<double> output, nuint count);

    internal static bool? TryHtmlInteger(ReadOnlySpan<char> text, out double result)
    {
        result = 0;
        if (!s_available || text.IsEmpty)
        {
            return null;
        }
        try
        {
            Span<double> value = stackalloc double[1];
            var status = HtmlInteger(MemoryMarshal.Cast<char, ushort>(text), (nuint)text.Length, value, 1);
            if (status == 1)
            {
                result = value[0];
                return true;
            }
            return status == -1 ? false : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_length_unit")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CssLengthUnit(ReadOnlySpan<ushort> unit, nuint length);

    internal static int? CssLengthUnit(ReadOnlySpan<char> unit)
    {
        try
        {
            var result = s_available && !unit.IsEmpty
                ? CssLengthUnit(MemoryMarshal.Cast<char, ushort>(unit), (nuint)unit.Length) : 0;
            return result > 0 ? result : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_static_alignment")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int StaticAlignment(ReadOnlySpan<ushort> position, nuint length, int flags, Span<double> sizes, nuint count);

    internal static bool? StaticAlignment(ReadOnlySpan<char> position, int flags, Span<double> sizes)
    {
        if (!s_available || position.IsEmpty || sizes.Length < 4)
        {
            return null;
        }
        try
        {
            return StaticAlignment(MemoryMarshal.Cast<char, ushort>(position), (nuint)position.Length, flags, sizes, (nuint)sizes.Length) switch
            {
                1 => true,
                2 => false,
                _ => null,
            };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_xml_token_utf16")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int XmlToken(ReadOnlySpan<ushort> text, nuint length, int kind);

    internal static int? XmlToken(ReadOnlySpan<char> text, int kind)
    {
        try
        {
            var end = s_available && !text.IsEmpty
                ? XmlToken(MemoryMarshal.Cast<char, ushort>(text), (nuint)text.Length, kind) : 0;
            return end > 0 && end - 1 <= text.Length ? end - 1 : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_absolute_size")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int AbsoluteSize(int flags, Span<double> sizes, nuint count);

    internal static bool? AbsoluteSize(int flags, Span<double> sizes)
    {
        if (!s_available || sizes.Length < 7)
        {
            return null;
        }
        try
        {
            return AbsoluteSize(flags, sizes, (nuint)sizes.Length) switch
            {
                1 => true,
                2 => false,
                _ => null,
            };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_form_entry")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int FormEntry(int kind, int flags);

    internal static int HtmlFormEntry(int kind, int flags)
    {
        try
        {
            return s_available ? FormEntry(kind, flags) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_position_clip_rects")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int PositionClipRects(Span<double> data, nuint length);

    internal static int? PositionClipRects(Span<double> data)
    {
        if (!s_available || data.Length < 8 || (data.Length - 4) % 4 != 0)
        {
            return null;
        }

        try
        {
            return PositionClipRects(data, (nuint)data.Length) switch
            {
                >= 0 and var count when count <= (data.Length - 4) / 4 => count,
                _ => null,
            };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_sizing_aspect_transfer")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int SizingAspectTransfer(Span<double> sizes, nuint length, int flags);

    internal static bool TrySizingAspectTransfer(Span<double> sizes, bool borderBox, bool fromWidth)
    {
        if (!s_available || sizes.Length < 4)
        {
            return false;
        }

        try
        {
            return SizingAspectTransfer(sizes, (nuint)sizes.Length,
                (borderBox ? 1 : 0) | (fromWidth ? 2 : 0)) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_absolute_alignment")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int AbsoluteAlignment(ReadOnlySpan<ushort> position, nuint length, int flags, Span<double> sizes, nuint count);

    internal static bool? AbsoluteAlignment(ReadOnlySpan<char> position, int flags, Span<double> sizes)
    {
        if (!s_available || position.IsEmpty || sizes.Length < 4)
        {
            return null;
        }
        try
        {
            return AbsoluteAlignment(MemoryMarshal.Cast<char, ushort>(position), (nuint)position.Length, flags, sizes, (nuint)sizes.Length) switch
            {
                1 => true,
                2 => false,
                _ => null,
            };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_patch_marker")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlPatchMarker(ReadOnlySpan<ushort> target, nuint length, int state);

    internal static int HtmlPatchMarker(ReadOnlySpan<char> target, int state)
    {
        try
        {
            return s_available && !target.IsEmpty
                ? HtmlPatchMarker(MemoryMarshal.Cast<char, ushort>(target), (nuint)target.Length, state) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_newlines")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlNewlines(ReadOnlySpan<ushort> input, nuint length, int mode, Span<ushort> output, nuint capacity);

    internal static int HtmlNewlines(ReadOnlySpan<char> input, int mode, Span<char> output)
    {
        if (!s_available || input.IsEmpty || output.IsEmpty || (uint)mode > 3)
        {
            return 0;
        }
        try
        {
            var written = HtmlNewlines(MemoryMarshal.Cast<char, ushort>(input), (nuint)input.Length, mode,
                MemoryMarshal.Cast<char, ushort>(output), (nuint)output.Length);
            return written > 0 && written - 1 <= output.Length ? written : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_foreign_token")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ForeignToken(ReadOnlySpan<ushort> name, nuint length, int flags);

    internal static int HtmlForeignToken(ReadOnlySpan<char> name, int flags)
    {
        try
        {
            return s_available && !name.IsEmpty
                ? ForeignToken(MemoryMarshal.Cast<char, ushort>(name), (nuint)name.Length, flags) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_block_justification")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int BlockJustification(ReadOnlySpan<ushort> position, nuint length, int flags, Span<double> sizes, nuint count);

    internal static bool? BlockJustification(ReadOnlySpan<char> position, int flags, Span<double> sizes)
    {
        if (!s_available || position.IsEmpty || sizes.Length < 2)
        {
            return null;
        }
        try
        {
            return BlockJustification(MemoryMarshal.Cast<char, ushort>(position), (nuint)position.Length, flags, sizes, (nuint)sizes.Length) switch
            {
                1 => true,
                2 => false,
                _ => null,
            };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_escape_utf16")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlEscape(ReadOnlySpan<ushort> text, nuint length, Span<ushort> output, nuint capacity, int mode);

    internal static int? HtmlEscape(ReadOnlySpan<char> text, Span<char> output, bool attribute, bool xml = false)
    {
        try
        {
            var written = s_available && !text.IsEmpty && output.Length >= text.Length
                ? HtmlEscape(MemoryMarshal.Cast<char, ushort>(text), (nuint)text.Length,
                    MemoryMarshal.Cast<char, ushort>(output), (nuint)output.Length, (xml ? 2 : 0) + (attribute ? 1 : 0))
                : 0;
            return written > 0 && written - 1 <= output.Length ? written - 1 : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_text_kind")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlTextKindNative(ReadOnlySpan<ushort> name, nuint length);

    internal static int HtmlTextKind(ReadOnlySpan<char> name)
    {
        try
        {
            return s_available && !name.IsEmpty
                ? HtmlTextKindNative(MemoryMarshal.Cast<char, ushort>(name), (nuint)name.Length) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_canvas_profile_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CanvasProfile(Span<double> colors, nuint count, ReadOnlySpan<double> transform, nuint length);

    internal static bool TryCanvasProfile(Span<double> colors, ReadOnlySpan<double> transform)
    {
        if (!s_available || colors.IsEmpty || colors.Length % 4 != 0 || transform.Length != 12)
        {
            return false;
        }
        try
        {
            return CanvasProfile(colors, (nuint)colors.Length, transform, (nuint)transform.Length) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_collapsed_text")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HtmlCollapsedText(ReadOnlySpan<ushort> input, nuint length, Span<ushort> output, nuint capacity);

    internal static int HtmlCollapsedText(ReadOnlySpan<char> input, Span<char> output)
    {
        if (!s_available || output.Length < input.Length || input.Length == int.MaxValue)
        {
            return 0;
        }
        try
        {
            return HtmlCollapsedText(MemoryMarshal.Cast<char, ushort>(input), (nuint)input.Length,
                MemoryMarshal.Cast<char, ushort>(output), (nuint)output.Length);
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_block_alignment")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int BlockAlignment(ReadOnlySpan<ushort> position, nuint length, int flags, Span<double> sizes, nuint count);

    internal static bool? BlockAlignment(ReadOnlySpan<char> position, int flags, Span<double> sizes)
    {
        if (!s_available || position.IsEmpty || sizes.Length < 2)
        {
            return null;
        }
        try
        {
            return BlockAlignment(MemoryMarshal.Cast<char, ushort>(position), (nuint)position.Length, flags, sizes, (nuint)sizes.Length) switch
            {
                1 => true,
                2 => false,
                _ => null,
            };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_canvas_composite_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CanvasComposite(Span<double> values, nuint length, int operation);

    internal static bool TryCanvasComposite(Span<double> values, int operation)
    {
        try
        {
            return s_available && !values.IsEmpty && CanvasComposite(values, (nuint)values.Length, operation) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_canvas_color_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CanvasColor(Span<double> values, nuint length, int source, int target);

    internal static bool TryCanvasColor(Span<double> values, int source, int target)
    {
        try
        {
            return s_available && !values.IsEmpty && values.Length % 4 == 0 &&
                CanvasColor(values, (nuint)values.Length, source, target) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_list_hint")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial long ListHint(int kind, ReadOnlySpan<ushort> value, nuint length, int reversed);

    internal static long? HtmlListHint(int kind, ReadOnlySpan<char> value, bool reversed)
    {
        try
        {
            return s_available && !value.IsEmpty
                ? ListHint(kind, MemoryMarshal.Cast<char, ushort>(value), (nuint)value.Length, reversed ? 1 : 0)
                : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_select_update")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int SelectUpdate(int operation, int flags);

    internal static int? HtmlSelectUpdate(int operation, int flags)
    {
        try
        {
            var result = s_available ? SelectUpdate(operation, flags) : -1;
            return result < 0 ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_display")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int Display(ReadOnlySpan<byte> kinds, nuint length);

    internal static int? CssDisplay(ReadOnlySpan<byte> kinds)
    {
        try
        {
            var result = s_available && !kinds.IsEmpty ? Display(kinds, (nuint)kinds.Length) : 0;
            return result == 0 ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_text_transform_utf16")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int TransformText(ReadOnlySpan<ushort> source, nuint length, int mode,
        ReadOnlySpan<int> map, nuint mapLength, ReadOnlySpan<int> extensions, nuint extensionLength,
        ReadOnlySpan<int> properties, nuint propertyLength, Span<ushort> destination, nuint capacity,
        Span<int> indices, nuint indexCapacity);

    internal static int? TextTransform(ReadOnlySpan<char> source, int mode, ReadOnlySpan<int> map,
        ReadOnlySpan<int> extensions, ReadOnlySpan<int> properties, Span<char> destination, Span<int> indices)
    {
        try
        {
            var result = s_available && !source.IsEmpty && !map.IsEmpty && !extensions.IsEmpty && !properties.IsEmpty
                ? TransformText(MemoryMarshal.Cast<char, ushort>(source), (nuint)source.Length, mode,
                    map, (nuint)map.Length, extensions, (nuint)extensions.Length, properties, (nuint)properties.Length,
                    MemoryMarshal.Cast<char, ushort>(destination), (nuint)destination.Length, indices, (nuint)indices.Length)
                : 0;
            return result > 0 ? result - 1 : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_html_resource_type")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ResourceType(ReadOnlySpan<ushort> input, nuint length, int mode);

    internal static int? HtmlResourceType(ReadOnlySpan<char> input, int mode)
    {
        try
        {
            var result = s_available && !input.IsEmpty
                ? ResourceType(MemoryMarshal.Cast<char, ushort>(input), (nuint)input.Length, mode) : -1;
            return result < 0 ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_style_range_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int StyleRange(ReadOnlySpan<double> terms, nuint length);

    internal static bool? CssStyleRange(ReadOnlySpan<double> terms)
    {
        try
        {
            var result = s_available && terms.Length is 5 or 8 ? StyleRange(terms, (nuint)terms.Length) : 0;
            return result == 0 ? null : result > 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_if_syntax_u8")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int IfSyntax(ReadOnlySpan<byte> kinds, nuint length);

    internal static bool? CssIfSyntax(ReadOnlySpan<byte> kinds)
    {
        try
        {
            var result = s_available && !kinds.IsEmpty ? IfSyntax(kinds, (nuint)kinds.Length) : 0;
            return result == 0 ? null : result > 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_reversed_counter")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ReversedCounter(Span<int> changes, nuint length);

    internal static bool? CssReversedCounter(Span<int> changes)
    {
        try
        {
            var result = s_available && !changes.IsEmpty ? ReversedCounter(changes, (nuint)changes.Length) : 0;
            return result == 0 ? null : result == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_hanging_punctuation")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HangingPunctuation(int first, int last, int policy, ReadOnlySpan<int> changes, nuint length);

    internal static int? HangingEdges(int first, int last, int policy, ReadOnlySpan<int> changes)
    {
        try
        {
            var result = s_available ? HangingPunctuation(first, last, policy, changes, (nuint)changes.Length) : 0;
            return result == 0 ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_function_args_i32")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int FunctionArguments(Span<int> slots, nuint length, int count);

    internal static bool? CssFunctionArguments(Span<int> slots, int count)
    {
        try
        {
            var result = s_available && !slots.IsEmpty ? FunctionArguments(slots, (nuint)slots.Length, count) : 0;
            return result == 0 ? null : result == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_vertical_forms_utf16")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int VerticalForms(ReadOnlySpan<ushort> text, nuint length, int mode,
        ReadOnlySpan<int> changes, nuint count, Span<byte> forms, nuint capacity);

    internal static bool TryVerticalForms(ReadOnlySpan<char> text, int mode, ReadOnlySpan<int> changes, Span<byte> forms)
    {
        try
        {
            return s_available && !text.IsEmpty && !changes.IsEmpty && forms.Length >= text.Length
                && VerticalForms(MemoryMarshal.Cast<char, ushort>(text), (nuint)text.Length, mode,
                    changes, (nuint)changes.Length, forms, (nuint)forms.Length) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_random_key_u8")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int RandomKey(ReadOnlySpan<byte> kinds, nuint length);

    internal static int? CssRandomKey(ReadOnlySpan<byte> kinds)
    {
        try
        {
            var result = s_available && !kinds.IsEmpty ? RandomKey(kinds, (nuint)kinds.Length) : 0;
            return result == 0 ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_counter_descriptor")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CounterDescriptor(Span<int> parts, nuint length, int descriptor);

    internal static int? CssCounterDescriptor(Span<int> parts, int descriptor)
    {
        try
        {
            var result = s_available && !parts.IsEmpty ? CounterDescriptor(parts, (nuint)parts.Length, descriptor) : 0;
            return result == 0 ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_palette_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int PaletteWeights(Span<double> percentages, nuint length, double progress);

    internal static bool TryPaletteWeights(Span<double> percentages, double progress)
    {
        try
        {
            return s_available && !percentages.IsEmpty
                && PaletteWeights(percentages, (nuint)percentages.Length, progress) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_punctuation_pair")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int PunctuationPair(int left, int right, int mode, ReadOnlySpan<int> changes, nuint length);

    internal static int? PunctuationEdges(int left, int right, int mode, ReadOnlySpan<int> changes)
    {
        try
        {
            var result = s_available ? PunctuationPair(left, right, mode, changes, (nuint)changes.Length) : 0;
            return result == 0 ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_writing_metrics_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int WritingMetrics(Span<double> values, nuint length, int operation);

    internal static bool TryWritingMetrics(Span<double> values, int operation)
    {
        try
        {
            return s_available && !values.IsEmpty && WritingMetrics(values, (nuint)values.Length, operation) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_ruby_metrics")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CssRubyMetrics(Span<double> values, nuint length, int operation);

    internal static bool TryCssRubyMetrics(Span<double> values, int operation)
    {
        try
        {
            return s_available && !values.IsEmpty && CssRubyMetrics(values, (nuint)values.Length, operation) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_serialize_ident_utf16")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int SerializeIdentUtf16(ReadOnlySpan<ushort> source, nuint length, Span<ushort> result, nuint capacity);

    internal static int? SerializeIdent(ReadOnlySpan<char> source, Span<char> result)
    {
        try
        {
            var length = s_available && !source.IsEmpty && !result.IsEmpty
                ? SerializeIdentUtf16(MemoryMarshal.Cast<char, ushort>(source), (nuint)source.Length,
                    MemoryMarshal.Cast<char, ushort>(result), (nuint)result.Length) : 0;
            return length > 0 && length <= result.Length ? length : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_counter_symbols")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CounterSymbols(Span<int> slots, nuint length, int system, int value, int count, int first);

    internal static int? CssCounterSymbols(Span<int> slots, int system, int value, int count, int first)
    {
        try
        {
            var result = s_available && !slots.IsEmpty
                ? CounterSymbols(slots, (nuint)slots.Length, system, value, count, first) : 0;
            return result == 0 || result > slots.Length ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_spacing_pair")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int SpacingPair(int left, int right, int mode, ReadOnlySpan<int> changes, nuint length);

    internal static int? AutoSpacing(int left, int right, int mode, ReadOnlySpan<int> changes)
    {
        try
        {
            var result = s_available ? SpacingPair(left, right, mode, changes, (nuint)changes.Length) : 0;
            return result == 0 ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_grid_place_i32")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int GridPlace(Span<int> data, nuint length, int dense);

    internal static bool TryGridPlace(Span<int> data, bool dense)
    {
        try
        {
            return s_available && data.Length >= 2 && (data.Length - 2) % 4 == 0
                && GridPlace(data, (nuint)data.Length, dense ? 1 : 0) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_text_spacing")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int TextSpacing(ReadOnlySpan<ushort> name, nuint length);

    internal static int CssTextSpacing(ReadOnlySpan<char> name)
    {
        try
        {
            return s_available && !name.IsEmpty
                ? TextSpacing(MemoryMarshal.Cast<char, ushort>(name), (nuint)name.Length) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_shadow_distance")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ShadowSpread(Span<byte> alpha, nuint length, int width, int radius,
        Span<int> scratch, nuint scratchLength);

    internal static bool CssShadowSpread(Span<byte> alpha, int width, int radius, Span<int> scratch)
    {
        try
        {
            return s_available && !alpha.IsEmpty && width > 0 && alpha.Length % width == 0
                && scratch.Length >= alpha.Length + 2L * (alpha.Length / width)
                && ShadowSpread(alpha, (nuint)alpha.Length, width, radius, scratch, (nuint)scratch.Length) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_shadow_shape")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ShadowShape(int kinds);

    internal static int CssShadowShape(int kinds)
    {
        try
        {
            return s_available ? ShadowShape(kinds) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_animation_layers")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int AnimationLayers(Span<byte> kinds, nuint length, int mode);

    internal static bool? CssAnimationLayers(Span<byte> kinds, int mode)
    {
        try
        {
            var result = s_available && !kinds.IsEmpty ? AnimationLayers(kinds, (nuint)kinds.Length, mode) : 0;
            return result switch { 1 => true, 2 => false, _ => null };
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_grid_intrinsic_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int GridIntrinsic(Span<double> tracks, nuint length, ReadOnlySpan<double> items, nuint itemLength,
        double gap, int constraint);

    internal static bool TryGridIntrinsic(Span<double> tracks, ReadOnlySpan<double> items, double gap, int constraint)
    {
        try
        {
            return s_available && !tracks.IsEmpty && !items.IsEmpty && tracks.Length % 9 == 0 && items.Length % 7 == 0
                && GridIntrinsic(tracks, (nuint)tracks.Length, items, (nuint)items.Length, gap, constraint) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_hyphen_points")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HyphenPoints(ReadOnlySpan<ushort> text, nuint length, ReadOnlySpan<byte> data, nuint bytes,
        ReadOnlySpan<ushort> index, nuint entries, Span<byte> points, nuint capacity, int minimum, int before, int after);

    internal static bool TryHyphenPoints(ReadOnlySpan<char> text, ReadOnlySpan<byte> data, ReadOnlySpan<ushort> index,
        Span<byte> points, int minimum, int before, int after)
    {
        try
        {
            return s_available && !text.IsEmpty && points.Length > text.Length
                && HyphenPoints(MemoryMarshal.Cast<char, ushort>(text), (nuint)text.Length, data, (nuint)data.Length,
                    index, (nuint)index.Length, points, (nuint)points.Length, minimum, before, after) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_hyphen_limits")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HyphenLimits(Span<double> values, nuint length);

    internal static int? CssHyphenLimits(Span<double> values)
    {
        try
        {
            var count = s_available && values.Length is > 0 and <= 3 ? HyphenLimits(values, (nuint)values.Length) : 0;
            return count > 0 && count <= values.Length ? count : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_hyphen_index")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int HyphenIndex(ReadOnlySpan<byte> data, nuint length, Span<ushort> index, nuint count);

    internal static bool TryHyphenIndex(ReadOnlySpan<byte> data, Span<ushort> index)
    {
        try
        {
            return s_available && !data.IsEmpty && !index.IsEmpty && HyphenIndex(data, (nuint)data.Length, index, (nuint)index.Length) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_decoration_metrics")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CssDecorationMetrics(Span<double> values, nuint length, int operation);

    internal static bool TryCssDecorationMetrics(Span<double> values, int operation)
    {
        try
        {
            return s_available && !values.IsEmpty && CssDecorationMetrics(values, (nuint)values.Length, operation) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_white_space_utf16")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int WhiteSpace(ReadOnlySpan<ushort> text, nuint length, Span<ushort> result, nuint capacity, int mode);

    internal static int? MapWhiteSpace(ReadOnlySpan<char> text, Span<char> result, int mode)
    {
        try
        {
            var count = s_available && !text.IsEmpty && !result.IsEmpty
                ? WhiteSpace(MemoryMarshal.Cast<char, ushort>(text), (nuint)text.Length,
                    MemoryMarshal.Cast<char, ushort>(result), (nuint)result.Length, mode) : 0;
            return count > 0 && count - 1 <= result.Length ? count - 1 : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_grid_inflate_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int GridInflate(Span<double> items, nuint length, int tracks, double leading, double trailing, double halfGapDifference);

    internal static bool TryGridInflate(Span<double> items, int tracks, double leading, double trailing, double halfGapDifference)
    {
        try
        {
            return s_available && !items.IsEmpty && items.Length % 5 == 0
                && GridInflate(items, (nuint)items.Length, tracks, leading, trailing, halfGapDifference) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_rollback")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int Rollback(Span<int> rows, nuint length, int current, int mode);

    internal static int? CssRollback(Span<int> rows, int current, int mode)
    {
        try
        {
            var result = s_available && !rows.IsEmpty ? Rollback(rows, (nuint)rows.Length, current, mode) : 0;
            return result == 0 ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_grid_subgrid_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int GridSubgrid(ReadOnlySpan<double> positions, nuint count, ReadOnlySpan<double> sizes,
        nuint sizeCount, Span<double> result, nuint capacity, double leading, double trailing, double gap, double nominal);

    internal static bool TryGridSubgrid(ReadOnlySpan<double> positions, ReadOnlySpan<double> sizes, Span<double> result,
        double leading, double trailing, double gap, double nominal)
    {
        try
        {
            return s_available && !positions.IsEmpty && positions.Length == sizes.Length && result.Length / 2 >= sizes.Length
                && result.Length > 2 * sizes.Length && GridSubgrid(positions, (nuint)positions.Length, sizes,
                    (nuint)sizes.Length, result, (nuint)result.Length, leading, trailing, gap, nominal) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_bidi_latin_run")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int LatinRun(ReadOnlySpan<ushort> text, nuint length, Span<int> indices, nuint capacity);

    internal static int? BidiLatinRun(ReadOnlySpan<char> text, Span<int> indices)
    {
        try
        {
            var result = s_available && !text.IsEmpty && !indices.IsEmpty
                ? LatinRun(MemoryMarshal.Cast<char, ushort>(text), (nuint)text.Length, indices, (nuint)indices.Length) : 0;
            return result == 0 ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_attribute_selector")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int AttributeSelector(ReadOnlySpan<byte> kinds, nuint length);

    internal static int? CssAttributeSelector(ReadOnlySpan<byte> kinds)
    {
        try
        {
            var result = s_available && !kinds.IsEmpty ? AttributeSelector(kinds, (nuint)kinds.Length) : 0;
            return result == 0 ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_image_density_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ImageDensity(ReadOnlySpan<double> densities, nuint length, double scale);

    internal static int? CssImageDensity(ReadOnlySpan<double> densities, double scale)
    {
        try
        {
            var result = s_available && !densities.IsEmpty ? ImageDensity(densities, (nuint)densities.Length, scale) : 0;
            return result == 0 ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_color_mix_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ColorMix(Span<double> values, nuint length, int operation);

    internal static bool TryColorMix(Span<double> values, int operation)
    {
        try
        {
            return s_available && !values.IsEmpty && ColorMix(values, (nuint)values.Length, operation) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_bidi_fragments")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int OrderFragments(ReadOnlySpan<int> owners, nuint ownersLength, ReadOnlySpan<int> order,
        nuint orderLength, Span<int> visual, nuint count, Span<int> ranks, nuint rankCount);

    internal static int? BidiFragments(ReadOnlySpan<int> owners, ReadOnlySpan<int> order, Span<int> visual, Span<int> ranks)
    {
        try
        {
            var result = s_available && !owners.IsEmpty && !visual.IsEmpty
                ? OrderFragments(owners, (nuint)owners.Length, order, (nuint)order.Length, visual, (nuint)visual.Length,
                    ranks, (nuint)ranks.Length) : 0;
            return result == 0 ? null : result - 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_grid_area_cells_utf16")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int AreaCells(ReadOnlySpan<ushort> row, nuint length, Span<int> bounds, nuint capacity);

    internal static int? GridAreaCells(ReadOnlySpan<char> row, Span<int> bounds)
    {
        try
        {
            var result = s_available && !row.IsEmpty && !bounds.IsEmpty
                ? AreaCells(MemoryMarshal.Cast<char, ushort>(row), (nuint)row.Length, bounds, (nuint)bounds.Length) : 0;
            return result == 0 ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_image_option")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ImageOption(ReadOnlySpan<byte> kinds, nuint length);

    internal static int? CssImageOption(ReadOnlySpan<byte> kinds)
    {
        try
        {
            var result = s_available && !kinds.IsEmpty ? ImageOption(kinds, (nuint)kinds.Length) : 0;
            return result == 0 ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_font_alternates")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int SelectAlternates(ReadOnlySpan<byte> table, nuint length, ReadOnlySpan<uint> settings,
        nuint count, Span<byte> result, nuint resultLength);

    internal static int FontAlternates(ReadOnlySpan<byte> table, ReadOnlySpan<uint> settings, Span<byte> result)
    {
        try
        {
            return s_available && !table.IsEmpty && !settings.IsEmpty && result.Length == table.Length && !table.Overlaps(result)
                ? SelectAlternates(table, (nuint)table.Length, settings, (nuint)settings.Length, result, (nuint)result.Length) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_cross_fade_inputs_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CrossFadeInputs(Span<double> values, nuint length, int operation);

    internal static bool TryCrossFadeInputs(Span<double> values, int operation)
    {
        try
        {
            return s_available && !values.IsEmpty && CrossFadeInputs(values, (nuint)values.Length, operation) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_cross_fade_f64")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CrossFade(Span<double> sum, nuint length, ReadOnlySpan<byte> pixels, nuint bytes, double weight);

    internal static bool TryCrossFade(Span<double> sum, ReadOnlySpan<byte> pixels, double weight)
    {
        try
        {
            return s_available && !pixels.IsEmpty && CrossFade(sum, (nuint)sum.Length, pixels, (nuint)pixels.Length, weight) == 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return false;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_bidi_levels")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ResolveBidi(ReadOnlySpan<int> scalars, nuint count,
        Span<int> levels, nuint levelCount, Span<int> order, nuint orderCount,
        Span<int> workspace, nuint workspaceLength, int direction);

    // Levels and order are indexed by scalar. Bit 21 of a scalar marks the
    // end of a soft line. Bit 22 keeps a space in its run. X9 removes
    // formatting controls by assigning them level -1.
    internal static int? BidiLevels(ReadOnlySpan<int> scalars, Span<int> levels, Span<int> order,
        Span<int> workspace, int direction)
    {
        try
        {
            var result = s_available && !scalars.IsEmpty
                ? ResolveBidi(scalars, (nuint)scalars.Length, levels, (nuint)levels.Length,
                    order, (nuint)order.Length, workspace, (nuint)workspace.Length, direction) : 0;
            return result == 0 ? null : result - 1;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_attr_number")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int AttrNumber(ReadOnlySpan<ushort> text, nuint length);

    internal static bool? CssAttrNumber(ReadOnlySpan<char> text)
    {
        try
        {
            return s_available && !text.IsEmpty ? Predicate(AttrNumber(MemoryMarshal.Cast<char, ushort>(text), (nuint)text.Length)) : null;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_attr_argument")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int AttrArgument(ReadOnlySpan<byte> kinds, nuint length);

    internal static int? CssAttrArgument(ReadOnlySpan<byte> kinds)
    {
        try
        {
            var result = s_available && !kinds.IsEmpty ? AttrArgument(kinds, (nuint)kinds.Length) : 0;
            return result == 0 ? null : result;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return null;
        }
    }

    [LibraryImport(Library, EntryPoint = "starling_css_font_alternate")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int FontAlternate(int group, int index);

    internal static int CssFontAlternate(int group, int index)
    {
        try
        {
            return s_available ? FontAlternate(group, index) : 0;
        }
        catch (Exception ex) when (LoadFailure(ex))
        {
            return 0;
        }
    }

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
