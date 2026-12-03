# Roadmap

Starling is an embeddable web engine for .NET applications, agents and scripts. It is not a desktop browser.

## Current surface

- [PageSession](page-session.md) provides navigation, basic input, page queries, diagnostics and CPU frames. The host drives frame advances and displays the pixels.
- The CLI renders pages and inspects HTML tokens. `parse`, `style`, `layout` and `js` remain stubs.
- The [MCP server](mcp.md) exposes telemetry. Browser-control tools still need a host.
- The [JavaScript engine](javascript.md) targets ECMAScript, ECMA-402 and stage 3 proposals such as Temporal and ShadowRealm. Decorators run but cannot yet replace the decorated value or add initializers.

The engine is experimental. It is not a sandbox or an HTML sanitizer. Embedding applications must set their own content and network trust policy.

## Next work

| Order | Outcome | Acceptance |
|---|---|---|
| 1. MCP and CLI | Host the browser tools on `PageSession`, add matching CLI actions and implement the existing CLI stubs. | Exercise each tool and command against pages served by Aspire `sites`. |
| 2. Embedding samples | Minimal .NET MAUI, Uno and Avalonia applications that display CPU frames and forward input. | Each sample builds and can display a page, follow a link and send input. No browser chrome. |
| 3. CDP | A Chrome DevTools Protocol server over the same page-session API. | A Puppeteer or Playwright script can navigate, evaluate and capture a page. |

The v1 goal is comparable functionality to Cloudflare Kitesurf for these uses. The exact feature checklist remains to be defined before MCP/CLI work is considered complete. This is a target, not a parity claim.

## Boundaries

- CPU paint is the supported path. GPU paint and compositing remain frozen because the current native WebGPU bindings are incompatible. Resuming that work needs compatible bindings and runtime verification.
- A desktop browser shell and multi-process sandboxing are outside v1.
- Fix engine and spec gaps needed by these use cases. Tests and their spec attributes record behavior, rather than milestone completion percentages.
