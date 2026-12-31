namespace Starling.Html.InputStream;

/// <summary>
/// Implements the input-stream preprocessor from
/// <see href="https://html.spec.whatwg.org/multipage/parsing.html#preprocessing-the-input-stream">
/// WHATWG HTML §13.2.4</see>, which delegates to
/// <see href="https://infra.spec.whatwg.org/#normalize-newlines">INFRA "normalize newlines"</see>:
/// <list type="bullet">
///   <item>Replace <c>U+000D U+000A</c> with a single <c>U+000A</c>.</item>
///   <item>Replace standalone <c>U+000D</c> with <c>U+000A</c>.</item>
/// </list>
/// <para>
/// NULL (<c>U+0000</c>) is <strong>not</strong> remapped here. Each tokenizer
/// state decides what to do with NULL per §13.2.5 — Data emits it verbatim
/// with a parse error; name-buffer states (tag name, attribute name, …) map
/// it to U+FFFD with a parse error. Doing the mapping at the preprocessor
/// would conflate a literal U+FFFD in source with a normalized NULL.
/// </para>
/// BOM stripping is the caller's responsibility (it happens in the byte-level
/// encoding sniffer per §13.2.3, which lives in <c>ByteSniffer</c>).
/// </summary>
/// <remarks>
/// The preprocessor is push-driven so the tokenizer can consume bytes as they
/// arrive on the network. Call <see cref="Feed(System.ReadOnlySpan{char})"/>
/// repeatedly with successive chunks; on the final chunk call
/// <see cref="EndOfInput"/> so a trailing standalone <c>U+000D</c> is emitted.
/// </remarks>
public sealed class PreprocessedStream
{
    // A pending '\r' (U+000D) may need to suppress a following '\n' or be
    // emitted as '\n'. We can't decide until we see the next char (or EOF),
    // so we buffer it across Feed() calls.
    private bool _pendingCr;

    private readonly GapBuffer _buffer;
    private int _pos;

    public PreprocessedStream() => _buffer = new();

    // A synchronous speculative scan shares the input but advances only its own cursor.
    internal PreprocessedStream(PreprocessedStream source)
    {
        _buffer = source._buffer;
        _pos = source._pos;
    }

    // HTML §13.2.4 "insertion point": dynamic markup insertion inserts input
    // here, and the tokenizer reads no further than here while it is defined.
    // Null means undefined. Saved points belong to enclosing script runs and
    // shift when input is inserted before them.
    private int? _insertionPoint;
    private readonly Stack<int?> _savedInsertionPoints = new();

    /// <summary>
    /// Push more code points into the stream. Each character is treated as a
    /// UTF-16 code unit; surrogate pairs are not joined here (the tokenizer
    /// uses code units, not runes, because the spec's algorithms are defined
    /// in terms of code points but every state machine inspection is a single
    /// code-unit comparison — see <see href="https://html.spec.whatwg.org/multipage/parsing.html#tokenization"/>).
    /// </summary>
    public void Feed(ReadOnlySpan<char> chars)
    {
        if (chars.IsEmpty)
        {
            return;
        }

        if (_pendingCr)
        {
            _buffer.InsertNormalized(_buffer.Count, "\r");
        }

        _pendingCr = chars[^1] == '\r';
        _buffer.InsertNormalized(_buffer.Count, _pendingCr ? chars[..^1] : chars);
    }

    /// <summary>
    /// Signal end-of-input. Flushes a dangling <c>\r</c> as <c>\n</c>.
    /// Idempotent.
    /// </summary>
    public void EndOfInput()
    {
        if (_pendingCr)
        {
            _pendingCr = false;
            _buffer.InsertNormalized(_buffer.Count, "\r");
        }
    }

    /// <summary>
    /// Returns the next code point, or <c>-1</c> if the stream is currently
    /// drained. Callers receiving <c>-1</c> may push more bytes via
    /// <see cref="Feed(System.ReadOnlySpan{char})"/> and try again, or call
    /// <see cref="EndOfInput"/> followed by one more <see cref="Read"/> to
    /// flush a pending <c>\r</c>.
    /// </summary>
    public int Read()
    {
        if (_pos >= Limit)
        {
            return -1;
        }

        return _buffer[_pos++];
    }

    /// <summary>
    /// Look at the next code point without consuming it. <c>-1</c> if drained.
    /// </summary>
    public int Peek()
    {
        if (_pos >= Limit)
        {
            return -1;
        }

        return _buffer[_pos];
    }

    /// <summary>
    /// Look at the code point <paramref name="offset"/> positions past
    /// <see cref="Peek"/>. <c>-1</c> if past the buffered region.
    /// </summary>
    public int PeekAt(int offset)
    {
        var idx = _pos + offset;
        if (idx < 0 || idx >= Limit)
        {
            return -1;
        }

        return _buffer[idx];
    }

    /// <summary>Advance the read position by <paramref name="n"/> code points.</summary>
    public void Advance(int n)
    {
        _pos += n;
        if (_pos > Limit)
        {
            _pos = Limit;
        }
    }

    /// <summary>
    /// Number of code points still buffered before the insertion point, or
    /// before the end of the buffer when the insertion point is undefined.
    /// </summary>
    public int Remaining => Limit - _pos;

