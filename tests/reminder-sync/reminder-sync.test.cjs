// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

// D4 page-module tests. Run from the repo root:
//   node --test tests/reminder-sync/reminder-sync.test.cjs
'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');

const modulePath = path.resolve(__dirname,
    '../../src/StudyLife.Client/wwwroot/js/reminder-sync.js');
const {
    createReminderSync, ENDPOINT, STORAGE_KEY, notifySessionEnded, autoStart,
    requestNativeStatus, previewNativeReminder, openNativeReminderSettings,
    listReminderDevices, revokeReminderDevice, syncNow, getNativeDeviceKey,
    disableNativeBackgroundSync, enableNativeBackgroundSync,
    upgradeNativeReminderChannels, openNative, scheduleDelayedTest,
    cancelDelayedTest, confirmTest
} = require(modulePath);

const flush = async () => {
    for (let i = 0; i < 8; i++) await new Promise(resolve => setImmediate(resolve));
};

function fakeBridge() {
    const listeners = [];
    const posted = [];
    return {
        posted,
        postMessage(text) { posted.push(JSON.parse(text)); },
        addEventListener(name, fn) { if (name === 'message') listeners.push(fn); },
        removeEventListener(name, fn) {
            const i = listeners.indexOf(fn);
            if (i >= 0) listeners.splice(i, 1);
        },
        dispatch(data) { for (const fn of [...listeners]) fn({ data }); },
        listenerCount() { return listeners.length; }
    };
}

function fakeTarget(extra) {
    const listeners = new Map();
    return Object.assign({
        addEventListener(name, fn) {
            if (!listeners.has(name)) listeners.set(name, []);
            listeners.get(name).push(fn);
        },
        removeEventListener(name, fn) {
            const list = listeners.get(name);
            if (!list) return;
            const i = list.indexOf(fn);
            if (i >= 0) list.splice(i, 1);
        },
        dispatch(name) { for (const fn of [...(listeners.get(name) || [])]) fn({}); },
        listenerCount(name) { return (listeners.get(name) || []).length; }
    }, extra || {});
}

function response(status, body) {
    const text = typeof body === 'string' ? body : JSON.stringify(body);
    return {
        status,
        ok: status >= 200 && status < 300,
        text: async () => text
    };
}

const SNAPSHOT = {
    schema: 1,
    accountScope: 'account:7',
    planVersion: 'v1-test',
    generatedAt: '2026-12-18T01:00:00Z',
    coverageStart: '2026-12-18T01:00:00Z',
    coverageEnd: '2027-01-01T01:00:00Z',
    occurrences: [],
    events: []
};

const DEVICE_KEY = '123e4567-e89b-12d3-a456-426614174000';
const DEVICE_TOKEN = 'srd_' + 'a'.repeat(43);
const DEVICES_ENDPOINT = '/api/reminder-sync/devices';
const DAY_MS = 24 * 60 * 60 * 1000;
const DEVICE_EXPIRES_UTC = '2027-01-17T00:00:00Z';

function setup(overrides) {
    const bridge = fakeBridge();
    const doc = fakeTarget({ visibilityState: 'visible' });
    const win = fakeTarget();
    const calls = [];
    let token = 'secret-session-token-xyz';
    const fetchImpl = async (url, init) => {
        calls.push({ url, init });
        return response(200, SNAPSHOT);
    };
    const options = Object.assign({
        bridge,
        doc,
        win,
        fetchImpl,
        getToken: () => token,
        timeoutMs: 0,
        periodMs: 0,
        minIntervalMs: 0
    }, overrides || {});
    const sync = createReminderSync(options);
    return { bridge, doc, win, calls, sync, setToken: t => { token = t; } };
}

test('browser without a native bridge does nothing (module exports only)', () => {
    const bridge = fakeBridge();
    let fetched = 0;
    const sync = createReminderSync({
        bridge: null,
        fetchImpl: async () => { fetched++; return response(200, SNAPSHOT); },
        getToken: () => 'token',
        doc: fakeTarget({ visibilityState: 'visible' }),
        win: fakeTarget(),
        timeoutMs: 0, periodMs: 0, minIntervalMs: 0
    });
    sync.start();
    assert.equal(fetched, 0);
    assert.equal(sync.getState().lastOutcome, null);
    assert.equal(STORAGE_KEY, 'studylife-session-token');
    assert.equal(ENDPOINT, '/api/reminder-sync/snapshot');
    assert.equal(typeof bridge.postMessage, 'function');
});

test('initial sync uses the existing token only as X-Session-Token header and posts the snapshot', async () => {
    const { bridge, calls, sync } = setup();
    sync.start();
    await flush();
    assert.equal(calls.length, 1);
    assert.equal(calls[0].url, '/api/reminder-sync/snapshot');
    assert.equal(calls[0].init.method, 'GET');
    assert.equal(calls[0].init.headers['X-Session-Token'], 'secret-session-token-xyz');
    assert.equal(calls[0].init.cache, 'no-store');
    assert.ok(!calls[0].url.includes('secret-session-token-xyz'));
    assert.equal(bridge.posted.length, 1);
    const message = bridge.posted[0];
    assert.equal(message.v, 1);
    assert.equal(message.type, 'snapshot');
    assert.deepEqual(message.snapshot, SNAPSHOT);
    assert.ok(!JSON.stringify(message).includes('secret-session-token-xyz'));
    assert.equal(sync.getState().lastOutcome, 'posted');
});

test('no token => no request at all', async () => {
    const { calls, doc, win, sync } = setup({ getToken: () => null });
    sync.start();
    doc.dispatch('visibilitychange');
    win.dispatch('online');
    await flush();
    assert.equal(calls.length, 0);
    await sync.syncNow();
    assert.equal(calls.length, 0);
});

test('401 ends the local plan, other HTTP errors only report a failure', async () => {
    const expired = setup({ fetchImpl: async () => response(401, '') });
    expired.sync.start();
    await flush();
    assert.deepEqual(expired.bridge.posted.map(m => m.type), ['session-ended']);
    assert.equal(expired.sync.getState().lastOutcome, 'session_ended');

    const broken = setup({ fetchImpl: async () => response(500, 'oops') });
    broken.sync.start();
    await flush();
    assert.equal(broken.bridge.posted[0].type, 'sync-failed');
    assert.equal(broken.bridge.posted[0].reason, 'http_500');

    const forbidden = setup({ fetchImpl: async () => response(403, '') });
    forbidden.sync.start();
    await flush();
    assert.equal(forbidden.bridge.posted[0].type, 'sync-failed');
    assert.equal(forbidden.bridge.posted[0].reason, 'http_403');
});

