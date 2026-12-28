# Sourced by build-xz.sh and xz-testdata.sh: xz-utils' sources, downloaded once into
# tools/native-ref/out/ and checked against their SHA-256, or XZ_SRC=<dir> for an extracted tree. Sets
# `out`, `xz_version` and `xz_src`. This is GitHub's archive of the release tag, which holds the
# sources and the CMake build alone: not the release tarball's generated autotools files.

out="$here/out"
mkdir -p "$out"

xz_version=5.8.5
xz_sha256=bb8cd43164df8cc54ed3359a66a78e8805a1fed0d40c7bac04ba89fac837c4f1

# The SHA-256 of a file: sha256sum where it exists (Linux), shasum elsewhere (macOS).
sha256_of() {
  if command -v sha256sum > /dev/null; then
    sha256sum "$1" | cut -d' ' -f1
  else
    shasum -a 256 "$1" | cut -d' ' -f1
  fi
}

if [[ -n "${XZ_SRC:-}" ]]; then
  xz_src="$XZ_SRC"
else
  xz_src="$out/xz-$xz_version"
  if [[ ! -d "$xz_src" ]]; then
    tarball="$out/xz-$xz_version.tar.gz"
    if [[ ! -f "$tarball" ]]; then
      curl -fsSL --retry 5 --retry-all-errors -o "$tarball" "https://github.com/tukaani-project/xz/archive/refs/tags/v$xz_version.tar.gz"
    fi
    if [[ "$(sha256_of "$tarball")" != "$xz_sha256" ]]; then
      echo "$tarball does not have the SHA-256 of xz-utils $xz_version" >&2
      exit 1
    fi
    tar -xzf "$tarball" -C "$out"
  fi
fi
