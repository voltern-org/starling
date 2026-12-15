# `testdata/webref` — pinned snapshot of `w3c/webref`

Source: <https://github.com/w3c/webref>
License: MIT
Snapshot commit: `589264b15ca2172f2592c5578a857b4d0e2840c1`
Fetched: 2026-05-19

This directory contains a curated subset of the [W3C webref](https://github.com/w3c/webref)
machine-readable specification data, used by:

1. `tools/Starling.SpecGen` to print a CSS definition catalog.
2. `tools/Starling.IdlGen` to generate DOM binding code and its surface manifest.
3. `tools/Starling.SpecGen` to generate the property value grammars in `src/Starling.Css/Properties/PropertyGrammars.g.cs`.

Conformance tests record coverage through Spec attributes and assertions.

## Layout

| Path | Source path in webref | Contents |
|---|---|---|
| `css/*.json` | `ed/css/*.json` | One file per CSSWG spec — properties, at-rules, value types, selectors, prose, anchor URLs. **123 files**. |
| `idl/*.idl`  | `ed/idl/*.idl`, the files in the list under "Refreshing" | Web IDL for the CSS specs and the core web platform specs, unmodified. `dom.idl` and `html.idl` hold the interfaces that the bindings generator targets. **97 files**. |
| `elements/html.json` | `ed/elements/html.json` | The HTML elements with the interface of each, unmodified. The bindings generator reads it for the tag-to-interface table. |
| `core-dom-surface.json` | Written by `tools/Starling.IdlGen` | The members of the 11 core DOM interfaces, with their descriptors. |

## Refreshing

```bash
# from a temp dir
git clone --depth 1 --filter=blob:none --sparse https://github.com/w3c/webref.git
cd webref
git sparse-checkout set ed/css ed/idl ed/elements
git rev-parse HEAD              # pin this commit in the README below

# copy into the repo
cp ed/css/*.json $REPO/testdata/webref/css/
cp ed/idl/{dom,css-*,cssom*,web-animations*,font-*,geometry*}.idl $REPO/testdata/webref/idl/
for spec in html fetch xhr url uievents encoding FileAPI hr-time selection-api \
    resize-observer intersection-observer performance-timeline pointerevents pointerlock webidl \
    streams storage console requestidlecallback touch-events clipboard-apis fullscreen \
    navigation-timing resource-timing user-timing webcrypto SVG trusted-types web-locks notifications \
    IndexedDB websockets mediaqueries-5 wai-aria mathml-core CSP input-events webgpu webgl1 service-workers \
    OES_standard_derivatives EXT_blend_minmax OES_element_index_uint OES_vertex_array_object \
    ANGLE_instanced_arrays webrtc media-source \
    encrypted-media webauthn credential-management media-capabilities permissions-policy \
    mediacapture-streams mediacapture-fromelement image-capture; do
  cp ed/idl/$spec.idl $REPO/testdata/webref/idl/
done
cp ed/elements/html.json $REPO/testdata/webref/elements/
```

Check a webref checkout with the parser before you copy from it:

```bash
dotnet run --project tools/Starling.IdlGen -- parse /path/to/webref/ed/idl
```

After a refresh, regenerate the property grammars:

```bash
dotnet run --project tools/Starling.SpecGen -- grammars
```

The generator fails when a property the engine parses has no grammar. Its tables pick the specification to follow where several define a property, and list the types the engine does not implement.

Then run `emit` as described in the [generator notes](../../tools/Starling.IdlGen/README.md). Review the generated changes.

Update the **Snapshot commit** line above when you refresh.

## Why commit it instead of fetching at build time?

- Reproducible builds — agents cloning the repo offline get the spec data.
- Pin the surface area we test against; spec drift is reviewed via PR diff.
- 2.9 MB CSS + IDL combined; small enough to ship in-tree.
