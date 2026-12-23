#!/usr/bin/env bash
# One-time installer for the SK plugins OnaPlotter exercises in the
# dev instance:
#
#   * signalk-anchoralarm-plugin (sbender9, v2.0.0+) - backs the
#     two-step anchor flow. Without it OnaPlotter falls through to
#     the manual JS-only flow on every drop.
#   * signalk-tides (openwatersio) - offline harmonic predictions:
#     environment.tide.* paths (incl. stationDistance) plus the tides
#     resource, so the tide HUD + anchor-tide alarm leave their dormant
#     state. Needs a station within 100 km of the (fake) position.
#   * @signalk/collision-alerts - server-side CPA alarms
#     (notifications.navigation.closestApproach.*) plus each target's
#     navigation.closestApproach; OnaPlotter leaves the targets it
#     reports to its alarms. Needs signalk-server >= 2.31 on Node >= 24.
#   * @meri-imperiumi/signalk-autostate - sets navigation.state from the
#     boat's movement; Collision Alerts reads it for its moored / at
#     anchor settings. See docs/signalk-collision-alerts.md.
#   * @signalk/open-meteo-provider - Weather API provider (no API key,
#     needs internet): the weather HUD card, Dashboard and route
#     forecast, Forecast here. Reports no weather warnings.
#   * @signalk/charts-plugin - the charts resource and tile server
#     (/signalk/chart-tiles/<id>/<z>/<x>/<y>). Under the bench compose
#     (docker-compose.bench.yml mounts docker/charts at
#     /home/node/bench-charts) it lists the grid charts that
#     scripts/make-test-chart.mjs writes; without that mount it scans
#     its default <config>/charts directory.
#
# Plugins land in the sk-data named volume so they persist across
# docker-compose restarts. Re-running this script is idempotent
# (npm install --no-save updates in place when versions change).
#
# Run AFTER `scripts/dev-sk.sh up` (the SK container has to be up
# so we can `docker exec` into it). The script:
#   1. Creates node_modules (a fresh sk-data volume has none) and
#      fixes its ownership so the plugin's npm install doesn't fail
#      on the SK container's default root-owned dir.
#   2. Runs `npm install` from inside the container to land the
#      packages in /home/node/.signalk/node_modules.
#   3. Writes plugin-config-data/<id>.json with enabled=true so the
#      plugins activate on the next SK restart without the helm
#      having to click through the admin UI.
#   4. Restarts the SK container so it discovers + activates them.
#
# Verify after running: log into http://localhost:3000/admin/ as
# admin / admin (dev creds in security.json). Webapps page should
# show OnaPlotter; Plugin Config page should show anchoralarm,
# Tides, Collision Alerts, Automatic Vessel State, Open-Meteo and SK Charts
# enabled.
set -euo pipefail

