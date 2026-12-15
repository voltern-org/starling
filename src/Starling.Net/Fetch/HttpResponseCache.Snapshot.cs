// SPDX-License-Identifier: Apache-2.0
using System.Security.Cryptography;
using System.Text;
using Starling.Net.Http;
using Starling.Net.Tls;
using Starling.Url;

namespace Starling.Net.Fetch;

internal sealed partial class HttpResponseCache
{
    private const int SnapshotVersion = 1;
    private readonly FileStream? _snapshot;

    private FileStream OpenSnapshot(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (file.Length is >= SHA256.HashSizeInBytes + sizeof(int) and <= Capacity)
            {
                var digest = new byte[SHA256.HashSizeInBytes];
                file.ReadExactly(digest);
                if (SHA256.HashData(file).AsSpan().SequenceEqual(digest))
                {
                    file.Position = digest.Length;
                    Restore(file);
                }
            }

            // Consume the snapshot before serving requests. A crash after a POST must not
            // resurrect a representation that the session invalidated.
            file.SetLength(0);
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private void SaveSnapshot(FileStream file)
    {
        file.Position = SHA256.HashSizeInBytes;
        using var writer = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true);
        writer.Write(SnapshotVersion);
        foreach (string key in _memory.Keys)
        {
            var entries = Variants(key);
            if (entries.Length == 0)
            {
                continue;
            }

            var start = file.Position;
            writer.Write(key);
            writer.Write(entries.Length);
            foreach (var entry in entries)
            {
                WriteEntry(writer, entry);
            }

            if (file.Position > Capacity)
            {
                file.SetLength(start);
                break;
            }
        }

        // Only a complete file has a valid checksum, including after an interrupted save.
        file.Position = SHA256.HashSizeInBytes;
        var digest = SHA256.HashData(file);
        file.Position = 0;
        file.Write(digest);
    }

    private void Restore(FileStream file)
    {
        using var reader = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
        if (reader.ReadInt32() != SnapshotVersion)
        {
            return;
        }

        var now = _clock.GetUtcNow();
        while (file.Position < file.Length)
        {
            var key = reader.ReadString();
            var entries = new List<Entry>();
            long size = 2L * key.Length;
            for (var count = reader.ReadInt32(); count > 0; count--)
            {
                var entry = ReadEntry(reader);
                if (now < entry.Received || now - entry.Received >= TimeSpan.FromDays(1))
                {
                    continue;
                }

                entries.Add(entry);
                size += entry.Size;
            }

            if (entries.Count > 0)
            {
                Store(key, entries.ToArray(), size);
            }
        }
    }

    private static void WriteEntry(BinaryWriter writer, Entry entry)
    {
        writer.Write(entry.Site.ToString());
        writer.Write(entry.Received.UtcTicks);
        writer.Write(entry.InitialAge.Ticks);
        writer.Write(entry.Lifetime.Ticks);
        writer.Write(entry.Reason);
        writer.Write(entry.Security.Protocol);
        writer.Write(entry.Security.IsEncrypted);
        writer.Write(entry.Security.Certificate is not null);
        if (entry.Security.Certificate is { } certificate)
        {
            writer.Write(certificate.Subject);
            writer.Write(certificate.Issuer);
            writer.Write(certificate.NotBefore.UtcTicks);
            writer.Write(certificate.NotAfter.UtcTicks);
        }

        writer.Write(entry.Vary.Count);
        foreach (var (name, value) in entry.Vary)
        {
            writer.Write(name);
            writer.Write(value is not null);
            if (value is not null)
            {
                writer.Write(value);
            }
        }

        writer.Write(entry.Headers.Count);
        foreach (var (name, value) in entry.Headers)
        {
            writer.Write(name);
            writer.Write(value);
        }

        writer.Write(entry.Body.Length);
        writer.Write(entry.Body);
    }

    private static Entry ReadEntry(BinaryReader reader)
    {
        var site = Site.Of(Origin.Of(UrlParser.Parse(reader.ReadString()).Value))!;
        var received = new DateTimeOffset(reader.ReadInt64(), TimeSpan.Zero);
        var age = TimeSpan.FromTicks(reader.ReadInt64());
        var lifetime = TimeSpan.FromTicks(reader.ReadInt64());
        var reason = reader.ReadString();
        var protocol = reader.ReadString();
        var encrypted = reader.ReadBoolean();
        var certificate = reader.ReadBoolean()
            ? new CertificateSummary(reader.ReadString(), reader.ReadString(), new DateTimeOffset(reader.ReadInt64(), TimeSpan.Zero),
                new DateTimeOffset(reader.ReadInt64(), TimeSpan.Zero)) : null;
        var vary = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var count = reader.ReadInt32(); count > 0; count--)
        {
            vary.Add(reader.ReadString(), reader.ReadBoolean() ? reader.ReadString() : null);
        }

        var headers = new HttpHeaders();
        for (var count = reader.ReadInt32(); count > 0; count--)
        {
            headers.Add(reader.ReadString(), reader.ReadString());
        }

        var length = reader.ReadInt32();
        if (length is < 0 or > MaxBody)
        {
            throw new InvalidDataException("Invalid cached body size.");
        }

        var body = new byte[length];
        reader.BaseStream.ReadExactly(body);
        return new Entry(site, vary, headers, body)
        {
            Reason = reason,
            Security = new ConnectionSecurity(protocol, encrypted, certificate),
            Received = received,
            InitialAge = age,
            Lifetime = lifetime,
            Control = Directives(headers)!,
        };
    }
}
