#!/usr/bin/env bash
# Uploads one release's installers and payloads to the public S3 update channel, then publishes
# the signed latest.json (last, so clients only see a version once its files are in place).
# Usage: publish-s3.sh <version> <artifacts-dir>
# Env: AWS_ACCESS_KEY_ID, AWS_SECRET_ACCESS_KEY, S3_ENDPOINT, S3_BUCKET, S3_PUBLIC_BASE_URL,
#      UPDATE_SIGNING_KEY (and REQUIRE_SIGNATURE, see finalize-manifest.sh)
# Safe to run again for the same version: files are overwritten, the manifest is rebuilt and re-signed.
set -euo pipefail

VERSION="${1:?version}"
DIR="${2:?artifacts dir}"
: "${S3_ENDPOINT:?}" "${S3_BUCKET:?}" "${S3_PUBLIC_BASE_URL:?}"

aws configure set default.s3.addressing_style path
# Cloudflare's Free plan caps a request body at 100 MB, so a single PUT of a large installer is
# rejected with 413. Upload in 8 MB parts above 16 MB so no request nears the cap. The size check
# below catches a bad multipart completion ("InvalidPart: ETag mismatch") and retries the file.
aws configure set default.s3.multipart_threshold 16MB
aws configure set default.s3.multipart_chunksize 8MB
aws configure set default.retry_mode standard
aws configure set default.max_attempts 5

FILES=(
  "FeeSyncer-Setup-${VERSION}.exe"
  "FeeSyncer-Framework-Setup-${VERSION}.exe"
  "FeeSyncer-Payload-${VERSION}.zip"
  "FeeSyncer-Framework-Payload-${VERSION}.zip"
  "FeeSyncer-Updater-Setup-${VERSION}.exe"
)

# Optional files: deltas (built when a previous payload exists) and Tray-only payloads (absent on releases before they existed).
for optional in "$DIR"/FeeSyncer-Delta-*-to-"${VERSION}".zip "$DIR"/FeeSyncer-Framework-Delta-*-to-"${VERSION}".zip \
                "$DIR/FeeSyncer-Tray-Payload-${VERSION}.zip" "$DIR/FeeSyncer-Framework-Tray-Payload-${VERSION}.zip"; do
  [ -f "$optional" ] && FILES+=("$(basename "$optional")")
done

for name in "${FILES[@]}"; do
  src="$DIR/$name"
  if [ ! -f "$src" ]; then
    echo "Expected artifact $src was not found" >&2
    exit 1
  fi

  attempt=1
  while true; do
    if aws s3 cp "$src" "s3://${S3_BUCKET}/${VERSION}/${name}" \
        --endpoint-url "$S3_ENDPOINT" \
        --cache-control "public,max-age=31536000,immutable"; then
      remote=$(aws s3api head-object --bucket "$S3_BUCKET" --key "${VERSION}/${name}" \
        --endpoint-url "$S3_ENDPOINT" --query ContentLength --output text)
      local_size=$(wc -c < "$src" | tr -d ' ')
      if [ "$remote" = "$local_size" ]; then
        echo "uploaded $name ($local_size bytes)"
        break
      fi
      echo "size mismatch for $name: remote $remote, local $local_size" >&2
    fi
    if [ "$attempt" -ge 3 ]; then
      echo "Giving up on $name after $attempt attempts" >&2
      exit 1
    fi
    attempt=$((attempt + 1))
    echo "retrying $name (attempt $attempt)"
    sleep 5
  done
done

bash .github/scripts/build-manifest.sh "$VERSION" "${S3_PUBLIC_BASE_URL}/${VERSION}" "$DIR" latest.json
bash .github/scripts/finalize-manifest.sh latest.json

aws s3 cp latest.json "s3://${S3_BUCKET}/latest.json" \
  --endpoint-url "$S3_ENDPOINT" \
  --content-type "application/json" \
  --cache-control "no-cache, no-store, must-revalidate"

if [ -f latest.json.sig ]; then
  aws s3 cp latest.json.sig "s3://${S3_BUCKET}/latest.json.sig" \
    --endpoint-url "$S3_ENDPOINT" \
    --content-type "application/octet-stream" \
    --cache-control "no-cache, no-store, must-revalidate"
fi

echo "Published ${VERSION} to the S3 update channel."
