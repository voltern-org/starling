# Spec test attributes

Reference `Starling.Spec.Common` from a test project that checks spec behavior.
Put each test with the code it exercises. The `[Spec]` attribute and the test's
assertions record coverage, not a separate status map.

| Attribute | Use |
|---|---|
| `[Spec(id, url, section?)]` | Adds `Spec:<id>` and optional `Section:<section>` MSTest categories. Stores the spec URL. |
| `[SpecFact]` | A spec test expected to pass. |
| `[PendingFact(reason)]` | A known gap with a real assertion body. Reports inconclusive unless pending tests are enabled. |
| `[SpecImplementedCategory]` | Adds the optional `Spec:Implemented` category to a class or method. |

Run from the repo root:

```bash
dotnet test tests/Starling.Css.Spec.Tests
dotnet test --filter "TestCategory~Spec:css-color-5"
STARLING_RUN_PENDING=true dotnet test --filter "TestCategory~Spec:css-color-5"
```

`SpecFact` and `PendingFact` do not add `Status` filter properties. Change a
pending test to `SpecFact` when its assertion passes with the fix.

CSS parsing and cascade tests live in `Starling.Css.Spec.Tests`. Layout and
paint tests belong in their layer's test project. The
[catalog tool](../../tools/Starling.SpecGen/README.md) lists upstream CSS
definitions, not test coverage.
