// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Globalization;
using System.Text;

namespace Starling.Url;

/// <summary>Builds URL text in a caller-provided buffer and rents pooled storage when the text grows.</summary>
/// <remarks>Call <see cref="Dispose"/> to return a rented buffer.</remarks>
public ref struct UrlStringBuilder
{
    private static readonly SearchValues<char> FormSafeChars = SearchValues.Create(
        "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz*-._");

    private Span<char> _buffer;
    private char[]? _rented;
    private int _position;
    private int _formFieldCount;

    public UrlStringBuilder(Span<char> initialBuffer)
    {
        _buffer = initialBuffer;
        _rented = null;
        _position = 0;
        _formFieldCount = 0;
    }

    /// <summary>The text written so far. Valid until the next append or dispose.</summary>
    public ReadOnlySpan<char> WrittenSpan => _buffer[.._position];

    /// <summary>Appends <paramref name="value"/> without encoding.</summary>
    public void AppendLiteral(char value)
    {
        EnsureCapacity(1);
        _buffer[_position++] = value;
    }

    /// <summary>Appends <paramref name="value"/> without encoding.</summary>
    public void AppendLiteral(ReadOnlySpan<char> value)
    {
        EnsureCapacity(value.Length);
        value.CopyTo(_buffer[_position..]);
        _position += value.Length;
    }

    /// <summary>Appends the URL §4.5 serialization of <paramref name="url"/>.</summary>
    /// <param name="url">The URL to serialize.</param>
    /// <param name="includeQuery">False omits the query string and its <c>?</c> delimiter.</param>
    /// <param name="includeFragment">False omits the fragment and its <c>#</c> delimiter.</param>
    public void AppendUrl(Url url, bool includeQuery = true, bool includeFragment = true)
    {
        ArgumentNullException.ThrowIfNull(url);
        var authority = url.Host is not null || url.IsFile;
        AppendLiteral(url.Scheme);
        AppendLiteral(authority ? "://" : url.Path.StartsWith("//", StringComparison.Ordinal) ? ":/." : ":");
        if (authority)
        {
            if (!string.IsNullOrEmpty(url.Username) || !string.IsNullOrEmpty(url.Password))
            {
                if (!string.IsNullOrEmpty(url.Username))
                {
                    AppendLiteral(url.Username);
                }

                if (!string.IsNullOrEmpty(url.Password))
                {
                    AppendLiteral(':');
                    AppendLiteral(url.Password);
                }

                AppendLiteral('@');
            }

            if (url.Host is not null)
            {
                AppendLiteral(url.Host);
            }

            if (url.Port is { } port)
            {
                AppendLiteral(':');
                AppendNumber(port);
            }
        }

        AppendLiteral(url.Path);
        if (includeQuery && url.Query is not null)
        {
            AppendLiteral('?');
            AppendLiteral(url.Query);
        }

        if (includeFragment && url.Fragment is not null)
        {
            AppendLiteral('#');
            AppendLiteral(url.Fragment);
        }
    }

    /// <summary>Appends a form-urlencoded <c>name=value</c> pair, preceded by <c>&amp;</c> when a field was already written.
    /// UTF-8 bytes are percent-encoded with uppercase hex digits, space is <c>+</c>, and <c>*</c>, <c>-</c>, <c>.</c>, <c>_</c> are unescaped.</summary>
    public void AppendFormField(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        if (_formFieldCount > 0)
        {
            AppendLiteral('&');
        }

        AppendFormEncoded(name);
        AppendLiteral('=');
        AppendFormEncoded(value);
        _formFieldCount++;
    }

    /// <summary>Copies the written text into a new ASCII byte array. Percent-encoded form text is ASCII.</summary>
    public byte[] ToAsciiBytes()
    {
        var bytes = GC.AllocateUninitializedArray<byte>(_position);
        _ = Encoding.ASCII.GetBytes(WrittenSpan, bytes);
        return bytes;
    }

    public void Dispose()
    {
        if (_rented is not null)
        {
            ArrayPool<char>.Shared.Return(_rented);
            _rented = null;
            _buffer = default;
        }
    }

    internal void AppendNumber(int value)
    {
        EnsureCapacity(11);
        if (!value.TryFormat(_buffer[_position..], out var written, default, CultureInfo.InvariantCulture))
        {
            throw new InvalidOperationException();
        }

        _position += written;
    }

    private void AppendFormEncoded(ReadOnlySpan<char> value)
    {
        Span<byte> utf8 = stackalloc byte[4];
        while (!value.IsEmpty)
        {
            var safeLength = value.IndexOfAnyExcept(FormSafeChars);
            if (safeLength < 0)
            {
                AppendLiteral(value);
                return;
            }

            if (safeLength > 0)
            {
                AppendLiteral(value[..safeLength]);
                value = value[safeLength..];
            }

            var current = value[0];
            if (char.IsAscii(current))
            {
                if (current == ' ')
                {
                    AppendLiteral('+');
                }
                else
                {
                    EnsureCapacity(3);
                    var target = _buffer;
                    var targetPosition = _position;
                    target[targetPosition++] = '%';
                    target[targetPosition++] = HexUpper(current >> 4);
                    target[targetPosition++] = HexUpper(current & 0xF);
                    _position = targetPosition;
                }

                value = value[1..];
                continue;
            }

            if (Rune.DecodeFromUtf16(value, out var rune, out var consumed) != OperationStatus.Done)
            {
                rune = Rune.ReplacementChar;
                consumed = 1;
            }

            value = value[consumed..];
            var count = rune.EncodeToUtf8(utf8);
            EnsureCapacity(count * 3);
            var buffer = _buffer;
            var position = _position;
            for (var i = 0; i < count; i++)
            {
                var octet = utf8[i];
                buffer[position++] = '%';
                buffer[position++] = HexUpper(octet >> 4);
                buffer[position++] = HexUpper(octet & 0xF);
            }

            _position = position;
        }
    }

    private void EnsureCapacity(int additional)
    {
        var required = _position + additional;
        if (required <= _buffer.Length)
        {
            return;
        }

        var newSize = Math.Max(required + 128, _buffer.Length * 2);
        var rented = ArrayPool<char>.Shared.Rent(newSize);
        _buffer[.._position].CopyTo(rented);
        if (_rented is not null)
        {
            ArrayPool<char>.Shared.Return(_rented);
        }

        _rented = rented;
        _buffer = rented;
    }

    private static char HexUpper(int value) => (char)(value < 10 ? '0' + value : 'A' + value - 10);
}
