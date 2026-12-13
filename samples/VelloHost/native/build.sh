#!/bin/sh
set -eu
out=${1:?usage: build.sh OUTPUT_DIRECTORY}
src=$(dirname "$0")
mkdir -p "$out"
glslangValidator -V --vn vertexShader "$src/cube.vert" -o "$out/cube_vert.h"
glslangValidator -V --vn fragmentShader "$src/sample.frag" -o "$out/sample_frag.h"
${CXX:-c++} -std=c++17 -O2 -Wall -Wextra -fPIC -shared -I"$out" "$src/host.cpp" -lvulkan -lX11 -o "$out/libcubehost.so"
