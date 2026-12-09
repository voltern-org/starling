// SPDX-License-Identifier: Apache-2.0
using Starling.Engine;

namespace Starling.Mcp.Browser;

/// <summary>
/// A Model Context Protocol server that lets an agent drive one <see cref="PageSession"/>. The host keeps
/// its own calls and its frame loop: the session serializes its calls with the agent's.
/// </summary>
public static class PageMcpServer
{
    private static readonly McpServerIdentity s_identity = new(
        "starling",
        "Starling",
        "Use browser_* tools to drive the page. Take a browser_screenshot or call browser_query to see it. " +
        "Coordinates are CSS pixels from the viewport's top-left corner.");

    /// <summary>Starts a server for <paramref name="page"/> at <paramref name="endpoint"/>, an <c>http</c> URL
    /// on a loopback host with a path, such as <c>http://127.0.0.1:3078/mcp</c>. Dispose the server before the
    /// page: that cancels the tool calls in flight. <paramref name="access"/> names the clients it serves. A
    /// client can read what the page shows, including form values, and act as the user on the sites the page is
    /// signed in to.</summary>
    /// <exception cref="ArgumentException">The endpoint is not a loopback <c>http</c> URL with a path.</exception>
    /// <exception cref="System.Net.HttpListenerException">The port is in use or the system refuses the address.</exception>
    public static async Task<StarlingMcpServer> StartAsync(
        PageSession page, Uri endpoint, McpClientAccess access, CancellationToken ct)
    {
        var server = new StarlingMcpServer(endpoint, access, s_identity, [new BrowserTools(page)]);
        try
        {
            await server.StartAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return server;
    }
}
