#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 1 ]]; then
    echo "Usage: $0 <installer-output-directory>" >&2
    exit 2
fi

root="$(cd "$(dirname "$0")/.." && pwd)"
mkdir -p "$1"
output="$(realpath "$1")"
overlay="$root/compat/client-update-bridge"
source_commit=1fa6f43753fd03ce673909562ccdb8342f3abfc0
source "$root/scripts/inno-env.sh"
if ! git -C "$root" cat-file -e "$source_commit^{commit}"; then
    echo "The bridge needs the historical source. Fetch the v2.2.0-beta tag and retry." >&2
    exit 1
fi

build="$(mktemp -d)"
trap 'rm -rf -- "$build"' EXIT
git -C "$root" archive "$source_commit" | tar -x -C "$build"
patch --batch --fuzz=0 -d "$build" -p1 < "$overlay/legacy.patch"
cp "$overlay"/BridgeSetup*.cs "$build/client/frontend/Services/"
printf '%s\n' 2.2.1 > "$build/VERSION"

payload="$build/dist"
mkdir -p "$payload/client-frontend"
for component in notifications firewall client/backend; do
    make -C "$build/$component" -j"$(nproc)" release
done
cp "$build/notifications/build/BigBrother Notifications.exe" "$build/firewall/build/BigBrother Firewall.exe" \
    "$build/client/backend/build/BigBrother Client Daemon.exe" "$payload/"
cp "$build/firewall/include/third-party/WinDivert-2.2.2-A/x64/"{WinDivert.dll,WinDivert64.sys} "$payload/"
cp "$build/VERSION" "$payload/client-version.txt"
dotnet publish "$build/client/frontend/BigBrother Client.csproj" -c Release -r win-x64 \
    --self-contained true -p:PublishSingleFile=true -o "$payload/client-frontend"

"${INNO_WINE_RUNNER[@]}" "$INNO_ISCC" --quiet-progress \
    "--output-dir=$(winepath -w "$build")" "$(winepath -w "$build/BigBrother-Client-Update.iss")"
package=BigBrother-2.2.1-Client-Update
python3 "$build/scripts/update-manifest.py" --package "$build/$package.exe" --changelog "$overlay/RELEASE.md"
cp "$build/$package.exe" "$build/$package.manifest.json" "$output/"
