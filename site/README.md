# Starling website

The static site for starlingbrowser.com. Plain HTML, CSS, and one small script. There is no build step.

## Preview

```bash
python3 -m http.server --directory site 8090
# then open http://localhost:8090
```

## Regenerate the hero image

The hero image is this page drawn by Starling. Each render nests the previous one, so run it a few times:

```bash
for i in 1 2 3 4; do
  dotnet src/Starling.Headless/bin/Release/net11.0/starling.dll \
    render http://localhost:8090/ -o site/img/render.png --viewport 1280x900
done
```

Keep font stacks written out in `css/styles.css`. Starling does not resolve `var()` inside `font-family` yet.

## How it ships

starlingbrowser.com is the `starlingbrowser-website` Cloudflare Worker, which serves this folder as static assets. Deploys are manual for now. `.github/workflows/pages.yml` also publishes the folder to GitHub Pages on every push to `main` that touches `site/`.

## Files

- `index.html` is the whole page.
- `css/styles.css` holds the styles.
- `js/inspect.js` runs inspect mode. Press I, or use the Inspect button, to see layout boxes.
- `fonts/` holds Schibsted Grotesk and JetBrains Mono, self-hosted under the SIL Open Font License.
- `img/` holds the logo and the hero render.
- `.nojekyll` tells Pages to serve the files as-is.
