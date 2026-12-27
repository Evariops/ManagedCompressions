# Sourced by build.sh and testdata.sh: a zstd release, 1.6.0 unless ZSTD_VERSION names another one
# this script knows the SHA-256 of, downloaded once into tools/native-ref/out/ and checked against
# it, or ZSTD_SRC=<dir> for an extracted tree. Sets `out` and `src`.

out="$here/out"
mkdir -p "$out"

# 1.6.0, the release the compressor reproduces byte for byte and the decoders' oracle; 1.5.7, the
# release before it, to compare with. The SHA-256s are those the releases publish beside their
# tarballs.
zstd_version="${ZSTD_VERSION:-1.6.0}"
case "$zstd_version" in
  1.5.7) zstd_sha256=eb33e51f49a15e023950cd7825ca74a4a2b43db8354825ac24fc1b7ee09e6fa3 ;;
  1.6.0) zstd_sha256=2ba599ae2a257976278e7e71e998433a387bfd18aa7b78678229fd5d84f5e9b8 ;;
  *) echo "zstd $zstd_version: no SHA-256 known" >&2; exit 1 ;;
esac

# The SHA-256 of a file: sha256sum where it exists (Linux), shasum elsewhere (macOS).
sha256_of() {
  if command -v sha256sum > /dev/null; then
    sha256sum "$1" | cut -d' ' -f1
  else
    shasum -a 256 "$1" | cut -d' ' -f1
  fi
}

if [[ -n "${ZSTD_SRC:-}" ]]; then
  src="$ZSTD_SRC"
else
  src="$out/zstd-$zstd_version"
  if [[ ! -d "$src" ]]; then
    tarball="$out/zstd-$zstd_version.tar.gz"
    if [[ ! -f "$tarball" ]]; then
      curl -fsSL --retry 5 --retry-all-errors -o "$tarball" "https://github.com/facebook/zstd/releases/download/v$zstd_version/zstd-$zstd_version.tar.gz"
    fi
    if [[ "$(sha256_of "$tarball")" != "$zstd_sha256" ]]; then
      echo "$tarball does not have the SHA-256 of zstd $zstd_version" >&2
      exit 1
    fi
    # Without the tests of its command line, which nothing here runs: they hold two symbolic links to a
    # file that comes after them, which Git Bash's tar cannot make.
    tar -xzf "$tarball" --exclude='*/tests/cli-tests' -C "$out"
  fi
fi
