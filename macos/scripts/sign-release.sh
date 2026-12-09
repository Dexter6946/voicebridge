#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 4 ]]; then
    echo 'Usage: sign-release.sh <unsigned ZIP> <output ZIP> <version> <arch>' >&2
    exit 2
fi
source_zip=$1
output_zip=$2
version=$3
arch=$4
scripts=$(cd -- "$(dirname -- "$0")" && pwd)

for variable in MACOS_CERTIFICATE_P12_BASE64 MACOS_CERTIFICATE_PASSWORD APPLE_NOTARY_KEY_P8_BASE64 APPLE_NOTARY_KEY_ID APPLE_NOTARY_ISSUER; do
    if [[ -z ${!variable:-} ]]; then
        echo "Missing GitHub Actions secret $variable" >&2
        exit 1
    fi
done

umask 077
temp_root=${RUNNER_TEMP:-${TMPDIR:-/tmp}}
stage=$(mktemp -d "${temp_root%/}/vibe-codesign.XXXXXXXX")
keychain="$stage/release.keychain-db"
cleanup() {
    if [[ -e "$keychain" ]]; then
        security delete-keychain "$keychain" >/dev/null 2>&1 || true
    fi
    case "$stage" in
        "${temp_root%/}"/vibe-codesign.*) rm -rf -- "$stage" ;;
    esac
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

certificate="$stage/certificate.p12"
auth_key="$stage/AuthKey.p8"
python3 - "$certificate" "$auth_key" <<'PY'
import base64
import binascii
import os
from pathlib import Path
import sys

for name, file in zip(("MACOS_CERTIFICATE_P12_BASE64", "APPLE_NOTARY_KEY_P8_BASE64"), sys.argv[1:]):
    try:
        data = base64.b64decode("".join(os.environ[name].split()), validate=True)
    except binascii.Error:
        sys.exit(f"Invalid Base64 in {name}")
    if not data:
        sys.exit(f"Empty decoded {name}")
    with Path(file).open("xb") as output:
        output.write(data)
PY
unset MACOS_CERTIFICATE_P12_BASE64 APPLE_NOTARY_KEY_P8_BASE64

keychain_password=$(openssl rand -base64 32)
security create-keychain -p "$keychain_password" "$keychain"
security unlock-keychain -p "$keychain_password" "$keychain"
security set-keychain-settings -lut 3600 "$keychain"
security import "$certificate" -k "$keychain" -P "$MACOS_CERTIFICATE_PASSWORD" -T /usr/bin/codesign >/dev/null
unset MACOS_CERTIFICATE_PASSWORD
rm -f -- "$certificate"
security set-key-partition-list -S apple-tool:,apple: -s -k "$keychain_password" "$keychain" >/dev/null
unset keychain_password

identity=$(security find-identity -v -p codesigning "$keychain" | awk '/"Developer ID Application:/{print $2}')
if ! [[ "$identity" =~ ^[A-Fa-f0-9]{40}$ ]]; then
    echo 'The certificate must provide exactly one valid Developer ID Application signing identity.' >&2
    exit 1
fi

python3 "$scripts/release_archive.py" extract-unsigned "$source_zip" "$stage" "$version" "$arch"
app="$stage/VibeVoidge.app"
codesign --force --options runtime --timestamp --keychain "$keychain" --sign "$identity" "$app"
codesign --verify --deep --strict --verbose=2 "$app"

submission="$stage/notarization.zip"
ditto -c -k --keepParent "$app" "$submission"
auth=(--key "$auth_key" --key-id "$APPLE_NOTARY_KEY_ID" --issuer "$APPLE_NOTARY_ISSUER")
response="$stage/notarization.json"
submitted=false
if xcrun notarytool submit "$submission" "${auth[@]}" --wait --timeout 20m --output-format json >"$response"; then
    submitted=true
fi

notary_id=$(python3 -c 'import json, sys; print(json.load(sys.stdin).get("id", ""))' <"$response" 2>/dev/null || true)
notary_status=$(python3 -c 'import json, sys; print(json.load(sys.stdin).get("status", ""))' <"$response" 2>/dev/null || true)
echo "Apple notary submission ${notary_id:-unknown}: ${notary_status:-no result}"
if ! $submitted || [[ "$notary_status" != Accepted ]]; then
    if [[ "$notary_id" =~ ^[0-9a-fA-F-]{36}$ ]]; then
        xcrun notarytool log "$notary_id" "${auth[@]}" || true
    fi
    exit 1
fi
rm -f -- "$auth_key"
xcrun stapler staple "$app"
xcrun stapler validate "$app"
python3 "$scripts/release_archive.py" pack-signed "$output_zip" "$stage" "$version" "$arch"
