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

# Optional file-level deltas against earlier releases: FeeSyncer[-Framework]-Delta-<from>-to-<version>.zip
delta_array() {
  local prefix="$1" items="[]" file from
  for file in "$DIR"/"${prefix}"-*-to-"${VERSION}".zip; do
    [ -f "$file" ] || continue
    from=$(basename "$file" .zip)
    from=${from#"${prefix}-"}
    from=${from%"-to-${VERSION}"}
    items=$(jq -n --argjson items "$items" --argjson artifact "$(artifact_json "$file")" --arg from "$from" \
      '$items + [($artifact + { from: $from })]')
  done
  echo "$items"
}

SELF=$(artifact_json "$(find_one "FeeSyncer-Setup-${VERSION}.exe")")
FRAMEWORK=$(artifact_json "$(find_one "FeeSyncer-Framework-Setup-${VERSION}.exe")")
PAYLOAD_SELF=$(artifact_json "$(find_one "FeeSyncer-Payload-${VERSION}.zip")")
PAYLOAD_FRAMEWORK=$(artifact_json "$(find_one "FeeSyncer-Framework-Payload-${VERSION}.zip")")
UPDATER=$(artifact_json "$(find_one "FeeSyncer-Updater-Setup-${VERSION}.exe")")
# Optional Tray-only payloads (the Tray updates on its own track, without a service restart).
tray_artifact() {
  local file
  file=$(find "$DIR" -maxdepth 1 -name "$1" -print -quit)
  if [ -n "$file" ]; then artifact_json "$file"; else echo null; fi
}
TRAY_SELF=$(tray_artifact "FeeSyncer-Tray-Payload-${VERSION}.zip")
TRAY_FRAMEWORK=$(tray_artifact "FeeSyncer-Framework-Tray-Payload-${VERSION}.zip")
DELTAS_SELF=$(delta_array "FeeSyncer-Delta")
DELTAS_FRAMEWORK=$(delta_array "FeeSyncer-Framework-Delta")

# Short plain-text release notes shown in the Tray while an update is pending (the Updater also caps them).
NOTES="${RELEASE_NOTES:-}"
NOTES="${NOTES:0:4000}"

jq -n \
  --arg version "$VERSION" \
  --arg publishedAt "$(date -u +%Y-%m-%dT%H:%M:%SZ)" \
  --argjson self "$SELF" \
  --argjson framework "$FRAMEWORK" \
  --argjson payloadSelf "$PAYLOAD_SELF" \
  --argjson payloadFramework "$PAYLOAD_FRAMEWORK" \
  --argjson updater "$UPDATER" \
  --argjson traySelf "$TRAY_SELF" \
  --argjson trayFramework "$TRAY_FRAMEWORK" \
  --argjson deltasSelf "$DELTAS_SELF" \
  --argjson deltasFramework "$DELTAS_FRAMEWORK" \
  --arg notes "$NOTES" \
  '{
    version: $version,
    publishedAt: $publishedAt,
    installers: { selfContained: $self, framework: $framework },
    payloads: { selfContained: $payloadSelf, framework: $payloadFramework },
    updater: ($updater + { version: $version })
  }
  + (if $traySelf != null or $trayFramework != null
     then { trayPayloads: ((if $traySelf != null then { selfContained: ($traySelf + { version: $version }) } else {} end)
                           + (if $trayFramework != null then { framework: ($trayFramework + { version: $version }) } else {} end)) }
     else {} end)
  + (if ($deltasSelf | length) + ($deltasFramework | length) > 0
     then { deltas: ((if ($deltasSelf | length) > 0 then { selfContained: $deltasSelf } else {} end)
                     + (if ($deltasFramework | length) > 0 then { framework: $deltasFramework } else {} end)) }
     else {} end)
  + (if $notes != "" then { notes: $notes } else {} end)' > "$OUT"
