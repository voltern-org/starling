# Roadmap

Starling’s goal is to let you use web content wherever you need it. A game could display a live score. A hardware device could show a control panel. An app, script or agent could read a page and fill out a form.

Starling handles the page. Each product decides how to send input and display the result.

## What you can do today

- [Load a page](page-session.md), follow links, send input and inspect the result. Your app controls when to draw each frame.
- [Browse in the terminal or save a page as an image](packages/Starling.md). The command-line interface (CLI) also shows how Starling reads HTML. The `parse`, `style`, `layout` and `js` commands are placeholders.
- [Connect an agent](mcp.md) through the Model Context Protocol (MCP). Start the server from your app using the .NET or C interface. The agent can interact with a page and inspect performance data.
- [Run JavaScript](javascript.md) to respond to clicks and change the page. The language guide lists supported features and limits, including decorators.

The engine is experimental. It is not a sandbox or an HTML sanitizer. Embedding applications must set their own content and network trust policy.

## Next work

The [rendering proposal](rendering.md) and [migration plan](rendering-migration.md) cover CPU and GPU rendering across the engine and its hosts.

| Order | Outcome | Acceptance |
|---|---|---|
| 1. MCP and CLI | Start the browser tools from the CLI, add matching CLI actions and implement the existing CLI stubs. | Exercise each tool and command against pages served by Aspire `sites`. |
| 2. Embedding samples | Minimal .NET MAUI, Uno and Avalonia applications that display CPU frames and forward input. | Each sample builds and can display a page, follow a link and send input. No browser chrome. |
| 3. CDP | A Chrome DevTools Protocol server over the same page-session API. | A Puppeteer or Playwright script can navigate, evaluate and capture a page. |

The v1 goal is to match Cloudflare Kitesurf for these uses. The MCP and CLI work still needs a feature checklist.

## Boundaries

- CPU paint is the supported path. Starling has no GPU compositor. The ImageSharp WebGPU rasterizer remains an opt-in backend (`STARLING_PAINT_BACKEND=imagesharp-webgpu`).
- Pages can detect [WebGPU](webgpu.md), but `navigator.gpu.requestAdapter()` resolves with `null`. Starling has no adapter that meets the WebGPU adapter guarantees.
- CSS transforms paint on the CPU. A 2D or translate-only transform draws as vector paths. A 3D transform under perspective renders the element flat, then warps that layer once. The warp samples bilinearly where it magnifies, and trilinearly over a mip chain, with up to 8 taps along a stretched footprint, where it shrinks. `transform-style: preserve-3d` builds a 3D rendering context. Each box in it paints as its own plane with the matrix accumulated from the context root. A binary space partition splits planes that cross and paints the pieces back to front. Hit testing picks the nearest plane at the point. A grouping property such as `overflow` other than `visible` or `clip`, `opacity` below 1, `filter` or `isolation: isolate` makes the box flat. `overflow: clip` keeps the context and clips the planes inside it at the clip edge, extruded along the box's z axis. `backface-visibility: hidden` uses the accumulated matrix. The pieces of a split plane share one rendered layer, and their split edges antialias without a seam.
- `backdrop-filter` reads what the element's backdrop root painted before it: the page, or the nearest ancestor with opacity, a filter, a mask, a `clip-path`, a blend mode, a backdrop filter, or a `will-change` hint for one of them. An animation or transition that is current or in effect on one of them counts as that hint, for backdrop roots, stacking contexts and containing blocks, without changing the computed `will-change` value. A frame in which an animation makes its element start or stop containing fixed descendants lays those descendants out again. It reads through normal isolation groups, 3D planes and the element's own groups; on the CPU path a 3D plane maps the backdrop through its perspective projection. A backdrop-filtered ancestor's own filtered backdrop is not part of its descendants' backdrop. An inline element filters the backdrop under each of its line fragments. On the CPU path, a rounded overflow clip between a backdrop and its backdrop root paints as a group, so its edge antialiases the source and the filtered backdrop once. The element's own opacity, filter, blend mode, mask and `clip-path` apply to its filtered backdrop. Under the WebGPU backend, a backdrop that must read the page through a group is skipped. On the CPU path, a backdrop `blur()` or `drop-shadow()` runs in the element's transformed coordinates, so its lengths scale, skew and rotate with a 2D transform. A backdrop `blur()` mirrors the backdrop at the edge of the element's border box, clipped to the viewport. Blurs with a deviation of 8 device pixels or more run on a reduced copy with box passes, so their cost does not grow with the radius.
- A desktop browser shell and multi-process sandboxing are outside v1.
- Fix engine and spec gaps needed by these use cases. Tests and their spec attributes record behavior, rather than milestone completion percentages.