test('network errors report sync-failed(network) and keep the native plan untouched', async () => {
    const { bridge, sync } = setup({
        fetchImpl: async () => { throw new Error('offline'); }
    });
    sync.start();
    await flush();
    assert.equal(bridge.posted.length, 1);
    assert.equal(bridge.posted[0].type, 'sync-failed');
    assert.equal(bridge.posted[0].reason, 'network');
});

test('malformed, empty, oversized and non-object responses are rejected locally', async () => {
    const cases = [
        ['', 'snapshot_empty'],
        ['not-json', 'snapshot_json'],
        ['[1,2,3]', 'snapshot_shape'],
        ['"just-a-string"', 'snapshot_shape'],
        ['x'.repeat(640 * 1024 + 1), 'snapshot_too_large']
    ];
    for (const [body, reason] of cases) {
        const { bridge, sync } = setup({ fetchImpl: async () => response(200, body) });
        sync.start();
        await flush();
        assert.equal(bridge.posted.length, 1, body.length + ' bytes');
        assert.equal(bridge.posted[0].type, 'sync-failed', body.length + ' bytes');
        assert.equal(bridge.posted[0].reason, reason, body.length + ' bytes');
    }
});

test('an envelope that would exceed the native size limit is replaced by sync-failed', async () => {
    const baseLength = JSON.stringify(Object.assign({}, SNAPSHOT, { pad: '' })).length;
    const pad = 'x'.repeat(640 * 1024 - baseLength - 20);
    const big = Object.assign({}, SNAPSHOT, { pad });
    const text = JSON.stringify(big);
    assert.ok(text.length < 640 * 1024, 'response text stays under the response cap');
    assert.ok(JSON.stringify({ v: 1, type: 'snapshot', requestId: 1, snapshot: big }).length > 640 * 1024,
        'envelope crosses the bridge cap');
    const { bridge, sync } = setup({ fetchImpl: async () => response(200, text) });
    sync.start();
    await flush();
    assert.equal(bridge.posted.length, 1);
    assert.equal(bridge.posted[0].type, 'sync-failed');
    assert.equal(bridge.posted[0].reason, 'snapshot_too_large');
});

test('native sync-requested message forces a fetch; ack/rejected are remembered', async () => {
    const { bridge, calls, sync } = setup();
    sync.start();
    await flush();
    assert.equal(calls.length, 1);
    bridge.dispatch(JSON.stringify({ v: 1, type: 'sync-requested' }));
    await flush();
    assert.equal(calls.length, 2);
    assert.equal(bridge.posted.length, 2);
    bridge.dispatch(JSON.stringify({ v: 1, type: 'ack', code: 'applied', requestId: 2 }));
    assert.deepEqual(sync.getState().lastReply, { type: 'ack', code: 'applied' });
    assert.equal(sync.getState().lastOutcome, 'posted');
});

test('resume/online/focus trigger a sync; hidden visibility does not; stop detaches everything', async () => {
    const { bridge, calls, doc, win, sync } = setup();
    sync.start();
    await flush();
    assert.equal(calls.length, 1);
    doc.visibilityState = 'hidden';
    doc.dispatch('visibilitychange');
    await flush();
    assert.equal(calls.length, 1, 'hidden page must not poll/sync');
    doc.visibilityState = 'visible';
    doc.dispatch('visibilitychange');
    await flush();
    assert.equal(calls.length, 2);
    win.dispatch('pageshow');
    await flush();
    assert.equal(calls.length, 3);
    win.dispatch('focus');
    await flush();
    assert.equal(calls.length, 4);
    win.dispatch('online');
    await flush();
    assert.equal(calls.length, 5);

    sync.stop();
    assert.equal(doc.listenerCount('visibilitychange'), 0);
    assert.equal(win.listenerCount('online'), 0);
    assert.equal(win.listenerCount('pageshow'), 0);
    assert.equal(win.listenerCount('focus'), 0);
    assert.equal(bridge.listenerCount(), 0);
    doc.dispatch('visibilitychange');
    win.dispatch('online');
    bridge.dispatch(JSON.stringify({ v: 1, type: 'sync-requested' }));
    await flush();
    assert.equal(calls.length, 5, 'stopped controller ignores every trigger');
});

test('overlapping triggers are serialised and a forced request queues one follow-up', async () => {
    let release;
    let started = 0;
    const gate = new Promise(resolve => { release = resolve; });
    const { calls, sync } = setup({
        fetchImpl: async () => {
            calls.push({});
            started++;
            if (started === 1) await gate;
            return response(200, SNAPSHOT);
        }
    });
    const first = sync.syncNow();
    const second = sync.syncNow();
    const third = sync.syncNow();
    assert.equal(started, 1, 'only one in-flight request');
    release();
    await Promise.all([first, second, third]);
    await flush();
    assert.equal(started, 2, 'one queued follow-up after the in-flight request');
});

test('minimum interval throttles non-forced triggers but not explicit syncNow', async () => {
    const { calls, doc, win, sync } = setup({ minIntervalMs: 60_000 });
    sync.start();
    await flush();
    assert.equal(calls.length, 1);
    doc.dispatch('visibilitychange');
    win.dispatch('online');
    await flush();
    assert.equal(calls.length, 1, 'events inside the throttle window are ignored');
    await sync.syncNow();
    assert.equal(calls.length, 2, 'forced native request ignores the throttle');
});

test('low-frequency visible timer is registered and cleared on stop', async () => {
    let intervalFn = null;
    let intervalMs = null;
    let cleared = false;
    const { calls, sync } = setup({
        periodMs: 15 * 60 * 1000,
        setInterval: (fn, ms) => { intervalFn = fn; intervalMs = ms; return 42; },
        clearInterval: id => { cleared = id === 42; }
    });
    sync.start();
    await flush();
    assert.equal(intervalMs, 15 * 60 * 1000);
    assert.equal(typeof intervalFn, 'function');
    assert.equal(calls.length, 1);
    intervalFn();
    await flush();
    assert.equal(calls.length, 2);
    sync.stop();
    assert.equal(cleared, true);
});

test('explicit logout hook posts session-ended without touching the token or fetching', async () => {
    const bridge = fakeBridge();
    global.window = { StudyOSReminderBridge: bridge };
    try {
        assert.equal(notifySessionEnded(), true);
        assert.deepEqual(bridge.posted, [{ v: 1, type: 'session-ended', requestId: 0 }]);
        global.window = {};
        assert.equal(notifySessionEnded(), false);
    } finally {
        delete global.window;
    }
});

