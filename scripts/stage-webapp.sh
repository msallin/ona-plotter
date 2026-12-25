#!/usr/bin/env bash
# Readies the wwwroot of a Release publish for the host that serves it. It
# patches the files in place and builds nothing.
#
#   scripts/stage-webapp.sh webapp <wwwroot> <stage-dir> [version]
#       For the Signal K server: the app under /signalk-onaplotter/, staged
#       as the npm package in <stage-dir>, which is replaced. The version
#       defaults to a local build stamp.
#   scripts/stage-webapp.sh pages <wwwroot> <base-href>
#       For GitHub Pages, under <base-href>.
#
# Either way ServerUrl is "auto", the page origin. The publish precompressed
# every file before these patches, so the .br / .gz siblings of the patched
# files would boot the app with base href "/". The Signal K server serves
# them, so those go; Pages compresses on its own, so every sibling goes.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

usage() {
    echo "Usage: $0 webapp <wwwroot> <stage-dir> [version]" >&2
    echo "       $0 pages <wwwroot> <base-href>" >&2
    exit 2
}

# Points index.html at the base href and the app at the page origin.
patch_wwwroot() {
    local wwwroot=$1 base=$2
    local index="$wwwroot/index.html"
    if [[ ! -f $index ]]; then
        echo "No $index: run dotnet publish first." >&2
        exit 1
    fi
    sed "s|<base href=\"/\" />|<base href=\"$base\" />|" "$index" > "$index.tmp"
    mv "$index.tmp" "$index"
    if ! grep -F "<base href=\"$base\" />" "$index"; then
        echo "$index: no <base href=\"/\" /> to patch." >&2
        exit 1
    fi
    printf '{ "SignalK": { "ServerUrl": "auto" } }\n' > "$wwwroot/appsettings.json"
}

# The package root is npm/: the manifest with this build's version, the
# plugin shim and its tests (the App Store runs npm test), the App Store
# screenshots, and the app as public/.
stage_package() {
    local wwwroot=$1 stage=$2 version=$3
    rm -rf "$stage"
    mkdir -p "$stage"
    cp "$REPO_ROOT"/npm/{package.json,index.js,index.test.js} "$stage/"
    (cd "$stage" && npm pkg set version="$version")
    cp -r "$REPO_ROOT/npm/screenshots" "$stage/screenshots"
    cp "$REPO_ROOT/npm/README.npm.md" "$stage/README.md"
    cp "$REPO_ROOT/LICENSE" "$stage/LICENSE"
    cp -r "$wwwroot" "$stage/public"
    echo "--- package.json ---"
    cat "$stage/package.json"
    echo "--- staging tree ---"
    find "$stage" -maxdepth 2 -type d | sort
}

case "${1:-}" in
    webapp)
        [[ $# -ge 3 && $# -le 4 && -n $3 ]] || usage
        patch_wwwroot "$2" /signalk-onaplotter/
        rm -f "$2"/{index.html,appsettings.json}.{br,gz}
        stage_package "$2" "$3" "${4:-1.0.$(date +%Y%m%d.%H%M)}"
        ;;
    pages)
        [[ $# -eq 3 ]] || usage
        patch_wwwroot "$2" "$3"
        find "$2" \( -name '*.br' -o -name '*.gz' \) -delete
        ;;
    *)
        usage
        ;;
esac
