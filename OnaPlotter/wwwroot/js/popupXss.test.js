// Popup / label HTML builders must escape every server-supplied string.
// Names, callsigns and OSM tags come off the air or from third parties;
// Leaflet writes popup and tooltip content with innerHTML.
// Run with: node --test OnaPlotter/wwwroot/js/popupXss.test.js

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { buildSelfPopupHtml } from './ownBoatPopup.js';
import { buildAtonPopupHtml } from './atonLayer.js';
import { buildAisPopupHtml } from './aisLayer.js';
import { buildMarinePoiPopupHtml } from './marinePoiLayer.js';
import { vertexTooltipHtml } from './routeLayer.js';

const PAYLOAD = '<img src=x onerror=alert(1)>';
const ATTR_PAYLOAD = '" onmouseover="alert(1)';

// No raw tag and no attribute break-out survives.
function assertInert(html) {
    assert.ok(!html.includes('<img src=x'), `raw tag in: ${html}`);
    assert.ok(!html.includes('" onmouseover="'), `attribute break-out in: ${html}`);
}

describe('own-boat popup', () => {
    it('escapes MMSI and callsign from the SignalK feed', () => {
        const html = buildSelfPopupHtml({ lat: 54, lon: 11 }, PAYLOAD, PAYLOAD, () => 'flag.png');
        assertInert(html);
        assert.ok(html.includes('&lt;img src=x onerror=alert(1)&gt;'));
    });

    it('escapes the flag URL attribute', () => {
        const html = buildSelfPopupHtml({}, '211000000', null, () => `x${ATTR_PAYLOAD}`);
        assertInert(html);
    });

    it('renders a normal identity', () => {
        // Realistic: German yacht with MMSI and callsign.
        const html = buildSelfPopupHtml({ sogMs: 2.5 }, '211234560', 'DA1234', () => 'f.png');
        assert.ok(html.includes('<td>211234560</td>'));
        assert.ok(html.includes('<td>DA1234</td>'));
        assert.ok(html.includes('4.9 kn'));
    });

    it('prints the C# readout with its reference', () => {
        // Helm on magnetic: the popup reads magnetic while the icon is
        // drawn true.
        const html = buildSelfPopupHtml(
            { iconTrueRad: 1.92, readout: { heading: '100\u00b0M', cog: '95\u00b0T' } }, null, null, () => 'f.png');
        assert.ok(html.includes('<td>HDG</td><td>100\u00b0M</td>'));
        assert.ok(html.includes('<td>COG</td><td>95\u00b0T</td>'));
    });

    it('dashes the readout before the first frame', () => {
        const html = buildSelfPopupHtml({}, null, null, () => 'f.png');
        assert.ok(html.includes('<td>HDG</td><td>--\u00b0</td>'));
        assert.ok(html.includes('<td>COG</td><td>--\u00b0</td>'));
    });

    it('escapes the readout text', () => {
        assertInert(buildSelfPopupHtml({ readout: { heading: PAYLOAD, cog: PAYLOAD } }, null, null, () => 'f.png'));
    });

    it('omits identity rows while unknown', () => {
        const html = buildSelfPopupHtml({}, null, null, () => 'f.png');
        assert.ok(!html.includes('MMSI'));
        assert.ok(!html.includes('ais-popup-flag'));
    });
});

describe('AtoN popup', () => {
    it('escapes title, subtitle and detail', () => {
        assertInert(buildAtonPopupHtml({ title: PAYLOAD, subtitle: PAYLOAD, detail: PAYLOAD }));
    });
});

