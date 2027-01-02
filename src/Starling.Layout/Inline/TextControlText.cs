// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Dom.Editing;
using Starling.Layout.Box;

namespace Starling.Layout.Inline;

// The value of a <textarea> laid out as a block of text. Each line between line feeds is a
// paragraph laid out by the inline formatting context on its own. A control keeps its last layout,
// so a later layout at the same width and style lays out only the paragraphs an edit touched and
// moves the rest.
internal sealed partial class InlineLayout
{
    private static readonly ConditionalWeakTable<Element, TextareaHolder> TextareaLayouts = [];

    // The properties a paragraph's line boxes depend on, besides its text and the width.
    private static readonly PropertyId[] ParagraphProperties =
    [
        PropertyId.FontFamily, PropertyId.FontSize, PropertyId.FontWeight, PropertyId.FontStyle, PropertyId.FontStretch,
        PropertyId.FontVariationSettings, PropertyId.FontOpticalSizing, PropertyId.FontSynthesisWeight, PropertyId.FontSynthesisStyle,
        PropertyId.LineHeight, PropertyId.LetterSpacing,
        PropertyId.WordSpacing, PropertyId.TabSize, PropertyId.WhiteSpace, PropertyId.WhiteSpaceCollapse, PropertyId.TextWrapMode, PropertyId.TextWrapStyle,
        PropertyId.OverflowWrap, PropertyId.WordBreak, PropertyId.LineBreak, PropertyId.TextTransform, PropertyId.TextIndent,
        PropertyId.TextAlignAll, PropertyId.TextAlignLast, PropertyId.TextJustify,
        PropertyId.TextOverflow, PropertyId.LineClamp,
    ];


    internal static bool IsTextarea(Element? element) => element is { Namespace: Element.HtmlNamespace, LocalName: "textarea" };

    /// <summary>[Spec] HTML §15.5.16: the textarea effective width, <c>cols</c> (default 20)
    /// average character widths. Scrollbars overlay the content, so they add nothing.</summary>
    internal double TextareaContentWidth(Box.Box textarea)
    {
        if (SizesWidthToContent(textarea))
        {
            return ContentSizedTextareaWidth(textarea);
        }

        var cols = (int)ReflectedAttributes.GetPositiveUnsignedLong(textarea.Element!, "cols", 20);
        return ColumnAdvance(textarea, cols, textarea: true);
    }

    // HTML §15.5. Input fields reserve one wide character. Textarea widths
    // are the sum of the average glyph advances, with no final rounding.
    private double ColumnAdvance(Box.Box box, int columns, bool textarea = false, bool file = false)
    {
        var fontSize = ResolveFontSize(box.Style);
        var spec = ResolveFontSpec(box.Style);
        var widths = file ? null : _measurer.CharWidths(fontSize, spec);
        var digit = widths is null ? _measurer.MeasureWidth("0", fontSize, spec) : 0;
        if (widths is null && digit <= 0)
        {
            digit = fontSize * 0.5;
        }
#if STARLING_BLOOD_ENGINE
        int mode = file ? 3 : widths is null ? 2 : textarea ? 1 : 0;
        Span<double> metrics = [widths?.Average ?? 0, widths?.Max ?? 0, digit, mode];
        if (Starling.Codecs.BloodNative.TryHtmlControlAdvance(metrics, columns))
        {
            return metrics[0];
        }
#endif
        if (widths is not { } measured)
        {
            return file ? Math.Ceiling(columns * digit) : columns * digit;
        }

        var average = Math.Max(measured.Average, Math.Round(measured.Average, MidpointRounding.AwayFromZero));
        return textarea ? columns * average
            : Math.Ceiling((columns * average) + Math.Round(measured.Max, MidpointRounding.AwayFromZero) - average);
    }

    /// <summary>[Spec] HTML §15.5.16: the textarea effective height, <c>rows</c> (default 2) times
    /// the line height.</summary>
    internal double TextareaContentHeight(Box.Box textarea)
    {
        if (SizesHeightToContent(textarea) && textarea.TextControlHeight is { } laid)
        {
            return laid;
        }

        var rows = ReflectedAttributes.GetUnsignedLong(textarea.Element!, "rows", 2);
        if (rows <= 0)
        {
            rows = 2;
        }

        var fontSize = ResolveFontSize(textarea.Style);
        return rows * ResolveLineHeight(textarea.Style, fontSize, ResolveFontSpec(textarea.Style));
    }

