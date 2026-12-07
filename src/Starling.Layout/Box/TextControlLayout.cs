// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Editing;

namespace Starling.Layout.Box;

/// <summary>The laid-out value of a text control: the run that draws it, its visual lines, and
/// the value offsets each fragment of the run covers.</summary>
public sealed class TextControlLayout
{
    /// <summary>Width of the insertion caret in CSS pixels.</summary>
    public const double CaretWidth = 1d;

    private readonly IReadOnlyList<int> _fragmentStarts;
    private readonly IReadOnlyList<int> _fragmentEnds;

    internal TextControlLayout(TextBox text, TextControlLines lines, IReadOnlyList<int> fragmentStarts, IReadOnlyList<int> fragmentEnds,
        bool showsPlaceholder)
    {
        Text = text;
        Lines = lines;
        _fragmentStarts = fragmentStarts;
        _fragmentEnds = fragmentEnds;
        ShowsPlaceholder = showsPlaceholder;
    }

    /// <summary>The run whose fragments draw the value or the placeholder.</summary>
    public TextBox Text { get; }

    /// <summary>The lines of the value. An empty value has one empty line, also when the
    /// placeholder shows.</summary>
    public TextControlLines Lines { get; }

    /// <summary>True when the run draws the placeholder, whose fragments cover no value offsets.</summary>
    public bool ShowsPlaceholder { get; }

    /// <summary>The value offsets [Start, End) that fragment <paramref name="index"/> of
    /// <see cref="Text"/> draws.</summary>
    public (int Start, int End) FragmentRange(int index) => (_fragmentStarts[index], _fragmentEnds[index]);
}
