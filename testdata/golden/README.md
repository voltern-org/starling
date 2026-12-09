# Golden images

This directory holds reference PNGs the renderer's output is compared against
during `dotnet test --filter TestCategory=GoldenImage`.

The `snapshots/` folder holds the nginx.org reference used by
`Starling.Engine.Tests/EngineSnapshotRenderTests.cs`. That test first checks
exact PNG bytes, then allows a similarity score of at least 0.99 for small
font and raster differences. The golden holds macOS system fonts, so the test
runs only on macOS. The `live/` folder holds captured live-site images.

Each test sets its own tolerance. See [tests](../../tests/README.md) for the
test suite entry points.
