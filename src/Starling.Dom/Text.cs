using System.Text;

namespace Starling.Dom;

public abstract class CharacterData : Node
{
    // Appends to long data go to a builder, so a parser that appends many
    // small chunks to one node costs linear time. _data caches the builder's
    // contents and is null after an append until something reads it.
    private const int BuilderThreshold = 256;
    private string? _data;
    private StringBuilder? _appended;

    protected CharacterData(string data)
    {
        _data = data;
    }

    private string Current => _data ??= _appended!.ToString();

    private int CurrentLength => _data?.Length ?? _appended!.Length;

    /// <summary>Setting replaces all of the data, so live range boundaries in
    /// this node move to offset 0 even when the value is unchanged.
    /// <a href="https://dom.spec.whatwg.org/#dom-characterdata-data">DOM §4.10</a></summary>
    public string Data
    {
        get => Current;
        set => ReplaceDataCore(0, CurrentLength, value ?? string.Empty);
    }

    internal void CopyTo(Span<char> destination)
    {
        if (_data is not null)
        {
            _data.AsSpan().CopyTo(destination);
        }
        else
        {
            _appended!.CopyTo(0, destination, _appended.Length);
        }
    }

    public override string? NodeValue
    {
        get => Data;
        set => Data = value ?? string.Empty;
    }

    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string TextContent
    {
        get => Data;
        set => Data = value ?? string.Empty;
    }

    /// <summary>The number of UTF-16 code units in the data.
    /// <a href="https://dom.spec.whatwg.org/#dom-characterdata-length">DOM §4.10</a></summary>
    public int Length => CurrentLength;

    /// <summary>
    /// <a href="https://dom.spec.whatwg.org/#concept-cd-substring">Substring data</a>:
    /// returns count code units starting at offset, clamped to the end. Throws
    /// IndexSizeError when offset is past the end.
    /// </summary>
    public string SubstringData(uint offset, uint count)
    {
        var length = CurrentLength;
        if (offset > (uint)length)
        {
            throw DomException.Create("IndexSizeError",
                $"substringData: offset {offset} is past the data length {length}.");
        }

        uint available = (uint)length - offset;
        uint take = count > available ? available : count;
        return _data is not null
            ? _data.Substring((int)offset, (int)take)
            : _appended!.ToString((int)offset, (int)take);
    }

    /// <summary>Append data to the end. <a href="https://dom.spec.whatwg.org/#dom-characterdata-appenddata">DOM §4.10</a></summary>
    public void AppendData(string data) => ReplaceData((uint)CurrentLength, 0, data);

    /// <summary>Insert data at offset. Throws IndexSizeError when offset is past the end.</summary>
    public void InsertData(uint offset, string data) => ReplaceData(offset, 0, data);

    /// <summary>Delete count code units at offset, clamped to the end. Throws IndexSizeError when offset is past the end.</summary>
    public void DeleteData(uint offset, uint count) => ReplaceData(offset, count, string.Empty);

    /// <summary>
    /// <a href="https://dom.spec.whatwg.org/#concept-cd-replace">Replace data</a>:
    /// the primitive the other mutators defer to. Removes count code units at
    /// offset (clamped to the end) and inserts data there. Throws IndexSizeError
    /// when offset is past the end. Live range boundaries in this node follow
    /// the edit.
    /// </summary>
    public void ReplaceData(uint offset, uint count, string data)
    {
        var length = CurrentLength;
        if (offset > (uint)length)
        {
            throw DomException.Create("IndexSizeError",
                $"replaceData: offset {offset} is past the data length {length}.");
        }

        uint available = (uint)length - offset;
        uint remove = count > available ? available : count;
        ReplaceDataCore((int)offset, (int)remove, data ?? string.Empty);
    }

