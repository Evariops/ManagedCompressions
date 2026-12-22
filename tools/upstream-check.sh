#!/usr/bin/env bash
# The releases of zstd, brotli, lz4 and xz newer than the versions the tests compare against
# (tools/native-ref): the newest on the reference's own line (1.6.x for 1.6.0), where fixes land, and
# the newest of all. A port to the byte has the bugs of what it ports: v0.5.0 went out eleven days
# after xz 5.8.5, with the LZMA2 encoder bug 5.8.5 had fixed.
#
#   tools/upstream-check.sh                 one line per newer release: library, reference, release
#   tools/upstream-check.sh --open-issues   and an issue for each that has none, open or closed
#
# Closing an issue is how a release is set aside: it is not opened again. Needs git; --open-issues
# needs gh, signed in, in a clone of the repository. .github/workflows/upstream.yml runs it.
set -euo pipefail

issues=false
case "${1:-}" in
  '') ;;
  --open-issues) issues=true ;;
  *) echo "usage: $0 [--open-issues]" >&2; exit 2 ;;
esac

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

if $issues; then
  titles="$(gh issue list --state all --limit 1000 --json title --jq '.[].title')"
fi

for library in zstd brotli lz4 xz; do
  case "$library" in
    zstd) url=https://github.com/facebook/zstd.git ;;
    brotli) url=https://github.com/google/brotli.git ;;
    lz4) url=https://github.com/lz4/lz4.git ;;
    xz) url=https://github.com/tukaani-project/xz.git ;;
  esac

  reference="$(sed -nE "s/^${library}_version=[^0-9]*([0-9]+\.[0-9]+\.[0-9]+).*/\1/p" "$here/native-ref/$library-source.sh")"
  if [[ -z "$reference" ]]; then
    echo "no ${library}_version in tools/native-ref/$library-source.sh" >&2
    exit 1
  fi

  # Releases alone: v1.2.3, not v1.2.3-rc1 nor v5.9.1alpha.
  releases="$(git ls-remote --tags --refs "$url" | sed -nE 's|.*refs/tags/v([0-9]+\.[0-9]+\.[0-9]+)$|\1|p' | sort -V)"
  if ! grep -qxF "$reference" <<< "$releases"; then
    echo "$url has no release $reference" >&2
    exit 1
  fi

  on_line="$(awk -v line="${reference%.*}." 'index($0, line) == 1' <<< "$releases" | tail -n 1)"
  newest="$(tail -n 1 <<< "$releases")"
  for release in $(printf '%s\n' "$on_line" "$newest" | sort -uV); do
    if [[ "$release" == "$reference" ]]; then
      continue
    fi

    echo "$library $reference $release"
    title="Upstream: $library $release is out, the reference is $reference"
    if ! $issues || grep -qF "Upstream: $library $release is out" <<< "$titles"; then
      continue
    fi

    # Commit messages are others' text: in a code block, where a name notifies nobody and a number links
    # nowhere, and which none of them can close.
    commits="$("$here/upstream-watch.sh" "$library" "v$reference" "v$release" | sed 's/~~~~/~ ~ ~/g')"
    gh issue create --title "$title" --body "\`tools/upstream-watch.sh $library v$reference v$release\` lists the commits that touch what this repository ports:

~~~~text
${commits:0:50000}
~~~~

To do: decide for each fix whether it is a fix here too, then move the reference (\`tools/native-ref/$library-source.sh\`) and run the tests, or close this issue to set the release aside."
  done
done
