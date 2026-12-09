#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 3 ]]; then
    echo 'Usage: verify-release.sh <signed ZIP> <version> <arch>' >&2
    exit 2
fi
archive=$1
version=$2
arch=$3
scripts=$(cd -- "$(dirname -- "$0")" && pwd)

case "$(uname -m):$arch" in
    arm64:arm64|x86_64:amd64) ;;
    *) echo "The $arch archive requires its matching native QA runner." >&2; exit 1 ;;
esac

applications="$HOME/Applications"
mkdir -p "$applications"
stage=$(mktemp -d "$applications/VibeVoidge-QA.XXXXXXXX")
app="$stage/VibeVoidge.app"
binary="$app/Contents/MacOS/VoiceBridge"

receiver_pid() {
    ps -axww -o pid= -o command= | awk -v binary="$binary" '
        {
            pid = $1
            sub(/^[[:space:]]*[0-9]+[[:space:]]+/, "")
            if ($0 == binary " -no-open" || index($0, binary " -no-open ") == 1) print pid
        }'
}
cleanup() {
    local pid attempt
    pid=$(receiver_pid) || true
    if [[ "$pid" =~ ^[0-9]+$ ]]; then
        kill -TERM "$pid" 2>/dev/null || true
        for attempt in {1..20}; do
            if ! kill -0 "$pid" 2>/dev/null; then break; fi
            sleep 0.25
        done
    fi
    case "$stage" in
        "$applications"/VibeVoidge-QA.*) rm -rf -- "$stage" ;;
    esac
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

python3 "$scripts/release_archive.py" extract-signed "$archive" "$stage" "$version" "$arch"
plutil -lint "$app/Contents/Info.plist"
codesign --verify --deep --strict --verbose=2 "$app"
details=$(codesign --display --verbose=4 "$app" 2>&1)
if ! grep -q '^Authority=Developer ID Application:' <<< "$details" ||
    ! grep -Eq '^CodeDirectory .*flags=.*\(.*runtime' <<< "$details" ||
    ! grep -q '^Timestamp=' <<< "$details"; then
    echo 'Expected a timestamped Developer ID Application signature with hardened runtime.' >&2
    exit 1
fi
xcrun stapler validate "$app"

printf -v downloaded_at '%x' "$(date +%s)"
xattr -w com.apple.quarantine "0081;$downloaded_at;Safari;$(uuidgen)" "$app"
test -n "$(xattr -p com.apple.quarantine "$app")"
if command -v syspolicy_check >/dev/null; then
    syspolicy_check distribution "$app"
else
    spctl --assess --type execute --verbose=4 "$app"
fi

stdout="$stage/receiver.stdout"
stderr="$stage/receiver.stderr"
touch "$stdout" "$stderr"
/usr/bin/open -n --stdout "$stdout" --stderr "$stderr" "$app" --args -no-open
panel=''
for attempt in {1..120}; do
    panel=$(awk '/http:\/\/127\.0\.0\.1:/{print $NF; exit}' "$stdout")
    if [[ -n "$panel" ]]; then break; fi
    sleep 0.5
done
if ! [[ "$panel" =~ ^http://127\.0\.0\.1:[0-9]+/$ ]]; then
    echo 'LaunchServices did not start the receiver control page from the quarantined application.' >&2
    cat "$stdout" "$stderr" >&2
    exit 1
fi
pid=$(receiver_pid)
if ! [[ "$pid" =~ ^[0-9]+$ ]] || ! kill -0 "$pid" 2>/dev/null; then
    echo 'The control page did not come from the installed application process.' >&2
    exit 1
fi

page=$(curl --fail --silent --show-error --max-time 10 "$panel")
code=$(sed -nE 's/.*id="code">([0-9]{6})<.*/\1/p' <<< "$page")
port=$(sed -nE 's@.*<code>http://[0-9.]+:([0-9]+)</code>.*@\1@p' <<< "$page" | sort -u)
if ! [[ "$code" =~ ^[0-9]{6}$ && "$port" =~ ^[0-9]+$ ]]; then
    echo 'The receiver panel did not show a valid pairing code and LAN port.' >&2
    exit 1
fi
endpoint="http://127.0.0.1:$port/v1/status"
reply=$(curl --fail --silent --show-error --max-time 10 -H "Authorization: Bearer $code" "$endpoint")
python3 -c 'import json, sys; result=json.load(sys.stdin); sys.exit(not (result.get("ok") is True and result.get("supportsTranscription") is False and result.get("supportsTasks") is True))' <<< "$reply"
unauthenticated=$(curl --silent --show-error --max-time 10 -o /dev/null -w '%{http_code}' "$endpoint")
[[ "$unauthenticated" == 401 ]]
echo "Verified $version $arch archive, Developer ID signature, notarization, Gatekeeper, app launch and local pairing."
