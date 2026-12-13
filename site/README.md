# Starling website

Edit the HTML, CSS and scripts to change starlingbrowser.com. The site deploys these files directly. Rebuild the WebAssembly module in `engine/` when the live demos need engine changes.

## Website copy

Describe Starling and its uses. Do not add readiness labels, roadmap details,
dates, or test percentages. The only version on the site is the published one
that `js/version.js` reads from NuGet. Do not make unsupported claims about
speed, customers, or production use. Use plain, short sentences without
"we". Reserve monospace for code and identifiers.

## Preview

```bash
python3 -m http.server --directory site 8090
# then open http://localhost:8090
```

## Rebuild the engine module

The home page draws itself and its other demos with Starling, compiled to WebAssembly by NetWasm. [samples/SiteDemo](../samples/SiteDemo) holds the module's source. It compiles the engine's source from `src/`, so rebuild the module when a paint, layout, CSS, or HTML change should show on the site:

```bash
dotnet publish samples/SiteDemo/StarlingDemo -c Release -p:NetWasmPublishTarget=browser
```

```bash
rsync -a --delete --exclude='*.d.mts' --exclude='*.type-symbols' samples/SiteDemo/StarlingDemo/bin/Release/net10.0-netwasm/publish/browser/ site/engine/
```

Run both from the repository root. The second command also removes files that the new build does not produce.

The copy leaves out `StarlingDemo.wasm.type-symbols`, an 8 MB file of type names. Without it the page still draws. The browser console shows a 404 for the file, and an engine error names a type as `type#<id>`.

The module cannot fetch. The page's scripts hand it the page's HTML with the style sheets inline, the font files, and each image. The browser decodes PNG files and Starling draws the pixels. Starling parses SVG itself.

## Regenerate the link preview image

`img/render.png` is the picture that link previews show. Every page names it in its `og:image` tag. It is the top of the home page drawn by Starling, with the live demo frame that Starling draws inside it.

Keep the preview server running in another terminal, and run from the repository root:

```bash
dotnet run -c Release --project src/Starling.Headless -- \
  render http://localhost:8090/ -o site/img/render.png --viewport 1280x670
```

Use a Release build. A Debug build starts the WebAssembly module too slowly, and the demo frame stays blank. The SDK pinned in [global.json](../global.json) builds it. A Release build checks the Six Labors license key that the repository includes.

A render waits at most 8 seconds for the page's work. A Release build on a fast machine needs about 5. When the demo frame comes out blank or reads "Loading", set `STARLING_PUMP_MAX_MS=20000` and render again. Look at the image before you commit it: a render that stops waiting reports no error.

If the viewport changes, change `og:image:width` and `og:image:height` on every page.

Keep font stacks written out in `css/styles.css`. Starling does not resolve `var()` inside `font-family` yet.

## How it ships

Cloudflare Workers Builds deploys this folder to the `starlingbrowser-website` Worker (starlingbrowser.com) on every push to `main` that touches `site/`. It runs `npx wrangler deploy` in `site/`. `wrangler.jsonc` holds the Worker config and its custom domains. `.assetsignore` keeps repo-only files off the site. Build logs are in the Cloudflare dashboard under the Worker's Deployments tab.

## Files

- `index.html` is the home page.
- `docs/index.html` lists the guides. The header and footer of every page link to it.
- `docs/browser-textures/index.html` covers [browser textures](../docs/browser-textures.md) in MonoGame, Godot .NET and Stride. Keep the examples in sync.
- `docs/cli/index.html` is the reference for the `starling` command. It repeats [the tool's NuGet readme](../docs/packages/Starling.md), so change both together.
- `docs/engine/index.html` shows how to embed the engine and test with it. It repeats [the engine's NuGet readme](../docs/packages/Starling.Engine.md), so change both together.
- `llms.txt` describes the site for language models, in the format at llmstxt.org. It lists each docs page, so add a line when you add a page.
- `css/styles.css` holds the styles.
- `js/tabs.js` runs the language tabs on the engine docs page.
- `css/hero.css`, `css/live.css`, and `css/engines.css` style the three live areas of the home page.
- `js/inspect.js` runs inspect mode. Press I, or use the Inspect button, to see layout boxes.
- `js/version.js` puts the latest stable version of the `Starling` package on NuGet beside the name in the header. It keeps the answer in the browser for 15 minutes. The header shows no version when NuGet does not answer.
- `js/engine.js` opens the WebAssembly module once and shares it between the three live areas.
- `js/hero.js` draws the home page inside the hero frame.
- `js/live.js` runs the "Run it in a browser tab" use. `js/pages.js` holds its ready pages.
- `js/engines.js` runs "Compare with your browser". `js/samples.js` holds its sample pages.
- `engine/` holds the WebAssembly module and the NetWasm runtime that loads it.
- `fonts/` holds Schibsted Grotesk and JetBrains Mono, self-hosted under the SIL Open Font License. Geist, Geist Mono, and Open Sans are there for the pages that the live areas draw.
- `img/` holds the logo, the link preview image `render.png`, and `favicon.svg`. The favicon is the logo with light ink for a dark tab strip. The logo keeps dark ink because the pages are always light.
- `img/samples/` holds sample windows on each framework's homepage or GitHub repository. `avalonia.png`, `gpui.png` and `terminal.png` are captures of the running samples and of `starling browse` in Ghostty. In the others, the page area is a `starling render` image placed in the sample's window; ImGui's window was captured on Linux, the rest on macOS.
