// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Text;

namespace Starling.Engine.Tests;

/// <summary>Two loopback HTTP servers on different ports, so two origins. Each serves
/// the pages added to it by path. A page's response can carry extra header lines.</summary>
internal sealed class FrameOrigins : IDisposable
{
    private readonly ConcurrentDictionary<string, (string Headers, string Body)> _first = new();
    private readonly ConcurrentDictionary<string, (string Headers, string Body)> _second = new();
    private readonly ConcurrentDictionary<string, Task> _holds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _releases = new(StringComparer.Ordinal);

    private FrameOrigins(StubHttpServer first, StubHttpServer second)
    {
        First = first;
        Second = second;
    }

    public StubHttpServer First { get; }

    public StubHttpServer Second { get; }

    /// <summary>The first origin, such as <c>http://127.0.0.1:1234</c>.</summary>
    public string A => $"http://127.0.0.1:{First.Port}";

    /// <summary>The second origin, on another port.</summary>
    public string B => $"http://127.0.0.1:{Second.Port}";

    /// <summary>Paths requested from either server, in order.</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    /// <summary>The value of the <c>Origin</c> header of each request by path, or
    /// an empty string when the request had none.</summary>
    public ConcurrentDictionary<string, string> OriginHeaders { get; } = new();

    /// <summary>The value of the <c>Referer</c> header of each request by path, or
    /// an empty string when the request had none.</summary>
    public ConcurrentDictionary<string, string> RefererHeaders { get; } = new();

    /// <summary>The value of the <c>Sec-Fetch-Site</c> header of each request by path, or
    /// an empty string when the request had none.</summary>
    public ConcurrentDictionary<string, string> SecFetchSiteHeaders { get; } = new();

    /// <summary>The method of the latest request of each path.</summary>
    public ConcurrentDictionary<string, string> Methods { get; } = new();

    public static async Task<FrameOrigins> StartAsync()
    {
        var pages = new FrameOrigins[1];
        var first = await StubHttpServer.StartAsync(request => pages[0].Respond(pages[0]._first, request));
        var second = await StubHttpServer.StartAsync(request => pages[0].Respond(pages[0]._second, request));
        pages[0] = new FrameOrigins(first, second);
        return pages[0];
    }

    /// <summary>Serves <paramref name="html"/> at <paramref name="path"/> on the first origin.</summary>
    public string OnA(string path, string html, string headers = "") => Add(_first, A, path, html, headers);

    /// <summary>Serves <paramref name="html"/> at <paramref name="path"/> on the second origin.</summary>
    public string OnB(string path, string html, string headers = "") => Add(_second, B, path, html, headers);

    /// <summary>Holds the response for <paramref name="path"/> until either
    /// origin is asked for <paramref name="releasedBy"/>.</summary>
    public void HoldUntil(string path, string releasedBy) =>
        _holds[path] = _releases.GetOrAdd(releasedBy, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    private static string Add(ConcurrentDictionary<string, (string, string)> pages, string origin, string path, string html, string headers)
    {
        pages[path] = (headers, html);
        return origin + path;
    }

    private byte[] Respond(ConcurrentDictionary<string, (string Headers, string Body)> pages, string request)
    {
        var requestLine = request.Split("\r\n")[0].Split(' ');
        var path = requestLine[1];
        Requests.Enqueue(path);
        Methods[path] = requestLine[0];
        OriginHeaders[path] = HeaderValue(request, "Origin");
        RefererHeaders[path] = HeaderValue(request, "Referer");
        SecFetchSiteHeaders[path] = HeaderValue(request, "Sec-Fetch-Site");
        var query = path.IndexOf('?', StringComparison.Ordinal);
        var key = query < 0 ? path : path[..query];
        _releases.GetOrAdd(key, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        if (_holds.TryGetValue(key, out var hold) && !hold.Wait(TimeSpan.FromSeconds(30)))
        {
            return Encoding.ASCII.GetBytes("HTTP/1.1 504 Gateway Timeout\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        }
        if (!pages.TryGetValue(key, out var page))
        {
            return Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        }

        var body = Encoding.UTF8.GetBytes(page.Body);
        var type = key.EndsWith(".js", StringComparison.Ordinal) ? "text/javascript"
            : key.EndsWith(".css", StringComparison.Ordinal) ? "text/css"
            : "text/html; charset=utf-8";
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\n{page.Headers}Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        return [.. head, .. body];
    }

    private static string HeaderValue(string request, string name)
    {
        foreach (var line in request.Split("\r\n"))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && line.AsSpan(0, colon).Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return line[(colon + 1)..].Trim();
            }
        }

        return "";
    }

    public void Dispose()
    {
        First.Dispose();
        Second.Dispose();
    }
}
