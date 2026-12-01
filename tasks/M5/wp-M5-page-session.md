---
id: wp:M5-page-session
milestone: M5
status: in_review
claimed_by: "amp-page-session"
claimed_at: "2026-12-01T01:15:00Z"
branch: main
depends_on: []
subsystem: Starling.Engine
plan_refs:
  - browser-plan/13_MILESTONES.md#current-focus-short-term-plan
---

# wp:M5-page-session — Host-independent page sessions

## Goal

Own a live page without a desktop window. Reuse the engine's load, script,
layout and paint paths for embedding and later MCP and CLI hosts.

## Inputs

Phase 1 removed the desktop GUI. BrowserSession, LaidOutPage and the UI-free
interaction helpers remain.

## Outputs

A PageSession API for navigation, history, input, queries, logs and CPU frames.
Move reusable interaction helpers into the engine with their existing tests.

## Acceptance

- Navigation, failed navigation, resize and disposal preserve page ownership.
- Input reaches page scripts without a window or UI dispatcher.
- Queries and CPU frames reflect page mutations and scrolling.
- Session logs do not include other sessions.
- Existing helper tests and new public API tests pass.

## Notes

MCP transport and CLI commands remain phase 3 work. PageSession serializes
operations. Returned query data and pixels must not expose mutable page state.

## Handoff log

- 2026-12-01 — Claimed by amp-page-session. Inspecting existing lifecycle and input contracts.
- 2026-12-01 — Implemented locally on main. PageSession owns the live document, shared cookies, serialized calls, history, input, snapshots and CPU frames. The host drives time with AdvanceAsync. Full relayout keeps frame and input geometry in sync. See docs/page-session.md for the API and input limits.
- 2026-12-01 — Folded Gui.Core helpers into Engine, Mcp and Paint. Moved their tests and removed Gui.Core and Gui.Tests from Starling.slnx. This changes the shared solution file. No generated or copied third-party code was added.
- 2026-12-01 — Build and whole-solution format check pass. The full Linux run reports 15,855 passed, 37 skipped and 11 failed. All 11 also fail in a clean worktree at c1b4b669: four native codec tests, five IdlGen baseline tests, one italic-font test and the nginx golden. Engine has 314 passed and that one baseline failure. All eight PageSession tests pass. Resize geometry, InputEvent data and pseudo-element context regressions were checked red then green.
- 2026-12-01 — Ran Todo and Animations through the real Aspire sites resource. Verified resource loading, text entry, Backspace, CPU captures, animation pause and back navigation. Inspected both Todo captures. Text entry is visible, but the Add button label is not centered. Submission was not tested and is not yet wired into PageSession.
- 2026-12-01 — Local evidence is under .amp/in/artifacts/page-session-*.log and page-session-*.png. Aspire is running on this runner with sites on port 8088. Started with ASPIRE_ALLOW_UNSECURED_TRANSPORT=true and dotnet run --project src/Starling.AppHost --no-build -p:UseAppHost=false --launch-profile http. The temporary validation harness and clean baseline worktree were removed. Changes remain uncommitted. Review, PR and macOS CI remain before this package can be marked complete.
- 2026-12-01 — Preparing the phase 2 pull request at the user's request. Local checks above are unchanged. Marked in_review, pending macOS CI and review. No merge is authorized for this phase.