    /// <summary>Lays out a block-level textarea <paramref name="contentWidth"/> wide. Sets its
    /// intrinsic width and returns the content height its <c>rows</c> ask for; the value
    /// overflows into the scroll container below that.</summary>
    internal double LayoutBlockTextarea(Box.Box textarea, double contentWidth)
    {
        textarea.TextControlWidth = TextareaContentWidth(textarea);
        LayoutTextareaValue(textarea, contentWidth);
        return TextareaContentHeight(textarea);
    }

    /// <summary>Lays the value or placeholder of <paramref name="textarea"/> out in lines
    /// <paramref name="contentWidth"/> wide from the top of its content box, and records them in
    /// <see cref="Box.Box.TextControl"/>.</summary>
    internal void LayoutTextareaValue(Box.Box textarea, double contentWidth)
    {
        if (FindRun(textarea) is not { } run)
        {
            textarea.TextControl = null;
            textarea.TextControlHeight = null;
            return;
        }

        if (!ReferenceEquals(run.Parent, textarea) && run.Parent is { } wrapper)
        {
            wrapper.Frame = new Rect(0, 0, contentWidth, 0);
        }

        var textStyle = run.Style ?? textarea.Style;
        var context = ParagraphContextFor(textarea.Element!, textarea.Style, textStyle, contentWidth);
        var holder = TextareaLayouts.GetOrCreateValue(textarea.Element!);
        if (run.IsPlaceholder)
        {
            holder.Last = null;
            var placeholder = new TextareaAssembly(run, _measurer.FontEnvironment, string.Empty);
            Build(placeholder, run.Text, context);
            var empty = new TextControlLines([new TextControlLine(0, 0, 0, context.LineHeight, [(float)context.EmptyLineX])]);
            textarea.TextControl = new TextControlLayout(run, empty, placeholder.Starts, placeholder.Ends, showsPlaceholder: true);
            textarea.TextControlHeight = placeholder.Lines.Count == 0 ? context.LineHeight
                : placeholder.Lines[^1].Top + placeholder.Lines[^1].Height;
            return;
        }

        var key = ParagraphKey(context);
        var environment = _measurer.FontEnvironment;
        TextareaAssembly? assembly;
        if (holder.Last is { } last && Equals(last.Environment, environment) && string.Equals(last.Key, key, StringComparison.Ordinal))
        {
            // A pass that cleared the run's fragments leaves nothing to splice into.
            assembly = !ReferenceEquals(last.Run, run) ? last.CopyTo(run)
                : run.Fragments.Count == last.Starts.Count ? last
                : null;
            if (assembly is null)
            {
                assembly = new TextareaAssembly(run, environment, key);
                Build(assembly, run.Text, context);
            }
            else
            {
                Update(assembly, run.Text, context);
            }
        }
        else
        {
            assembly = new TextareaAssembly(run, environment, key);
            Build(assembly, run.Text, context);
        }

        holder.Last = assembly;
        textarea.TextControl = assembly.Published ??= new TextControlLayout(run, new TextControlLines(assembly.Lines), assembly.Starts,
            assembly.Ends, showsPlaceholder: false);
        textarea.TextControlHeight = textarea.TextControl.Lines.Height;
    }

    /// <summary>[Spec] CSS Forms 1 §3: <c>field-sizing: content</c> sizes a text control to the text it
    /// shows, its value or else its placeholder, in place of <c>size</c>, <c>cols</c> and <c>rows</c>.</summary>
    internal static bool SizesToContent(Box.Box control)
        => control.Style?.Get(PropertyId.FieldSizing) is CssKeyword { Name: "content" };

    internal static bool SizesWidthToContent(Box.Box control)
        => SizesToContent(control) || Block.IntrinsicSizes.IsIntrinsicSizeKeyword(control.Style?.Get(PropertyId.Width));

    internal static bool SizesHeightToContent(Box.Box control)
        => SizesToContent(control) || Block.IntrinsicSizes.IsIntrinsicSizeKeyword(control.Style?.Get(PropertyId.Height));

    // A control sized to its text leaves room for the caret after the text, as Chrome does.
    private const double ContentSizedCaretWidth = 1;

