#!/usr/bin/env python3
# SPDX-License-Identifier: Apache-2.0
# Usage: python3 tools/check-native-library.py <library-folder>
#
# Checks the Starling.Native library as a C host gets it from a release archive.
# <library-folder> is the unpacked archive. The script loads the library from
# that folder with ctypes, so the host process and the working directory are in
# other folders. It loads a page whose title a script sets, then paints a frame.
import ctypes
import pathlib
import sys
import tempfile

WIDTH, HEIGHT = 320, 240
NOTICES = ('LICENSE', 'NOTICE', 'THIRD_PARTY_NOTICES.md')

# The module is the 8-byte WebAssembly header. Compiling it makes the engine load
# libwasmtime, which must come from the library's folder.
PAGE = """<!doctype html><title>static</title><script>
try {
  new WebAssembly.Instance(new WebAssembly.Module(new Uint8Array([0, 97, 115, 109, 1, 0, 0, 0])));
  document.title = 'scripted ' + 6 * 7;
} catch (error) {
  document.title = String(error);
}
</script>"""


def library_name():
    if sys.platform == 'win32':
        return 'Starling.Native.dll'
    return 'libStarling.Native.dylib' if sys.platform == 'darwin' else 'libStarling.Native.so'


def main(folder):
    missing = [name for name in (library_name(), 'starling.h', *NOTICES) if not (folder / name).is_file()]
    if missing:
        sys.exit(f'{folder} lacks {", ".join(missing)}.')

    starling = ctypes.CDLL(str(folder / library_name()))
    starling.starling_last_error.restype = ctypes.c_char_p
    starling.starling_session_create.restype = ctypes.c_void_p
    starling.starling_session_destroy.argtypes = [ctypes.c_void_p]
    starling.starling_navigate.argtypes = [ctypes.c_void_p, ctypes.c_char_p]
    starling.starling_title.argtypes = [
        ctypes.c_void_p, ctypes.c_char_p, ctypes.c_size_t, ctypes.POINTER(ctypes.c_size_t)]
    starling.starling_render.argtypes = [
        ctypes.c_void_p, ctypes.c_char_p, ctypes.c_size_t,
        ctypes.POINTER(ctypes.c_int32), ctypes.POINTER(ctypes.c_int32)]

    def require(succeeded, call):
        if not succeeded:
            error = starling.starling_last_error()
            sys.exit(f'{call} failed: {error.decode() if error else "no error text"}')

    session = starling.starling_session_create(WIDTH, HEIGHT)
    require(session, 'starling_session_create')

    with tempfile.TemporaryDirectory() as work:
        page = pathlib.Path(work, 'page.html')
        page.write_text(PAGE)
        require(starling.starling_navigate(session, page.as_uri().encode()) == 0, 'starling_navigate')

    title = ctypes.create_string_buffer(1024)
    length = ctypes.c_size_t()
    require(starling.starling_title(session, title, len(title), ctypes.byref(length)) == 0, 'starling_title')
    if title.value != b'scripted 42':
        sys.exit(f'The page script did not run: the title is {title.value!r}.')

    frame = ctypes.create_string_buffer(WIDTH * HEIGHT * 4)
    width, height = ctypes.c_int32(), ctypes.c_int32()
    require(
        starling.starling_render(session, frame, len(frame), ctypes.byref(width), ctypes.byref(height)) == 0,
        'starling_render')
    if (width.value, height.value) != (WIDTH, HEIGHT):
        sys.exit(f'The frame is {width.value}x{height.value}, not {WIDTH}x{HEIGHT}.')

    starling.starling_session_destroy(session)
    print('Starling.Native library check passed.')


if __name__ == '__main__':
    if len(sys.argv) != 2:
        sys.exit('Usage: python3 tools/check-native-library.py <library-folder>')
    main(pathlib.Path(sys.argv[1]).resolve())
