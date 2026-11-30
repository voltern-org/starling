# Starling — product truth

Inferred from the repo and the owner's v1 decisions (2026-11). Not yet confirmed in an interview.

## What it is

Starling is a web browser engine written in .NET. It does not use Chromium, Gecko, or WebKit. The HTML parser, DOM, CSS cascade, layout, paint, and JavaScript engine are Starling's own code. It is experimental.

## Who it is for

.NET developers who need to load and render real web pages inside their own software, without shipping or driving a Chromium.

## How people use it (v1 direction)

1. **Embed it in a .NET app.** Example: an email client that renders HTML mail. Minimal samples are planned for MAUI, Uno, and Avalonia.
2. **Drive it from an agent or a script.** A command-line tool and an MCP server. Today the CLI has `render <url> -o page.png` (with `--viewport`, `--dump-layout`, `--frames`) and `tokenize`. `parse`, `style`, `layout`, and `js` are stubs. The MCP browser tools live in the old desktop app and move onto the engine in v1.
3. **Chrome DevTools Protocol (CDP) server.** Planned after MCP and the CLI are solid.

There is no desktop browser app. The old GUI is being removed.

## Proof that exists today

- Renders real sites headlessly to PNG on the CPU (example.com, the Cloudflare blog, React TodoMVC).
- Test262 language suite: 95% (README badge). Web Platform Tests subset: 91% (README badge).
- Paint is CPU-only, through SixLabors ImageSharp. GPU paint is frozen.

## Website copy

The site stays true at any point in the project. No readiness labels, roadmap, versions, dates, or test percentages. Describe what Starling is and how it is used. Follow Slate's content rules: only what the reader needs, no disclaimers, no "we", monospace only for code and identifiers.

## What must not be claimed

No speed comparisons, no customers, no production readiness, no shipped embedding API or CDP server yet. Say "planned" for those.

## Brand

- Name: Starling. Logo: `site/img/logo.svg`.
- Domain: starlingbrowser.com. Code: github.com/voltern-org/starling. Apache-2.0.
- Voice: plain, short sentences, honest about status (see `.agents/skills/writing-style`).

## Platform

web
