# Starling.Mcp.Browser

This package starts a Model Context Protocol (MCP) server on a Starling `PageSession`. An agent can then load pages, send input, read the page and take screenshots.

The package is a preview. It targets .NET 11. NuGet installs the `Starling.Engine` package of the same version with it.

`Starling.Engine` depends on a `SixLabors.Fonts` preview that only the Six Labors feed has. Add that feed with the source and package mapping in [Starling’s NuGet configuration](https://github.com/voltern-org/starling/blob/main/nuget.config).

```csharp
using Starling.Engine;
using Starling.Mcp;
using Starling.Mcp.Browser;

await using var page = new PageSession(
    new RenderOptions(new ViewportSize(1024, 768), 16));

var access = McpClientAccess.Bearer.Generate();
await using var mcp = await PageMcpServer.StartAsync(
    page, new Uri("http://127.0.0.1:3078/mcp"), access, CancellationToken.None);
// Give access.Token to the agent. It sends Authorization: Bearer <token> with each request.
```

The server listens only on a loopback address. It refuses a request without the token. `browser_navigate` loads only `http`, `https` and `data` URLs and `about:blank`.

The host keeps its frame loop: `AdvanceAsync`, then a render when `NeedsRenderAsync` is true. Dispose the server before the page.

See [the MCP server](https://github.com/voltern-org/starling/blob/main/docs/mcp.md) for the tools, access control and transport.

Starling is licensed under Apache-2.0. Third-party notices are in `THIRD_PARTY_NOTICES.md` in this package.
