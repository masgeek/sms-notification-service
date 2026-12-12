#!/usr/bin/env bash
# Writes the (unsigned, schema-1 shaped) latest.json for one release location.
# Usage: build-manifest.sh <version> <url-prefix> <artifacts-dir> <out-file>
#   url-prefix: where this version's files are published, without a trailing slash
#               (GitHub: .../releases/download/<tag>, S3: <public-base>/<version>)
# finalize-manifest.sh then adds schema 2 fields and the signature.
set -euo pipefail

VERSION="${1:?version}"
PREFIX="${2:?url prefix}"
DIR="${3:?artifacts dir}"
OUT="${4:?output file}"

find_one() {
  local file
  file=$(find "$DIR" -maxdepth 1 -name "$1" -print -quit)
  if [ -z "$file" ]; then
    echo "Expected artifact $1 was not found in $DIR" >&2
    exit 1
  fi
  echo "$file"
}

artifact_json() {
  jq -n \
    --arg url "${PREFIX}/$(basename "$1")" \
    --arg sha256 "$(sha256sum "$1" | cut -d' ' -f1)" \
    --argjson size "$(stat -c%s "$1")" \
    '{ url: $url, sha256: $sha256, size: $size }'
}

SELF=$(artifact_json "$(find_one "FeeSyncer-Setup-${VERSION}.exe")")
FRAMEWORK=$(artifact_json "$(find_one "FeeSyncer-Framework-Setup-${VERSION}.exe")")
PAYLOAD_SELF=$(artifact_json "$(find_one "FeeSyncer-Payload-${VERSION}.zip")")
PAYLOAD_FRAMEWORK=$(artifact_json "$(find_one "FeeSyncer-Framework-Payload-${VERSION}.zip")")
UPDATER=$(artifact_json "$(find_one "FeeSyncer-Updater-Setup-${VERSION}.exe")")

jq -n \
  --arg version "$VERSION" \
  --arg publishedAt "$(date -u +%Y-%m-%dT%H:%M:%SZ)" \
  --argjson self "$SELF" \
  --argjson framework "$FRAMEWORK" \
  --argjson payloadSelf "$PAYLOAD_SELF" \
  --argjson payloadFramework "$PAYLOAD_FRAMEWORK" \
  --argjson updater "$UPDATER" \
  '{
    version: $version,
    publishedAt: $publishedAt,
    installers: { selfContained: $self, framework: $framework },
    payloads: { selfContained: $payloadSelf, framework: $payloadFramework },
    updater: ($updater + { version: $version })
  }' > "$OUT"