    private static readonly Dictionary<PropertyId, CssValue> StartAligned = new()
    {
        [PropertyId.TextAlignAll] = new CssKeyword("start"),
        [PropertyId.TextAlignLast] = new CssKeyword("auto"),
    };

    // Wide enough that no paragraph wraps, and finite so start-aligned lines stay at their offsets.
    private const double UnwrappedWidth = 1e7;

    /// <summary>The intrinsic content width of a single-line text control sized to its text.</summary>
    internal double ContentSizedInputWidth(Box.Box control)
    {
        var fontSize = ResolveFontSize(control.Style);
        var spec = ResolveFontSpec(control.Style);
        var text = FindRun(control) is { } run
            && ControlRunFragment(run, control.Style, textControl: true, 0, fontSize, spec, 0) is { } fragment
            ? fragment.Width : 0;
        return text + (SizesToContent(control) ? ContentSizedCaretWidth : 0);
    }

    // The widest line of the textarea's text with no paragraph wrapped.
    private double ContentSizedTextareaWidth(Box.Box textarea)
    {
        if (FindRun(textarea) is not { } run)
        {
            return ContentSizedCaretWidth;
        }

        var context = ParagraphContextFor(textarea.Element!, textarea.Style?.WithOverrides(StartAligned), run.Style ?? textarea.Style, UnwrappedWidth);
        var fragments = new List<TextFragment>();
        LayParagraphs(run.Text, 0, run.Text.Length, 0, context, fragments, [], [], [], []);
        var width = 0d;
        foreach (var fragment in fragments)
        {
            width = Math.Max(width, fragment.X + fragment.Width);
        }

        return width + (SizesToContent(textarea) ? ContentSizedCaretWidth : 0);
    }

    /// <summary>Lays out in place the run a laid-out textarea shows now, its value or its placeholder.
    /// Its box keeps its size, so only its lines change.</summary>
    internal void RelayoutTextareaText(Box.Box textarea)
        => LayoutTextareaValue(textarea, Math.Max(0, textarea.Frame.Width - textarea.Border.Horizontal - textarea.Padding.Horizontal));

    /// <summary>Lays out in place the run a laid-out single-line text control shows now, its value or
    /// its placeholder. Its box keeps its size, so only its one line changes.</summary>
    internal void RelayoutInputText(Box.Box control)
    {
        var line = control.TextControl!.Lines.Lines[0];
        var fontSize = ResolveFontSize(control.Style);
        var spec = ResolveFontSpec(control.Style);
        var baseline = _measurer.Baseline(fontSize, spec, line.Height);
        if (FindRun(control) is { } run)
        {
            run.Fragments.Clear();
            if (ControlRunFragment(run, control.Style, textControl: true, 0, fontSize, spec, 0) is { } fragment)
            {
                run.Fragments.Add(fragment with { Y = line.Top, Height = line.Height, Baseline = baseline });
            }
        }

        RecordInputLine(control, control.Element!, line.Top, line.Height);
    }

    /// <summary>Records in <see cref="Box.Box.TextControl"/> the one line of single-line text control
    /// <paramref name="box"/>, whose value or placeholder run sits at <paramref name="lineTop"/>.
    /// A password run shows one mask character per code point, so its caret stops map each value
    /// offset to the mask character it starts.</summary>
    private static void RecordInputLine(Box.Box box, Element control, double lineTop, double lineHeight)
    {
        if (FindRun(box) is not { } run)
        {
            box.TextControl = null;
            return;
        }

        TextFragment? fragment = run.Fragments.Count > 0 ? run.Fragments[0] : null;
        if (run.IsPlaceholder)
        {
            var none = new int[run.Fragments.Count];
            var empty = new TextControlLine(0, 0, lineTop, lineHeight, [(float)(fragment?.X ?? 0)]);
            box.TextControl = new TextControlLayout(run, new TextControlLines([empty]), none, none, showsPlaceholder: true);
            return;
        }

        var value = HtmlFormControls.EditText(control);
        var password = control.LocalName == "input" && HtmlFormControls.InputType(control) == "password";
        var stops = new float[value.Length + 1];
        var shownIndex = 0;
        for (var i = 0; i <= value.Length; i++)
        {
            var secondOfPair = i > 0 && i < value.Length && char.IsLowSurrogate(value[i]) && char.IsHighSurrogate(value[i - 1]);
            if (i > 0)
            {
                var closesPair = i >= 2 && char.IsLowSurrogate(value[i - 1]) && char.IsHighSurrogate(value[i - 2]);
                shownIndex += password && closesPair ? 0 : 1;
            }

            stops[i] = secondOfPair ? float.NaN
                : fragment is { } shownFragment ? (float)(shownFragment.X + PenX(shownFragment, shownIndex))
                : 0f;
        }

        var line = new TextControlLine(0, value.Length, lineTop, lineHeight, stops);
        int[] starts = fragment is null ? [] : [0];
        int[] ends = fragment is null ? [] : [value.Length];
        box.TextControl = new TextControlLayout(run, new TextControlLines([line]), starts, ends, showsPlaceholder: false);
    }

