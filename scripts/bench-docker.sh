#!/usr/bin/env bash
# Desktop Chromium bake-off baseline in Docker (docs/bakeoff/README.md):
# runs OnaPlotter.UiTests/bench-baseline.spec.js in the Playwright image
# against a running bench stack, so the desktop rows need no browser (or
# its system libraries) on the host. The image's Playwright version is the
# one OnaPlotter.UiTests resolves; results land in docs/bakeoff/ (or
# BENCH_OUT) owned by the calling user.
#
# Usage:
#   scripts/bench-docker.sh                       # loop x3 + ctxloss, History and chart page
#   BENCH_MODES=soak BENCH_PAGES=history scripts/bench-docker.sh
# Environment (all optional):
#   BASE_URL   the staged bundle, default http://localhost:3000/signalk-onaplotter/
#   SK_URL     the SignalK server for the login, default the origin of BASE_URL
#   SK_USER / SK_PASSWORD   default admin / admin (the dev stack's login)
#   BENCH_DEVICE, BENCH_ENGINE, BENCH_PAGES, BENCH_MODES, BENCH_RUNS, BENCH_OUT
#     passed to the spec (see its header)
# The container uses the host network, so localhost means the host.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
UI_TESTS="$REPO_ROOT/OnaPlotter.UiTests"

BASE_URL=${BASE_URL:-http://localhost:3000/signalk-onaplotter/}
# "http://host:port/path" -> "http://host:port"
SK_URL=${SK_URL:-$(printf '%s' "$BASE_URL" | sed -E 's#^(https?://[^/]+).*#\1#')}

if [ ! -d "$UI_TESTS/node_modules/@playwright/test" ]; then
    (cd "$UI_TESTS" && npm install --no-audit --no-fund)
fi
PW_VERSION=$(node -p "require('$UI_TESTS/node_modules/@playwright/test/package.json').version")

# Files the container writes must belong to the caller. Rootless Docker
# (or userns-remap) already maps the container's root to the calling
# user, where running as the caller's uid would map to a stranger and
# fail on the mount; a rootful daemon needs the caller's uid passed in.
USER_ARGS=(--user "$(id -u):$(id -g)")
if docker info --format '{{json .SecurityOptions}}' | grep -qE 'rootless|userns'; then
    USER_ARGS=()
fi

docker run --rm --network host --ipc host \
    "${USER_ARGS[@]}" \
    -e HOME=/tmp \
    -e BENCH_RUN=1 \
    -e BASE_URL="$BASE_URL" \
    -e SK_URL="$SK_URL" \
    -e SK_USER="${SK_USER:-admin}" \
    -e SK_PASSWORD="${SK_PASSWORD:-admin}" \
    -e BENCH_DEVICE="${BENCH_DEVICE:-desktop}" \
    -e BENCH_ENGINE="${BENCH_ENGINE:-}" \
    -e BENCH_PAGES="${BENCH_PAGES:-history,map}" \
    -e BENCH_MODES="${BENCH_MODES:-loop,ctxloss}" \
    -e BENCH_RUNS="${BENCH_RUNS:-3}" \
    -e BENCH_OUT="${BENCH_OUT:-/repo/docs/bakeoff}" \
    -v "$REPO_ROOT:/repo" \
    -w /repo/OnaPlotter.UiTests \
    "mcr.microsoft.com/playwright:v$PW_VERSION-noble" \
    npx playwright test bench-baseline.spec.js --project chromium --reporter list
