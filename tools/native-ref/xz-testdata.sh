#!/usr/bin/env bash
# Writes xz-utils' test files into tests/ManagedCompressions.Xz.Tests/testdata/: tests/files of the
# release tag (xz-source.sh), good, bad and unsupported .xz, .lzma and .lz files, with the README that
# describes each. The repository does not keep them; they remain under xz-utils' 0BSD license.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/xz-source.sh"
target="$here/../../tests/ManagedCompressions.Xz.Tests/testdata"

if [[ -f "$target/.version" && "$(cat "$target/.version")" == "$xz_version" ]]; then
  echo "xz test data already at $xz_version"
  exit 0
fi

rm -rf "$target"
mkdir -p "$target"
cp "$xz_src"/tests/files/* "$target/"
echo "$xz_version" > "$target/.version"
echo "xz test data: $(ls "$target" | wc -l) files"
