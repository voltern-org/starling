# Third-Party Notices

Starling source code is licensed under Apache-2.0 unless a file or directory
states a different license.

This file tracks third-party code, data, and assets that ship in this repo or
are required by the current build.

## Blood runtime

The engine kernels and the optional resampling and blur library include
runtime code from [Blood 0.0.28](https://github.com/anomalyco/blood/releases/tag/v0.0.28).
The build copies its [MIT license](src/Starling.Paint/Blood/Blood-LICENSE.txt)
beside the libraries.

## Font shaping and drawing

`starling_fonts` uses [Fibrin](https://tangled.org/rockorager.dev/fibrin) and
[blood-font-raster](https://github.com/adonm/blood-font-raster/tree/b82c91bd1d6804e1a27742519d367b1ade93e523)
with patches in `src/Starling.Paint/BloodFonts`. The build script pins both revisions.
The rasterizer and [blood-woff](https://github.com/adonm/blood-woff/tree/0f4c93d0d274ec03a1943d55e62f4fc19e95e441) use Apache-2.0.
Fibrin names the licenses of its inputs in `NOTICE`. A license for Fibrin's
own code is TBD. Confirm permission before redistribution.

The following works use the MIT license below:

- [Blood 0.0.25](https://github.com/anomalyco/blood/releases/tag/v0.0.25) runtime and Brotli decoder. Copyright (c) 2026 Anomaly.
- [Brotli static dictionary](https://github.com/google/brotli). Copyright (c) the Brotli Authors.
- Fibrin's `tools/gen/data/ms-use` data. Copyright (c) Microsoft Corporation.
- [Unicode.Bidi 0.4.0](https://www.nuget.org/packages/Unicode.Bidi/0.4.0). Copyright (c) 2006 Erik A. Brandstadmoen.
- [unicode-bidi 0.3.18](https://crates.io/crates/unicode-bidi/0.3.18), the source of that port. Copyright The Servo Project Developers.

The Unicode tables use Unicode License v3, reproduced below. Copyright © 1991-2026 Unicode, Inc.

```text
Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

Fibrin derives shaping logic and data from [HarfBuzz](https://github.com/harfbuzz/harfbuzz). Its `NOTICE` includes the following license:

```text
Copyright © 2010-2022  Google, Inc.
Copyright © 2015-2020  Ebrahim Byagowi
Copyright © 2019,2020  Facebook, Inc.
Copyright © 2012,2015  Mozilla Foundation
Copyright © 2011  Codethink Limited
Copyright © 2008,2010  Nokia Corporation and/or its subsidiary(-ies)
Copyright © 2009  Keith Stribley
Copyright © 2011  Martin Hosken and SIL International
Copyright © 2007  Chris Wilson
Copyright © 2005,2006,2020,2021,2022,2023  Behdad Esfahbod
Copyright © 2004,2007,2008,2009,2010,2013,2021,2022,2023  Red Hat, Inc.
Copyright © 1998-2005  David Turner and Werner Lemberg
Copyright © 2016  Igalia S.L.
Copyright © 2022  Matthias Clasen
Copyright © 2018,2021  Khaled Hosny
Copyright © 2018,2019,2020  Adobe, Inc
Copyright © 2013-2015  Alexei Podtelezhnikov

For full copyright notices consult the individual files in the package.

Permission is hereby granted, without written agreement and without
license or royalty fees, to use, copy, modify, and distribute this
software and its documentation for any purpose, provided that the
above copyright notice and the following two paragraphs appear in
all copies of this software.

IN NO EVENT SHALL THE COPYRIGHT HOLDER BE LIABLE TO ANY PARTY FOR
DIRECT, INDIRECT, SPECIAL, INCIDENTAL, OR CONSEQUENTIAL DAMAGES
ARISING OUT OF THE USE OF THIS SOFTWARE AND ITS DOCUMENTATION, EVEN
IF THE COPYRIGHT HOLDER HAS BEEN ADVISED OF THE POSSIBILITY OF SUCH
DAMAGE.

THE COPYRIGHT HOLDER SPECIFICALLY DISCLAIMS ANY WARRANTIES, INCLUDING,
BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND
FITNESS FOR A PARTICULAR PURPOSE.  THE SOFTWARE PROVIDED HEREUNDER IS
ON AN "AS IS" BASIS, AND THE COPYRIGHT HOLDER HAS NO OBLIGATION TO
PROVIDE MAINTENANCE, SUPPORT, UPDATES, ENHANCEMENTS, OR MODIFICATIONS.
```

## WHATWG Encoding indexes

Starling.Common embeds the unmodified [Encoding Standard indexes](https://encoding.spec.whatwg.org/indexes.json)
for legacy character encoders. SHA-256: `b7c8961095f0b4cae8f4a16a5011e7c84047a60c1277e28ee8df9e56074ee509`.
The [WHATWG license](https://github.com/whatwg/encoding/blob/main/LICENSE) applies to the data.

```text
Copyright © WHATWG (Apple, Google, Mozilla, Microsoft).

BSD 3-Clause License

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its
   contributors may be used to endorse or promote products derived from
   this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## Rune host

The [Rune host](samples/RuneHost/) uses [Rune](https://github.com/anomalyco/rune).
[Cargo.lock](samples/RuneHost/Cargo.lock) identifies the revision and dependencies.

```text
MIT License

Copyright (c) 2026 Anomaly

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Starling.Rendering.Vello

The [CPU library](src/Starling.Rendering.Vello/Cpu/native/Cargo.lock) uses [vello_cpu](https://crates.io/crates/vello_cpu).
The [GPU library](src/Starling.Rendering.Vello/Gpu/native/Cargo.lock) uses [ash](https://crates.io/crates/ash) on Linux and Windows.
On macOS it uses [objc2-metal](https://crates.io/crates/objc2-metal) and the MIT-licensed bindings below. Its cross-platform Rust
dependencies are [Vello](https://crates.io/crates/vello), [wgpu](https://crates.io/crates/wgpu),
[raw-window-handle](https://crates.io/crates/raw-window-handle), [pollster](https://crates.io/crates/pollster)
and [bytemuck](https://crates.io/crates/bytemuck). Each permits Apache-2.0.

### Objective-C bindings

[objc2, objc2-encode, objc2-foundation and block2](https://github.com/madsmtm/objc2/blob/d7d2fa23ceaa5e6096c923b081040e5d81b3b9df/LICENSE.md)
use the MIT license.

```text
Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Starling.RegExp

Path: `lib/starling-regexp/`

Source: <https://github.com/starling-browser/starling-regexp>

License: Apache-2.0. See `lib/starling-regexp/LICENSE`.

`Starling.RegExp` is a Git submodule with its own license and package metadata.

## fdlibm

Path: `Expm1` in `src/Starling.Js/Intrinsics/MathObj.cs`

Source: fdlibm 5.3, `s_expm1.c` version 1.5 04/04/22, <https://www.netlib.org/fdlibm/s_expm1.c>

License: fdlibm notice, kept in a comment at the function:

```text
Copyright (C) 2004 by Sun Microsystems, Inc. All rights reserved.

Permission to use, copy, modify, and distribute this
software is freely granted, provided that this notice
is preserved.
```

## V8 date parser

Path: `src/Starling.Js/Intrinsics/DateCtor.LegacyParse.cs`

Source: V8 `src/date/dateparser.h`, `dateparser-inl.h` and `dateparser.cc`,
commit `5f752dc05462`, <https://github.com/v8/v8/tree/5f752dc05462/src/date>

License: BSD-3-Clause:

```text
Copyright 2014, the V8 project authors. All rights reserved.
The ported files carry: Copyright 2011 the V8 project authors.
Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are
met:

    * Redistributions of source code must retain the above copyright
      notice, this list of conditions and the following disclaimer.
    * Redistributions in binary form must reproduce the above
      copyright notice, this list of conditions and the following
      disclaimer in the documentation and/or other materials provided
      with the distribution.
    * Neither the name of Google Inc. nor the names of its
      contributors may be used to endorse or promote products derived
      from this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## Chromium table height distribution

`src/Starling.Layout/Table/TableLayout.Heights.cs` adapts the row and row
group distribution algorithms from Chromium's [table_layout_utils.cc](https://github.com/chromium/chromium/blob/main/third_party/blink/renderer/core/layout/table/table_layout_utils.cc).

License: [BSD-3-Clause](https://github.com/chromium/chromium/blob/main/LICENSE):

```text
Copyright 2020 The Chromium Authors
Copyright 2015 The Chromium Authors

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are
met:

   * Redistributions of source code must retain the above copyright
notice, this list of conditions and the following disclaimer.
   * Redistributions in binary form must reproduce the above
copyright notice, this list of conditions and the following disclaimer
in the documentation and/or other materials provided with the
distribution.
   * Neither the name of Google LLC nor the names of its
contributors may be used to endorse or promote products derived from
this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## WOFF2 reference decoder

Path: `DecodeTriplets` in `src/Starling.Paint/Woff2Decoder.cs`

Source: Google woff2, `TripletDecode` in `src/woff2_dec.cc`,
<https://github.com/google/woff2>

`Woff2Decoder` is written from the W3C WOFF File Format 2.0 specification. The
point-triplet arithmetic in `DecodeTriplets` has the same form as the reference
decoder.

License: MIT.

```text
Copyright (c) 2013-2017 by the WOFF2 Authors.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in
all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.  IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
THE SOFTWARE.
```

## IANA Time Zone Database

Path: `src/Starling.Js/Intrinsics/IntlObj.TimeZoneData.cs` (generated by
`tools/gen-intl-timezone-data.py`)

Source: tzdata 2026f, <https://www.iana.org/time-zones>, as packaged in Debian
`tzdata 2026f-0+deb13u1`, built with `PACKRATDATA=backzone PACKRATLIST=zone.tab`

License: public domain. The file holds Zone and Link names and the `zone.tab`
region of each zone.

## English hyphenation

Starling.Layout embeds [hyph-en-us.tex](src/Starling.Layout/Inline/hyph-en-us.tex)
from the [hyph-utf8 package](https://raw.githubusercontent.com/hyphenation/tex-hyphen/master/hyph-utf8/tex/generic/hyph-utf8/patterns/tex/hyph-en-us.tex).
The file has SHA-256 `f4ffcd96c5cbc886bdad23f95dcae8edc3cd3620eae62f7946eceda97c4e68f8`.

Copyright (C) 1990, 2004, 2005 Gerard D.C. Kuiken

Copying and distribution of this file, with or without modification,
are permitted in any medium without royalty provided the copyright
notice and this notice are preserved.

## Unicode CLDR

Paths: `src/Starling.Js/Intrinsics/IntlObj.LocaleData.cs` (generated by
`tools/gen-intl-locale-data.py`), the list patterns in
`src/Starling.Js/Intrinsics/IntlObj.More.cs`, and the quotation marks in
`src/Starling.Layout/Tree/QuoteData.g.cs` (generated by `tools/gen-quote-data.py`
from `cldr-misc-full` and `cldr-core`).

Source: Unicode CLDR 49, <https://github.com/unicode-org/cldr-json> release
49.0.0

License: Unicode License v3 (`Unicode-3.0`), reproduced below. The Intl table holds
week data, preferred hour cycles and calendars by region, default numbering
systems, English currency and calendar display names, the duration unit
patterns, unit list patterns and number symbols of `de`, `es`, `sr` and `zh`,
the metazones of each time zone, and English long metazone names.

```text
UNICODE LICENSE V3

COPYRIGHT AND PERMISSION NOTICE

Copyright © 2015-2024 Unicode, Inc.

NOTICE TO USER: Carefully read the following legal agreement. BY
DOWNLOADING, INSTALLING, COPYING OR OTHERWISE USING DATA FILES, AND/OR
SOFTWARE, YOU UNEQUIVOCALLY ACCEPT, AND AGREE TO BE BOUND BY, ALL OF THE
TERMS AND CONDITIONS OF THIS AGREEMENT. IF YOU DO NOT AGREE, DO NOT
DOWNLOAD, INSTALL, COPY, DISTRIBUTE OR USE THE DATA FILES OR SOFTWARE.

Permission is hereby granted, free of charge, to any person obtaining a
copy of data files and any associated documentation (the "Data Files") or
software and any associated documentation (the "Software") to deal in the
Data Files or Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, and/or sell
copies of the Data Files or Software, and to permit persons to whom the
Data Files or Software are furnished to do so, provided that either (a)
this copyright and permission notice appear with all copies of the Data
Files or Software, or (b) this copyright and permission notice appear in
associated Documentation.

THE DATA FILES AND SOFTWARE ARE PROVIDED "AS IS", WITHOUT WARRANTY OF ANY
KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT OF
THIRD PARTY RIGHTS.

IN NO EVENT SHALL THE COPYRIGHT HOLDER OR HOLDERS INCLUDED IN THIS NOTICE
BE LIABLE FOR ANY CLAIM, OR ANY SPECIAL INDIRECT OR CONSEQUENTIAL DAMAGES,
OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS,
WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION,
ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THE DATA
FILES OR SOFTWARE.

Except as contained in this notice, the name of a copyright holder shall
not be used in advertising or otherwise to promote the sale, use or other
dealings in these Data Files or Software without prior written
authorization of the copyright holder.

SPDX-License-Identifier: Unicode-3.0
```

## Unicode Character Database

Path: `src/Starling.RegExp/UnicodeCaseData.g.cs` (generated by
`tools/gen-unicode-case-folding.py`)

Source: Unicode 17.0.0 `CaseFolding.txt`, `UnicodeData.txt` and
`SpecialCasing.txt`, <https://www.unicode.org/Public/17.0.0/ucd/>

Copyright © 2025 Unicode®, Inc.

License: Unicode License v3 (`Unicode-3.0`), reproduced under Unicode CLDR
above. The file holds the simple case foldings and the single code point
uppercase mappings that RegExp case-insensitive matching uses.

Path: `src/Starling.Common/Text/UnicodeSegmentationData.g.cs` (generated by
`tools/gen-unicode-segmentation.py`)

Source: Unicode 17.0.0 `auxiliary/GraphemeBreakProperty.txt`,
`auxiliary/WordBreakProperty.txt`, `auxiliary/SentenceBreakProperty.txt`,
`DerivedCoreProperties.txt` and `emoji/emoji-data.txt`,
<https://www.unicode.org/Public/17.0.0/ucd/>

License: Unicode License v3 (`Unicode-3.0`). The file holds the grapheme,
word and sentence break properties, Indic_Conjunct_Break and
Extended_Pictographic, which the text segmentation in `Starling.Common` uses.

Paths: `src/Starling.Common/Text/BidiStrongData.g.cs` and
`src/Starling.Codecs/Blood/bidi_data.blood` (generated by `tools/gen-unicode-bidi.py`).

Source: Unicode 17.0.0 [DerivedBidiClass.txt](https://www.unicode.org/Public/17.0.0/ucd/extracted/DerivedBidiClass.txt)
and [BidiBrackets.txt](https://www.unicode.org/Public/17.0.0/ucd/BidiBrackets.txt)

License: Unicode License v3 (`Unicode-3.0`). These tables supply character
classes and bracket pairs for bidirectional text.

The CSS text spacing table in `src/Starling.Layout/Text/SpacingData.g.cs`
uses [Unicode 17.0.0 character data](https://www.unicode.org/Public/17.0.0/ucd/)
under the same license. `tools/gen-unicode-spacing.py` combines
`Scripts.txt`, `ScriptExtensions.txt`, `EastAsianWidth.txt`,
`extracted/DerivedGeneralCategory.txt` and `VerticalOrientation.txt`.

The text conversion tables in `src/Starling.Dom/TextTransformData.g.cs`
use Unicode 17.0.0 under the same license. `tools/gen-unicode-transforms.py`
reads `UnicodeData.txt`, `SpecialCasing.txt`, `DerivedCoreProperties.txt`,
`PropList.txt`, `Scripts.txt` and `EastAsianWidth.txt` for case, width, kana,
mathematical italic forms and segment breaks.

Path: `src/Starling.Layout/Text/JoiningData.g.cs` (generated by
`tools/gen-unicode-joining.py`)

Source: Unicode 17.0.0 [DerivedJoiningType.txt](https://www.unicode.org/Public/17.0.0/ucd/extracted/DerivedJoiningType.txt)

Copyright © 2025 Unicode®, Inc. License: Unicode License v3 (`Unicode-3.0`).

Path: `src/Starling.Url/IdnaData.g.cs` (generated by `tools/gen-idna.py`)

Source: Unicode 17.0.0 <https://www.unicode.org/Public/17.0.0/idna/IdnaMappingTable.txt>

Copyright © 2025 Unicode®, Inc. License: Unicode License v3 (`Unicode-3.0`).
Starling uses these mappings for nontransitional domain processing.

## Six Labors Stack

Packages:

- `SixLabors.ImageSharp`
- `SixLabors.ImageSharp.Drawing`
- `SixLabors.ImageSharp.Drawing.WebGPU`
- `SixLabors.Fonts`
- `SixLabors.PolygonClipper`

License: Six Labors Split License, Version 1.0, plus any commercial terms that
apply to your use.

ImageSharp.Drawing brings in `SixLabors.Fonts` as a dependency. Starling
uses the native font library for text. Release builds
require a valid Six Labors license key. The repo ships an assembly-scoped
community key in `sixlabors.lic`. It is valid only for the `Starling.Paint` and
`Starling.Package` assemblies.

## wgpu-native

Files: `runtimes/<rid>/native/libwgpu_native.{dylib,so}` and `wgpu_native.dll`,
shipped inside `SixLabors.ImageSharp.Drawing.WebGPU`. The opt-in
`imagesharp-webgpu` paint backend loads them.

Source: TBD. The binary is built from the `gfx-rs` wgpu project.

License: TBD. The package carries no license file for the native binary.

## DirectX Shader Compiler

Files: `runtimes/win-*/native/dxcompiler.dll` and `dxil.dll`, shipped inside
`SixLabors.ImageSharp.Drawing.WebGPU` for Windows.

Source: TBD.

License: TBD. The package carries no license file for these binaries.

## Silk.NET

Packages:

- `Silk.NET.Core`
- `Silk.NET.GLFW`
- `Silk.NET.Maths`
- `Silk.NET.SDL`
- `Silk.NET.Windowing.Common`
- `Silk.NET.Windowing.Glfw`
- `Silk.NET.Windowing.Sdl`

Source: <https://github.com/dotnet/Silk.NET>

License: MIT.

`SixLabors.ImageSharp.Drawing.WebGPU` brings these in at runtime.

## GLFW

Package: `Ultz.Native.GLFW`, which ships `libglfw.3.dylib` and the other
platform builds.

Source: <https://github.com/glfw/glfw>

License: Zlib.

`Silk.NET.Windowing.Glfw` brings it in.

## SDL2

Package: `Ultz.Native.SDL`, which ships `libSDL2-2.0.dylib` and the other
platform builds.

Source: <https://github.com/libsdl-org/SDL>

License: Zlib.

`Silk.NET.Windowing.Sdl` brings it in.

## Wasmtime

Package: `Wasmtime`, which ships `libwasmtime.dylib` and the other platform
builds. `Starling.Bindings` uses it for WebAssembly.

Source: <https://github.com/bytecodealliance/wasmtime-dotnet>

License: Apache-2.0 WITH LLVM-exception.

## OpenTelemetry .NET

Packages: `OpenTelemetry` and its `Api`, `Extensions.Hosting`,
`Exporter.OpenTelemetryProtocol`, `Instrumentation.Http` and
`Instrumentation.Runtime` packages. `Starling.Telemetry` and the headless tool
use them.

Source: <https://github.com/open-telemetry/opentelemetry-dotnet> and
<https://github.com/open-telemetry/opentelemetry-dotnet-contrib>

Copyright The OpenTelemetry Authors.

License: Apache-2.0.

## Model Context Protocol C# SDK

Package: `ModelContextProtocol.Core`. `Starling.Mcp` uses it.

Source: <https://github.com/modelcontextprotocol/csharp-sdk>

© Model Context Protocol a Series of LF Projects, LLC.

License: Apache-2.0.

## Microsoft .NET Packages

Packages: `Microsoft.Extensions.*` (configuration, dependency injection,
logging, AI abstractions and dependency model), `Microsoft.DotNet.PlatformAbstractions`,
`System.CommandLine` and `System.IO.Hashing`.

© Microsoft Corporation. All rights reserved.

License: MIT.

## Geist Fonts

Paths:

- `src/Starling.Paint/Resources/Fonts/`: `Geist-Variable.ttf` and
  `GeistMono-Variable.ttf`, embedded in `Starling.Paint`
- `samples/MauiBrowser/Resources/Fonts/`, also embedded in `samples/AvaloniaBrowser`
- `samples/UnoBrowser/Assets/Fonts/`

Source: <https://github.com/vercel/geist-font>

License: SIL Open Font License 1.1. See `OFL.txt` in each folder.

## Uno Platform

Packages: `Uno.Sdk` and the packages it brings in, such as `Uno.WinUI`. Only
`samples/UnoBrowser` uses them.

Source: <https://github.com/unoplatform/uno>

License: Apache-2.0.

## Android host build tools

[samples/AndroidHost](samples/AndroidHost/) holds the Gradle Wrapper: `gradlew`, `gradlew.bat` and
`gradle/wrapper/gradle-wrapper.jar`. Its build uses the Android Gradle Plugin and the Kotlin Gradle
Plugin. Only that sample uses them.

Sources: <https://github.com/gradle/gradle>, <https://android.googlesource.com/platform/tools/base> and
<https://github.com/JetBrains/kotlin>

License: Apache-2.0.

## Avalonia

Packages: `Avalonia`, `Avalonia.Desktop`, `Avalonia.Themes.Fluent` and the
packages they bring in, such as SkiaSharp and HarfBuzzSharp. Only
`samples/AvaloniaBrowser` uses them.

Source: <https://github.com/AvaloniaUI/Avalonia>

License: MIT.

## Goo

Package: `Goo` and the native libraries it brings in, such as SDL and
HarfBuzz. Only `samples/GooBrowser` uses it.

Source: <https://github.com/obselate/goo>

License: MIT. The package's `THIRD-PARTY-NOTICES.md` lists the licenses of its
native libraries.

The optional [macOS resize patch](samples/GooBrowser/metal-live-resize.patch)
includes the Goo license and changes Metal presentation during live resize.

## Open Sans

Path: `src/Starling.Paint/Resources/Fonts/OpenSans-Regular.ttf`

Source: <https://fonts.google.com/specimen/Open+Sans>

License: Apache-2.0.

## ICU Umm al-Qura Month Lengths

Path: `src/Starling.Js/Intrinsics/Temporal/CalendarSystems.Lunisolar.cs` (the `s_monthLengths` table)

Source: ICU `icu4c/source/i18n/islamcal.cpp` (`UMALQURA_MONTHLENGTH`) at commit
`59af52bb6f96`, <https://github.com/unicode-org/icu/blob/59af52bb6f96/icu4c/source/i18n/islamcal.cpp>.
AH 1597 to 1600 come from the binary strings in that table's last comment line.

The table gives the 29- or 30-day length of each month of AH 1300 to 1600.

Copyright notices in the source file:

```text
© 2016 and later: Unicode, Inc. and others.
License & terms of use: http://www.unicode.org/copyright.html

Copyright (C) 2003-2015, International Business Machines Corporation
and others. All Rights Reserved.
```

License: Unicode License v3 (`Unicode-3.0`), from ICU's `LICENSE` file:

```text
UNICODE LICENSE V3

COPYRIGHT AND PERMISSION NOTICE

Copyright © 1991-2026 Unicode, Inc.

NOTICE TO USER: Carefully read the following legal agreement. BY
DOWNLOADING, INSTALLING, COPYING OR OTHERWISE USING DATA FILES, AND/OR
SOFTWARE, YOU UNEQUIVOCALLY ACCEPT, AND AGREE TO BE BOUND BY, ALL OF THE
TERMS AND CONDITIONS OF THIS AGREEMENT. IF YOU DO NOT AGREE, DO NOT
DOWNLOAD, INSTALL, COPY, DISTRIBUTE OR USE THE DATA FILES OR SOFTWARE.

Permission is hereby granted, free of charge, to any person obtaining a
copy of data files and any associated documentation (the "Data Files") or
software and any associated documentation (the "Software") to deal in the
Data Files or Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, and/or sell
copies of the Data Files or Software, and to permit persons to whom the
Data Files or Software are furnished to do so, provided that either (a)
this copyright and permission notice appear with all copies of the Data
Files or Software, or (b) this copyright and permission notice appear in
associated Documentation.

THE DATA FILES AND SOFTWARE ARE PROVIDED "AS IS", WITHOUT WARRANTY OF ANY
KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT OF
THIRD PARTY RIGHTS.

IN NO EVENT SHALL THE COPYRIGHT HOLDER OR HOLDERS INCLUDED IN THIS NOTICE
BE LIABLE FOR ANY CLAIM, OR ANY SPECIAL INDIRECT OR CONSEQUENTIAL DAMAGES,
OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS,
WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION,
ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THE DATA
FILES OR SOFTWARE.

Except as contained in this notice, the name of a copyright holder shall
not be used in advertising or otherwise to promote the sale, use or other
dealings in these Data Files or Software without prior written
authorization of the copyright holder.

SPDX-License-Identifier: Unicode-3.0
```

## ICU4X East Asian Traditional Calendar Data

Path: `src/Starling.Js/Intrinsics/Temporal/CalendarSystems.Chinese.cs` (the
`s_qing`, `s_china` and `s_korea` tables and the `MeanYear` rule)

Source: ICU4X `components/calendar/src/cal/east_asian_traditional/`
(`qing_data.rs`, `china_data.rs`, `korea_data.rs` and `simple.rs`) at commit
`d8653c20a1d4`, <https://github.com/unicode-org/icu4x/tree/d8653c20a1d41ddb7b3ed49c09b1c5f956a57523/components/calendar/src/cal/east_asian_traditional>.

The tables give the new year, the leap month and the 29- or 30-day month
lengths of the chinese calendar for 1900 to 2102 and the dangi calendar for
1912 to 2102. `MeanYear` follows the mean new moon and mean solar term rule
of `simple.rs` for other years.

License: Unicode License v3 (`Unicode-3.0`), from ICU4X's `LICENSE` file:

```text
UNICODE LICENSE V3

COPYRIGHT AND PERMISSION NOTICE

Copyright © 2020-2024 Unicode, Inc.

NOTICE TO USER: Carefully read the following legal agreement. BY
DOWNLOADING, INSTALLING, COPYING OR OTHERWISE USING DATA FILES, AND/OR
SOFTWARE, YOU UNEQUIVOCALLY ACCEPT, AND AGREE TO BE BOUND BY, ALL OF THE
TERMS AND CONDITIONS OF THIS AGREEMENT. IF YOU DO NOT AGREE, DO NOT
DOWNLOAD, INSTALL, COPY, DISTRIBUTE OR USE THE DATA FILES OR SOFTWARE.

Permission is hereby granted, free of charge, to any person obtaining a
copy of data files and any associated documentation (the "Data Files") or
software and any associated documentation (the "Software") to deal in the
Data Files or Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, and/or sell
copies of the Data Files or Software, and to permit persons to whom the
Data Files or Software are furnished to do so, provided that either (a)
this copyright and permission notice appear with all copies of the Data
Files or Software, or (b) this copyright and permission notice appear in
associated Documentation.

THE DATA FILES AND SOFTWARE ARE PROVIDED "AS IS", WITHOUT WARRANTY OF ANY
KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT OF
THIRD PARTY RIGHTS.

IN NO EVENT SHALL THE COPYRIGHT HOLDER OR HOLDERS INCLUDED IN THIS NOTICE
BE LIABLE FOR ANY CLAIM, OR ANY SPECIAL INDIRECT OR CONSEQUENTIAL DAMAGES,
OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS,
WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION,
ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THE DATA
FILES OR SOFTWARE.

Except as contained in this notice, the name of a copyright holder shall
not be used in advertising or otherwise to promote the sale, use or other
dealings in these Data Files or Software without prior written
authorization of the copyright holder.

SPDX-License-Identifier: Unicode-3.0
```

## W3C Webref Data

Path: `testdata/webref/`

Source: <https://github.com/w3c/webref>

License: MIT. See `testdata/webref/README.md` for the pinned snapshot.

## Web Platform Tests HTML Reflection Data

Path: `tools/Starling.IdlGen/Data/html-enumerated.json`

Source: [WPT HTML reflection tables](https://github.com/web-platform-tests/wpt/tree/2f79718126841d68bf361edc9318123d82013ed7/html/dom),
adapted to the HTML Standard. See [the upstream BSD-3-Clause license](testdata/wpt/LICENSE.md).

## Public Suffix List

Path: `src/Starling.Net/Resources/Psl/effective_tld_names.dat`

Source: <https://publicsuffix.org/>

License: Mozilla Public License 2.0. The file carries its upstream license
notice.

## FusionCache

`Starling.Net` stores HTTP responses with [FusionCache](https://github.com/ZiggyCreatures/FusionCache) 2.10.0.

```text
MIT License

Copyright (c) 2020-2026 Jody Donetti

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Mediana

`Starling.Codecs` uses [Mediana](https://github.com/bvdcode/Mediana) 0.1.93
for Matroska, MP4, VP9, Opus, H.264 and AAC. The software license does not
determine patent licensing requirements for codec distribution.

```text
MIT License

Copyright (c) 2026 Vadim Belov

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## NLayer

`Starling.Codecs` decodes MPEG audio with [NLayer](https://github.com/naudio/NLayer) 3.0.1, a NuGet package
dependency of `Starling.Engine`. NLayer uses the MIT license.

```text
MIT License

Copyright (c) 2018 Mark Heath, Andrew Ward & Contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```
