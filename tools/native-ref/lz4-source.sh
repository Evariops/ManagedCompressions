# Sourced by build-lz4.sh and lz4-testdata.sh: lz4's sources, downloaded once into tools/native-ref/out/
# and checked against their SHA-256, or LZ4_SRC=<dir> for an extracted tree. Sets `out`, `lz4_version`
# and `lz4_src`. lz4 publishes no release tarball of its own: this is GitHub's archive of the tag.

out="$here/out"
mkdir -p "$out"

lz4_version=1.11.1
lz4_sha256=683fed08a844ad012196381e40badf80c0bbe4962959761416d41c9e67d77ec7

# The SHA-256 of a file: sha256sum where it exists (Linux), shasum elsewhere (macOS).
sha256_of() {
  if command -v sha256sum > /dev/null; then
    sha256sum "$1" | cut -d' ' -f1
  else
    shasum -a 256 "$1" | cut -d' ' -f1
  fi
}

if [[ -n "${LZ4_SRC:-}" ]]; then
  lz4_src="$LZ4_SRC"
else
  lz4_src="$out/lz4-$lz4_version"
  if [[ ! -d "$lz4_src" ]]; then
    tarball="$out/lz4-$lz4_version.tar.gz"
    if [[ ! -f "$tarball" ]]; then
      curl -fsSL -o "$tarball" "https://github.com/lz4/lz4/archive/refs/tags/v$lz4_version.tar.gz"
    fi
    if [[ "$(sha256_of "$tarball")" != "$lz4_sha256" ]]; then
      echo "$tarball does not have the SHA-256 of lz4 $lz4_version" >&2
      exit 1
    fi
    tar -xzf "$tarball" -C "$out"
  fi
fi
