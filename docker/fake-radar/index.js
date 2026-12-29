// Signal K server plugin that registers the fake radar as a Radar API
// provider. docker-compose.dev.yml mounts this directory into the server's
// own node_modules, so the dev stack serves the radar on the real routes:
//   GET /signalk/v2/api/vessels/self/radars            (lean list)
//   GET .../radars/{id}/capabilities | /state | /controls[/{cid}]
//   PUT .../radars/{id}/controls/{cid}
//   WS  .../radars/{id}/spokes                         (binary spoke stream)
// The spoke socket is the server's binary stream manager; this plugin
// feeds it with emitData('radars/{id}', frame), as mayara's plugin does.
//
// Off unless FAKE_RADAR=1 on the server container, so the plain dev
// stack and CI's WebKit leg keep a server without radars. The radar itself
// lives in radarProvider.mjs (ESM, loaded on start); this file is the CommonJS
// shim signalk-server requires.

const fs = require('fs');
const path = require('path');

const PLUGIN_ID = 'ona-fake-radar';
const DEFAULT_CAPTURE = path.join(__dirname, 'capture.spokes');

module.exports = function fakeRadarPlugin(app) {
    let radar = null;
    // Bumped by every start and stop. A start whose generation is no longer
    // current when its async import resolves was superseded (start, stop,
    // start), so only the latest start registers the provider and pumps.
    let generation = 0;

    function teardown() {
        if (radar === null) return;
        radar.stop();
        app.radarApi.unRegister(PLUGIN_ID);
        app.binaryStreamManager.cleanupStream(`radars/${radar.id}`);
        radar = null;
    }

    async function start(gen) {
        const { POWER, createFakeRadar, parseRadarConfig } = await import('./radarProvider.mjs');
        if (gen !== generation) return;
        // A second start without a stop replaces the running radar.
        teardown();
        const cfg = parseRadarConfig(process.env, DEFAULT_CAPTURE, (p) => fs.existsSync(p));
        radar = createFakeRadar(cfg, {
            readFile: (p) => new Uint8Array(fs.readFileSync(p)),
            getSelfPath: (p) => app.getSelfPath(p),
            emitFrame: (frame) => app.binaryStreamManager.emitData(
                `radars/${cfg.radarId}`, Buffer.from(frame.buffer, frame.byteOffset, frame.byteLength)),
            publish: (values) => app.handleMessage(PLUGIN_ID, { updates: [{ values }] }),
            now: () => performance.now(),
            wallClock: () => Date.now(),
            setInterval: (fn, ms) => setInterval(fn, ms),
            clearInterval: (h) => clearInterval(h),
            log: (message) => console.log(`[${PLUGIN_ID}] ${message}`),
        });
        app.radarApi.register(PLUGIN_ID, { name: 'Ona fake radar', methods: radar.methods });
        radar.start();
        const source = radar.capture
            ? `replaying ${cfg.capturePath} (${radar.capture.records.length} frames${radar.capture.truncated ? ', truncated tail dropped' : ''})`
            : 'synthetic scene';
        const power = cfg.power === POWER.transmit ? '' : `, started in ${cfg.power === POWER.standby ? 'standby' : 'off'}`;
        app.setPluginStatus(`Radar ${radar.id}: ${source}${power}`);
    }

    const plugin = {
        id: PLUGIN_ID,
        name: 'Ona fake radar',
        description: 'Development radar for OnaPlotter: synthetic or replayed spokes on the Radar API',
        schema: { type: 'object', properties: {} },
        // Settles when the latest start has run, failed or not.
        started: Promise.resolve(),
        start() {
            const gen = ++generation;
            if (process.env.FAKE_RADAR !== '1') {
                app.setPluginStatus('Idle: set FAKE_RADAR=1 on the server to serve the fake radar');
                return;
            }
            plugin.started = start(gen).catch((e) => {
                if (gen === generation) app.setPluginError(`Fake radar failed to start: ${e.message}`);
            });
        },
        stop() {
            generation++;
            teardown();
        },
    };
    return plugin;
};