    private ParagraphContext ParagraphContextFor(Element element, ComputedStyle? containerStyle, ComputedStyle? textStyle, double width)
    {
        var fontSize = ResolveFontSize(textStyle);
        var spec = ResolveFontSpec(textStyle);
        var lineHeight = ResolveLineHeight(textStyle, fontSize, spec);
        var indent = ResolveTextIndent(containerStyle, fontSize, width);
        return new ParagraphContext(element, containerStyle, textStyle, width, WhiteSpaceMode.Resolve(textStyle), lineHeight,
            _measurer.Baseline(fontSize, spec, lineHeight),
            EmptyLineX(containerStyle, indent.At(first: true, forced: true), width),
            EmptyLineX(containerStyle, indent.At(first: false, forced: true), width));
    }

    // Lays out every paragraph of text into an empty assembly.
    private void Build(TextareaAssembly assembly, string text, ParagraphContext context)
    {
        assembly.Run.Fragments.Clear();
        LayParagraphs(text, 0, text.Length, 0, context, assembly.Run.Fragments, assembly.Starts, assembly.Ends, assembly.Lines,
            assembly.Paragraphs);
        assembly.Text = text;
    }

    // Lays out only the paragraphs that the change from the assembly's text to text touches, between
    // their longest common prefix and suffix, and moves the paragraphs after them.
    private void Update(TextareaAssembly assembly, string text, ParagraphContext context)
    {
        var old = assembly.Text;
        if (string.Equals(old, text, StringComparison.Ordinal))
        {
            assembly.Text = text;
            return;
        }

        var prefix = old.AsSpan().CommonPrefixLength(text);
        var suffix = CommonSuffixLength(old.AsSpan(prefix), text.AsSpan(prefix));
        var delta = text.Length - old.Length;
        var paragraphs = assembly.Paragraphs;
        var first = ParagraphAt(paragraphs, prefix);
        var last = ParagraphAt(paragraphs, old.Length - suffix);
        var from = paragraphs[first];
        var to = paragraphs[last];

        var fragments = new List<TextFragment>();
        var starts = new List<int>();
        var ends = new List<int>();
        var lines = new List<TextControlLine>();
        var slots = new List<ParagraphSlot>();
        var height = LayParagraphs(text, from.Start, to.Start + to.Length + delta, from.Top, context, fragments, starts, ends, lines, slots);

        var fragmentFrom = from.FirstFragment;
        var fragmentCount = to.FirstFragment + to.FragmentCount - fragmentFrom;
        var lineFrom = from.FirstLine;
        var lineCount = to.FirstLine + to.LineCount - lineFrom;
        var heightDelta = height - (to.Top + to.Height - from.Top);
        var runFragments = assembly.Run.Fragments;
        Splice(runFragments, fragmentFrom, fragmentCount, fragments);
        Splice(assembly.Starts, fragmentFrom, fragmentCount, starts);
        Splice(assembly.Ends, fragmentFrom, fragmentCount, ends);
        Splice(assembly.Lines, lineFrom, lineCount, lines);

        // LayParagraphs numbered the new fragments and lines from zero.
        for (var i = 0; i < slots.Count; i++)
        {
            slots[i] = slots[i] with { FirstFragment = slots[i].FirstFragment + fragmentFrom, FirstLine = slots[i].FirstLine + lineFrom };
        }

        Splice(paragraphs, first, last - first + 1, slots);

        for (var i = fragmentFrom + fragments.Count; i < runFragments.Count; i++)
        {
            if (heightDelta != 0)
            {
                runFragments[i] = runFragments[i] with { Y = runFragments[i].Y + heightDelta };
            }

            assembly.Starts[i] += delta;
            assembly.Ends[i] += delta;
        }

        for (var i = lineFrom + lines.Count; i < assembly.Lines.Count; i++)
        {
            assembly.Lines[i] = assembly.Lines[i].Shifted(delta, heightDelta);
        }

        var fragmentShift = fragments.Count - fragmentCount;
        var lineShift = lines.Count - lineCount;
        for (var i = first + slots.Count; i < paragraphs.Count; i++)
        {
            var slot = paragraphs[i];
            paragraphs[i] = slot with
            {
                Start = slot.Start + delta,
                Top = slot.Top + heightDelta,
                FirstFragment = slot.FirstFragment + fragmentShift,
                FirstLine = slot.FirstLine + lineShift,
            };
        }

        assembly.Text = text;
    }