test('token is read at call time, so a sign-in on the same page starts syncing', async () => {
    let token = null;
    const { calls, win, sync } = setup({ getToken: () => token });
    sync.start();
    await flush();
    assert.equal(calls.length, 0);
    token = 'fresh-token';
    win.dispatch('focus');
    await flush();
    assert.equal(calls.length, 1);
    assert.equal(calls[0].init.headers['X-Session-Token'], 'fresh-token');
});

// ------------------------------------------------------------------ D7 bridge / device credential tests

test('device credential onboarding registers once via the session-authenticated same-origin endpoint', async () => {
    const bridge = fakeBridge();
    const calls = [];
    const devicesPayload = {
        id: 12, deviceKey: DEVICE_KEY, label: 'StudyOS Android', platform: 'android',
        scope: 'reminder_snapshot_read', token: DEVICE_TOKEN,
        createdAtUtc: '2026-12-18T00:00:00Z', expiresAtUtc: DEVICE_EXPIRES_UTC,
        lastUsedAtUtc: null, revokedAtUtc: null
    };
    const sync = createReminderSync({
        bridge,
        doc: fakeTarget({ visibilityState: 'visible' }),
        win: fakeTarget(),
        fetchImpl: async (url, init) => {
            calls.push({ url, init });
            if (url === DEVICES_ENDPOINT) return response(200, devicesPayload);
            return response(200, SNAPSHOT);
        },
        getToken: () => 'secret-session-token-xyz',
        timeoutMs: 0, periodMs: 0, minIntervalMs: 0, deviceCredentials: true
    });
    sync.start();
    await flush();
    const keyRequest = bridge.posted.find(m => m.type === 'device-key-requested');
    assert.ok(keyRequest, 'device-key-requested is sent when enabled');
    assert.equal(typeof keyRequest.requestId, 'number');
    assert.ok(bridge.posted.some(m => m.type === 'snapshot'), 'snapshot sync starts independently');

    bridge.dispatch(JSON.stringify({
        v: 1, type: 'device-key', requestId: keyRequest.requestId, deviceKey: DEVICE_KEY,
        hasCredential: false, credentialExpiresAtEpochMs: null, backgroundScheduled: false
    }));
    await flush();

    const deviceCalls = calls.filter(c => c.url === DEVICES_ENDPOINT);
    assert.equal(deviceCalls.length, 1, 'registration is attempted once');
    const post = deviceCalls[0];
    assert.equal(post.init.method, 'POST');
    assert.equal(post.init.headers['Accept'], 'application/json');
    assert.equal(post.init.headers['Content-Type'], 'application/json');
    assert.equal(post.init.headers['X-Session-Token'], 'secret-session-token-xyz');
    assert.equal(post.init.credentials, 'same-origin');
    assert.equal(post.init.cache, 'no-store');
    assert.ok(!post.url.includes('secret-session-token-xyz'));
    assert.deepEqual(JSON.parse(post.init.body), {
        deviceKey: DEVICE_KEY, label: 'StudyOS Android', platform: 'android'
    });

    const credential = bridge.posted.find(m => m.type === 'device-credential');
    assert.ok(credential, 'validated credential is forwarded to native');
    assert.equal(credential.token, DEVICE_TOKEN);
    assert.equal(credential.expiresAtEpochMs, Date.parse(DEVICE_EXPIRES_UTC));
    assert.equal(typeof credential.requestId, 'number');
    assert.ok(!JSON.stringify(bridge.posted).includes('secret-session-token-xyz'),
        'the session token never crosses the bridge');
    assert.equal(sync.getState().lastReply, null, 'device-key is not handled as an ack');
});

test('existing native credential is reused unless missing or expiring within seven days', async () => {
    const NOW = 1_800_000_000_000;

    async function countRegistrations(keyFields) {
        const bridge = fakeBridge();
        let deviceCalls = 0;
        const sync = createReminderSync({
            bridge,
            doc: fakeTarget({ visibilityState: 'visible' }),
            win: fakeTarget(),
            fetchImpl: async (url) => {
                if (url === DEVICES_ENDPOINT) {
                    deviceCalls++;
                    return response(200, { token: DEVICE_TOKEN, expiresAtUtc: DEVICE_EXPIRES_UTC });
                }
                return response(200, SNAPSHOT);
            },
            getToken: () => 'secret-session-token-xyz',
            now: () => NOW,
            timeoutMs: 0, periodMs: 0, minIntervalMs: 0, deviceCredentials: true,
            requestTimeoutMs: 200
        });
        sync.start();
        await flush();
        const keyRequest = bridge.posted.find(m => m.type === 'device-key-requested');
        bridge.dispatch(JSON.stringify(Object.assign({
            v: 1, type: 'device-key', requestId: keyRequest.requestId,
            deviceKey: DEVICE_KEY, backgroundScheduled: true
        }, keyFields)));
        await flush();
        sync.stop();
        return deviceCalls;
    }

    assert.equal(await countRegistrations({
        hasCredential: true, credentialExpiresAtEpochMs: NOW + 8 * DAY_MS
    }), 0, 'valid credential beyond the refresh window must not be re-registered');
    assert.equal(await countRegistrations({
        hasCredential: true, credentialExpiresAtEpochMs: NOW + 6 * DAY_MS
    }), 1, 'credential expiring within seven days is renewed');
    assert.equal(await countRegistrations({
        hasCredential: true, credentialExpiresAtEpochMs: null
    }), 1, 'missing expiry is renewed');
    assert.equal(await countRegistrations({
        hasCredential: false, credentialExpiresAtEpochMs: NOW + 100 * DAY_MS
    }), 1, 'absent credential is registered');
});

test('device registration failures stay silent and never block or loop snapshot sync', async () => {
    const modes = ['http500', 'bad_token', 'bad_expiry', 'nonjson', 'network'];
    for (const mode of modes) {
        const bridge = fakeBridge();
        let deviceCalls = 0;
        const sync = createReminderSync({
            bridge,
            doc: fakeTarget({ visibilityState: 'visible' }),
            win: fakeTarget(),
            fetchImpl: async (url) => {
                if (url === DEVICES_ENDPOINT) {
                    deviceCalls++;
                    if (mode === 'http500') return response(500, 'oops');
                    if (mode === 'bad_token') return response(200, { token: 'not-srd', expiresAtUtc: DEVICE_EXPIRES_UTC });
                    if (mode === 'bad_expiry') return response(200, { token: DEVICE_TOKEN, expiresAtUtc: 'not-a-date' });
                    if (mode === 'nonjson') return response(200, 'not-json');
                    throw new Error('offline');
                }
                return response(200, SNAPSHOT);
            },
            getToken: () => 'secret-session-token-xyz',
            timeoutMs: 0, periodMs: 0, minIntervalMs: 0, deviceCredentials: true,
            requestTimeoutMs: 200
        });
        sync.start();
        await flush();
        const keyRequest = bridge.posted.find(m => m.type === 'device-key-requested');
        bridge.dispatch(JSON.stringify({
            v: 1, type: 'device-key', requestId: keyRequest.requestId, deviceKey: DEVICE_KEY,
            hasCredential: false, credentialExpiresAtEpochMs: null, backgroundScheduled: false
        }));
        await flush();
        assert.equal(deviceCalls, 1, mode + ': one attempt only');
        assert.equal(bridge.posted.filter(m => m.type === 'device-credential').length, 0, mode);
        assert.equal(bridge.posted.filter(m => m.type === 'sync-failed').length, 0, mode);
        assert.ok(bridge.posted.some(m => m.type === 'snapshot'), mode + ': snapshot still posted');
        assert.equal(sync.getState().lastOutcome, 'posted', mode);
        sync.stop();
    }
});

