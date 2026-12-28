#!/usr/bin/env bash
# Whether a release may rely on the last run of a workflow too long for its own: the nightly fuzzing,
# the large tests. That run, on main, must be green, and must have run the code released: the same
# commit, or one with nothing different under the paths named but Markdown files, which no run reads.
#
#   tools/release-gate.sh fuzz.yml schedule 48 src fuzz
#   tools/release-gate.sh large-tests.yml any any src
#
# The workflow, the event that starts the runs that count (any for all of them), the most hours since the
# run started (any for no limit), then the paths. The release is GITHUB_REF_NAME, at GITHUB_SHA. ACCEPTED,
# when it is that release's tag, lets it through all the same: the failure is then a warning. Needs gh,
# signed in, and the whole history of the repository. .github/workflows/ci.yml runs it.
set -euo pipefail

if [[ $# -lt 4 ]]; then
  echo "usage: $0 <workflow> <event>|any <hours>|any <path>..." >&2
  exit 2
fi

workflow="$1"
event="$2"
hours="$3"
paths=("${@:4}")

events=()
if [[ "$event" != any ]]; then
  events=(--event "$event")
fi

run="$(gh run list --workflow "$workflow" ${events[@]+"${events[@]}"} --branch main --status completed --limit 1 \
  --json conclusion,headSha,createdAt,url --jq '.[0] // empty | "\(.conclusion) \(.headSha) \(.createdAt) \(.url)"')"

problems=()
if [[ -z "$run" ]]; then
  url="$workflow"
  problems+=("$workflow has no completed run on main")
else
  read -r conclusion commit created url <<< "$run"
  echo "the last run of $workflow: $conclusion, on $commit, started $created, $url"
  if [[ "$conclusion" != success ]]; then
    problems+=("it is not green: $conclusion")
  fi

  if [[ "$hours" != any ]]; then
    age=$(( ($(date -u +%s) - $(date -u -d "$created" +%s)) / 3600 ))
    if (( age >= hours )); then
      problems+=("it is $age hours old, for $hours at most")
    fi
  fi

  if [[ "$commit" != "$GITHUB_SHA" ]]; then
    if ! git cat-file -e "$commit^{commit}" 2> /dev/null; then
      problems+=("it ran $commit, which is not in the repository's history")
    elif ! git diff --quiet "$commit" "$GITHUB_SHA" -- "${paths[@]}" ':(exclude)*.md'; then
      problems+=("it ran $commit, and the release has other files under ${paths[*]}")
    fi
  fi
fi

if [[ ${#problems[@]} -eq 0 ]]; then
  exit 0
fi

level=error
if [[ "${ACCEPTED:-}" == "$GITHUB_REF_NAME" ]]; then
  level=warning
fi

for problem in "${problems[@]}"; do
  echo "::$level::the last run of $workflow, $url: $problem"
done

if [[ "$level" == error ]]; then
  exit 1
fi

echo "released all the same, as the repository variable says"
