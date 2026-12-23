#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(dirname "$SCRIPT_DIR")"
if [[ "${1:-}" == --help ]]; then
    echo "Usage: $0 <Debug|Release> [payload-dir [installer-output-dir [changelog-file]]]"
    echo "Defaults: $REPO_ROOT/dist, $REPO_ROOT/dist/installers, repository VERSION; matching release notes or Unreleased"
    exit 0
fi
source "$SCRIPT_DIR/build-configuration.sh"
if [[ $# -gt 4 ]]; then
    echo "Too many arguments; use --help for usage." >&2
    exit 2
fi
source "$SCRIPT_DIR/frontend-files.sh"
PAYLOAD_DIR="$(realpath -e "${2:-$REPO_ROOT/dist}")"
if [[ ! -f "$PAYLOAD_DIR/build-configuration.txt" ]] || \
    [[ "$(cat "$PAYLOAD_DIR/build-configuration.txt")" != "$BUILD_CONFIGURATION" ]]; then
    echo "Payload configuration does not match $BUILD_CONFIGURATION; run build.sh $BUILD_CONFIGURATION for this payload first." >&2
    exit 1
fi
source "$SCRIPT_DIR/inno-env.sh"
INSTALLER_OUTPUT_DIR="${3:-$REPO_ROOT/dist/installers}"
VERSION="$(python3 "$SCRIPT_DIR/version.py")"
BUILD_JOBS="$(nproc)"
CHANGELOG_FILE="${4:-$REPO_ROOT/CHANGELOG.md}"
python3 "$SCRIPT_DIR/update-manifest.py" --changelog "$CHANGELOG_FILE" --validate-only
if [[ ! -f "$INNO_ISCC" ]]; then
    echo "Inno Setup compiler not found: $INNO_ISCC" >&2
    echo "Run $SCRIPT_DIR/install-inno-setup.sh first." >&2
    exit 1
fi
for file in 'BigBrother Firewall Worker.exe' 'BigBrother Web Proxy Worker.exe' 'BigBrother Web Proxy.exe' 'BigBrother Process Monitor.exe' 'BigBrother Firewall.exe' 'BigBrother Client Daemon.exe' \
    'BigBrother Server Daemon.exe' 'BigBrother Notifications.exe' WinDivert.dll WinDivert64.sys \
    'client-frontend/BigBrother Client.exe' 'server-frontend/BigBrother Server.exe'; do
    if [[ ! -f "$PAYLOAD_DIR/$file" ]]; then
        echo "Missing installer payload: $PAYLOAD_DIR/$file" >&2
        exit 1
    fi
done
for frontend in client-frontend server-frontend; do
    for file in "${FRONTEND_NATIVE_DLLS[@]}"; do
        if [[ ! -f "$PAYLOAD_DIR/$frontend/$file" ]]; then
            echo "Missing installer payload: $PAYLOAD_DIR/$frontend/$file" >&2
            exit 1
        fi
    done
done
python3 "$SCRIPT_DIR/update_bundle.py" "$BUILD_CONFIGURATION" "$PAYLOAD_DIR"
if [[ "$BUILD_CONFIGURATION" == Debug ]]; then
    dotnet publish "$REPO_ROOT/app/client/installer" -c Debug -r win-x64 --self-contained true \
        -p:PublishSingleFile=true -o "$PAYLOAD_DIR/Installer"
fi
cp "$REPO_ROOT/installer/client-components.json" "$PAYLOAD_DIR/client-components.json"
if [[ "$BUILD_CONFIGURATION" == Release ]]; then
    python3 "$SCRIPT_DIR/release.py" verify-frontends "$PAYLOAD_DIR"
    release_destination="$(realpath -m "$INSTALLER_OUTPUT_DIR")"
    mkdir -p "$(dirname "$release_destination")"
    INSTALLER_OUTPUT_DIR="$(mktemp -d "$(dirname "$release_destination")/.bb-candidate.XXXXXXXX")"
    release_payload="$(mktemp -d)"
    trap 'rm -rf -- "$release_payload"' EXIT
    python3 "$SCRIPT_DIR/release.py" snapshot "$PAYLOAD_DIR" "$release_payload"
    PAYLOAD_DIR="$release_payload"
    echo "Building candidate in $INSTALLER_OUTPUT_DIR"
else
    mkdir -p "$INSTALLER_OUTPUT_DIR"
    INSTALLER_OUTPUT_DIR="$(realpath -e "$INSTALLER_OUTPUT_DIR")"
fi
PAYLOAD_WINDOWS="$(winepath -w "$PAYLOAD_DIR")"
OUTPUT_WINDOWS="$(winepath -w "$INSTALLER_OUTPUT_DIR")"
printf '%s\n' "$VERSION" > "$PAYLOAD_DIR/client-version.txt"
for product in Client Server Client-Update; do
    SCRIPT_WINDOWS="$(winepath -w "$REPO_ROOT/installer/BigBrother-$product.iss")"
    "${INNO_WINE_RUNNER[@]}" "$INNO_ISCC" --quiet-progress \
        "--define=PayloadDir=$PAYLOAD_WINDOWS" "--define=ProductVersion=$VERSION" \
        "--define=BuildJobs=$BUILD_JOBS" \
        "--output-dir=$OUTPUT_WINDOWS" "$SCRIPT_WINDOWS"
done
python3 "$SCRIPT_DIR/update-manifest.py" --changelog "$CHANGELOG_FILE" \
    --package "$INSTALLER_OUTPUT_DIR/BigBrother-$VERSION-Client-Update.exe" --standalone
python3 "$SCRIPT_DIR/update-manifest.py" --changelog "$CHANGELOG_FILE" \
    --package "$INSTALLER_OUTPUT_DIR/BigBrother-$VERSION-Client-Setup.exe"
python3 "$SCRIPT_DIR/update_bundle.py" "$BUILD_CONFIGURATION" "$PAYLOAD_DIR" --bundle "$INSTALLER_OUTPUT_DIR"
python3 "$SCRIPT_DIR/release.py" checksums "$INSTALLER_OUTPUT_DIR"
if [[ "$BUILD_CONFIGURATION" == Release ]]; then
    test_runner=(python3)
    if [[ -z "${DISPLAY:-}" ]]; then test_runner=(xvfb-run -a python3); fi
    "${test_runner[@]}" "$SCRIPT_DIR/release.py" packages "$INSTALLER_OUTPUT_DIR" "$PAYLOAD_DIR"
    echo "Candidate ready for Windows qualification at $INSTALLER_OUTPUT_DIR"
    echo "Promote the qualified candidate with release.py promote to $release_destination"

fi

echo "Installers and client update built in $INSTALLER_OUTPUT_DIR"
