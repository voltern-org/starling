# CSS spec catalog

Reads `testdata/webref/css/*.json` and prints a Markdown table of upstream
CSS specs, with counts of properties, at-rules, selectors, and value types.

Run from the repo root:

```bash
dotnet run --project tools/Starling.SpecGen -- catalog
```

To save a local report, redirect the output to a path of your choice:

```bash
dotnet run --project tools/Starling.SpecGen -- catalog > /tmp/starling-css-catalog.md
```

This is a list of spec definitions, not an engine coverage report. Test
coverage is recorded by [Spec attributes and assertions](../../tests/Starling.Spec.Common/README.md).
The `report` command is not implemented. Web Platform Tests use a
[separate runner](../../tests/Starling.Wpt.Tests/README.md).

The input is a pinned MIT-licensed subset of `w3c/webref`. See the
[snapshot notes](../../testdata/webref/README.md) for its source and refresh steps.