    /// <summary>True when input lies past a defined insertion point, so
    /// running out of <see cref="Remaining"/> input is not the end of the
    /// stream.</summary>
    public bool HasInputPastInsertionPoint => Limit < _buffer.Count;

    /// <summary>True while the insertion point is defined.</summary>
    public bool HasInsertionPoint => _insertionPoint is not null;

    private int Limit => _insertionPoint ?? _buffer.Count;

    /// <summary>
    /// Sets the insertion point just before the next input character and
    /// saves the previous one for <see cref="RestoreInsertionPoint"/>
    /// (HTML §13.2.6.4.8, a parser-executed script).
    /// </summary>
    public void SaveAndSetInsertionPointAtCursor()
    {
        _savedInsertionPoints.Push(_insertionPoint);
        _insertionPoint = _pos;
    }

    /// <summary>Restores the insertion point that
    /// <see cref="SaveAndSetInsertionPointAtCursor"/> saved.</summary>
    public void RestoreInsertionPoint() => _insertionPoint = _savedInsertionPoints.Pop();

    /// <summary>Makes the insertion point undefined, as after the parser
    /// finishes a script and continues with the rest of its input.</summary>
    public void ClearInsertionPoint() => _insertionPoint = null;

    /// <summary>
    /// Inserts <paramref name="chars"/> just before the insertion point and
    /// moves the insertion point past them (HTML §8.4.3 "document write
    /// steps" step 10). Newlines are normalized across successive writes.
    /// </summary>
    /// <exception cref="InvalidOperationException">The insertion point is
    /// undefined.</exception>
    public void InsertAtInsertionPoint(ReadOnlySpan<char> chars)
    {
        if (_insertionPoint is not { } at)
        {
            throw new InvalidOperationException("The insertion point is undefined.");
        }

        int inserted = _buffer.InsertNormalized(at, chars);
        _insertionPoint = at + inserted;
        if (_savedInsertionPoints.Count > 0)
        {
            var saved = _savedInsertionPoints.ToArray();
            _savedInsertionPoints.Clear();
            for (var i = saved.Length - 1; i >= 0; i--)
            {
                _savedInsertionPoints.Push(saved[i] is { } point && point >= at ? point + inserted : saved[i]);
            }
        }
    }

    // Input inserted at the insertion point lands in a gap kept there, so a
    // write costs its own length, not the length of the input after it.
    private sealed class GapBuffer
    {
        private char[] _items = new char[256];
        private int _gapStart;
        private int _gapEnd = 256;

        public int Count => _items.Length - (_gapEnd - _gapStart);

        public int this[int index]
        {
            get
            {
                var c = index < _gapStart ? _items[index] : _items[index + _gapEnd - _gapStart];
                return c == '\r' ? '\n' : c;
            }
        }

        public int InsertNormalized(int index, ReadOnlySpan<char> chars)
        {
            MoveGapTo(index);
            // A trailing CR is readable immediately as LF. Retain its identity
            // until the next write at this position, even across nested scripts.
            if (!chars.IsEmpty && index > 0 && _items[index - 1] == '\r')
            {
                _items[index - 1] = '\n';
                if (chars[0] == '\n')
                {
                    chars = chars[1..];
                }
            }

            if (_gapEnd - _gapStart < chars.Length)
            {
                Grow(chars.Length);
            }

#if STARLING_BLOOD_ENGINE
            if (chars.Contains('\r'))
            {
                var written = Codecs.BloodNative.HtmlNewlines(chars, mode: 0, _items.AsSpan(_gapStart, chars.Length));
                if (written > 1)
                {
                    _gapStart += written - 1;
                    if (chars[^1] == '\r')
                    {
                        _items[_gapStart - 1] = '\r';
                    }
                    return written - 1;
                }
            }
#endif
            // The unmodified input bounds the space needed after CRLF collapse.
            int cr;
            while ((cr = chars.IndexOf('\r')) >= 0)
            {
                chars[..cr].CopyTo(_items.AsSpan(_gapStart));
                _gapStart += cr;
                chars = chars[(cr + 1)..];
                _items[_gapStart++] = chars.IsEmpty ? '\r' : '\n';
                if (!chars.IsEmpty && chars[0] == '\n')
                {
                    chars = chars[1..];
                }
            }

            chars.CopyTo(_items.AsSpan(_gapStart));
            _gapStart += chars.Length;
            return _gapStart - index;
        }

        private void MoveGapTo(int index)
        {
            if (index < _gapStart)
            {
                var moved = _gapStart - index;
                Array.Copy(_items, index, _items, _gapEnd - moved, moved);
                _gapStart = index;
                _gapEnd -= moved;
            }
            else if (index > _gapStart)
            {
                var moved = index - _gapStart;
                Array.Copy(_items, _gapEnd, _items, _gapStart, moved);
                _gapStart = index;
                _gapEnd += moved;
            }
        }

        private void Grow(int needed)
        {
            var count = Count;
            var capacity = Math.Max(_items.Length * 2, count + needed);
            var items = new char[capacity];
            var tail = _items.Length - _gapEnd;
            Array.Copy(_items, 0, items, 0, _gapStart);
            Array.Copy(_items, _gapEnd, items, capacity - tail, tail);
            _items = items;
            _gapEnd = capacity - tail;
        }
    }
}