CONTAINER=${CONTAINER:-ona-sk-dev}
# The server as the host reaches it (for the wait after the restart).
SK_URL=${SK_URL:-http://localhost:3000}
PLUGINS=("signalk-anchoralarm-plugin" "signalk-tides"
         "@signalk/collision-alerts" "@meri-imperiumi/signalk-autostate"
         "@signalk/open-meteo-provider" "@signalk/charts-plugin")
# Plugin ids (plugin-config-data/<id>.json) of the packages above.
PLUGIN_IDS=("anchoralarm" "tides" "collision-alerts" "signalk-autostate" "open-meteo" "charts")
# Where docker-compose.bench.yml mounts docker/charts inside the container.
BENCH_CHARTS=/home/node/bench-charts
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

# Bench grid charts: the host directory actually mounted (the stack may
# have been started from another checkout), empty when the container has
# no bench mount. Missing charts, and charts an older generator wrote
# (fewer zooms, other tiles: its metadata's onaGenerator), are written
# here, before anything in the container changes, so a missing `node`
# aborts cleanly; current charts are left alone, and a rewrite keeps the
# centre they were made for (a custom --lat/--lon run survives).
BENCH_CHARTS_SRC=$(docker inspect -f \
    "{{range .Mounts}}{{if eq .Destination \"$BENCH_CHARTS\"}}{{.Source}}{{end}}{{end}}" "$CONTAINER")
if [[ -n "$BENCH_CHARTS_SRC" ]]; then
    echo "==> Checking the bench grid charts in $BENCH_CHARTS_SRC..."
    node "$REPO_ROOT/scripts/make-test-chart.mjs" --out "$BENCH_CHARTS_SRC" --if-stale
fi

echo "==> Fixing node_modules ownership in $CONTAINER..."
docker exec --user 0 "$CONTAINER" \
    sh -c "mkdir -p /home/node/.signalk/node_modules && chown -R node:node /home/node/.signalk/node_modules"

echo "==> Installing plugins (this may take ~30s the first time)..."
docker exec "$CONTAINER" sh -c \
    "cd /home/node/.signalk && npm install ${PLUGINS[*]} --no-audit --no-fund"

echo "==> Enabling the plugins via plugin-config-data..."
# Default settings for each: an empty configuration makes Collision
# Alerts start with its "Along the coast" limits, Tides use the station
# nearest the vessel and autostate its own defaults. An existing file is overwritten, so this also re-enables
# a plugin switched off in the admin UI.
for id in "${PLUGIN_IDS[@]}"; do
    docker exec "$CONTAINER" sh -c \
        "echo '{\"enabled\": true, \"configuration\": {}}' > /home/node/.signalk/plugin-config-data/$id.json"
done

# Charts: point the plugin at the bench mount when the container has it
# (the plugin then scans only that path).
if [[ -n "$BENCH_CHARTS_SRC" ]]; then
    docker exec "$CONTAINER" sh -c \
        "echo '{\"enabled\": true, \"configuration\": {\"chartPaths\": [\"$BENCH_CHARTS\"]}}' > /home/node/.signalk/plugin-config-data/charts.json"
fi

# signalk-tides replaces signalk-tides-api here. A volume set up by an
# earlier version of this script still has tides-api enabled; both
# publish the same environment.tide.* paths, so switch it off (keeping
# its configuration) rather than let the two sources interleave.
docker exec "$CONTAINER" node -e '
const fs = require("fs");
const f = "/home/node/.signalk/plugin-config-data/tides-api.json";
if (fs.existsSync(f)) {
  const c = JSON.parse(fs.readFileSync(f, "utf8"));
  c.enabled = false;
  fs.writeFileSync(f, JSON.stringify(c, null, 2));
  console.log("==> Disabled the signalk-tides-api plugin (replaced by signalk-tides)");
}'

echo "==> Restarting $CONTAINER so plugins activate..."
docker restart "$CONTAINER" >/dev/null

# Wait for SK to come back up so the helm can hit the URL right away.
echo -n "==> Waiting for SK to come up "
until curl -fsS "$SK_URL/signalk" >/dev/null 2>&1; do
    echo -n "."
    sleep 2
done
echo " ready."

echo
echo "Plugins installed + enabled:"
echo "  - signalk-anchoralarm-plugin v2.0.0+ (PUT navigation.anchor.position works)"
echo "  - signalk-tides (nearest station to the vessel; pick another via http://localhost:3000/admin/)"
echo "  - @signalk/collision-alerts (Along the coast limits; CPA alarms for the fake AIS targets)"
echo "  - @meri-imperiumi/signalk-autostate (navigation.state from own movement)"
echo "  - @signalk/open-meteo-provider (Weather API forecasts; needs internet)"
echo "  - @signalk/charts-plugin (bench grid charts ona-grid + ona-grid-overlay under the bench compose)"
echo
echo "Open OnaPlotter:        http://localhost:3000/signalk-onaplotter/"
echo "Open SK admin UI:       http://localhost:3000/admin/  (admin / admin)"
