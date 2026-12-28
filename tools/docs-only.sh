#!/usr/bin/env bash
# Whether a change touches the documentation alone: prints true when every file that differs between two
# commits is a Markdown file, added or modified, and false otherwise.
#
#   tools/docs-only.sh <base> <head>
#
# No build and no test reads a Markdown file. One deleted or renamed counts as code all the same: packing
# needs each package's README. Two commits without a difference print false. .github/workflows/ci.yml runs it.
set -euo pipefail

if [[ $# -ne 2 ]]; then
  echo "usage: $0 <base> <head>" >&2
  exit 2
fi

changes="$(git diff --no-renames --name-status "$1" "$2" --)"

if [[ -n "$changes" ]] && ! grep -qvE $'^[AM]\t.*\\.md$' <<< "$changes"; then
  echo true
else
  echo false
fi
