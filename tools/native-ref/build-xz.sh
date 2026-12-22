#!/usr/bin/env bash
# Builds liblzma from xz-utils' sources (xz-source.sh) into tools/native-ref/out/liblzma_ref.<ext>: the
# oracle of the XZ tests and fuzzing, a shared library with liblzma's whole API, built by xz-utils' own
# CMake build, threads included (lzma_stream_encoder_mt). The encoder computes in integers only: its
# bytes depend neither on the compiler nor on the processor.
#
# Windows builds it with MSVC from a Developer Command Prompt, after this script has downloaded the
# sources (XZ_DOWNLOAD_ONLY=1), from a path without non-ASCII characters (MSVC's linker fails on them):
#   cmake -S xz-5.8.5 -B build -G "NMake Makefiles" -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=ON
#         -DXZ_NLS=OFF -DXZ_DOC=OFF
#   nmake -C build liblzma, then build\liblzma.dll copied to tools\native-ref\out\liblzma_ref.dll
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/xz-source.sh"
if [[ -n "${XZ_DOWNLOAD_ONLY:-}" ]]; then
  echo "sources: $xz_src"
  exit 0
fi

# A version of its own: CMake refuses a build directory made from other sources.
build="$out/xz-build-$xz_version"
cmake -S "$xz_src" -B "$build" -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=ON \
  -DXZ_NLS=OFF -DXZ_DOC=OFF -DXZ_TOOL_XZ=OFF -DXZ_TOOL_XZDEC=OFF -DXZ_TOOL_LZMADEC=OFF \
  -DXZ_TOOL_LZMAINFO=OFF -DXZ_TOOL_SCRIPTS=OFF > /dev/null
cmake --build "$build" --target liblzma -j "$(getconf _NPROCESSORS_ONLN 2> /dev/null || echo 4)" > /dev/null

case "$(uname -s)" in
  Darwin) built="$build/liblzma.dylib"; ext=dylib ;;
  MINGW* | MSYS* | CYGWIN*) built="$build/liblzma.dll"; ext=dll ;;
  *) built="$build/liblzma.so"; ext=so ;;
esac

cp -L "$built" "$out/liblzma_ref.$ext"
echo "built: $out/liblzma_ref.$ext"