    // Lays out the paragraphs of text[start, end), where start begins a paragraph and end ends one,
    // from top down. Appends their fragments, fragment offsets, lines and paragraphs in value
    // coordinates, numbering fragments and lines from the lists' current ends, and returns their height.
    private double LayParagraphs(string text, int start, int end, double top, ParagraphContext context, List<TextFragment> fragments,
        List<int> starts, List<int> ends, List<TextControlLine> lines, List<ParagraphSlot> slots)
    {
        var y = top;
        var paragraphStart = start;
        while (true)
        {
            var paragraphEnd = context.WhiteSpace.PreserveNewlines ? text.IndexOf('\n', paragraphStart, end - paragraphStart) : -1;
            if (paragraphEnd < 0)
            {
                paragraphEnd = end;
            }

            var firstParagraph = paragraphStart == 0;
            var laid = paragraphEnd == paragraphStart
                ? EmptyParagraph(firstParagraph ? context.EmptyLineX : context.LaterEmptyLineX, context.LineHeight, context.Baseline)
                : LayoutParagraph(text[paragraphStart..paragraphEnd], firstParagraph, context);
            slots.Add(new ParagraphSlot(paragraphStart, paragraphEnd - paragraphStart, y, laid.Height, fragments.Count,
                laid.Fragments.Length, lines.Count, laid.Lines.Length));
            foreach (var fragment in laid.Fragments)
            {
                fragments.Add(fragment with { Y = fragment.Y + y });
            }

            for (var i = 0; i < laid.FragmentStarts.Length; i++)
            {
                starts.Add(paragraphStart + laid.FragmentStarts[i]);
                ends.Add(paragraphStart + laid.FragmentEnds[i]);
            }

            foreach (var line in laid.Lines)
            {
                lines.Add(new TextControlLine(paragraphStart + line.Start, paragraphStart + line.End, y + line.Top, line.Height, line.Stops));
            }

            y += laid.Height;
            if (paragraphEnd == end)
            {
                return y - top;
            }

            paragraphStart = paragraphEnd + 1;
        }
    }

    private static int CommonSuffixLength(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        var limit = Math.Min(a.Length, b.Length);
        var length = 0;
        while (length < limit && a[a.Length - 1 - length] == b[b.Length - 1 - length])
        {
            length++;
        }

        return length;
    }

    // The paragraph that holds offset: the last one that starts at or before it.
    private static int ParagraphAt(List<ParagraphSlot> paragraphs, int offset)
    {
        var low = 0;
        var high = paragraphs.Count - 1;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (paragraphs[mid].Start <= offset)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        return low;
    }

    // Replaces list[index, index + count) with replacement, overwriting in place where it can.
    private static void Splice<T>(List<T> list, int index, int count, List<T> replacement)
    {
        var common = Math.Min(count, replacement.Count);
        for (var i = 0; i < common; i++)
        {
            list[index + i] = replacement[i];
        }

        if (count > common)
        {
            list.RemoveRange(index + common, count - common);
        }
        else if (replacement.Count > common)
        {
            list.InsertRange(index + common, replacement.GetRange(common, replacement.Count - common));
        }
    }