test('native-status resolves by requestId, is not treated as an ack, and accepts >2 KiB status objects', async () => {
    const { bridge, sync } = setup({ requestTimeoutMs: 500 });
    sync.start();
    await flush();
    let resolved;
    const pending = sync.requestNativeStatus().then(value => { resolved = value; return value; });
    const request = bridge.posted[bridge.posted.length - 1];
    assert.equal(request.type, 'status-requested');
    assert.equal(typeof request.requestId, 'number');

    bridge.dispatch(JSON.stringify({
        v: 1, type: 'native-status', requestId: request.requestId + 1000, status: { ignored: true }
    }));
    await flush();
    assert.equal(resolved, undefined, 'a mismatched requestId must not resolve');

    const status = {
        native: { pendingCount: 1, gaps: [] },
        sync: { planVersion: 'v1', active: true, expired: false },
        background: { scheduled: true, credentialPresent: true },
        audibility: { verified: false, evidenceLevel: 'registration_and_delivery_only' },
        pad: 'x'.repeat(5000)
    };
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'native-status', requestId: request.requestId, status
    }));
    assert.deepEqual(await pending, status);
    assert.equal(sync.getState().lastReply, null, 'native-status is not an ack');

    bridge.dispatch(JSON.stringify({ v: 1, type: 'ack', code: 'applied', requestId: 99999 }));
    assert.deepEqual(sync.getState().lastReply, { type: 'ack', code: 'applied' });
    bridge.dispatch(JSON.stringify({ v: 1, type: 'device-key', requestId: 99998, deviceKey: DEVICE_KEY }));
    assert.deepEqual(sync.getState().lastReply, { type: 'ack', code: 'applied' });
});

test('preview and open-settings correlate acks and validate arguments locally', async () => {
    const { bridge, sync } = setup({ requestTimeoutMs: 500 });
    sync.start();
    await flush();

    const beforeInvalid = bridge.posted.length;
    assert.equal(await sync.previewNativeReminder('bogus'), false);
    assert.equal(await sync.previewNativeReminder(null), false);
    assert.equal(bridge.posted.length, beforeInvalid, 'invalid preview types send nothing');

    const previewPromise = sync.previewNativeReminder('preparation');
    const previewRequest = bridge.posted[bridge.posted.length - 1];
    assert.equal(previewRequest.type, 'preview');
    assert.equal(previewRequest.reminderType, 'preparation');
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'ack', code: 'posted', requestId: previewRequest.requestId + 1
    }));
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'ack', code: 'posted', requestId: previewRequest.requestId
    }));
    assert.equal(await previewPromise, true);

    const secondPreview = sync.previewNativeReminder('lunch_end');
    const secondRequest = bridge.posted[bridge.posted.length - 1];
    assert.equal(secondRequest.reminderType, 'lunch_end');
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'ack', code: 'not_posted', requestId: secondRequest.requestId
    }));
    assert.equal(await secondPreview, false);

    assert.equal(await sync.openNativeReminderSettings('format_disk'), null);
    const settingsPromise = sync.openNativeReminderSettings('battery_optimization');
    const settingsRequest = bridge.posted[bridge.posted.length - 1];
    assert.equal(settingsRequest.type, 'open-settings');
    assert.equal(settingsRequest.target, 'battery_optimization');
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'ack', code: 'opened', requestId: settingsRequest.requestId
    }));
    assert.equal(await settingsPromise, 'opened');

    const rejectedSettings = sync.openNativeReminderSettings('notifications');
    const rejectedRequest = bridge.posted[bridge.posted.length - 1];
    assert.equal(rejectedRequest.target, 'notifications');
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'rejected', code: 'settings_target', requestId: rejectedRequest.requestId
    }));
    assert.equal(await rejectedSettings, null);
});

test('status/preview/settings time out neutrally when native never answers', async () => {
    const bridge = fakeBridge();
    const sync = createReminderSync({
        bridge,
        doc: fakeTarget({ visibilityState: 'visible' }),
        win: fakeTarget(),
        fetchImpl: async () => response(200, SNAPSHOT),
        getToken: () => 'secret-session-token-xyz',
        timeoutMs: 0, periodMs: 0, minIntervalMs: 0, requestTimeoutMs: 10
    });
    sync.start();
    await flush();
    assert.equal(await sync.requestNativeStatus(), null);
    assert.equal(await sync.previewNativeReminder('class_start'), false);
    assert.equal(await sync.openNativeReminderSettings('notifications'), null);
    sync.stop();
});

test('exported APIs are neutral without a bridge and an ordinary browser autoStart never registers', async () => {
    let fetched = 0;
    let scheduled = 0;
    assert.equal(await requestNativeStatus(), null);
    assert.equal(await previewNativeReminder('class_start'), false);
    assert.equal(await openNativeReminderSettings('notifications'), null);

    global.window = {
        document: {
            readyState: 'complete', visibilityState: 'visible',
            addEventListener() {}, removeEventListener() {}
        },
        fetch: async () => { fetched++; return response(200, SNAPSHOT); },
        setTimeout: () => { scheduled++; return 1; },
        addEventListener() {}, removeEventListener() {}
    };
    try {
        assert.equal(autoStart(), null);
        assert.equal(fetched, 0, 'no bridge: zero requests');
        assert.equal(global.window.StudyOSReminderSyncController, undefined, 'no controller is created');
        assert.equal(scheduled, 1, 'only the existing delayed bridge discovery is scheduled');
    } finally {
        delete global.window;
    }
});

