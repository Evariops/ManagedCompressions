#!/usr/bin/env bash
# Builds lz4 from its sources (lz4-source.sh) into tools/native-ref/out/liblz4_ref.<ext>: the oracle of
# the LZ4 tests and fuzzing, with lz4frame and the functions lz4 keeps for static linking (the
# streaming compressors, the dictionaries), which a packaged binding does not export. lz4frame is
# built without its threads: it then compresses its jobs on the calling thread, into the same bytes.
#
# Windows, with no GNU-style compiler, builds it with MSVC from a Developer Command Prompt, in
# tools/native-ref/out after this script has downloaded the sources (LZ4_DOWNLOAD_ONLY=1):
#   cl /O2 /LD /DLZ4_DLL_EXPORT=1 /DLZ4_PUBLISH_STATIC_FUNCTIONS /DLZ4F_PUBLISH_STATIC_FUNCTIONS
#      lz4-<version>\lib\lz4.c lz4-<version>\lib\lz4hc.c lz4-<version>\lib\lz4frame.c
#      lz4-<version>\lib\xxhash.c /Feliblz4_ref.dll
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lz4-source.sh"
if [[ -n "${LZ4_DOWNLOAD_ONLY:-}" ]]; then
  echo "sources: $lz4_src"
  exit 0
fi

cc="${CC:-cc}"
echo "compiler: $($cc --version | head -1)"

pic=()
case "$(uname -s)" in
  Darwin) shared=(-dynamiclib); ext=dylib ;;
  MINGW* | MSYS* | CYGWIN*) shared=(-shared); ext=dll ;;
  *) shared=(-shared); ext=so; pic=(-fPIC) ;;
esac

lib="$lz4_src/lib"
$cc -O2 ${pic[@]+"${pic[@]}"} "${shared[@]}" -DLZ4_PUBLISH_STATIC_FUNCTIONS -DLZ4F_PUBLISH_STATIC_FUNCTIONS \
  "$lib/lz4.c" "$lib/lz4hc.c" "$lib/lz4frame.c" "$lib/xxhash.c" -o "$out/liblz4_ref.$ext"
echo "built: $out/liblz4_ref.$ext"