describe('AIS popup', () => {
    it('escapes every identity and COLREGS string', () => {
        const rec = {
            v: {
                context: `vessels.urn:mrn:imo:mmsi:${ATTR_PAYLOAD}`,
                lastAisSeen: '2026-05-17T11:42:13Z',
                colregsLabel: PAYLOAD, colregsRole: PAYLOAD, snoozable: true,
            },
            s: { title: PAYLOAD, subtitle: PAYLOAD, name: ATTR_PAYLOAD, mmsi: '' },
        };
        assertInert(buildAisPopupHtml(rec));
    });

    it('escapes the Unsnooze link of a snoozed boat', () => {
        const rec = {
            v: {
                context: `vessels.urn:mrn:imo:mmsi:${ATTR_PAYLOAD}`,
                lastAisSeen: '2026-05-17T11:42:13Z',
                snoozedUntil: '2026-05-17T11:52:13Z',
            },
            s: { title: 'X', name: ATTR_PAYLOAD, mmsi: '' },
        };
        assertInert(buildAisPopupHtml(rec));
    });

    it('prints C#\'s COG / HDG / BRG text with its reference, escaped', () => {
        const v = {
            context: 'vessels.urn:mrn:imo:mmsi:211234567', lastAisSeen: '2026-05-17T11:42:13Z',
            cogText: '170°M', headingText: '--°', bearingText: '350°M',
        };
        const html = buildAisPopupHtml({ v, s: { title: 'A', name: 'A', mmsi: '' } });
        assert.ok(html.includes('<td>COG</td><td>170°M</td>'));
        assert.ok(html.includes('<td>HDG</td><td>--°</td>'));
        assert.ok(html.includes('<td>BRG</td><td>350°M</td>'));
        assertInert(buildAisPopupHtml({ v: { ...v, cogText: PAYLOAD, bearingText: PAYLOAD }, s: { title: 'A', name: 'A', mmsi: '' } }));
    });

    it('dashes BRG without an own fix', () => {
        const v = { context: 'vessels.urn:mrn:imo:mmsi:211234567', lastAisSeen: '2026-05-17T11:42:13Z' };
        const html = buildAisPopupHtml({ v, s: { title: 'A', name: 'A', mmsi: '' } });
        assert.ok(html.includes('<td>BRG</td><td>--°</td>'));
    });
});

describe('AIS popup snooze row', () => {
    const base = { context: 'vessels.urn:mrn:imo:mmsi:211234567', lastAisSeen: '2026-05-17T11:42:13Z' };
    // No MMSI: the flag lookup needs a DOM.
    const s = { title: 'ALPHA', name: 'ALPHA', mmsi: '' };

    it('offers Snooze on a threatening boat', () => {
        const html = buildAisPopupHtml({ v: { ...base, snoozable: true }, s });
        assert.ok(html.includes('data-ona-snooze="1"'));
        assert.ok(!html.includes('data-ona-unsnooze'));
    });

    it('shows the snooze end and Unsnooze on a snoozed boat', () => {
        // Snoozed until 11:52 UTC; rendered in the tablet's local time.
        const until = '2026-05-17T11:52:13Z';
        const d = new Date(until);
        const hhmm = `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;
        const html = buildAisPopupHtml({ v: { ...base, snoozedUntil: until }, s });
        assert.ok(html.includes(`Snoozed until ${hhmm}`));
        assert.ok(html.includes('data-ona-unsnooze="1"'));
        assert.ok(!html.includes('data-ona-snooze="1"'));
    });

    it('shows neither on a quiet boat', () => {
        const html = buildAisPopupHtml({ v: { ...base }, s });
        assert.ok(!html.includes('snooze'));
    });
});

describe('marine POI popup', () => {
    it('escapes name, category and tags', () => {
        assertInert(buildMarinePoiPopupHtml({
            id: `n1${ATTR_PAYLOAD}`, name: PAYLOAD, category: PAYLOAD,
            tags: { operator: PAYLOAD },
        }));
    });

    it('drops a javascript: website link', () => {
        const html = buildMarinePoiPopupHtml({
            id: 'n1', category: 'marina', tags: { website: 'javascript:alert(1)' },
        });
        assert.ok(!html.includes('javascript:'));
        assert.ok(!html.includes('Website'));
    });

    it('keeps an https website link', () => {
        const html = buildMarinePoiPopupHtml({
            id: 'n1', category: 'marina', tags: { website: 'https://marina.example/' },
        });
        assert.ok(html.includes('href="https://marina.example/"'));
    });
});

// Saved-route vertex dots: bindTooltip writes innerHTML, and the point
// label comes from coordinatesMeta any Signal K client can write.
describe('vertexTooltipHtml', () => {
    it('escapes the point label', () => {
        const html = vertexTooltipHtml('Route', 0, '<img src=x onerror=alert(1)>');
        assert.equal(html, 'Route [1] · &lt;img src=x onerror=alert(1)&gt;');
    });

    it('without a label is the route name and number', () => {
        assert.equal(vertexTooltipHtml('Route', 2, null), 'Route [3]');
        assert.equal(vertexTooltipHtml('Route', 2, undefined), 'Route [3]');
        assert.equal(vertexTooltipHtml('Route', 2, ''), 'Route [3]');
    });

    it('an unnamed route falls back to WPT n', () => {
        assert.equal(vertexTooltipHtml('', 0, null), 'WPT 1');
        assert.equal(vertexTooltipHtml('', 0, 'Buoy A'), 'WPT 1 · Buoy A');
    });
});
