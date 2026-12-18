// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only
//
// D4/D7 page side of the reminder sync bridge. D6 loads it once from the shared entry (after the
// native WebView has attached its WebMessageListener "StudyOSReminderBridge"). In an ordinary
// browser, or on a page without the native bridge, it does nothing at all.
//
// Security properties:
//  * the existing StudyOS session token (localStorage "studylife-session-token", the same value
//    the Blazor SessionHandler sends as X-Session-Token) is only ever put into the
//    X-Session-Token header of same-origin fetches to /api/reminder-sync/snapshot and (only from
//    the native bridge onboarding flow) POST /api/reminder-sync/devices;
//  * it is never sent through the bridge, appended to a URL, or logged; no other storage key,
//    cookie or credential is read;
//  * the native bridge may hand back a separate device credential (srd_...) which is forwarded to
//    the native side once and never logged, stored by the page, or written to the DOM;
//  * whatever the server returns is treated as data: only JSON object text under the size limit
//    is forwarded to the native bridge, which re-validates every field itself;
//  * no DOM, UI, timer state, study record or AI call is touched.
(function (root, factory) {
    if (typeof module === 'object' && module.exports) module.exports = factory();
    else root.StudyOSReminderSync = factory();
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
    'use strict';

    var PROTOCOL = 1;
    var STORAGE_KEY = 'studylife-session-token';
    var ENDPOINT = '/api/reminder-sync/snapshot';
    var DEVICES_ENDPOINT = '/api/reminder-sync/devices';
    var MAX_RESPONSE_CHARS = 640 * 1024;
    var DEFAULT_TIMEOUT_MS = 20000;
    var DEFAULT_REQUEST_TIMEOUT_MS = 3000;
    var DEFAULT_MIN_INTERVAL_MS = 5000;
    var DEFAULT_PERIOD_MS = 15 * 60 * 1000;
    var CREDENTIAL_REFRESH_MS = 7 * 24 * 60 * 60 * 1000;
    var DEVICE_TOKEN_PATTERN = /^srd_[A-Za-z0-9_-]{40,120}$/;
    var DEVICE_KEY_PATTERN = /^[A-Za-z0-9_-]{16,100}$/;
    var PREVIEW_TYPES = {
        class_start: true, class_end: true, wrap_up: true, preparation: true, lunch_end: true
    };
    var SETTINGS_TARGETS = {
        notifications: true, exact_alarms: true, core_channel: true, aux_channel: true,
        app_details: true, battery_optimization: true
    };
    var NATIVE_SHELL_TARGETS = {
        app_info: true, startup_background: true
    };
    var DELAYED_TEST_SECONDS = {
        15: true, 30: true, 60: true
    };
    var TEST_CONFIRM_FIELDS = {
        seen: true, heard: true
    };
    var REMINDER_MODES = {
        home: true, library: true, silent: true
    };
    var REMINDER_SCOPES = {
        always: true, today: true
    };
    var MESSAGE_UNAVAILABLE = 'unavailable';
    var MESSAGE_TIMEOUT = 'timeout';

    function hasOwn(map, key) {
        return typeof key === 'string' && Object.prototype.hasOwnProperty.call(map, key);
    }

    function safeGetToken(storage) {
        try {
            var token = storage && storage.getItem(STORAGE_KEY);
            return typeof token === 'string' && token.length > 0 && token.length <= 4096 ? token : null;
        } catch (e) {
            return null;
        }
    }

    /**
     * @param {object} options bridge, fetchImpl, getToken, doc, win, now, timers...
     *   deviceCredentials: when true (autoStart does this), ask native for its device key once and
     *   register a separate device credential through the session-authenticated same-origin
     *   endpoint when native has none or it expires within 7 days.
     * @returns {{start:Function, stop:Function, syncNow:Function, getState:Function,
     *   requestNativeStatus:Function, previewNativeReminder:Function,
     *   openNativeReminderSettings:Function, openNative:Function, scheduleDelayedTest:Function,
     *   cancelDelayedTest:Function, confirmTest:Function, setReminderMode:Function}}
     */
    function createReminderSync(options) {
        options = options || {};
        var bridge = options.bridge;
        var fetchImpl = options.fetchImpl;
        var getToken = options.getToken || function () { return null; };
        var doc = options.doc || (typeof document !== 'undefined' ? document : null);
        var win = options.win || (typeof window !== 'undefined' ? window : null);
        var now = options.now || function () { return Date.now(); };
        var setTimeoutImpl = options.setTimeout || setTimeout;
        var clearTimeoutImpl = options.clearTimeout || clearTimeout;
        var setIntervalImpl = options.setInterval || setInterval;
        var clearIntervalImpl = options.clearInterval || clearInterval;
        var timeoutMs = options.timeoutMs == null ? DEFAULT_TIMEOUT_MS : options.timeoutMs;
        var requestTimeoutMs = options.requestTimeoutMs == null
            ? DEFAULT_REQUEST_TIMEOUT_MS : options.requestTimeoutMs;
        var minIntervalMs = options.minIntervalMs == null ? DEFAULT_MIN_INTERVAL_MS : options.minIntervalMs;
        var periodMs = options.periodMs == null ? DEFAULT_PERIOD_MS : options.periodMs;
        var deviceCredentials = options.deviceCredentials === true;

        var started = false;
        var stopped = false;
        var busy = false;
        var queued = false;
        var inFlight = null;
        var lastAttemptAt = 0;
        var counter = 0;
        var periodTimer = null;
        var lastReply = null;
        var lastOutcome = null;
        var pending = {};
        var credentialRequested = false;
        var credentialBusy = false;

        function post(message) {
            if (!bridge || typeof bridge.postMessage !== 'function') return false;
            try {
                var text = JSON.stringify(message);
                if (text.length > MAX_RESPONSE_CHARS) {
                    message = { v: PROTOCOL, type: 'sync-failed', requestId: message.requestId || 0, reason: 'snapshot_too_large' };
                    text = JSON.stringify(message);
                }
                bridge.postMessage(text);
                return true;
            } catch (e) {
                return false;
            }
        }

        function removePending(requestId) {
            var entry = pending[requestId];
            if (!entry) return null;
            delete pending[requestId];
            if (entry.timer != null) {
                try { clearTimeoutImpl(entry.timer); } catch (e) { /* ignore */ }
            }
            return entry;
        }

        function resolvePending(requestId, value) {
            var entry = removePending(requestId);
            if (entry) entry.resolve(value);
        }

        function trackRequest(kind, requestId, fallback) {
            return new Promise(function (resolve) {
                var timer = null;
                if (requestTimeoutMs > 0) {
                    timer = setTimeoutImpl(function () {
                        var entry = pending[requestId];
                        if (!entry) return;
                        delete pending[requestId];
                        entry.resolve(fallback);
                    }, requestTimeoutMs);
                }
                pending[requestId] = {
                    kind: kind, resolve: resolve, fallback: fallback, timer: timer
                };
            });
        }

        function nextRequestId() {
            return ++counter;
        }

        function fail(requestId, reason) {
            lastOutcome = reason;
            post({ v: PROTOCOL, type: 'sync-failed', requestId: requestId, reason: reason });
        }

        function runOnce() {
            if (!bridge || typeof bridge.postMessage !== 'function') return Promise.resolve();
            var token = getToken();
            if (!token || !fetchImpl) return Promise.resolve();
            var requestId = ++counter;
            var controller = typeof AbortController !== 'undefined' ? new AbortController() : null;
            var timer = null;
            var headers = { 'Accept': 'application/json', 'X-Session-Token': token };
            var init = { method: 'GET', headers: headers, cache: 'no-store', credentials: 'same-origin' };
            if (controller) init.signal = controller.signal;
            if (timeoutMs > 0) {
                timer = setTimeoutImpl(function () { if (controller) controller.abort(); }, timeoutMs);
            }
            var request;
            try {
                request = Promise.resolve(fetchImpl(ENDPOINT, init));
            } catch (e) {
                request = Promise.reject(e);
            }
            return request.then(function (response) {
                if (!response) { fail(requestId, 'network'); return; }
                if (response.status === 401) {
                    lastOutcome = 'session_ended';
                    post({ v: PROTOCOL, type: 'session-ended', requestId: requestId });
                    return;
                }
                if (!response.ok) { fail(requestId, 'http_' + response.status); return; }
                return Promise.resolve(response.text()).then(function (text) {
                    if (typeof text !== 'string' || text.length === 0) { fail(requestId, 'snapshot_empty'); return; }
                    if (text.length > MAX_RESPONSE_CHARS) { fail(requestId, 'snapshot_too_large'); return; }
                    var snapshot;
                    try { snapshot = JSON.parse(text); } catch (e) { fail(requestId, 'snapshot_json'); return; }
                    if (!snapshot || typeof snapshot !== 'object' || Array.isArray(snapshot)) {
                        fail(requestId, 'snapshot_shape');
                        return;
                    }
                    lastOutcome = 'posted';
                    post({ v: PROTOCOL, type: 'snapshot', requestId: requestId, snapshot: snapshot });
                });
            }).catch(function (error) {
                var aborted = error && (error.name === 'AbortError' || error.code === 20);
                fail(requestId, aborted ? 'timeout' : 'network');
            }).then(function () {
                if (timer != null) clearTimeoutImpl(timer);
            });
        }

        function requestSync(force) {
            if (stopped) return Promise.resolve();
            if (busy) {
                if (force) queued = true;
                return inFlight || Promise.resolve();
            }
            var t = now();
            if (!force && lastAttemptAt > 0 && t - lastAttemptAt < minIntervalMs) return Promise.resolve();
            lastAttemptAt = t;
            busy = true;
            var p = runOnce().then(function () { busy = false; inFlight = null; }, function () { busy = false; inFlight = null; });
            inFlight = p;
            return p.then(function () {
                if (queued && !stopped) {
                    queued = false;
                    return requestSync(true);
                }
                return undefined;
            });
        }

        // ---------------------------------------------------------------- device credential onboarding

        function requestDeviceKey() {
            if (stopped || !bridge || typeof bridge.postMessage !== 'function') {
                return Promise.resolve(null);
            }
            var requestId = nextRequestId();
            var promise = trackRequest('device-key', requestId, null);
            if (!post({ v: PROTOCOL, type: 'device-key-requested', requestId: requestId })) {
                resolvePending(requestId, null);
                return Promise.resolve(null);
            }
            return promise;
        }

        /**
         * One silent attempt per page load. It never blocks snapshot sync and never reports a
         * failure to the page; a later page load can try again.
         */
        function ensureDeviceCredential() {
            if (!deviceCredentials || !bridge || stopped || credentialRequested) return Promise.resolve();
            credentialRequested = true;
            return requestDeviceKey().then(function (message) {
                if (stopped || !message || typeof message !== 'object') return;
                if (message.backgroundDisabled === true) {
                    // U4: the user explicitly revoked this device's background authorization in
                    // the reminder settings. Do not silently re-register on the next page load.
                    return;
                }
                var deviceKey = message.deviceKey;
                if (typeof deviceKey !== 'string' || !DEVICE_KEY_PATTERN.test(deviceKey)) return;
                var expiresAt = message.credentialExpiresAtEpochMs;
                var expiryValid = typeof expiresAt === 'number' && isFinite(expiresAt) && expiresAt > 0;
                if (message.hasCredential === true && expiryValid
                    && expiresAt - now() >= CREDENTIAL_REFRESH_MS) {
                    return; // native already has a valid credential that is not near expiry
                }
                return registerDeviceCredential(deviceKey);
            });
        }

        function registerDeviceCredential(deviceKey) {
            if (stopped || !bridge || typeof fetchImpl !== 'function' || credentialBusy) {
                return Promise.resolve(false);
            }
            var sessionToken = getToken();
            if (!sessionToken) return Promise.resolve(false);
            credentialBusy = true;
            var controller = typeof AbortController !== 'undefined' ? new AbortController() : null;
            var timer = null;
            if (timeoutMs > 0) {
                timer = setTimeoutImpl(function () { if (controller) controller.abort(); }, timeoutMs);
            }
            var headers = {
                'Accept': 'application/json',
                'Content-Type': 'application/json',
                'X-Session-Token': sessionToken
            };
            var init = {
                method: 'POST',
                headers: headers,
                body: JSON.stringify({ deviceKey: deviceKey, label: 'StudyOS Android', platform: 'android' }),
                credentials: 'same-origin',
                cache: 'no-store'
            };
            if (controller) init.signal = controller.signal;
            var request;
            try {
                request = Promise.resolve(fetchImpl(DEVICES_ENDPOINT, init));
            } catch (e) {
                request = Promise.reject(e);
            }
            return request.then(function (response) {
                if (!response || !response.ok) return false;
                return Promise.resolve(response.text()).then(function (text) {
                    if (typeof text !== 'string' || text.length === 0 || text.length > MAX_RESPONSE_CHARS) return false;
                    var payload;
                    try { payload = JSON.parse(text); } catch (e) { return false; }
                    if (!payload || typeof payload !== 'object' || Array.isArray(payload)) return false;
                    if (typeof payload.token !== 'string' || !DEVICE_TOKEN_PATTERN.test(payload.token)) return false;
                    if (typeof payload.expiresAtUtc !== 'string') return false;
                    var expiresAtMs = Date.parse(payload.expiresAtUtc);
                    if (!isFinite(expiresAtMs) || expiresAtMs <= 0) return false;
                    var credentialRequestId = nextRequestId();
                    var stored = trackRequest('credential', credentialRequestId, false);
                    if (!post({
                        v: PROTOCOL,
                        type: 'device-credential',
                        requestId: credentialRequestId,
                        token: payload.token,
                        expiresAtEpochMs: expiresAtMs
                    })) {
                        resolvePending(credentialRequestId, false);
                        return false;
                    }
                    return stored;
                });
            }).catch(function () {
                // Silent by design: no sync-failed message and no retry loop for registration.
                return false;
            }).then(function (storedResult) {
                if (timer != null) clearTimeoutImpl(timer);
                credentialBusy = false;
                return storedResult === true;
            });
        }

        // ---------------------------------------------------------------- request/response APIs

        function requestNativeStatus() {
            if (stopped || !bridge || typeof bridge.postMessage !== 'function') {
                return Promise.resolve(null);
            }
            var requestId = nextRequestId();
            var promise = trackRequest('status', requestId, null);
            if (!post({ v: PROTOCOL, type: 'status-requested', requestId: requestId })) {
                resolvePending(requestId, null);
                return Promise.resolve(null);
            }
            return promise;
        }

        function previewNativeReminder(type) {
            if (stopped || !bridge || typeof type !== 'string' || !PREVIEW_TYPES[type]) {
                return Promise.resolve(false);
            }
            var requestId = nextRequestId();
            var promise = trackRequest('preview', requestId, false);
            if (!post({ v: PROTOCOL, type: 'preview', requestId: requestId, reminderType: type })) {
                resolvePending(requestId, false);
                return Promise.resolve(false);
            }
            return promise;
        }

        function openNativeReminderSettings(target) {
            if (stopped || !bridge || typeof target !== 'string' || !SETTINGS_TARGETS[target]) {
                return Promise.resolve(null);
            }
            var requestId = nextRequestId();
            var promise = trackRequest('settings', requestId, null);
            if (!post({ v: PROTOCOL, type: 'open-settings', requestId: requestId, target: target })) {
                resolvePending(requestId, null);
                return Promise.resolve(null);
            }
            return promise;
        }

        // ---------------------------------------------------------------- native shell + test acknowledgements

        function requestAckCode(messageType, kind, payload) {
            if (stopped || !bridge || typeof bridge.postMessage !== 'function') {
                return Promise.resolve(MESSAGE_UNAVAILABLE);
            }
            var requestId = nextRequestId();
            var promise = trackRequest(kind, requestId, MESSAGE_TIMEOUT);
            var message = { v: PROTOCOL, type: messageType, requestId: requestId };
            if (payload) {
                for (var key in payload) {
                    if (hasOwn(payload, key)) message[key] = payload[key];
                }
            }
            if (!post(message)) {
                resolvePending(requestId, MESSAGE_UNAVAILABLE);
                return Promise.resolve(MESSAGE_UNAVAILABLE);
            }
            return promise;
        }

        /**
         * Ask the native shell to open one of its own overlay pages. Resolves the native code
         * (opened/unsupported/failed), or a client code (unavailable/timeout) when no answer can
         * be obtained. Never throws when the bridge is absent.
         */
        function openNative(target) {
            if (stopped || !bridge || typeof bridge.postMessage !== 'function') {
                return Promise.resolve(MESSAGE_UNAVAILABLE);
            }
            if (!hasOwn(NATIVE_SHELL_TARGETS, target)) {
                return Promise.resolve('unsupported');
            }
            return requestAckCode('open-native', 'open-native', { target: target });
        }

        /**
         * Schedule one delayed lock-screen test through the native scheduler. Only 15, 30 or 60
         * (numeric) are forwarded. Resolves scheduled or the native rejection code
         * (notifications_disabled/exact_alarm_denied/unsupported_delay/failed), or
         * unavailable/timeout without a bridge/answer.
         */
        function scheduleDelayedTest(seconds) {
            if (stopped || !bridge || typeof bridge.postMessage !== 'function') {
                return Promise.resolve(MESSAGE_UNAVAILABLE);
            }
            if (typeof seconds !== 'number' || !isFinite(seconds)
                || !hasOwn(DELAYED_TEST_SECONDS, String(seconds))) {
                return Promise.resolve('unsupported_delay');
            }
            return requestAckCode('delayed-test', 'delayed-test', { delaySeconds: seconds });
        }

        /** Cancel a pending delayed test. Resolves cancelled/not_scheduled/failed or unavailable/timeout. */
        function cancelDelayedTest() {
            if (stopped || !bridge || typeof bridge.postMessage !== 'function') {
                return Promise.resolve(MESSAGE_UNAVAILABLE);
            }
            return requestAckCode('delayed-test-cancel', 'delayed-test-cancel', null);
        }

        /**
         * Record an explicit user self-report for the last posted test notification. Only "seen"
         * and "heard" are forwarded; the page never guesses or auto-sets these fields. Resolves
         * recorded/no_test/invalid_field or unavailable/timeout.
         */
        function confirmTest(field) {
            if (stopped || !bridge || typeof bridge.postMessage !== 'function') {
                return Promise.resolve(MESSAGE_UNAVAILABLE);
            }
            if (!hasOwn(TEST_CONFIRM_FIELDS, field)) {
                return Promise.resolve('invalid_field');
            }
            return requestAckCode('test-ack', 'test-ack', { field: field });
        }

        /**
         * Persist one explicit mode/scope choice through the native bridge. Validation mirrors
         * the native whitelist; no audio is played here. Resolves saved or a safe rejection code.
         */
        function setReminderMode(mode, scope) {
            if (!hasOwn(REMINDER_MODES, mode)) return Promise.resolve('invalid_mode');
            if (!hasOwn(REMINDER_SCOPES, scope)) return Promise.resolve('invalid_scope');
            return requestAckCode('reminder-mode-set', 'reminder-mode',
                { mode: mode, scope: scope });
        }

        // ---------------------------------------------------------------- U4 controls

        function sendBooleanControl(messageType, kind) {
            if (stopped || !bridge || typeof bridge.postMessage !== 'function') {
                return Promise.resolve(false);
            }
            var requestId = nextRequestId();
            var promise = trackRequest(kind, requestId, false);
            if (!post({ v: PROTOCOL, type: messageType, requestId: requestId })) {
                resolvePending(requestId, false);
                return Promise.resolve(false);
            }
            return promise.then(function (value) { return value === true; });
        }

        function disableBackgroundSync() {
            return sendBooleanControl('background-disable', 'background-disable');
        }

        function enableBackgroundSync() {
            return sendBooleanControl('background-enable', 'background-enable')
                .then(function (enabled) {
                    if (!enabled) return false;
                    return requestDeviceKey().then(function (message) {
                        if (stopped || !message || typeof message !== 'object') return false;
                        if (message.backgroundDisabled === true) return false;
                        var deviceKey = message.deviceKey;
                        if (typeof deviceKey !== 'string' || !DEVICE_KEY_PATTERN.test(deviceKey)) {
                            return false;
                        }
                        return registerDeviceCredential(deviceKey)
                            .then(function (stored) {
                                if (!stored) return false;
                                return requestSync(true).then(function () { return true; });
                            });
                    });
                });
        }

        function upgradeChannels() {
            return sendBooleanControl('channel-upgrade', 'channel-upgrade');
        }

        function onNativeMessage(event) {
            var data = event && event.data;
            if (typeof data !== 'string' || data.length > MAX_RESPONSE_CHARS) return;
            try {
                var message = JSON.parse(data);
                if (!message || message.v !== PROTOCOL) return;
                if (message.type === 'sync-requested') {
                    requestSync(true);
                    return;
                }
                if (message.type === 'ack' || message.type === 'rejected') {
                    lastReply = { type: String(message.type), code: typeof message.code === 'string' ? message.code : '' };
                }
                var requestId = message.requestId;
                if (typeof requestId !== 'number' || !isFinite(requestId)) return;
                var entry = pending[requestId];
                if (!entry) return;
                if (message.type === 'device-key' && entry.kind === 'device-key') {
                    resolvePending(requestId, message);
                } else if (message.type === 'native-status' && entry.kind === 'status') {
                    var status = message.status;
                    resolvePending(requestId,
                        status && typeof status === 'object' && !Array.isArray(status) ? status : null);
                } else if ((message.type === 'ack' || message.type === 'rejected')
                    && entry.kind === 'device-key') {
                    resolvePending(requestId, null);
                } else if ((message.type === 'ack' || message.type === 'rejected')
                    && entry.kind === 'status') {
                    resolvePending(requestId, null);
                } else if ((message.type === 'ack' || message.type === 'rejected')
                    && entry.kind === 'preview') {
                    resolvePending(requestId,
                        message.type === 'ack' && message.code === 'posted');
                } else if ((message.type === 'ack' || message.type === 'rejected')
                    && entry.kind === 'settings') {
                    resolvePending(requestId,
                        message.type === 'ack' && typeof message.code === 'string'
                            ? message.code : null);
                } else if ((message.type === 'ack' || message.type === 'rejected')
                    && entry.kind === 'credential') {
                    resolvePending(requestId,
                        message.type === 'ack' && message.code === 'credential_stored');
                } else if ((message.type === 'ack' || message.type === 'rejected')
                    && entry.kind === 'background-disable') {
                    resolvePending(requestId,
                        message.type === 'ack' && message.code === 'disabled');
                } else if ((message.type === 'ack' || message.type === 'rejected')
                    && entry.kind === 'background-enable') {
                    resolvePending(requestId,
                        message.type === 'ack' && message.code === 'enabled');
                } else if ((message.type === 'ack' || message.type === 'rejected')
                    && entry.kind === 'channel-upgrade') {
                    resolvePending(requestId,
                        message.type === 'ack' && message.code === 'channels_upgraded');
                } else if ((message.type === 'ack' || message.type === 'rejected')
                    && (entry.kind === 'open-native' || entry.kind === 'delayed-test'
                        || entry.kind === 'delayed-test-cancel' || entry.kind === 'test-ack')) {
                    resolvePending(requestId,
                        typeof message.code === 'string' && message.code.length > 0
                            ? message.code : 'failed');
                } else if ((message.type === 'ack' || message.type === 'rejected')
                    && entry.kind === 'reminder-mode') {
                    resolvePending(requestId,
                        typeof message.code === 'string' && message.code.length > 0
                            ? message.code : 'failed');
                }
            } catch (e) {
                // Ignore malformed native replies; never reflect them into the page or logs.
            }
        }

        function visible() {
            return !doc || doc.visibilityState == null || doc.visibilityState === 'visible';
        }

        function onResume() {
            if (visible()) requestSync(false);
        }

        function onVisibility() {
            if (visible()) requestSync(false);
        }

        function onOnline() {
            requestSync(false);
        }

        function start() {
            if (started || stopped) return;
            started = true;
            if (bridge) {
                if (typeof bridge.addEventListener === 'function') bridge.addEventListener('message', onNativeMessage);
                else bridge.onmessage = onNativeMessage;
            }
            if (doc && typeof doc.addEventListener === 'function') {
                doc.addEventListener('visibilitychange', onVisibility);
            }
            if (win && typeof win.addEventListener === 'function') {
                win.addEventListener('pageshow', onResume);
                win.addEventListener('focus', onResume);
                win.addEventListener('online', onOnline);
            }
            if (periodMs > 0) {
                periodTimer = setIntervalImpl(function () {
                    if (visible()) requestSync(false);
                }, periodMs);
            }
            requestSync(true);
            if (deviceCredentials) ensureDeviceCredential();
        }

        function stop() {
            stopped = true;
            if (bridge) {
                if (typeof bridge.removeEventListener === 'function') bridge.removeEventListener('message', onNativeMessage);
                else if (bridge.onmessage === onNativeMessage) bridge.onmessage = null;
            }
            if (doc && typeof doc.removeEventListener === 'function') {
                doc.removeEventListener('visibilitychange', onVisibility);
            }
            if (win && typeof win.removeEventListener === 'function') {
                win.removeEventListener('pageshow', onResume);
                win.removeEventListener('focus', onResume);
                win.removeEventListener('online', onOnline);
            }
            if (periodTimer != null) clearIntervalImpl(periodTimer);
            periodTimer = null;
            for (var id in pending) {
                if (!Object.prototype.hasOwnProperty.call(pending, id)) continue;
                var entry = removePending(id);
                if (!entry) continue;
                if (entry.kind === 'open-native' || entry.kind === 'delayed-test'
                    || entry.kind === 'delayed-test-cancel' || entry.kind === 'test-ack'
                    || entry.kind === 'reminder-mode') {
                    entry.resolve(MESSAGE_UNAVAILABLE);
                } else {
                    entry.resolve(
                        entry.kind === 'preview' || entry.kind === 'credential'
                        || entry.kind === 'background-disable' || entry.kind === 'background-enable'
                        || entry.kind === 'channel-upgrade' ? false : null);
                }
            }
        }

        return {
            start: start,
            stop: stop,
            syncNow: function () { return requestSync(true); },
            requestNativeStatus: requestNativeStatus,
            previewNativeReminder: previewNativeReminder,
            openNativeReminderSettings: openNativeReminderSettings,
            openNative: openNative,
            scheduleDelayedTest: scheduleDelayedTest,
            cancelDelayedTest: cancelDelayedTest,
            confirmTest: confirmTest,
            setReminderMode: setReminderMode,
            getDeviceKey: requestDeviceKey,
            disableBackgroundSync: disableBackgroundSync,
            enableBackgroundSync: enableBackgroundSync,
            upgradeChannels: upgradeChannels,
            getState: function () {
                return { busy: busy, lastAttemptAt: lastAttemptAt, lastOutcome: lastOutcome, lastReply: lastReply };
            }
        };
    }

    function autoStart() {
        if (typeof window === 'undefined' || !window.document || typeof window.fetch !== 'function') return null;
        var attempts = 0;
        function tryStart() {
            var bridge = window.StudyOSReminderBridge;
            if (!bridge || typeof bridge.postMessage !== 'function') {
                if (++attempts < 20 && typeof window.setTimeout === 'function') {
                    window.setTimeout(tryStart, 1500);
                }
                return;
            }
            var sync = createReminderSync({
                bridge: bridge,
                fetchImpl: window.fetch.bind(window),
                getToken: function () { return safeGetToken(window.localStorage); },
                doc: window.document,
                win: window,
                deviceCredentials: true
            });
            window.StudyOSReminderSyncController = sync;
            sync.start();
        }
        tryStart();
        return window.StudyOSReminderSyncController || null;
    }

    /**
     * Explicit logout hook for D6: the C# client clears its own token without a server round
     * trip, so without this message the native plan would survive until the next 401/account
     * switch. Call as window.StudyOSReminderSync.notifySessionEnded() from the logout path
     * (SessionTokenStore.OnLoggedOutAsync); it only posts the fixed "session-ended" envelope.
     */
    function notifySessionEnded() {
        if (typeof window === 'undefined') return false;
        var bridge = window.StudyOSReminderBridge;
        if (!bridge || typeof bridge.postMessage !== 'function') return false;
        try {
            bridge.postMessage(JSON.stringify({ v: PROTOCOL, type: 'session-ended', requestId: 0 }));
            if (window.StudyOSReminderSyncController &&
                typeof window.StudyOSReminderSyncController.stop === 'function') {
                window.StudyOSReminderSyncController.stop();
            }
            return true;
        } catch (e) {
            return false;
        }
    }

    // ---------------------------------------------------------------- server-side device list (U4)

    function boundedText(value, max) {
        return typeof value === 'string' ? value.slice(0, max) : '';
    }

    function deviceError(reason, status) {
        return { ok: false, status: status || 0, devices: [], reason: reason };
    }

    function sessionTokenFromWindow() {
        if (typeof window === 'undefined' || !window.localStorage) return null;
        return safeGetToken(window.localStorage);
    }

    /**
     * GET /api/reminder-sync/devices with the existing session token (same header as the
     * snapshot fetch). Returns only the device metadata fields the settings UI displays; never a
     * token or hash. Ordinary browsers can use this too (it needs no native bridge).
     */
    function listReminderDevices() {
        if (typeof window === 'undefined' || typeof window.fetch !== 'function') {
            return Promise.resolve(deviceError('unavailable', 0));
        }
        var token = sessionTokenFromWindow();
        if (!token) return Promise.resolve(deviceError('no_session', 0));
        var controller = typeof AbortController !== 'undefined' ? new AbortController() : null;
        var timer = null;
        var init = {
            method: 'GET',
            headers: { 'Accept': 'application/json', 'X-Session-Token': token },
            cache: 'no-store', credentials: 'same-origin'
        };
        if (controller) {
            init.signal = controller.signal;
            timer = setTimeout(function () { controller.abort(); }, 15000);
        }
        var request;
        try {
            request = Promise.resolve(window.fetch(DEVICES_ENDPOINT, init));
        } catch (e) {
            request = Promise.reject(e);
        }
        return request.then(function (response) {
            if (!response) return deviceError('network', 0);
            if (response.status === 401) return deviceError('session_ended', 401);
            if (!response.ok) return deviceError('http_' + response.status, response.status);
            return Promise.resolve(response.text()).then(function (text) {
                if (typeof text !== 'string' || text.length > MAX_RESPONSE_CHARS) {
                    return deviceError('response_too_large', response.status);
                }
                var list;
                try { list = JSON.parse(text); } catch (e) {
                    return deviceError('invalid_json', response.status);
                }
                if (!Array.isArray(list)) return deviceError('invalid_shape', response.status);
                var devices = [];
                for (var i = 0; i < list.length; i++) {
                    var item = list[i];
                    if (!item || typeof item !== 'object' || Array.isArray(item)) continue;
                    if (typeof item.id !== 'number' && typeof item.id !== 'string') continue;
                    devices.push({
                        id: item.id,
                        deviceKey: boundedText(item.deviceKey, 100),
                        label: boundedText(item.label, 120),
                        platform: boundedText(item.platform, 40),
                        scope: boundedText(item.scope, 80),
                        createdAtUtc: boundedText(item.createdAtUtc, 40),
                        lastUsedAtUtc: typeof item.lastUsedAtUtc === 'string'
                            ? item.lastUsedAtUtc.slice(0, 40) : null,
                        expiresAtUtc: boundedText(item.expiresAtUtc, 40),
                        revokedAtUtc: typeof item.revokedAtUtc === 'string'
                            ? item.revokedAtUtc.slice(0, 40) : null,
                        active: item.active === true
                    });
                }
                return { ok: true, status: response.status, devices: devices };
            });
        }).catch(function (error) {
            var aborted = error && (error.name === 'AbortError' || error.code === 20);
            return deviceError(aborted ? 'timeout' : 'network', 0);
        }).then(function (result) {
            if (timer != null) clearTimeout(timer);
            return result;
        });
    }

    /** DELETE /api/reminder-sync/devices/{id} with the existing session token. */
    function revokeReminderDevice(deviceId) {
        if (typeof window === 'undefined' || typeof window.fetch !== 'function') {
            return Promise.resolve({ ok: false, status: 0, reason: 'unavailable' });
        }
        var id = null;
        if (typeof deviceId === 'number' && isFinite(deviceId) && deviceId > 0) {
            id = String(Math.floor(deviceId));
        } else if (typeof deviceId === 'string' && /^[0-9]{1,18}$/.test(deviceId)) {
            id = deviceId;
        }
        if (!id) return Promise.resolve({ ok: false, status: 0, reason: 'invalid_id' });
        var token = sessionTokenFromWindow();
        if (!token) return Promise.resolve({ ok: false, status: 0, reason: 'no_session' });
        var controller = typeof AbortController !== 'undefined' ? new AbortController() : null;
        var timer = null;
        var init = {
            method: 'DELETE',
            headers: { 'Accept': 'application/json', 'X-Session-Token': token },
            cache: 'no-store', credentials: 'same-origin'
        };
        if (controller) {
            init.signal = controller.signal;
            timer = setTimeout(function () { controller.abort(); }, 15000);
        }
        var request;
        try {
            request = Promise.resolve(window.fetch(DEVICES_ENDPOINT + '/' + encodeURIComponent(id), init));
        } catch (e) {
            request = Promise.reject(e);
        }
        return request.then(function (response) {
            if (!response) return { ok: false, status: 0, reason: 'network' };
            if (response.status === 204 || response.ok) {
                return { ok: true, status: response.status };
            }
            return {
                ok: false, status: response.status,
                reason: response.status === 401 ? 'session_ended' : 'http_' + response.status
            };
        }).catch(function (error) {
            var aborted = error && (error.name === 'AbortError' || error.code === 20);
            return { ok: false, status: 0, reason: aborted ? 'timeout' : 'network' };
        }).then(function (result) {
            if (timer != null) clearTimeout(timer);
            return result;
        });
    }

    // ---------------------------------------------------------------- exported UI callbacks (no UI here)

    function activeController() {
        if (typeof window === 'undefined') return null;
        var controller = window.StudyOSReminderSyncController;
        if (!controller || typeof controller.requestNativeStatus !== 'function') return null;
        return controller;
    }

    /** Resolves the native status object, or null without a bridge / on timeout. */
    function requestNativeStatus() {
        var controller = activeController();
        return controller ? controller.requestNativeStatus() : Promise.resolve(null);
    }

    /** Resolves true only when the native acknowledgement code is "posted". */
    function previewNativeReminder(type) {
        var controller = activeController();
        return controller ? controller.previewNativeReminder(type) : Promise.resolve(false);
    }

    /** Resolves the native acknowledgement code (opened/unsupported/failed) or null. */
    function openNativeReminderSettings(target) {
        var controller = activeController();
        return controller ? controller.openNativeReminderSettings(target) : Promise.resolve(null);
    }

    /** Resolves opened/unsupported/failed, or unavailable/timeout without a native bridge/answer. */
    function openNative(target) {
        var controller = activeController();
        if (!controller || typeof controller.openNative !== 'function') {
            return Promise.resolve(MESSAGE_UNAVAILABLE);
        }
        return controller.openNative(target);
    }

    /** Resolves scheduled or a native rejection code; unavailable/timeout without a bridge/answer. */
    function scheduleDelayedTest(seconds) {
        var controller = activeController();
        if (!controller || typeof controller.scheduleDelayedTest !== 'function') {
            return Promise.resolve(MESSAGE_UNAVAILABLE);
        }
        return controller.scheduleDelayedTest(seconds);
    }

    /** Resolves cancelled/not_scheduled/failed, or unavailable/timeout without a bridge/answer. */
    function cancelDelayedTest() {
        var controller = activeController();
        if (!controller || typeof controller.cancelDelayedTest !== 'function') {
            return Promise.resolve(MESSAGE_UNAVAILABLE);
        }
        return controller.cancelDelayedTest();
    }

    /** Resolves recorded/no_test/invalid_field, or unavailable/timeout without a bridge/answer. */
    function confirmTest(field) {
        var controller = activeController();
        if (!controller || typeof controller.confirmTest !== 'function') {
            return Promise.resolve(MESSAGE_UNAVAILABLE);
        }
        return controller.confirmTest(field);
    }

    /** Resolves saved / invalid_mode / invalid_scope / failed, or unavailable/timeout. */
    function setNativeReminderMode(mode, scope) {
        var controller = activeController();
        if (!controller || typeof controller.setReminderMode !== 'function') {
            return Promise.resolve(MESSAGE_UNAVAILABLE);
        }
        return controller.setReminderMode(mode, scope);
    }

    /** Effective native mode/scope object or null when the bridge/app has no mode protocol. */
    function getNativeReminderMode() {
        return requestNativeStatus().then(function (status) {
            var nativeStatus = status && typeof status === 'object' ? status.native : null;
            var mode = nativeStatus && typeof nativeStatus === 'object'
                ? nativeStatus.reminderMode : null;
            return mode && typeof mode === 'object' && !Array.isArray(mode) ? mode : null;
        });
    }

    function getNativeDeviceKey() {
        var controller = activeController();
        if (!controller || typeof controller.getDeviceKey !== 'function') return Promise.resolve(null);
        return controller.getDeviceKey().then(function (message) {
            return message && typeof message.deviceKey === 'string' ? message.deviceKey : null;
        });
    }

    function disableNativeBackgroundSync() {
        var controller = activeController();
        if (!controller || typeof controller.disableBackgroundSync !== 'function') {
            return Promise.resolve(false);
        }
        return controller.disableBackgroundSync();
    }

    function enableNativeBackgroundSync() {
        var controller = activeController();
        if (!controller || typeof controller.enableBackgroundSync !== 'function') {
            return Promise.resolve(false);
        }
        return controller.enableBackgroundSync();
    }

    function upgradeNativeReminderChannels() {
        var controller = activeController();
        if (!controller || typeof controller.upgradeChannels !== 'function') {
            return Promise.resolve(false);
        }
        return controller.upgradeChannels();
    }

    function syncNow() {
        var controller = activeController();
        return controller ? controller.syncNow() : Promise.resolve(null);
    }

    if (typeof window !== 'undefined' && window.document) {
        if (window.document.readyState === 'loading') {
            window.document.addEventListener('DOMContentLoaded', autoStart);
        } else {
            autoStart();
        }
    }

    return {
        PROTOCOL: PROTOCOL,
        STORAGE_KEY: STORAGE_KEY,
        ENDPOINT: ENDPOINT,
        DEVICES_ENDPOINT: DEVICES_ENDPOINT,
        createReminderSync: createReminderSync,
        autoStart: autoStart,
        notifySessionEnded: notifySessionEnded,
        requestNativeStatus: requestNativeStatus,
        previewNativeReminder: previewNativeReminder,
        openNativeReminderSettings: openNativeReminderSettings,
        openNative: openNative,
        scheduleDelayedTest: scheduleDelayedTest,
        cancelDelayedTest: cancelDelayedTest,
        confirmTest: confirmTest,
        getNativeReminderMode: getNativeReminderMode,
        setNativeReminderMode: setNativeReminderMode,
        syncNow: syncNow,
        getNativeDeviceKey: getNativeDeviceKey,
        disableNativeBackgroundSync: disableNativeBackgroundSync,
        enableNativeBackgroundSync: enableNativeBackgroundSync,
        upgradeNativeReminderChannels: upgradeNativeReminderChannels,
        listReminderDevices: listReminderDevices,
        revokeReminderDevice: revokeReminderDevice
    };
});
