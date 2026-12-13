# Embed Starling in Blazor

The [StarlingView component](../../docs/packages/Starling.Blazor.md) runs the bundled page's JavaScript and draws its canvas. Both hosts use [PageView](PageView.razor) for the title and PNG download.

Use the SDK in `global.json`. To render in the browser, publish the [standalone WebAssembly app](../BlazorWasm) and serve its static files:

```sh
dotnet publish samples/BlazorWasm -c Release
python3 -m http.server 5085 --bind 127.0.0.1 --directory samples/BlazorWasm/bin/Release/net11.0/publish/wwwroot
```

Open `http://localhost:5085/`. After the first scene appears, switch the browser to offline mode. Changing scenes and resetting the document still work.

To render on the server instead:

```sh
dotnet run --project samples/BlazorBrowser
```

Open the address that ASP.NET Core prints. Click the landscape or focus it and press Enter. The scene changes from Sunset to Midnight to Daybreak. Reload resets the scene. Source shows the HTML that Starling loaded.

The sample captures a 960 × 480 frame after loading and after each click. It does not stream animations or load user-supplied URLs. To try another trusted page, replace `Landscape.html` and rebuild.