test('window StudyOSReminderSync callbacks delegate to the active controller', async () => {
    const { bridge, sync } = setup({ requestTimeoutMs: 500 });
    sync.start();
    await flush();
    global.window = { StudyOSReminderSyncController: sync };
    try {
        const statusPromise = requestNativeStatus();
        const statusRequest = bridge.posted[bridge.posted.length - 1];
        assert.equal(statusRequest.type, 'status-requested');
        bridge.dispatch(JSON.stringify({
            v: 1, type: 'native-status', requestId: statusRequest.requestId, status: { ok: true }
        }));
        assert.deepEqual(await statusPromise, { ok: true });

        const previewPromise = previewNativeReminder('wrap_up');
        const previewRequest = bridge.posted[bridge.posted.length - 1];
        assert.equal(previewRequest.type, 'preview');
        bridge.dispatch(JSON.stringify({
            v: 1, type: 'ack', code: 'not_posted', requestId: previewRequest.requestId
        }));
        assert.equal(await previewPromise, false);

        const settingsPromise = openNativeReminderSettings('core_channel');
        const settingsRequest = bridge.posted[bridge.posted.length - 1];
        assert.equal(settingsRequest.type, 'open-settings');
        assert.equal(settingsRequest.target, 'core_channel');
        bridge.dispatch(JSON.stringify({
            v: 1, type: 'ack', code: 'opened', requestId: settingsRequest.requestId
        }));
        assert.equal(await settingsPromise, 'opened');
    } finally {
        delete global.window;
        sync.stop();
    }
});

test('autoStart enables one device credential request when the bridge exists', async () => {
    const bridge = fakeBridge();
    let fetched = 0;
    const win = fakeTarget({
        document: fakeTarget({ visibilityState: 'visible' }),
        localStorage: { getItem: key => (key === STORAGE_KEY ? 'secret-session-token-xyz' : null) },
        fetch: async () => { fetched++; return response(200, SNAPSHOT); },
        StudyOSReminderBridge: bridge
    });
    global.window = win;
    try {
        const sync = autoStart();
        assert.ok(sync);
        assert.equal(global.window.StudyOSReminderSyncController, sync);
        await flush();
        const types = bridge.posted.map(m => m.type);
        assert.ok(types.includes('device-key-requested'));
        assert.ok(types.includes('snapshot'));
        assert.equal(fetched, 1);

        const keyRequest = bridge.posted.find(m => m.type === 'device-key-requested');
        bridge.dispatch(JSON.stringify({
            v: 1, type: 'device-key', requestId: keyRequest.requestId, deviceKey: DEVICE_KEY,
            hasCredential: true, credentialExpiresAtEpochMs: Date.now() + 8 * DAY_MS,
            backgroundScheduled: true
        }));
        await flush();
        assert.equal(fetched, 1, 'a valid existing credential causes no extra request');
        sync.stop();
    } finally {
        delete global.window;
    }
});

test('logout envelope carries no credential and stops pending native requests', async () => {
    const bridge = fakeBridge();
    let deviceCalls = 0;
    const sync = createReminderSync({
        bridge,
        doc: fakeTarget({ visibilityState: 'visible' }),
        win: fakeTarget(),
        fetchImpl: async (url) => {
            if (url === DEVICES_ENDPOINT) {
                deviceCalls++;
                return response(200, { token: DEVICE_TOKEN, expiresAtUtc: DEVICE_EXPIRES_UTC });
            }
            return response(200, SNAPSHOT);
        },
        getToken: () => 'secret-session-token-xyz',
        timeoutMs: 0, periodMs: 0, minIntervalMs: 0, deviceCredentials: true,
        requestTimeoutMs: 500
    });
    sync.start();
    await flush();
    const pendingStatus = sync.requestNativeStatus();
    global.window = { StudyOSReminderBridge: bridge, StudyOSReminderSyncController: sync };
    try {
        assert.equal(notifySessionEnded(), true);
        assert.deepEqual(bridge.posted[bridge.posted.length - 1],
            { v: 1, type: 'session-ended', requestId: 0 });
        assert.equal(await pendingStatus, null, 'pending requests resolve and stop on logout');
        const wire = JSON.stringify(bridge.posted);
        assert.ok(!wire.includes('secret-session-token-xyz'));
        assert.ok(!wire.includes(DEVICE_TOKEN));
        assert.equal(deviceCalls, 0, 'logout does not make any extra registration request');
        assert.equal(bridge.listenerCount(), 0);
    } finally {
        delete global.window;
    }
});

test('U4: explicit background opt-out suppresses automatic registration on page load', async () => {
    const bridge = fakeBridge();
    let deviceCalls = 0;
    const sync = createReminderSync({
        bridge,
        doc: fakeTarget({ visibilityState: 'visible' }),
        win: fakeTarget(),
        fetchImpl: async (url) => {
            if (url === DEVICES_ENDPOINT) {
                deviceCalls++;
                return response(200, { token: DEVICE_TOKEN, expiresAtUtc: DEVICE_EXPIRES_UTC });
            }
            return response(200, SNAPSHOT);
        },
        getToken: () => 'secret-session-token-xyz',
        timeoutMs: 0, periodMs: 0, minIntervalMs: 0, deviceCredentials: true,
        requestTimeoutMs: 500
    });
    sync.start();
    await flush();
    const keyRequest = bridge.posted.find(m => m.type === 'device-key-requested');
    assert.ok(keyRequest);
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'device-key', requestId: keyRequest.requestId, deviceKey: DEVICE_KEY,
        hasCredential: false, credentialExpiresAtEpochMs: null, backgroundScheduled: false,
        backgroundDisabled: true
    }));
    await flush();
    assert.equal(deviceCalls, 0, 'revoked background sync must not auto-register again');
    sync.stop();
});

