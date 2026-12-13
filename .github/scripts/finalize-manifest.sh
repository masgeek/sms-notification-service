#!/usr/bin/env bash
# Upgrades a legacy latest.json to manifest schema 2 in place and, when UPDATE_SIGNING_KEY
# (PEM, ECDSA P-256) is set, writes a detached DER signature next to it as <file>.sig.
# Root-level version/publishedAt/installers are kept so older clients keep working.
#
# Signing is mandatory (REQUIRE_SIGNATURE, default 1): a missing key fails the release, and the signature must verify
# against a key pinned in the source before it is accepted. Set REQUIRE_SIGNATURE=0 only to bootstrap the very first
# release, before the key exists (see docs/update-signing-key.md).
# Usage: finalize-manifest.sh <latest.json>
set -euo pipefail

FILE="${1:?manifest path required}"
VALID_DAYS="${MANIFEST_VALID_DAYS:-30}"

NOW=$(date -u +%s)
ISSUED=$(date -u -d "@${NOW}" +%Y-%m-%dT%H:%M:%SZ)
EXPIRES=$(date -u -d "@$((NOW + VALID_DAYS * 86400))" +%Y-%m-%dT%H:%M:%SZ)

TMP="${FILE}.tmp"
jq --argjson sequence "$NOW" --arg issuedAt "$ISSUED" --arg expiresAt "$EXPIRES" '
  . + {
    schema: 2,
    sequence: $sequence,
    issuedAt: $issuedAt,
    expiresAt: $expiresAt,
    channels: { stable: ({ version: .version, publishedAt: .publishedAt, installers: .installers } + (if .payloads then { payloads: .payloads } else {} end) + (if .trayPayloads then { trayPayloads: .trayPayloads } else {} end) + (if .deltas then { deltas: .deltas } else {} end) + (if .notes then { notes: .notes } else {} end)) }
  }' "$FILE" > "$TMP"
mv "$TMP" "$FILE"

if [ -z "${UPDATE_SIGNING_KEY:-}" ]; then
  if [ "${REQUIRE_SIGNATURE:-1}" != "0" ]; then
    echo "::error::UPDATE_SIGNING_KEY is not set, so ${FILE} cannot be signed. Add the secret (docs/update-signing-key.md) or set the repository variable UPDATE_SIGNING_REQUIRED to false to bootstrap."
    exit 1
  fi

  echo "::warning::UPDATE_SIGNING_KEY not set; manifest ${FILE} left UNSIGNED (REQUIRE_SIGNATURE=0)"
  rm -f "${FILE}.sig"
  exit 0
fi

KEY_FILE=$(mktemp)
PUB_FILE=$(mktemp)
trap 'rm -f "$KEY_FILE" "$PUB_FILE"' EXIT
umask 077
printf '%s\n' "$UPDATE_SIGNING_KEY" > "$KEY_FILE"

openssl dgst -sha256 -sign "$KEY_FILE" -out "${FILE}.sig" "$FILE"
openssl pkey -in "$KEY_FILE" -pubout -out "$PUB_FILE"
openssl dgst -sha256 -verify "$PUB_FILE" -signature "${FILE}.sig" "$FILE" > /dev/null

# The signature must also verify against the key pinned in the shipped code, or every updated client would reject it.
if [ "${REQUIRE_SIGNATURE:-1}" != "0" ]; then
  bash "$(dirname "$0")/verify-pinned-signature.sh" "$FILE" "${FILE}.sig"
fi

echo "Signed ${FILE} (sequence ${NOW}, expires ${EXPIRES})"
