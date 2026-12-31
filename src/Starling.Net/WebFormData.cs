// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Common.Encoding;
using Starling.Common.Text;
using Starling.Url;

namespace Starling.Net;

public sealed class WebFormData
{
    private readonly TimeProvider _clock;

    public WebFormData() : this(TimeProvider.System) { }

    public WebFormData(TimeProvider clock) => _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    public abstract class Entry
    {
        private Entry(string name) => Name = name;
        public string Name
        {
            get;
        }

        public sealed class Text(string name, string value) : Entry(name)
        {
            public string Value { get; } = value;
        }

        public sealed class Binary(string name, WebBlob value, string? fileName) : Entry(name)
        {
            public WebBlob Value { get; } = value;
            public string FileName { get; } = fileName ?? (value as WebFile)?.Name ?? "blob";
        }
    }

    private readonly List<Entry> _entries = [];
    public IReadOnlyList<Entry> Entries => _entries;

    public void Append(Entry entry) => _entries.Add(entry);

    public void Append(string name, string value) => Append(new Entry.Text(name, value));
    public void Append(string name, WebBlob value, string? filename) => Append(FileEntry(name, value, filename));

    public void Set(string name, string value) => Set(new Entry.Text(name, value));
    public void Set(string name, WebBlob value, string? filename) => Set(FileEntry(name, value, filename));

    // Allocate the File once so get(), getAll() and the iterators expose
    // the same object. An explicit name always creates a copy.
    private Entry.Binary FileEntry(string name, WebBlob value, string? filename)
    {
        var file = value is WebFile original && filename is null ? original
            : new WebFile(value.Bytes, value.Type, filename ?? "blob",
                (value as WebFile)?.LastModified ?? _clock.GetUtcNow().ToUnixTimeMilliseconds());
        return new Entry.Binary(name, file, null);
    }

    public void Set(Entry entry) => ReplaceOrDelete(entry.Name, entry);

    public void Delete(string name) => ReplaceOrDelete(name, null);

    private void ReplaceOrDelete(string name, Entry? replacement)
    {
        var write = 0;
        for (var i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            if (entry.Name != name)
            {
                if (write != i)
                {
                    _entries[write] = entry;
                }

                write++;
            }
            else if (replacement is not null)
            {
                _entries[write++] = replacement;
                replacement = null;
            }
        }

        _entries.RemoveRange(write, _entries.Count - write);
        if (replacement is not null)
        {
            _entries.Add(replacement);
        }
    }

    public bool Has(string name) => Get(name) is not null;

    public Entry? Get(string name)
    {
        foreach (var entry in _entries)
        {
            if (entry.Name == name)
            {
                return entry;
            }
        }

        return null;
    }

    public IEnumerable<Entry> GetAll(string name)
    {
        foreach (var entry in _entries)
        {
            if (entry.Name == name)
            {
                yield return entry;
            }
        }
    }

    public static WebFormData Parse(string body)
    {
        var form = new WebFormData();
        foreach (var (name, value) in UrlSearchParams.ParseForm(body))
        {
            form.Append(new Entry.Text(name, value));
        }

        return form;
    }

    public byte[] SerializeMultipart(string encoding, out string contentType)
    {
        const string Prefix = "multipart/form-data; boundary=";
        contentType = $"{Prefix}----starling-formdata-{Guid.NewGuid():N}";
        var boundary = contentType.AsSpan(Prefix.Length);
        var size = WriteMultipart(default, boundary, encoding);
        var body = GC.AllocateUninitializedArray<byte>(size);
        if (WriteMultipart(body, boundary, encoding) != size)
        {
            throw new InvalidOperationException("The form changed during serialization.");
        }

        return body;
    }

    private static string MultipartText(string value)
#if STARLING_BLOOD_ENGINE
        => HtmlLineEndings.Apply(value, HtmlLineEnding.Submission, Codecs.BloodNative.HtmlNewlines);
#else
        => HtmlLineEndings.Apply(value, HtmlLineEnding.Submission, null);
#endif

    private int WriteMultipart(Span<byte> destination, ReadOnlySpan<char> boundary, string encoding)
    {
        var writer = new MultipartWriter(destination);
        foreach (var entry in _entries)
        {
            writer.Write("--"u8);
            writer.Write(boundary, Encoding.ASCII);
            writer.Write("\r\nContent-Disposition: form-data; name=\""u8);
            writer.WriteEscaped(MultipartText(entry.Name), encoding);
            switch (entry)
            {
                case Entry.Binary file:
                    writer.Write("\"; filename=\""u8);
                    writer.WriteEscaped(file.FileName, encoding);
                    writer.Write("\"\r\nContent-Type: "u8);
                    writer.Write(file.Value.Type.Length == 0 ? "application/octet-stream" : file.Value.Type, Encoding.ASCII);
                    writer.Write("\r\n\r\n"u8);
                    writer.Write(file.Value.Bytes.Span);
                    break;
                case Entry.Text text:
                    writer.Write("\"\r\n\r\n"u8);
                    var value = MultipartText(text.Value);
                    if (encoding == WhatwgEncodingLabels.Canonical.Utf8)
                    {
                        writer.Write(value, Encoding.UTF8);
                    }
                    else
                    {
                        writer.Write(WhatwgEncoder.Encode(value, encoding));
                    }

                    break;
            }

            writer.Write("\r\n"u8);
        }

        writer.Write("--"u8);
        writer.Write(boundary, Encoding.ASCII);
        writer.Write("--\r\n"u8);
        return writer.Length;
    }

    // The sizing pass and the write pass share the exact same field encoding.
    private ref struct MultipartWriter(Span<byte> destination)
    {
        private readonly Span<byte> _destination = destination;

        public int Length { get; private set; }

        public void Write(ReadOnlySpan<byte> value)
        {
            if (!_destination.IsEmpty)
            {
                value.CopyTo(_destination[Length..]);
            }

            Length = checked(Length + value.Length);
        }

        public void Write(ReadOnlySpan<char> value, Encoding encoding)
        {
            var bytes = _destination.IsEmpty ? encoding.GetByteCount(value) : encoding.GetBytes(value, _destination[Length..]);
            Length = checked(Length + bytes);
        }

        // HTML §4.10.22.8 escapes bytes after encoding. ISO-2022-JP can produce
        // a quote byte even when the original name contains no quote.
        public void WriteEscaped(string name, string encoding)
        {
            if (encoding == WhatwgEncodingLabels.Canonical.Utf8 && name.AsSpan().IndexOfAny('\n', '\r', '"') < 0)
            {
                Write(name, Encoding.UTF8);
                return;
            }

            ReadOnlySpan<byte> value = WhatwgEncoder.Encode(name, encoding);
            while (true)
            {
                var index = value.IndexOfAny((byte)'\n', (byte)'\r', (byte)'"');
                if (index < 0)
                {
                    Write(value);
                    return;
                }

                Write(value[..index]);
                Write(value[index] switch { (byte)'\n' => "%0A"u8, (byte)'\r' => "%0D"u8, _ => "%22"u8 });
                value = value[(index + 1)..];
            }
        }
    }
}