test('U4: disable, re-enable, credential ack and channel upgrade round-trip through the bridge', async () => {
    const calls = [];
    const { bridge, sync } = setup({
        requestTimeoutMs: 500,
        fetchImpl: async (url, init) => {
            calls.push({ url, init });
            if (url === DEVICES_ENDPOINT) {
                return response(200, {
                    token: DEVICE_TOKEN, expiresAtUtc: DEVICE_EXPIRES_UTC
                });
            }
            return response(200, SNAPSHOT);
        }
    });
    sync.start();
    await flush();
    assert.equal(calls.length, 1);

    const disablePromise = sync.disableBackgroundSync();
    const disableRequest = bridge.posted[bridge.posted.length - 1];
    assert.equal(disableRequest.type, 'background-disable');
    assert.equal(typeof disableRequest.requestId, 'number');
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'ack', code: 'disabled', requestId: disableRequest.requestId
    }));
    assert.equal(await disablePromise, true);

    const enablePromise = sync.enableBackgroundSync();
    const enableRequest = bridge.posted[bridge.posted.length - 1];
    assert.equal(enableRequest.type, 'background-enable');
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'ack', code: 'enabled', requestId: enableRequest.requestId
    }));
    await flush();
    const keyRequest = bridge.posted[bridge.posted.length - 1];
    assert.equal(keyRequest.type, 'device-key-requested');
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'device-key', requestId: keyRequest.requestId, deviceKey: DEVICE_KEY,
        hasCredential: false, credentialExpiresAtEpochMs: null, backgroundScheduled: false,
        backgroundDisabled: false
    }));
    await flush();
    const credential = bridge.posted.find(m => m.type === 'device-credential');
    assert.ok(credential, 'enabling registers a fresh credential with the session token');
    assert.equal(credential.token, DEVICE_TOKEN);
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'ack', code: 'credential_stored', requestId: credential.requestId
    }));
    await flush();
    assert.equal(await enablePromise, true);
    assert.ok(calls.some(c => c.url === DEVICES_ENDPOINT && c.init.method === 'POST'));
    assert.equal(calls.filter(c => c.url === ENDPOINT).length, 2,
        'enabling triggers one fresh snapshot sync');

    const upgradePromise = sync.upgradeChannels();
    const upgradeRequest = bridge.posted[bridge.posted.length - 1];
    assert.equal(upgradeRequest.type, 'channel-upgrade');
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'ack', code: 'channels_upgraded', requestId: upgradeRequest.requestId
    }));
    assert.equal(await upgradePromise, true);

    const failedUpgrade = sync.upgradeChannels();
    const failedRequest = bridge.posted[bridge.posted.length - 1];
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'ack', code: 'upgrade_failed', requestId: failedRequest.requestId
    }));
    assert.equal(await failedUpgrade, false);
    sync.stop();
});

test('U4: device list and revoke use the session token only in headers and return safe metadata', async () => {
    const requests = [];
    let nextResponse = response(200, [
        {
            id: 12, deviceKey: DEVICE_KEY, label: 'StudyOS Android', platform: 'android',
            scope: 'reminder_snapshot_read', token: DEVICE_TOKEN, tokenHash: 'secret-hash',
            createdAtUtc: '2026-12-18T00:00:00Z', lastUsedAtUtc: null,
            expiresAtUtc: DEVICE_EXPIRES_UTC, revokedAtUtc: null, active: true,
            extra: { arbitrary: true }
        },
        { id: 13, deviceKey: 'x', label: '旧手机', platform: 'android', active: false },
        { label: 'missing id' },
        'garbage'
    ]);
    global.window = {
        localStorage: {
            getItem: key => (key === STORAGE_KEY ? 'secret-session-token-xyz' : null)
        },
        fetch: async (url, init) => {
            requests.push({ url, init });
            return nextResponse;
        }
    };
    try {
        const listed = await listReminderDevices();
        assert.equal(listed.ok, true);
        assert.equal(listed.devices.length, 2);
        assert.equal(requests[0].url, DEVICES_ENDPOINT);
        assert.equal(requests[0].init.method, 'GET');
        assert.equal(requests[0].init.headers['X-Session-Token'], 'secret-session-token-xyz');
        assert.equal(requests[0].init.credentials, 'same-origin');
        assert.deepEqual(Object.keys(listed.devices[0]).sort(), [
            'active', 'createdAtUtc', 'deviceKey', 'expiresAtUtc', 'id', 'label',
            'lastUsedAtUtc', 'platform', 'revokedAtUtc', 'scope'
        ]);
        assert.equal(listed.devices[0].token, undefined);
        assert.equal(listed.devices[0].tokenHash, undefined);
        assert.equal(listed.devices[0].extra, undefined);

        nextResponse = response(204, '');
        const revoked = await revokeReminderDevice(12);
        assert.deepEqual(revoked, { ok: true, status: 204 });
        assert.equal(requests[1].url, DEVICES_ENDPOINT + '/12');
        assert.equal(requests[1].init.method, 'DELETE');
        assert.equal(requests[1].init.headers['X-Session-Token'], 'secret-session-token-xyz');

        nextResponse = response(404, '');
        assert.equal((await revokeReminderDevice('13')).ok, false);
        nextResponse = response(401, '');
        const expired = await listReminderDevices();
        assert.equal(expired.ok, false);
        assert.equal(expired.reason, 'session_ended');
        const before = requests.length;
        assert.equal((await revokeReminderDevice('../../etc')).reason, 'invalid_id');
        assert.equal(requests.length, before, 'invalid ids never reach fetch');
    } finally {
        delete global.window;
    }
});

test('U4: exported U4 callbacks delegate to the active controller and stay neutral without one', async () => {
    assert.equal(await getNativeDeviceKey(), null);
    assert.equal(await disableNativeBackgroundSync(), false);
    assert.equal(await enableNativeBackgroundSync(), false);
    assert.equal(await upgradeNativeReminderChannels(), false);
    assert.equal(await syncNow(), null);
    const calls = [];
    global.window = {
        StudyOSReminderSyncController: {
            requestNativeStatus: async () => null,
            getDeviceKey: async () => ({ deviceKey: DEVICE_KEY }),
            disableBackgroundSync: async () => { calls.push('disable'); return true; },
            enableBackgroundSync: async () => { calls.push('enable'); return true; },
            upgradeChannels: async () => { calls.push('upgrade'); return true; },
            syncNow: async () => { calls.push('sync'); return 'done'; }
        }
    };
    try {
        assert.equal(await getNativeDeviceKey(), DEVICE_KEY);
        assert.equal(await disableNativeBackgroundSync(), true);
        assert.equal(await enableNativeBackgroundSync(), true);
        assert.equal(await upgradeNativeReminderChannels(), true);
        assert.equal(await syncNow(), 'done');
        assert.deepEqual(calls, ['disable', 'enable', 'upgrade', 'sync']);
    } finally {
        delete global.window;
    }
});

