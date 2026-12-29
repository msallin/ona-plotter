#!/usr/bin/env bash
# One-time installer for the SK plugins OnaPlotter exercises in the
# dev instance:
#
#   * signalk-anchoralarm-plugin (sbender9, v2.0.0+) - backs the
#     two-step anchor flow. Without it OnaPlotter has no anchor
#     watch and says that the plugin is required.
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
#   * signalk-tidal-currents - the tidal current overlay. Its grid
#     answers 503 until a dataset is downloaded in its webapp (Tidal
#     Currents Manager; needs internet) or put into
#     <config>/plugin-config-data/signalk-tidal-currents. Publishes a
#     predicted environment.current then.
#   * @signalk/charts-plugin - the charts resource and tile server
#     (/signalk/chart-tiles/<id>/<z>/<x>/<y>), for the charts in its
#     default <config>/charts directory.
#
# Plugins land in the sk-data named volume so they persist across
# docker-compose restarts. Re-running this script is idempotent
# (npm install updates in place when versions change).
#
# CHARTS_PLUGIN_VERSION chooses the version of @signalk/charts-plugin (the
# newest without), e.g.
#   CHARTS_PLUGIN_VERSION=3.9.0 scripts/dev-sk-plugins.sh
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
# Verify after running: log into $SK_URL/admin/ as
# admin / admin (dev creds in security.json). The Plugin Config page
# should show anchoralarm, Tides, Collision Alerts, Automatic Vessel
# State, Open-Meteo, Tidal Currents and SK Charts enabled.
set -euo pipefail

CONTAINER=${CONTAINER:-ona-sk-dev}
# The server as the host reaches it.
SK_URL=${SK_URL:-http://localhost:3000}
CHARTS_PLUGIN="@signalk/charts-plugin${CHARTS_PLUGIN_VERSION:+@$CHARTS_PLUGIN_VERSION}"
# "package id": the npm package and its plugin-config-data/<id>.json.
PLUGINS=(
    "signalk-anchoralarm-plugin anchoralarm"
    "signalk-tides tides"
    "@signalk/collision-alerts collision-alerts"
    "@meri-imperiumi/signalk-autostate signalk-autostate"
    "@signalk/open-meteo-provider open-meteo"
    "signalk-tidal-currents signalk-tidal-currents"
    "$CHARTS_PLUGIN charts"
)

echo "==> Fixing node_modules ownership in $CONTAINER..."
docker exec --user 0 "$CONTAINER" \
    sh -c "mkdir -p /home/node/.signalk/node_modules && chown -R node:node /home/node/.signalk/node_modules"

echo "==> Installing plugins (this may take ~30s the first time)..."
docker exec "$CONTAINER" sh -c \
    "cd /home/node/.signalk && npm install ${PLUGINS[*]% *} --no-audit --no-fund"

echo "==> Enabling the plugins via plugin-config-data..."
# Default settings for each: an empty configuration makes Collision
# Alerts start with its "Along the coast" limits, Tides use the station
# nearest the vessel and autostate its own defaults. An existing file is
# overwritten, so this also re-enables a plugin switched off in the admin UI.
for plugin in "${PLUGINS[@]}"; do
    read -r _ id <<<"$plugin"
    docker exec "$CONTAINER" sh -c \
        "echo '{\"enabled\": true, \"configuration\": {}}' > /home/node/.signalk/plugin-config-data/$id.json"
done

echo "==> Restarting $CONTAINER so plugins activate..."
docker restart "$CONTAINER" >/dev/null

# Wait for SK to come back up so the helm can hit the URL right away.
echo -n "==> Waiting for SK to come up "
tries=60
until curl -fsS --max-time 5 "$SK_URL/signalk" >/dev/null 2>&1; do
    if ((--tries == 0)); then
        echo " no answer from $SK_URL. The server's last lines:"
        docker logs --tail 50 "$CONTAINER"
        exit 1
    fi
    echo -n "."
    sleep 2
done
echo " ready."

echo
echo "Plugins installed + enabled:"
echo "  - signalk-anchoralarm-plugin v2.0.0+ (PUT navigation.anchor.position works)"
echo "  - signalk-tides (nearest station to the vessel; pick another via $SK_URL/admin/)"
echo "  - @signalk/collision-alerts (Along the coast limits; CPA alarms for the fake AIS targets)"
echo "  - @meri-imperiumi/signalk-autostate (navigation.state from own movement)"
echo "  - @signalk/open-meteo-provider (Weather API forecasts; needs internet)"
echo "  - signalk-tidal-currents (no currents until a dataset is downloaded: $SK_URL/plugins/signalk-tidal-currents/)"
echo "  - $CHARTS_PLUGIN (charts in <config>/charts)"
echo
echo "Open OnaPlotter:        http://localhost:5282/  (dotnet run --project OnaPlotter)"
echo "Open SK admin UI:       $SK_URL/admin/  (admin / admin)"