    private void ReplaceDataCore(int offset, int count, string data)
    {
        var oldLength = CurrentLength;
        var oldData = new PreviousData(_data, _appended, oldLength);
        bool changed;
        if (offset == oldLength && count == 0 && oldLength >= BuilderThreshold)
        {
            changed = data.Length > 0;
            if (changed)
            {
                _appended ??= new StringBuilder(_data);
                _appended.Append(data);
                _data = null;
            }
        }
        else if (count == oldLength)
        {
            changed = _data is null ? !_appended!.Equals(data.AsSpan()) : _data != data;
            _data = data;
            _appended = null;
        }
        else
        {
            var old = Current;
            changed = !old.AsSpan(offset, count).SequenceEqual(data);
            if (changed)
            {
                _data = string.Concat(old.AsSpan(0, offset), data, old.AsSpan(offset + count));
                _appended = null;
            }
        }

        DomRange.OnReplaceData(this, offset, count, data.Length);
        OnDataReplaced();

        // The mutation record is due even when the data is unchanged; layout is not.
        if (changed)
        {
            if (ParentNode is Element { LocalName: "textarea", InputValue: null } textarea)
            {
                HtmlFormControls.ClampSelection(textarea);
                textarea.FormStateIfAny?.ValueRanges?.ValueChanged(textarea);
            }

            OwnerDocument?.NoteCharacterDataChange(this, oldLength);
            OnTreeMutated(affectsLayout: ParentNode is null || !NeverRenders(ParentNode));
            OwnerDocument?.RecordLayoutMutation(this, LayoutChangeKind.TextChanged);
            // HTML §4.2.6: a style element's sheet follows its child text.
            if (ParentNode is Element { LocalName: "style" } style)
            {
                HtmlStyleElements.Update(style);
                if (IsConnectedToDocument)
                {
                    OwnerDocument?.NotifyStyleSheetsChanged();
                }
            }
        }

        OwnerDocument?.CharacterDataMutated?.Invoke(this, oldData);
    }

    /// <summary>Runs in DOM "replace data" after the data and the live ranges
    /// change, also when the new data equals the old data.</summary>
    private protected virtual void OnDataReplaced()
    {
    }

    // Appends keep the old prefix intact. Materialize it only when the first
    // observer requests it and share the resulting string with later observers.
    internal struct PreviousData(string? value, StringBuilder? builder, int length)
    {
        internal string GetValue() => value ??= builder!.ToString(0, length);
    }
}

public class Text : CharacterData
{
    public Text(string data) : base(data)
    {
    }

    public override NodeKind Kind => NodeKind.Text;

    public override string NodeName => "#text";

    /// <summary>DOM §4.2.2.3 <c>assignedSlot</c>: the slot this text is
    /// assigned to, or null when there is none or its shadow root is closed.</summary>
    public Element? AssignedSlot => Element.FindOpenSlot(this);

    public override string ToString() => $"Text({Data.Length} chars)";

    /// <summary>
    /// The concatenated data of this node and its contiguous Text-node siblings,
    /// in tree order. <a href="https://dom.spec.whatwg.org/#dom-text-wholetext">DOM §4.11</a>
    /// </summary>
    public string WholeText
    {
        get
        {
            if (PreviousSibling is not Text && NextSibling is not Text)
            {
                return Data;
            }

            var start = this;
            var length = Length;
            while (start.PreviousSibling is Text previous)
            {
                length = checked(length + previous.Length);
                start = previous;
            }
            for (var node = NextSibling; node is Text text; node = node.NextSibling)
            {
                length = checked(length + text.Length);
            }

            return string.Create(length, start, static (target, first) =>
            {
                for (Node? node = first; node is Text text; node = node.NextSibling)
                {
                    text.CopyTo(target);
                    target = target[text.Length..];
                }
            });
        }
    }

    /// <summary>
    /// Split this node at offset: the data after offset moves into a new Text node
    /// inserted as the next sibling, which is returned. Throws IndexSizeError when
    /// offset is past the end.
    /// <a href="https://dom.spec.whatwg.org/#dom-text-splittext">DOM §4.11</a>
    /// </summary>
    public Text SplitText(uint offset)
    {
        if (offset > (uint)Length)
        {
            throw DomException.Create("IndexSizeError",
                $"splitText: offset {offset} is past the data length {Length}.");
        }

        uint count = (uint)Length - offset;
        var newNode = new Text(SubstringData(offset, count)) { OwnerDocument = OwnerDocument };

        if (ParentNode is { } parent)
        {
            parent.InsertBefore(newNode, NextSibling);
            DomRange.OnSplitText(this, newNode, (int)offset);
        }

        DeleteData(offset, count);
        return newNode;
    }
}

public sealed class Comment : CharacterData
{
    public Comment(string data) : base(data)
    {
    }

    public override NodeKind Kind => NodeKind.Comment;

    public override string NodeName => "#comment";
}

/// <summary>A CDATASection, which is a Text node.
/// <a href="https://dom.spec.whatwg.org/#interface-cdatasection">DOM §4.12</a></summary>
public sealed class CData : Text
{
    public CData(string data) : base(data)
    {
    }

    public override NodeKind Kind => NodeKind.CDataSection;

    public override string NodeName => "#cdata-section";
}
