// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;

namespace Starling.Css.Values;

/// <summary>A synchronous view of a CSS value or one argument of a function.</summary>
internal readonly ref struct ComponentValues
{
    private readonly ReadOnlySpan<CssComponentValue> _span;
    private readonly IReadOnlyList<CssComponentValue>? _list;
    private readonly int _offset;

    public ComponentValues(IReadOnlyList<CssComponentValue> values)
    {
        Length = values.Count;
        switch (values)
        {
            case List<CssComponentValue> list:
                _span = CollectionsMarshal.AsSpan(list);
                break;
            case CssComponentValue[] array:
                _span = array;
                break;
            default:
                _list = values;
                break;
        }
    }

    private ComponentValues(ComponentValues source, int offset, int length)
    {
        Length = length;
        _list = source._list;
        if (_list is null)
        {
            _span = source._span.Slice(offset, length);
        }
        else
        {
            _offset = source._offset + offset;
        }
    }

    public int Length { get; }

    public CssComponentValue this[int index] => _list is null ? _span[index] : _list[_offset + index];

    public int ArgumentCount(int start = 0)
    {
        if (start > Length)
        {
            return 0;
        }

        int count = 1;
        for (int i = start; i < Length; i++)
        {
            if (this[i] is CssTokenValue { Token.Type: CssTokenType.Comma })
            {
                count++;
            }
        }

        return count;
    }

    // Commas in nested functions and blocks belong to their own component lists.
    public ComponentValues ReadArgument(scoped ref int position)
    {
        int start = position;
        while (position < Length && this[position] is not CssTokenValue { Token.Type: CssTokenType.Comma })
        {
            position++;
        }

        var argument = new ComponentValues(this, start, position - start);
        position++;
        return argument;
    }
}