test('Android redesign: openNative validates targets and correlates opened/unsupported/failed', async () => {
    const { bridge, sync } = setup({ requestTimeoutMs: 500 });
    sync.start();
    await flush();

    const beforeInvalid = bridge.posted.length;
    for (const target of ['battery_optimization', 'toString', '__proto__', null, 7, undefined]) {
        assert.equal(await sync.openNative(target), 'unsupported');
    }
    assert.equal(bridge.posted.length, beforeInvalid, 'disallowed targets send nothing');

    const openedPromise = sync.openNative('app_info');
    const openedRequest = bridge.posted[bridge.posted.length - 1];
    assert.equal(openedRequest.v, 1);
    assert.equal(openedRequest.type, 'open-native');
    assert.equal(openedRequest.target, 'app_info');
    assert.equal(typeof openedRequest.requestId, 'number');

    // Wrong requestId, unknown type and wrong protocol must be ignored.
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'ack', code: 'failed', requestId: openedRequest.requestId + 1
    }));
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'other', code: 'failed', requestId: openedRequest.requestId
    }));
    bridge.dispatch(JSON.stringify({
        v: 2, type: 'ack', code: 'failed', requestId: openedRequest.requestId
    }));
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'ack', code: 'opened', requestId: openedRequest.requestId
    }));
    assert.equal(await openedPromise, 'opened');

    const startupPromise = sync.openNative('startup_background');
    const startupRequest = bridge.posted[bridge.posted.length - 1];
    assert.equal(startupRequest.type, 'open-native');
    assert.equal(startupRequest.target, 'startup_background');
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'rejected', code: 'failed', requestId: startupRequest.requestId
    }));
    assert.equal(await startupPromise, 'failed');
    assert.deepEqual(sync.getState().lastReply, { type: 'rejected', code: 'failed' });
    sync.stop();
});

test('Android redesign: delayed test scheduling validates 15/30/60 seconds and correlates acks', async () => {
    const { bridge, sync } = setup({ requestTimeoutMs: 500 });
    sync.start();
    await flush();

    const beforeInvalid = bridge.posted.length;
    for (const invalid of [0, 5, 31, 14, 61, -15, 15.5, NaN, Infinity, '15', '30', null, undefined]) {
        assert.equal(await sync.scheduleDelayedTest(invalid), 'unsupported_delay', String(invalid));
    }
    assert.equal(bridge.posted.length, beforeInvalid, 'disallowed delays send nothing');

    const first = sync.scheduleDelayedTest(15);
    const firstRequest = bridge.posted[bridge.posted.length - 1];
    assert.equal(firstRequest.type, 'delayed-test');
    assert.equal(firstRequest.delaySeconds, 15);
    const second = sync.scheduleDelayedTest(60);
    const secondRequest = bridge.posted[bridge.posted.length - 1];
    assert.equal(secondRequest.type, 'delayed-test');
    assert.equal(secondRequest.delaySeconds, 60);
    assert.notEqual(secondRequest.requestId, firstRequest.requestId);

    // Out-of-order replies correlate by requestId.
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'ack', code: 'scheduled', requestId: secondRequest.requestId
    }));
    assert.equal(await second, 'scheduled');
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'ack', code: 'scheduled', requestId: firstRequest.requestId
    }));
    assert.equal(await first, 'scheduled');

    for (const code of ['notifications_disabled', 'exact_alarm_denied', 'unsupported_delay', 'failed']) {
        const promise = sync.scheduleDelayedTest(30);
        const request = bridge.posted[bridge.posted.length - 1];
        assert.equal(request.delaySeconds, 30);
        bridge.dispatch(JSON.stringify({
            v: 1, type: 'rejected', code, requestId: request.requestId
        }));
        assert.equal(await promise, code);
    }
    sync.stop();
});

test('Android redesign: delayed cancel and explicit seen/heard confirmation round-trip', async () => {
    const { bridge, sync } = setup({ requestTimeoutMs: 500 });
    sync.start();
    await flush();

    const cancelPromise = sync.cancelDelayedTest();
    const cancelRequest = bridge.posted[bridge.posted.length - 1];
    assert.equal(cancelRequest.type, 'delayed-test-cancel');
    assert.equal('delaySeconds' in cancelRequest, false);
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'ack', code: 'cancelled', requestId: cancelRequest.requestId
    }));
    assert.equal(await cancelPromise, 'cancelled');
    for (const code of ['not_scheduled', 'failed']) {
        const promised = sync.cancelDelayedTest();
        const request = bridge.posted[bridge.posted.length - 1];
        bridge.dispatch(JSON.stringify({
            v: 1, type: 'ack', code, requestId: request.requestId
        }));
        assert.equal(await promised, code);
    }

    const beforeInvalid = bridge.posted.length;
    for (const invalid of ['saw', 'hearing', 'SEEN', '', null, undefined, 1]) {
        assert.equal(await sync.confirmTest(invalid), 'invalid_field', String(invalid));
    }
    assert.equal(bridge.posted.length, beforeInvalid, 'invalid fields send nothing');

    for (const [field, code] of [['seen', 'recorded'], ['heard', 'recorded'], ['heard', 'no_test']]) {
        const promise = sync.confirmTest(field);
        const request = bridge.posted[bridge.posted.length - 1];
        assert.equal(request.type, 'test-ack');
        assert.equal(request.field, field);
        bridge.dispatch(JSON.stringify({
            v: 1, type: 'ack', code, requestId: request.requestId
        }));
        assert.equal(await promise, code);
    }
    sync.stop();
});

test('Android redesign: new APIs stay unavailable without a bridge, time out, and stop cleanly', async () => {
    // No bridge: every new API resolves a clear unavailable code instead of throwing.
    const noBridge = createReminderSync({
        bridge: null,
        doc: fakeTarget({ visibilityState: 'visible' }),
        win: fakeTarget(),
        fetchImpl: async () => response(200, SNAPSHOT),
        getToken: () => 'secret-session-token-xyz',
        timeoutMs: 0, periodMs: 0, minIntervalMs: 0, requestTimeoutMs: 20
    });
    noBridge.start();
    assert.equal(await noBridge.openNative('app_info'), 'unavailable');
    assert.equal(await noBridge.scheduleDelayedTest(15), 'unavailable');
    assert.equal(await noBridge.cancelDelayedTest(), 'unavailable');
    assert.equal(await noBridge.confirmTest('seen'), 'unavailable');
    noBridge.stop();

    // A bridge whose postMessage throws synchronously also yields unavailable.
    const brokenBridge = {
        postMessage() { throw new Error('bridge gone'); },
        addEventListener() {}, removeEventListener() {}
    };
    const broken = createReminderSync({
        bridge: brokenBridge,
        doc: fakeTarget({ visibilityState: 'visible' }),
        win: fakeTarget(),
        fetchImpl: async () => response(200, SNAPSHOT),
        getToken: () => 'secret-session-token-xyz',
        timeoutMs: 0, periodMs: 0, minIntervalMs: 0, requestTimeoutMs: 20
    });
    assert.equal(await broken.openNative('app_info'), 'unavailable');
    assert.equal(await broken.scheduleDelayedTest(30), 'unavailable');
    assert.equal(await broken.cancelDelayedTest(), 'unavailable');
    assert.equal(await broken.confirmTest('heard'), 'unavailable');

    // Silent native: new requests time out with the explicit timeout code.
    const { sync } = setup({ requestTimeoutMs: 10 });
    sync.start();
    await flush();
    assert.equal(await sync.openNative('app_info'), 'timeout');
    assert.equal(await sync.scheduleDelayedTest(15), 'timeout');
    assert.equal(await sync.cancelDelayedTest(), 'timeout');
    assert.equal(await sync.confirmTest('seen'), 'timeout');

    // stop() resolves any still-pending new request as unavailable.
    const stoppedSync = createReminderSync({
        bridge: fakeBridge(), doc: fakeTarget({ visibilityState: 'visible' }), win: fakeTarget(),
        fetchImpl: async () => response(200, SNAPSHOT), getToken: () => 'token',
        timeoutMs: 0, periodMs: 0, minIntervalMs: 0, requestTimeoutMs: 500
    });
    stoppedSync.start();
    const pending = stoppedSync.openNative('app_info');
    stoppedSync.stop();
    assert.equal(await pending, 'unavailable');
});

