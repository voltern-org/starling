# Display a web page in Dear ImGui

Enter a web address in the window to open a page. You can also supply the address when you start the app.

## Build on macOS arm64

The C++ example in `main.cpp` calls Starling through the C interface in [starling.h](../../src/Starling.Native/starling.h).

Run these from the repository root. CMake downloads Dear ImGui and GLFW.

```bash
dotnet publish src/Starling.Native -c Release -r osx-arm64 -o samples/ImGuiHost/bin
```

```bash
cmake -S samples/ImGuiHost -B samples/ImGuiHost/build -DCMAKE_BUILD_TYPE=Release
```

```bash
cmake --build samples/ImGuiHost/build
```

To use a library in another folder, add `-DSTARLING_LIB_DIR=<folder>` to the first `cmake` command. That folder must hold `libStarling.Native.dylib` and `libwasmtime.dylib`.

## Run

```bash
samples/ImGuiHost/build/imguihost https://example.com/
```

The URL is optional. Without one the window opens empty with the address bar focused.

The fonts load from `samples/MauiBrowser/Resources/Fonts`. To use another folder, add `-DSTARLING_FONT_DIR=<folder>` to the first `cmake` command.
