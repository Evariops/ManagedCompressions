# Sourced by build-zlib-ng.sh: zlib-ng's sources, downloaded once into tools/native-ref/out/ and checked
# against their SHA-256, or ZLIBNG_SRC=<dir> for an extracted tree. Sets `out`, `zlibng_version` and
# `zlibng_src`. ZLIBNG_VERSION picks the release: 2.3.3 by default, the latest, which the benchmarks
# measure; 2.2.5 is the one .NET 10 and .NET 11 ship, the tests' oracle, which needs no build.

out="$here/out"
mkdir -p "$out"

zlibng_version="${ZLIBNG_VERSION:-2.3.3}"
case "$zlibng_version" in
  2.3.3) zlibng_sha256=f9c65aa9c852eb8255b636fd9f07ce1c406f061ec19a2e7d508b318ca0c907d1 ;;
  2.2.5) zlibng_sha256=5b3b022489f3ced82384f06db1e13ba148cbce38c7941e424d6cb414416acd18 ;;
  *) echo "no SHA-256 known for zlib-ng $zlibng_version" >&2; exit 1 ;;
esac

# The SHA-256 of a file: sha256sum where it exists (Linux), shasum elsewhere (macOS).
sha256_of() {
  if command -v sha256sum > /dev/null; then
    sha256sum "$1" | cut -d' ' -f1
  else
    shasum -a 256 "$1" | cut -d' ' -f1
  fi
}

if [[ -n "${ZLIBNG_SRC:-}" ]]; then
  zlibng_src="$ZLIBNG_SRC"
else
  zlibng_src="$out/zlib-ng-$zlibng_version"
  if [[ ! -d "$zlibng_src" ]]; then
    tarball="$out/zlib-ng-$zlibng_version.tar.gz"
    if [[ ! -f "$tarball" ]]; then
      curl -fsSL -o "$tarball" "https://github.com/zlib-ng/zlib-ng/archive/refs/tags/$zlibng_version.tar.gz"
    fi
    if [[ "$(sha256_of "$tarball")" != "$zlibng_sha256" ]]; then
      echo "$tarball does not have the SHA-256 of zlib-ng $zlibng_version" >&2
      exit 1
    fi
    tar -xzf "$tarball" -C "$out"
  fi
fi