test('Android redesign: exported new callbacks resolve unavailable without a controller and delegate when present', async () => {
    assert.equal(await openNative('app_info'), 'unavailable');
    assert.equal(await scheduleDelayedTest(15), 'unavailable');
    assert.equal(await cancelDelayedTest(), 'unavailable');
    assert.equal(await confirmTest('seen'), 'unavailable');

    const calls = [];
    global.window = {
        StudyOSReminderSyncController: {
            requestNativeStatus: async () => null,
            openNative: async target => { calls.push(['open', target]); return 'opened'; },
            scheduleDelayedTest: async seconds => { calls.push(['schedule', seconds]); return 'scheduled'; },
            cancelDelayedTest: async () => { calls.push(['cancel']); return 'cancelled'; },
            confirmTest: async field => { calls.push(['confirm', field]); return 'recorded'; }
        }
    };
    try {
        assert.equal(await openNative('startup_background'), 'opened');
        assert.equal(await scheduleDelayedTest(60), 'scheduled');
        assert.equal(await cancelDelayedTest(), 'cancelled');
        assert.equal(await confirmTest('heard'), 'recorded');
        assert.deepEqual(calls, [
            ['open', 'startup_background'], ['schedule', 60], ['cancel'], ['confirm', 'heard']
        ]);
    } finally {
        delete global.window;
    }
});

test('Android redesign: native-status keeps the nested test object and unknown messages never leak', async () => {
    const { bridge, sync } = setup({ requestTimeoutMs: 500 });
    sync.start();
    await flush();
    const promise = sync.requestNativeStatus();
    const request = bridge.posted[bridge.posted.length - 1];
    const status = {
        native: { postNotificationsGranted: true, notificationsEnabled: true, exactAlarmsAllowed: true },
        sync: { active: true, expired: false },
        background: { scheduled: true, credentialPresent: true, disabledByUser: false },
        test: {
            pending: false, delayedAtEpochMs: 1792292100000, delaySeconds: 30,
            lastKind: 'delayed', planAtEpochMs: 1792292130000, triggerAtEpochMs: 1792292130100,
            postedAtEpochMs: 1792292130200, systemActiveAtEpochMs: 1792292130300,
            userSawAtEpochMs: null, userHeardAtEpochMs: null,
            clickAtEpochMs: null, clickTarget: null, outcome: 'posted',
            notificationId: 7303, tag: 'studyos-test-delayed'
        }
    };
    bridge.dispatch(JSON.stringify({ v: 1, type: 'native-status', requestId: request.requestId, status }));
    assert.deepEqual(await promise, status);
    assert.equal(sync.getState().lastReply, null, 'native-status with nested test is not an ack');
    sync.stop();
});

test('reminder mode: explicit choice posts a strict envelope and resolves only its ack', async () => {
    const { bridge, sync } = setup({ requestTimeoutMs: 1000 });
    sync.start();
    await flush();

    // Invalid values are rejected locally and never reach the native bridge.
    assert.equal(await sync.setReminderMode('loud', 'always'), 'invalid_mode');
    assert.equal(await sync.setReminderMode('home', 'forever'), 'invalid_scope');
    assert.equal(await sync.setReminderMode(null, null), 'invalid_mode');
    const before = bridge.posted.length;

    const saved = sync.setReminderMode('library', 'today');
    const request = bridge.posted[bridge.posted.length - 1];
    assert.equal(bridge.posted.length, before + 1);
    assert.equal(request.v, 1);
    assert.equal(request.type, 'reminder-mode-set');
    assert.equal(request.mode, 'library');
    assert.equal(request.scope, 'today');
    assert.equal(typeof request.requestId, 'number');
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'ack', code: 'saved', requestId: request.requestId
    }));
    assert.equal(await saved, 'saved');

    const rejected = sync.setReminderMode('silent', 'always');
    const second = bridge.posted[bridge.posted.length - 1];
    assert.equal(second.type, 'reminder-mode-set');
    assert.equal(second.mode, 'silent');
    assert.equal(second.scope, 'always');
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'rejected', code: 'failed', requestId: second.requestId
    }));
    assert.equal(await rejected, 'failed');

    // A late answer to the first request must not resolve or duplicate the new choice.
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'ack', code: 'saved', requestId: request.requestId
    }));
    sync.stop();
});

test('reminder mode: status exposes effective native mode and never invents one', async () => {
    const { bridge, sync } = setup({ requestTimeoutMs: 1000 });
    sync.start();
    await flush();

    const promise = sync.requestNativeStatus();
    const request = bridge.posted[bridge.posted.length - 1];
    assert.equal(request.type, 'status-requested');
    bridge.dispatch(JSON.stringify({
        v: 1, type: 'native-status', requestId: request.requestId,
        status: {
            native: {
                reminderMode: {
                    mode: 'library', scope: 'today',
                    expiresAtEpochMs: 1797604800000, expiredOverride: false
                }
            }
        }
    }));
    const status = await promise;
    assert.equal(status.native.reminderMode.mode, 'library');
    assert.equal(status.native.reminderMode.scope, 'today');
    assert.equal(status.native.reminderMode.expiresAtEpochMs, 1797604800000);
    sync.stop();

    const second = setup({ requestTimeoutMs: 1000 });
    second.sync.start();
    await flush();
    const missing = second.sync.requestNativeStatus();
    const req2 = second.bridge.posted[second.bridge.posted.length - 1];
    second.bridge.dispatch(JSON.stringify({
        v: 1, type: 'native-status', requestId: req2.requestId,
        status: { native: {} }
    }));
    const oldStatus = await missing;
    assert.equal(oldStatus.native.reminderMode, undefined);
    second.sync.stop();
});
