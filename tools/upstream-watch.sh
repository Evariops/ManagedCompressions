#!/usr/bin/env bash
# The commits of an upstream release that touch what this library ports, the ones whose message speaks
# of a security concern listed first: what to read before deciding whether a fix upstream is a fix
# here too. zstd's commit 0c9d2975 (a decoder reaching past its window, fixed in 1.6.0) was found so.
#
#   tools/upstream-watch.sh zstd   v1.6.0 v1.6.1
#   tools/upstream-watch.sh brotli v1.1.0 v1.2.0
#   tools/upstream-watch.sh lz4    v1.11.1 dev
#   tools/upstream-watch.sh xz     v5.8.4 master
#   tools/upstream-watch.sh zlib-ng 2.2.5 develop
#
# Needs git; reads the upstream repository's history without its files (a blobless clone).
set -euo pipefail

if [[ $# -lt 2 ]]; then
  echo "usage: $0 zstd|brotli|lz4|xz|zlib-ng <from-tag> [<to-ref>]" >&2
  exit 2
fi

case "$1" in
  zstd) url=https://github.com/facebook/zstd.git; paths=(lib/decompress lib/compress lib/common doc/zstd_compression_format.md) ;;
  brotli) url=https://github.com/google/brotli.git; paths=(c/dec c/enc c/common) ;;
  lz4) url=https://github.com/lz4/lz4.git; paths=(lib) ;;
  xz) url=https://github.com/tukaani-project/xz.git; paths=(src/liblzma doc/xz-file-format.txt doc/lzma-file-format.txt) ;;
  # zlib-ng keeps its sources at the root; the patterns match deflate's and inflate's files there.
  zlib-ng) url=https://github.com/zlib-ng/zlib-ng.git; paths=('deflate*' 'inflate*' 'inffast*' 'inftrees*' 'trees*' match_tpl.h 'insert_string*' arch/generic) ;;
  *) echo "unknown library: $1" >&2; exit 2 ;;
esac

from="$2"
to="${3:-HEAD}"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
git clone -q --filter=blob:none --no-checkout "$url" "$work/repo"
cd "$work/repo"

keywords='leak|uninit|stale|bound|overflow|underflow|overrun|overread|out[- ]of[- ]bounds|oob|reject|validat|corrupt|malformed|fuzz|cve|security|sanitiz|use[- ]after|double[- ]free|window|offset|dictionar'
echo "== $1 $from..$to: commits whose message speaks of a security concern"
git log --oneline -i -E --grep="$keywords" "$from..$to" -- "${paths[@]}"
echo
echo "== every commit touching ${paths[*]}"
git log --oneline "$from..$to" -- "${paths[@]}"
