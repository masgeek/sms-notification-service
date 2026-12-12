#!/usr/bin/env bash
# Verifies <file>.sig against the public keys pinned in the source (UpdateSigningKeys.PinnedPublicKeys).
# A release whose signature no pinned key accepts would be rejected by every updated client, so CI fails first.
# Usage: verify-pinned-signature.sh <file> <signature> [source-file]
set -euo pipefail

FILE="${1:?file required}"
SIG="${2:?signature required}"
SOURCE="${3:-src/Shared/Updates/ManifestSignatureVerifier.cs}"

# Pinned keys are base64 SubjectPublicKeyInfo strings; every P-256 SPKI starts with MFkwEwYH.
mapfile -t KEYS < <(grep -oE '"MFkwEwYH[A-Za-z0-9+/=]+"' "$SOURCE" | tr -d '"' || true)

if [ "${#KEYS[@]}" -eq 0 ]; then
  echo "::error::No public key is pinned in ${SOURCE}. Generate the signing key and pin its public key first (docs/update-signing-key.md)."
  exit 1
fi

WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT

for key in "${KEYS[@]}"; do
  printf '%s' "$key" | base64 -d > "$WORK/key.der"
  if openssl pkey -pubin -inform DER -in "$WORK/key.der" -out "$WORK/key.pem" 2> /dev/null &&
    openssl dgst -sha256 -verify "$WORK/key.pem" -signature "$SIG" "$FILE" > /dev/null 2>&1; then
    echo "Signature verifies against a pinned public key (${#KEYS[@]} pinned)."
    exit 0
  fi
done

echo "::error::${SIG} does not verify against any of the ${#KEYS[@]} public key(s) pinned in ${SOURCE}. The signing secret and the pinned key do not match."
exit 1
