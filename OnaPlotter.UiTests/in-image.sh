#!/usr/bin/env bash
# Runs a command in this folder in Playwright's own image, of the version
# package-lock.json has: installing WebKit's libraries with apt took up to 6
# minutes. The container is on the host's network and gets the variables the
# specs read. After `npm ci`:
#
#   OnaPlotter.UiTests/in-image.sh npx playwright test --project=webkit smoke
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")"
version=$(node -p "require('@playwright/test/package.json').version")
exec docker run --rm --init --network host --ipc host \
    -v "$(cd .. && pwd):/repo" -w /repo/OnaPlotter.UiTests \
    -e CI -e BASE_URL -e SK_URL -e SK_USER -e SK_PASSWORD \
    -e FUZZ_CLICKS -e RADAR -e INSTALLED -e WEBAPP \
    "mcr.microsoft.com/playwright:v$version-noble" "$@"
