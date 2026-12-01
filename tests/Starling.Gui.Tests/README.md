# Starling.Gui.Tests

Tests for `src/Starling.Gui.Core`: the parts of page interaction that need no
window.

## What it covers

Hit testing (including sticky boxes), scrolling, text selection, input method
editor (IME) composition, link resolution, URL bar input normalization, the
accessibility tree, and the MCP browser-control tool descriptors.

## How to run

```bash
dotnet test tests/Starling.Gui.Tests
```

No display is needed. This code moves under the page session API in phase 2 of
[`13_MILESTONES.md`](../../browser-plan/13_MILESTONES.md#current-focus-short-term-plan).
