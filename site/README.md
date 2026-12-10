# Starling website

The static site for starlingbrowser.com. Plain HTML, CSS, and one small script. There is no build step.

## Website copy

Describe Starling and its uses. Do not add readiness labels, roadmap details,
versions, dates, or test percentages. Do not make unsupported claims about
speed, customers, or production use. Use plain, short sentences without
"we". Reserve monospace for code and identifiers.

## Preview

```bash
python3 -m http.server --directory site 8090
# then open http://localhost:8090
```

## Regenerate the hero image

The hero image is this page drawn by Starling. Each render nests the previous one, so run it a few times:

```bash
for i in 1 2 3 4; do
  STARLING_PAINT_BACKEND=imagesharp dotnet run --project src/Starling.Headless -- \
    render http://localhost:8090/ -o site/img/render.png --viewport 1280x900
done
```

Keep the preview server running in another terminal. Use the SDK pinned in
[global.json](../global.json). This uses CPU paint and a Debug build, so it
does not need a Release license key or a prebuilt binary.

Keep font stacks written out in `css/styles.css`. Starling does not resolve `var()` inside `font-family` yet.

## How it ships

Cloudflare Workers Builds deploys this folder to the `starlingbrowser-website` Worker (starlingbrowser.com) on every push to `main` that touches `site/`. It runs `npx wrangler deploy` in `site/`. `wrangler.jsonc` holds the Worker config and its custom domains. `.assetsignore` keeps repo-only files off the site. Build logs are in the Cloudflare dashboard under the Worker's Deployments tab.

## Files

- `index.html` is the home page.
- `docs/index.html` lists the guides. The header and footer of every page link to it.
- `docs/cli/index.html` is the reference for the `starling` command. It repeats [the tool's NuGet readme](../docs/packages/Starling.md), so change both together.
- `docs/engine/index.html` shows how to embed the engine and test with it. It repeats [the engine's NuGet readme](../docs/packages/Starling.Engine.md), so change both together.
- `llms.txt` describes the site for language models, in the format at llmstxt.org. It lists each docs page, so add a line when you add a page.
- `css/styles.css` holds the styles.
- `js/tabs.js` runs the language tabs on the engine docs page.
- `js/inspect.js` runs inspect mode. Press I, or use the Inspect button, to see layout boxes.
- `fonts/` holds Schibsted Grotesk and JetBrains Mono, self-hosted under the SIL Open Font License.
- `img/` holds the logo and the hero render.
- `img/samples/` holds captures from running sample browsers against the local website preview. ImGui was captured on Linux; the other samples were captured on macOS.
