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

The catalog lists spec definitions. It does not measure engine coverage.

The input is a pinned MIT-licensed subset of `w3c/webref`. See the
[snapshot notes](../../testdata/webref/README.md) for its source and refresh steps.
