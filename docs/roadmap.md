# Roadmap

Starling is an embeddable web engine for .NET applications, agents and scripts. It is not a desktop browser.

## Current surface

- [PageSession](page-session.md) provides navigation, basic input, page queries, diagnostics and CPU frames. The host drives frame advances and displays the pixels.
- The CLI renders pages and inspects HTML tokens. `parse`, `style`, `layout` and `js` remain stubs.
- The [MCP server](mcp.md) lets an agent drive a `PageSession` in any host, from .NET or through the C interface. It also exposes telemetry. The CLI does not start it for a page yet.
- The [JavaScript engine](javascript.md) targets ECMAScript, ECMA-402 and stage 3 proposals such as Temporal and ShadowRealm. Decorators run but cannot yet replace the decorated value or add initializers.

The engine is experimental. It is not a sandbox or an HTML sanitizer. Embedding applications must set their own content and network trust policy.

## Next work

| Order | Outcome | Acceptance |
|---|---|---|
| 1. MCP and CLI | Start the browser tools from the CLI, add matching CLI actions and implement the existing CLI stubs. | Exercise each tool and command against pages served by Aspire `sites`. |
| 2. Embedding samples | Minimal .NET MAUI, Uno and Avalonia applications that display CPU frames and forward input. | Each sample builds and can display a page, follow a link and send input. No browser chrome. |
| 3. CDP | A Chrome DevTools Protocol server over the same page-session API. | A Puppeteer or Playwright script can navigate, evaluate and capture a page. |

The v1 goal is comparable functionality to Cloudflare Kitesurf for these uses. The exact feature checklist remains to be defined before MCP/CLI work is considered complete. This is a target, not a parity claim.

## Boundaries

- CPU paint is the supported path. Starling has no GPU compositor. The ImageSharp WebGPU rasterizer remains an opt-in backend (`STARLING_PAINT_BACKEND=imagesharp-webgpu`).
- CSS transforms paint on the CPU. A 2D or translate-only transform draws as vector paths. A 3D transform under perspective renders the element flat, then warps that layer once. The warp samples bilinearly where it magnifies, and trilinearly over a mip chain, with up to 8 taps along a stretched footprint, where it shrinks. `transform-style: preserve-3d` builds a 3D rendering context. Each box in it paints as its own plane with the matrix accumulated from the context root. A binary space partition splits planes that cross and paints the pieces back to front. Hit testing picks the nearest plane at the point. A grouping property such as `overflow` other than `visible` or `clip`, `opacity` below 1, `filter` or `isolation: isolate` makes the box flat. `overflow: clip` keeps the context and clips the planes inside it at the clip edge, extruded along the box's z axis. `backface-visibility: hidden` uses the accumulated matrix. The pieces of a split plane share one rendered layer, and their split edges antialias without a seam.
- `backdrop-filter` reads what the element's backdrop root painted before it: the page, or the nearest ancestor group for opacity, a filter, a mask, a blend mode or a 3D plane. It reads through normal isolation groups and the element's own groups. An element with a backdrop filter does not yet act as a backdrop root for its descendants. Under the WebGPU backend, a backdrop that must read the page through a group is skipped. Blurs with a deviation of 8 device pixels or more run on a reduced copy with box passes, so their cost does not grow with the radius.
- A desktop browser shell and multi-process sandboxing are outside v1.
- Fix engine and spec gaps needed by these use cases. Tests and their spec attributes record behavior, rather than milestone completion percentages.
