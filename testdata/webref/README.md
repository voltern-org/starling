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
| `idl/*.idl`  | `ed/idl/*.idl`, the files in the list under "Refreshing" | Web IDL for CSS and the core web platform. `dom.idl` and `html.idl` hold the interfaces that the bindings generator targets. **119 files**. |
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
    streams compression storage console requestidlecallback touch-events orientation-event clipboard-apis fullscreen \
    navigation-timing resource-timing user-timing webcrypto SVG trusted-types web-locks notifications \
    IndexedDB websockets mediaqueries-5 wai-aria mathml-core CSP input-events webgpu webgl1 service-workers \
    OES_standard_derivatives EXT_blend_minmax OES_element_index_uint OES_vertex_array_object \
    ANGLE_instanced_arrays OES_texture_float OES_texture_float_linear WEBGL_color_buffer_float \
    EXT_float_blend OES_texture_half_float OES_texture_half_float_linear EXT_color_buffer_half_float \
    WEBGL_depth_texture EXT_texture_filter_anisotropic EXT_shader_texture_lod EXT_frag_depth WEBGL_draw_buffers EXT_sRGB \
    WEBGL_compressed_texture_s3tc WEBGL_compressed_texture_s3tc_srgb KHR_parallel_shader_compile WEBGL_lose_context \
    webrtc media-source video-rvfc \
    encrypted-media webauthn credential-management media-capabilities permissions-policy \
    mediacapture-streams mediacapture-fromelement image-capture mediastream-recording webvtt; do
  cp ed/idl/$spec.idl $REPO/testdata/webref/idl/
done
cp ed/elements/html.json $REPO/testdata/webref/elements/
```

`dom.idl` has the `ProcessingInstruction` interface of webref commit `568260427c1aab57ba4ee7911a878a8befc08c02`, with its constructor and attribute members. The rest of the file is at the snapshot commit. A refresh of `dom.idl` to that commit or later removes this difference.

After refreshing `media-source.idl`, keep `[Exposed=Window]` on the three track lists of `SourceBuffer`, as in [Media Source Extensions §5](https://www.w3.org/TR/media-source-2/#sourcebuffer).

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
