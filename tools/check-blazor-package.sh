#!/usr/bin/env bash
# Usage: tools/check-blazor-package.sh <package-folder> <version>
set -euo pipefail

packages=$(realpath "$1")
version=$2
repo=$(realpath "$(dirname "$0")/..")
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

cp "$repo/global.json" "$work/"
sed -e "/<clear /a\    <add key=\"local\" value=\"$packages\" />" \
    -e '/<packageSourceMapping>/a\    <packageSource key="local"><package pattern="Starling.*" /></packageSource>' \
    "$repo/nuget.config" > "$work/nuget.config"

cat > "$work/Check.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Starling.Blazor" Version="$version" />
  </ItemGroup>
</Project>
EOF

cat > "$work/Probe.razor" <<'EOF'
@using Starling.Blazor
<StarlingView Html="@html" Width="317" Height="129" FrameChanged="OnFrame" />

@code {
    private string html = "<title>Initial</title><script>document.title = 'Rendered ✓';</script>";

    private void OnFrame(StarlingFrame frame)
    {
        if (frame.Title == "Replacement")
        {
            return;
        }

        if (frame.Title != "Rendered ✓")
        {
            throw new InvalidOperationException("Missing script-generated title.");
        }

        var png = Convert.FromBase64String(frame.PngDataUrl["data:image/png;base64,".Length..]);
        if (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) != 317 ||
            System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)) != 129)
        {
            throw new InvalidOperationException("Unexpected PNG dimensions.");
        }

        html = "<title>Replacement</title>";
    }
}
EOF

cat > "$work/Program.cs" <<'EOF'
// SPDX-License-Identifier: Apache-2.0
using Check;
using Microsoft.AspNetCore.Components.Web;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRazorComponents();
await using var app = builder.Build();
await using var renderer = new HtmlRenderer(app.Services, app.Services.GetRequiredService<ILoggerFactory>());
await renderer.Dispatcher.InvokeAsync(async () =>
{
    var view = await renderer.RenderComponentAsync<Probe>();
    var markup = view.ToHtmlString();
    if (!markup.Contains("data:image/png;base64,iVBORw0KGgo") || !markup.Contains("Replacement"))
    {
        throw new InvalidOperationException("The replacement document did not render.");
    }
});
EOF

dotnet run --project "$work" --configuration Release

# A server-only framework reference prevents a browser-wasm consumer from building.
dotnet new blazorwasm --empty --no-restore -o "$work/Browser"
dotnet add "$work/Browser" package Starling.Blazor --version "$version" --no-restore
cp "$work/Probe.razor" "$work/Browser/App.razor"
dotnet build "$work/Browser" --configuration Release
