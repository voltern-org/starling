#!/usr/bin/env bash
# Usage: tools/check-mcp-browser-package.sh <package-folder> <version>
#
# Checks the Starling.Mcp.Browser package as a NuGet consumer gets it. A new
# console app outside the repository takes Starling.Mcp.Browser and
# Starling.Engine from <package-folder>, the SixLabors.Fonts preview from the
# Six Labors feed and their other dependencies from nuget.org. The app starts the page MCP server, checks that a request without
# the token gets 401, and loads a page with browser_navigate.
set -euo pipefail

packages=$(cd "$1" && pwd)
version=$2
repo=$(cd "$(dirname "$0")/.." && pwd)
tfm=$(sed -n 's:.*<TargetFramework>\(.*\)</TargetFramework>.*:\1:p' "$repo/Directory.Build.props" | head -n 1)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

# The same SDK as the repository, without its build settings and package sources.
cp "$repo/global.json" "$work/"
cat > "$work/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$packages" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="sixlabors" value="https://f.feedz.io/sixlabors/sixlabors/nuget/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local">
      <package pattern="Starling.*" />
    </packageSource>
    <packageSource key="sixlabors">
      <package pattern="SixLabors.Fonts" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
EOF

cat > "$work/McpBrowserPackageCheck.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>$tfm</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Starling.Mcp.Browser" Version="$version" />
  </ItemGroup>
</Project>
EOF

cat > "$work/Program.cs" <<'EOF'
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Starling.Engine;
using Starling.Mcp;
using Starling.Mcp.Browser;

var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
var endpoint = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/mcp");
listener.Stop();

await using var page = new PageSession(new RenderOptions(new ViewportSize(1024, 768), 16));
var access = McpClientAccess.Bearer.Generate();
await using var mcp = await PageMcpServer.StartAsync(page, endpoint, access, CancellationToken.None);
using var http = new HttpClient();

var initialize = new JsonObject
{
    ["protocolVersion"] = "2025-11-25",
    ["capabilities"] = new JsonObject(),
    ["clientInfo"] = new JsonObject { ["name"] = "package-check", ["version"] = "1" },
};
var (refused, _) = await PostAsync("initialize", initialize, token: null);
Require(refused == HttpStatusCode.Unauthorized, $"initialize without the token returned {(int)refused}.");

var navigate = new JsonObject
{
    ["name"] = "browser_navigate",
    ["arguments"] = new JsonObject { ["url"] = "data:text/html," + Uri.EscapeDataString("<title>packaged</title>") },
};
var (status, body) = await PostAsync("tools/call", navigate, access.Token);
var data = body.Split('\n').FirstOrDefault(line => line.StartsWith("data:", StringComparison.Ordinal));
var title = data is null ? null : JsonNode.Parse(data["data:".Length..])?["result"]?["structuredContent"]?["title"]?.GetValue<string>();
Require(status == HttpStatusCode.OK && title == "packaged", $"browser_navigate returned {(int)status}: {body}");

Console.WriteLine("Starling.Mcp.Browser package check passed.");
return 0;

async Task<(HttpStatusCode Status, string Body)> PostAsync(string method, JsonObject @params, string? token)
{
    var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = @params };
    using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(message) };
    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
    if (token is not null)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    using var response = await http.SendAsync(request);
    return (response.StatusCode, await response.Content.ReadAsStringAsync());
}

static void Require(bool condition, string failure)
{
    if (!condition)
    {
        throw new InvalidOperationException(failure);
    }
}
EOF

dotnet run --project "$work"
