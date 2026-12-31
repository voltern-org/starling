// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Box;

/// <summary>The <c>list-style-position</c> of a marker (CSS Lists 3 §3.2).</summary>
public enum MarkerPosition
{
    /// <summary>The initial value: the marker hangs before the item's content edge.</summary>
    Outside,

    /// <summary>The marker leads the item's first line.</summary>
    Inside,
}

/// <summary>A bullet that Chrome paints as a shape rather than a glyph.</summary>
public enum MarkerSymbol
{
    Disc,
    Circle,
    Square,
}

/// <summary>What a list item's marker shows.</summary>
public abstract record MarkerContent
{
    private MarkerContent()
    {
    }

    public sealed record Symbol(MarkerSymbol Shape) : MarkerContent;

    public sealed record Text(string Value) : MarkerContent;

    /// <summary>Text and image symbols from a counter or explicit marker content, in logical order.</summary>
    public sealed record Sequence(IReadOnlyList<MarkerContent> Parts) : MarkerContent;

    /// <summary>A <c>list-style-image</c> drawn at <paramref name="Width"/> by <paramref name="Height"/> CSS px.</summary>
    public sealed record Image(ImageSource Source, double Width, double Height) : MarkerContent;

    /// <summary>A color or cross-fade image, sized against the marker's em square.</summary>
    public sealed record Generated(BackgroundImage Value, double Width, double Height) : MarkerContent;

    /// <summary>A gradient <c>list-style-image</c>, which has no natural size, drawn as a <paramref name="Size"/> CSS px square.</summary>
    public sealed record Gradient(CssGradient Value, double Size) : MarkerContent;
}

/// <summary>
/// The <c>::marker</c> box of a <c>display: list-item</c> box (CSS Lists 3
/// §3), its first child. An inside marker is an inline box at the start of
/// the first line. An outside marker takes no part in inline flow; block
/// layout places it before the item's content edge on the first baseline.
/// A text marker holds its text as a child text box.
/// </summary>
public sealed class MarkerBox : InlineBox
{
    public MarkerBox(ComputedStyle style, MarkerPosition position, MarkerContent content)
        : base(style, element: null)
    {
        Position = position;
        Content = content;
        if (content is MarkerContent.Text text)
        {
            AppendChild(new TextBox(text.Value, style));
        }
        else if (content is MarkerContent.Sequence sequence)
        {
            var imageStyle = style.WithOverrides(new Dictionary<PropertyId, CssValue> { [PropertyId.Display] = new CssKeyword("inline-block") });
            foreach (var part in sequence.Parts)
            {
                AppendChild(part is MarkerContent.Text run
                    ? new TextBox(run.Value, style)
                    : new MarkerBox(imageStyle, MarkerPosition.Inside, part));
            }
        }
    }

    public MarkerPosition Position { get; }

    /// <summary>What the marker shows. Counter changes update a text marker in place.</summary>
    public MarkerContent Content { get; private set; }

    /// <summary>The text of a text marker.</summary>
    public TextBox? Label => Content is MarkerContent.Text ? (TextBox)Children[0] : null;

    /// <summary>Replaces a text marker's text. Returns false when it is unchanged.</summary>
    internal bool UpdateText(string text)
    {
        if (Content is not MarkerContent.Text old || old.Value == text || Label is not { } label)
        {
            return false;
        }

        Content = new MarkerContent.Text(text);
        label.Text = text;
        label.Fragments.Clear();
        return true;
    }
}