    private static TextBox? FindRun(Box.Box box)
    {
        foreach (var child in box.Children)
        {
            if (child is TextBox text)
            {
                return text;
            }

            if (child.Kind == BoxKind.AnonymousBlock && FindRun(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private static string ParagraphKey(ParagraphContext context)
    {
        var key = new StringBuilder();
        key.Append(context.Width.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        key.Append('|').Append((int)Starling.Dom.CharacterTransform.Language(context.Element));
        foreach (var style in (ReadOnlySpan<ComputedStyle?>)[context.ContainerStyle, context.TextStyle])
        {
            foreach (var property in ParagraphProperties)
            {
                key.Append('|');
                if (style?.Get(property) is { } value)
                {
                    key.Append(ComputedStyle.ToCssText(value));
                }
            }
        }

        return key.ToString();
    }

    // The caret of an empty line sits at the start edge, or where text-align puts a line's content.
    private static double EmptyLineX(ComputedStyle? style, double indent, double width)
    {
        var align = (style?.Get(PropertyId.TextAlignLast) as CssKeyword)?.Name;
        if (align is null or "auto")
        {
            align = (style?.Get(PropertyId.TextAlignAll) as CssKeyword)?.Name;
        }
        else if (align == "justify")
        {
            return width / 2;
        }
        return align switch
        {
            "center" or "-webkit-center" => width / 2,
            "right" or "end" or "-webkit-right" => width,
            _ => Math.Max(0, indent),
        };
    }

    private static ParagraphLines EmptyParagraph(double x, double lineHeight, double baseline)
        => new(lineHeight,
            [new TextFragment(string.Empty, x, 0, 0, lineHeight, baseline)],
            [0],
            [0],
            [new ParagraphLine(0, 0, 0, lineHeight, [(float)x])]);

    private ParagraphLines LayoutParagraph(string paragraph, bool firstParagraph, ParagraphContext context)
    {
        var container = new BlockBox(context.ContainerStyle, context.Element);
        var run = new TextBox(paragraph, context.TextStyle);
        container.AppendChild(run);
        var height = LayoutLines(container, context.Width, measure: false, floats: null, verticalLines: false, editableValue: true, firstParagraph: firstParagraph);
        _tokens.Remove(run);

        var fragments = run.Fragments.ToArray();
        var rendered = TextTransforms.ApplyToRun(paragraph, context.TextStyle, run, keepLength: false);
        var (starts, ends) = AlignFragments(rendered, fragments, context.WhiteSpace.CollapseSpaces);
        if (rendered.Length != paragraph.Length)
        {
            ScaleOffsets(starts, rendered.Length, paragraph.Length);
            ScaleOffsets(ends, rendered.Length, paragraph.Length);
        }

        var lines = new List<ParagraphLine>();
        var lineFirst = 0;
        for (var i = 1; i <= fragments.Length; i++)
        {
            if (i < fragments.Length && fragments[i].Y == fragments[lineFirst].Y)
            {
                continue;
            }

            var start = lines.Count == 0 ? 0 : starts[lineFirst];
            var end = i == fragments.Length ? paragraph.Length : starts[i];
            lines.Add(new ParagraphLine(start, end, fragments[lineFirst].Y, fragments[lineFirst].Height,
                Stops(paragraph, fragments, starts, ends, lineFirst, i, start, end)));
            lineFirst = i;
        }

        return new ParagraphLines(height, fragments, starts, ends, [.. lines]);
    }

    // The value offsets each fragment covers. The fragments follow the text in order; collapsed
    // white space either leads a line and was dropped, or became one space fragment.
    private static (int[] Starts, int[] Ends) AlignFragments(string text, TextFragment[] fragments, bool collapse)
    {
        var starts = new int[fragments.Length];
        var ends = new int[fragments.Length];
        var cursor = 0;
        for (var i = 0; i < fragments.Length; i++)
        {
            var fragment = fragments[i].Text;
            if (collapse && fragment == " ")
            {
                starts[i] = cursor;
                cursor++;
                while (cursor < text.Length && IsCollapsible(text[cursor]))
                {
                    cursor++;
                }
            }
            else
            {
                while (collapse && cursor < text.Length && IsCollapsible(text[cursor]))
                {
                    cursor++;
                }

                starts[i] = cursor;
                cursor = Math.Min(cursor + fragment.Length, text.Length);
            }

            cursor = Math.Min(cursor, text.Length);
            ends[i] = cursor;
        }

        return (starts, ends);

        static bool IsCollapsible(char c) => c is ' ' or '\t' or '\n' or '\r';
    }

    private static void ScaleOffsets(int[] offsets, int from, int to)
    {
        for (var i = 0; i < offsets.Length; i++)
        {
            offsets[i] = (int)Math.Round(offsets[i] * (double)to / from);
        }
    }

    // The caret's left edge before each offset of the line [start, end].
    private static float[] Stops(string text, TextFragment[] fragments, int[] starts, int[] ends, int first, int last, int start, int end)
    {
        var stops = new float[end - start + 1];
        var x = fragments[first].X;
        var next = start;
        for (var i = first; i < last; i++)
        {
            var fragment = fragments[i];
            for (; next < starts[i] && next <= end; next++)
            {
                stops[next - start] = (float)x;
            }

            var span = ends[i] - starts[i];
            for (; next < ends[i] && next <= end; next++)
            {
                var index = next - starts[i];
                var charIndex = span == fragment.Text.Length ? index : index == 0 ? 0 : fragment.Text.Length;
                stops[next - start] = next > 0 && next < text.Length && char.IsLowSurrogate(text[next]) && char.IsHighSurrogate(text[next - 1])
                    ? float.NaN
                    : (float)(fragment.X + PenX(fragment, charIndex));
            }

            x = fragment.X + fragment.Width;
        }

        for (; next <= end; next++)
        {
            stops[next - start] = (float)x;
        }

        return stops;
    }

    // The pen offset before code unit index within a fragment. Letter- and word-spacing widen
    // the fragment past its shaped advance, spread evenly over its code units.
    private static double PenX(TextFragment fragment, int index)
    {
        var length = fragment.Text.Length;
        if (length == 0 || index <= 0)
        {
            return 0;
        }

        if (index >= length)
        {
            return fragment.Width;
        }

        if (fragment.Shaped is { } shaped && shaped.Glyphs.Length == length)
        {
            return shaped.Glyphs[index].X + (index * (fragment.Width - shaped.Advance) / length);
        }

        return fragment.Width * index / length;
    }

    /// <summary>One visual line of a paragraph, offsets and top relative to the paragraph.</summary>
    private sealed record ParagraphLine(int Start, int End, double Top, double Height, float[] Stops);

    /// <summary>A paragraph's laid-out fragments, the offsets each covers, and its lines.</summary>
    private sealed record ParagraphLines(double Height, TextFragment[] Fragments, int[] FragmentStarts, int[] FragmentEnds, ParagraphLine[] Lines);

    /// <summary>Layout inputs shared by the paragraphs of a textarea.</summary>
    private readonly record struct ParagraphContext(Element Element, ComputedStyle? ContainerStyle, ComputedStyle? TextStyle,
        double Width, WhiteSpaceMode WhiteSpace, double LineHeight, double Baseline, double EmptyLineX, double LaterEmptyLineX);

    /// <summary>A paragraph of the value at offset <see cref="Start"/>, <see cref="Length"/> code units
    /// before its line feed, with the fragments and lines that draw it.</summary>
    private readonly record struct ParagraphSlot(int Start, int Length, double Top, double Height, int FirstFragment, int FragmentCount,
        int FirstLine, int LineCount);

    private sealed class TextareaHolder
    {
        public TextareaAssembly? Last { get; set; }
    }

    /// <summary>A textarea value laid out at one width, style and set of fonts: the run whose
    /// fragments draw it, the value offsets of each fragment, its lines and its paragraphs.</summary>
    private sealed class TextareaAssembly(TextBox run, object environment, string key)
    {
        public TextBox Run { get; } = run;

        public object Environment { get; } = environment;

        public string Key { get; } = key;

        public string Text { get; set; } = string.Empty;

        public List<int> Starts { get; } = [];

        public List<int> Ends { get; } = [];

        public List<TextControlLine> Lines { get; } = [];

        public List<ParagraphSlot> Paragraphs { get; } = [];

        public TextControlLayout? Published { get; set; }

        // The same layout for the run of a rebuilt box tree, which starts with no fragments.
        public TextareaAssembly CopyTo(TextBox other)
        {
            var copy = new TextareaAssembly(other, Environment, Key) { Text = Text };
            other.Fragments.Clear();
            other.Fragments.AddRange(Run.Fragments);
            copy.Starts.AddRange(Starts);
            copy.Ends.AddRange(Ends);
            copy.Lines.AddRange(Lines);
            copy.Paragraphs.AddRange(Paragraphs);
            return copy;
        }
    }
}
