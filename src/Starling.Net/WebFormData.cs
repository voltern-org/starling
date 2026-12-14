// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Url;

namespace Starling.Net;

public sealed class WebFormData
{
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
    public void Append(string name, WebBlob value, string? filename) => Append(new Entry.Binary(name, value, filename));

    public void Set(string name, string value) => Set(new Entry.Text(name, value));
    public void Set(string name, WebBlob value, string? filename) => Set(new Entry.Binary(name, value, filename));

    public void Set(Entry entry)
    {
        Delete(entry.Name);
        Append(entry);
    }

    public void Delete(string name)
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
        }

        _entries.RemoveRange(write, _entries.Count - write);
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

    public byte[] SerializeMultipart(out string contentType)
    {
        const string Prefix = "multipart/form-data; boundary=";
        contentType = $"{Prefix}----starling-formdata-{Guid.NewGuid():N}";
        var boundary = contentType.AsSpan(Prefix.Length);
        var size = WriteMultipart(default, boundary);
        var body = GC.AllocateUninitializedArray<byte>(size);
        if (WriteMultipart(body, boundary) != size)
        {
            throw new InvalidOperationException("The form changed during serialization.");
        }

        return body;
    }

    private int WriteMultipart(Span<byte> destination, ReadOnlySpan<char> boundary)
    {
        var writer = new MultipartWriter(destination);
        foreach (var entry in _entries)
        {
            writer.Write("--"u8);
            writer.Write(boundary, Encoding.ASCII);
            writer.Write("\r\nContent-Disposition: form-data; name=\""u8);
            writer.WriteEscaped(entry.Name);
            switch (entry)
            {
                case Entry.Binary file:
                    writer.Write("\"; filename=\""u8);
                    writer.WriteEscaped(file.FileName);
                    writer.Write("\"\r\n"u8);
                    if (file.Value.Type.Length > 0)
                    {
                        writer.Write("Content-Type: "u8);
                        writer.Write(file.Value.Type, Encoding.ASCII);
                        writer.Write("\r\n"u8);
                    }

                    writer.Write("\r\n"u8);
                    writer.Write(file.Value.Bytes.Span);
                    break;
                case Entry.Text text:
                    writer.Write("\"\r\n\r\n"u8);
                    writer.Write(text.Value, Encoding.UTF8);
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

        // HTML multipart names and filenames escape LF, CR and quote.
        public void WriteEscaped(ReadOnlySpan<char> value)
        {
            while (true)
            {
                var index = value.IndexOfAny('\n', '\r', '"');
                if (index < 0)
                {
                    Write(value, Encoding.ASCII);
                    return;
                }

                Write(value[..index], Encoding.ASCII);
                Write(value[index] switch { '\n' => "%0A"u8, '\r' => "%0D"u8, _ => "%22"u8 });
                value = value[(index + 1)..];
            }
        }
    }
}
