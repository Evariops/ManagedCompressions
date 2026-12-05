#!/usr/bin/env bash
# Builds zlib-ng from its sources (zlib-ng-source.sh) into tools/native-ref/out/libz-ng_ref.<ext>: the
# reference the zlib benchmarks measure beside the zlib-ng .NET ships. A shared library with zlib-ng's
# native API (zng_*), built by its own CMake build as distributions build it: optimized, with every
# instruction set its CMake knows compiled in and picked at run time (AVX2, AVX-512, VPCLMULQDQ on
# x64; NEON, CRC32 on arm64).
#
# Windows builds it with MSVC from a Developer Command Prompt, after this script has downloaded the
# sources (ZLIBNG_DOWNLOAD_ONLY=1), from a path without non-ASCII characters (MSVC's linker fails on them):
#   cmake -S zlib-ng-2.3.3 -B build -G "NMake Makefiles" -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=ON
#         -DZLIB_COMPAT=OFF -DBUILD_TESTING=OFF
#   cmake --build build --target zlib-ng, then build\zlib-ng2.dll copied to tools\native-ref\out\libz-ng_ref.dll
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/zlib-ng-source.sh"
if [[ -n "${ZLIBNG_DOWNLOAD_ONLY:-}" ]]; then
  echo "sources: $zlibng_src"
  exit 0
fi

build="$out/zlib-ng-build"
cmake -S "$zlibng_src" -B "$build" -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=ON -DZLIB_COMPAT=OFF \
  -DBUILD_TESTING=OFF > /dev/null
cmake --build "$build" --target zlib-ng -j "$(getconf _NPROCESSORS_ONLN 2> /dev/null || echo 4)" > /dev/null

case "$(uname -s)" in
  Darwin) built="$build/libz-ng.dylib"; ext=dylib ;;
  MINGW* | MSYS* | CYGWIN*) built="$build/zlib-ng2.dll"; ext=dll ;;
  *) built="$build/libz-ng.so"; ext=so ;;
esac

cp -L "$built" "$out/libz-ng_ref.$ext"
echo "built: $out/libz-ng_ref.$ext"
