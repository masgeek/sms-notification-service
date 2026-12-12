#!/usr/bin/env bash
# Exit 0 when files that ship in a release changed between <base> and HEAD, 1 when only
# docs/tests/workflows/other non-shipped files changed. Prints the matching files.
# Usage: code-changed.sh <base-ref>   (a two-dot diff; pass "origin/main...HEAD"-style by giving the base "$(git merge-base origin/main HEAD)")
# Keep PATTERN in one place: release.yml and release-pr.yml both call this script.
set -euo pipefail

BASE="${1:?usage: code-changed.sh <base-ref>}"
PATTERN='^(src/|installer/|publish\.ps1$|publish-framework\.ps1$|FeeSyncer\.slnx$|Directory\.Build\.targets$|Directory\.Packages\.props$|global\.json$|nuget\.config$)'

MATCHED=$(git diff --name-only "$BASE" HEAD | grep -E "$PATTERN" || true)
if [ -n "$MATCHED" ]; then
  echo "$MATCHED" | head -50
  exit 0
fi
exit 1
