// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using Starling.Layout.Text;
using Starling.Paint.DisplayList;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Ui.Tests;

/// <summary>Every character advances 7 px, so expected positions are plain arithmetic.</summary>
internal sealed class FixedWidthMeasurer : ITextMeasurer
{
    public const double Advance = 7;

    public double MeasureWidth(string text, double fontSize, FontSpec spec) => text.Length * Advance;

    public ShapedRun Shape(string text, double fontSize, FontSpec spec)
    {
        var glyphs = new ShapedGlyph[text.Length];
        for (var i = 0; i < glyphs.Length; i++)
        {
            glyphs[i] = new ShapedGlyph(text[i], (float)(i * Advance), 0);
        }

        return new GlyphShapedRun(glyphs, text.Length * Advance);
    }

    public double NormalLineHeight(double fontSize, FontSpec spec) => fontSize * 1.2;

    public double Baseline(double fontSize, FontSpec spec) => fontSize * 0.8;

    public double XHeight(double fontSize, FontSpec spec) => fontSize * 0.5;

    public CharWidths? CharWidths(double fontSize, FontSpec spec) => null;
}

internal static class W
{
    public static Widget.Column Column(params Widget[] children) => new([.. children]);

    public static Widget.Row Row(params Widget[] children) => new([.. children]);

    public static Widget.Scroll Scroll(params Widget[] children) => new([.. children]);

    public static Widget.Section Section(string title, params Widget[] children) => new(title, [.. children]);

    public static Widget.Text Body(string value) => new(value, TextRole.Body);

    public static Widget.ListItem Item(int index, bool actionable = true) =>
        new(new ItemKey($"k{index}"), $"Item {index}") { ActionName = actionable ? new ActionName($"open {index}") : null };

    public static Widget.Scroll Items(int count, bool actionable = true)
    {
        var builder = ImmutableArray.CreateBuilder<Widget>(count);
        for (var i = 0; i < count; i++)
        {
            builder.Add(Item(i, actionable));
        }

        return new Widget.Scroll(builder.MoveToImmutable());
    }
}

internal static class Items
{
    public static List<DrawText> Texts(PaintList list) => [.. list.Items.OfType<DrawText>()];

    public static DrawText Text(PaintList list, string text) => Texts(list).Single(t => t.Text == text);

    public static List<string> ItemTitles(PaintList list) =>
        [.. Texts(list).Where(t => t.Text.StartsWith("Item ", StringComparison.Ordinal)).Select(t => t.Text)];
}
