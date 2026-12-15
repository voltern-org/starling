// SPDX-License-Identifier: Apache-2.0
using System.Security.Cryptography;
using System.Text;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Net.Http;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Js.Hosting.Caches;

/// <summary>The file that holds the caches of one storage key. A write replaces the
/// whole file through a temporary file, so a crash leaves the old or the new content.</summary>
internal sealed class CacheFile
{
    private const int Magic = 0x53435453;
    private const int Version = 1;

    private readonly string _key;
    private readonly string _path;

    private CacheFile(string key, string path)
    {
        _key = key;
        _path = path;
    }

    /// <summary>The file of <paramref name="key"/> in <paramref name="directory"/>. Its name is a
    /// hash of the key, so a key never names a path, and the file repeats the key to rule out collisions.</summary>
    public static CacheFile For(string directory, StorageKey key)
    {
        var serialized = key.Serialize();
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(serialized)));
        return new CacheFile(serialized, Path.Combine(directory, name + ".cache"));
    }

    /// <summary>The stored caches in creation order. A missing, unreadable or foreign file has none.</summary>
    public IReadOnlyList<(string Name, IReadOnlyList<CacheItem> Items)> Read()
    {
        try
        {
            using var reader = new BinaryReader(File.OpenRead(_path), Encoding.UTF8);
            if (reader.ReadInt32() != Magic || reader.ReadInt32() != Version || reader.ReadString() != _key)
            {
                return [];
            }

            var caches = new List<(string, IReadOnlyList<CacheItem>)>();
            for (var count = reader.ReadInt32(); count > 0; count--)
            {
                var name = reader.ReadString();
                var items = new List<CacheItem>();
                for (var itemCount = reader.ReadInt32(); itemCount > 0; itemCount--)
                {
                    items.Add(ReadItem(reader));
                }

                caches.Add((name, items));
            }

            return caches;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or ArgumentException)
        {
            return [];
        }
    }

    /// <summary>Replaces the file with <paramref name="caches"/>.</summary>
    /// <exception cref="IOException">The write failed; the file keeps its old content.</exception>
    public void Write(IEnumerable<(string Name, IReadOnlyList<CacheItem> Items)> caches)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(Version);
            writer.Write(_key);
            var list = caches.ToList();
            writer.Write(list.Count);
            foreach (var (name, items) in list)
            {
                writer.Write(name);
                writer.Write(items.Count);
                foreach (var item in items)
                {
                    WriteItem(writer, item);
                }
            }
        }

        var temporary = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllBytes(temporary, buffer.ToArray());
            File.Move(temporary, _path, overwrite: true);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(ex.Message, ex);
        }
    }

    private static void WriteItem(BinaryWriter writer, CacheItem item)
    {
        var request = item.Request;
        writer.Write(request.Method);
        writer.Write(request.Url);
        WriteHeaders(writer, request.Headers);
        switch (request.ReferrerValue)
        {
            case RequestReferrer.Url url:
                writer.Write((byte)2);
                writer.Write(url.Value.ToString());
                break;
            case RequestReferrer.Client:
                writer.Write((byte)1);
                break;
            default:
                writer.Write((byte)0);
                break;
        }

        writer.Write((int)request.ReferrerPolicy);
        writer.Write((int)request.Destination);
        writer.Write((int)request.Mode);
        writer.Write((int)request.Credentials);
        writer.Write((int)request.Cache);
        writer.Write((int)request.Redirect);
        writer.Write(request.Integrity);
        writer.Write(request.Keepalive);

        var response = item.Response.Response;
        writer.Write((int)response.Type);
        writer.Write(response.Status);
        writer.Write(response.StatusText);
        WriteHeaders(writer, response.Headers);
        WriteUrls(writer, response.UrlList);
        WriteBody(writer, item.Response.Body);
        writer.Write(response.Opaque is not null);
        if (response.Opaque is { } opaque)
        {
            writer.Write(opaque.Status);
            WriteHeaders(writer, opaque.Headers);
            WriteUrls(writer, opaque.UrlList);
            writer.Write(opaque.RequestIncludesCredentials);

            // A stored opaque response always has its whole internal body.
            WriteBody(writer, opaque.Body.Result is OpaqueBody.Buffered buffered ? buffered.Bytes : null);
        }

        // The size keeps the padding the item got when it was stored.
        writer.Write(item.SizeBytes);
    }

    private static CacheItem ReadItem(BinaryReader reader)
    {
        var request = new FetchRequest
        {
            Method = reader.ReadString(),
            ParsedUrl = ParseUrl(reader.ReadString()),
            Headers = ReadHeaders(reader),
            ReferrerValue = reader.ReadByte() switch
            {
                2 => new RequestReferrer.Url(ParseUrl(reader.ReadString())),
                1 => new RequestReferrer.Client(),
                _ => new RequestReferrer.NoReferrer(),
            },
            ReferrerPolicy = ReadEnum<ReferrerPolicy>(reader),
            Destination = ReadEnum<RequestDestination>(reader),
            Mode = ReadEnum<RequestMode>(reader),
            Credentials = ReadEnum<RequestCredentials>(reader),
            Cache = ReadEnum<RequestCache>(reader),
            Redirect = ReadEnum<RequestRedirect>(reader),
            Integrity = reader.ReadString(),
            Keepalive = reader.ReadBoolean(),
        };
        var type = ReadEnum<ResponseType>(reader);
        var status = reader.ReadInt32();
        var statusText = reader.ReadString();
        var headers = ReadHeaders(reader);
        var urls = ReadUrls(reader);
        var body = ReadBody(reader);
        OpaqueResponseInternals? opaque = null;
        if (reader.ReadBoolean())
        {
            var opaqueStatus = reader.ReadInt32();
            var opaqueHeaders = ReadHeaders(reader);
            var opaqueUrls = ReadUrls(reader);
            var credentials = reader.ReadBoolean();
            var opaqueBody = ReadBody(reader) is { } bytes ? new OpaqueBody.Buffered(bytes) : (OpaqueBody)new OpaqueBody.None();
            opaque = new OpaqueResponseInternals(opaqueStatus, opaqueHeaders, opaqueUrls, credentials, Task.FromResult(opaqueBody));
        }

        var response = new FetchResponse
        {
            Type = type,
            Status = status,
            StatusText = statusText,
            Headers = headers,
            UrlList = urls,
            Opaque = opaque,
        };
        return CacheItem.Restore(request, new CachedResponse(response, body), reader.ReadInt64());
    }

    private static void WriteHeaders(BinaryWriter writer, HttpHeaders headers)
    {
        writer.Write(headers.Count);
        foreach (var (name, value) in headers)
        {
            writer.Write(name);
            writer.Write(value);
        }
    }

    private static HttpHeaders ReadHeaders(BinaryReader reader)
    {
        var headers = new HttpHeaders();
        for (var count = reader.ReadInt32(); count > 0; count--)
        {
            headers.Append(reader.ReadString(), reader.ReadString());
        }

        headers.Guard = HeadersGuard.Immutable;
        return headers;
    }

    private static void WriteUrls(BinaryWriter writer, IReadOnlyList<StarlingUrl> urls)
    {
        writer.Write(urls.Count);
        foreach (var url in urls)
        {
            writer.Write(url.ToString());
        }
    }

    private static List<StarlingUrl> ReadUrls(BinaryReader reader)
    {
        var urls = new List<StarlingUrl>();
        for (var count = reader.ReadInt32(); count > 0; count--)
        {
            urls.Add(ParseUrl(reader.ReadString()));
        }

        return urls;
    }

    private static void WriteBody(BinaryWriter writer, ReadOnlyMemory<byte>? body)
    {
        writer.Write(body is null ? -1 : body.Value.Length);
        if (body is { } bytes)
        {
            writer.Write(bytes.Span);
        }
    }

    private static ReadOnlyMemory<byte>? ReadBody(BinaryReader reader)
    {
        var length = reader.ReadInt32();
        if (length < 0)
        {
            return null;
        }

        var bytes = reader.ReadBytes(length);
        return bytes.Length == length ? bytes : throw new InvalidDataException("The cache file ends inside a body.");
    }

    private static T ReadEnum<T>(BinaryReader reader)
        where T : struct, Enum
    {
        var value = (T)(object)reader.ReadInt32();
        return Enum.IsDefined(value) ? value : throw new InvalidDataException($"The cache file holds an unknown {typeof(T).Name}.");
    }

    private static StarlingUrl ParseUrl(string text)
    {
        var parsed = global::Starling.Url.UrlParser.Parse(text);
        return parsed.IsOk ? parsed.Value : throw new InvalidDataException($"The cache file holds an invalid URL: {text}");
    }
}
