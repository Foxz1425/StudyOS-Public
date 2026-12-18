// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Behavioural coverage for the classroom frame loop. These tests install a tiny deterministic DOM
// and clock stub (no dependencies, no browser) so rAF timestamps, timers, bridge messages and DOM
// writes can be asserted exactly. The real classroom-visual.js / geometry.js / motion-policy.js
// modules under wwwroot are executed unchanged.

import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import { fileURLToPath } from 'node:url';
import {
    lesson, circle, cue, lessonInto, circleInto, cueInto,
    clamp, ease, mix, timeCenter,
} from '../../src/StudyLife.Client/wwwroot/js/classroom/geometry.js';
import {
    needsAnimationFrame, bellNeedsFrames, countdownChangeDelay, hasContinuousMotion,
    classroomSnapshotFromPayload,
} from '../../src/StudyLife.Client/wwwroot/js/classroom/motion-policy.js';
import {
    createClassroomVisual, classroomSetData, classroomSetUi, classroomSetLowPower,
    classroomDispose, classroomInspect,
} from '../../src/StudyLife.Client/wwwroot/js/classroom/classroom-visual.js';
import {
    SUNSET_MS, sunsetEndY, sunsetU, sunsetWireY, sunsetTimelineInto, sunsetRowsInto,
} from '../../src/StudyLife.Client/wwwroot/js/classroom/sunset.js';

const here = fileURLToPath(new URL('.', import.meta.url));
const visualPath = fileURLToPath(new URL(
    '../../src/StudyLife.Client/wwwroot/js/classroom/classroom-visual.js', import.meta.url));
const cssPath = fileURLToPath(new URL(
    '../../src/StudyLife.Client/wwwroot/css/studyos-final.css', import.meta.url));
const fixturePath = fileURLToPath(new URL(
    '../../tools/ui-final-u1-preview/fixtures/manifest.json', import.meta.url));
const manifest = JSON.parse(fs.readFileSync(fixturePath, 'utf8'));
const visualSource = fs.readFileSync(visualPath, 'utf8');
const cssSource = fs.readFileSync(cssPath, 'utf8');

const FIXTURE = (name) => structuredClone(manifest.payloads[name]);

class FakeClassList {
    constructor() { this.set = new Set(); }
    add(...names) { for (const name of names) this.set.add(name); }
    remove(...names) { for (const name of names) this.set.delete(name); }
    toggle(name, force) {
        const on = force === undefined ? !this.set.has(name) : !!force;
        if (on) this.set.add(name); else this.set.delete(name);
        return on;
    }
    contains(name) { return this.set.has(name); }
}

function makeStyle(writes) {
    const target = {};
    return new Proxy(target, {
        set(obj, prop, value) {
            obj[prop] = value;
            writes.push([String(prop), value]);
            return true;
        },
        get(obj, prop) {
            if (prop === 'setProperty') {
                return (name, value) => {
                    obj[name] = value;
                    writes.push([String(name), value]);
                };
            }
            if (prop === 'getPropertyValue') return (name) => obj[name] ?? '';
            return obj[prop];
        },
    });
}

class FakeElement {
    constructor(tag) {
        this.tagName = String(tag).toLowerCase();
        this.attrs = new Map();
        this.dataset = {};
        this.children = [];
        this.parentNode = null;
        this.listeners = new Map();
        this.hidden = false;
        this.disabled = false;
        this.title = '';
        this.tabIndex = -1;
        this.classList = new FakeClassList();
        this._text = '';
        this.textWrites = [];
        this.attrWrites = [];
        this.styleWrites = [];
        this.style = makeStyle(this.styleWrites);
        this.width = 0;
        this.height = 0;
        this.clientWidth = 342;
        this.offsetWidth = 80;
        this.scrollWidth = 120;
        this.scrollHeight = 40;
        this.clientHeight = 100;
        this._ctx = null;
    }
    get textContent() { return this._text; }
    set textContent(value) {
        this._text = String(value);
        this.textWrites.push(this._text);
    }
    setAttribute(name, value) {
        this.attrs.set(name, String(value));
        this.attrWrites.push([name, String(value)]);
    }
    getAttribute(name) { return this.attrs.has(name) ? this.attrs.get(name) : null; }
    removeAttribute(name) { this.attrs.delete(name); }
    appendChild(child) {
        this.children.push(child);
        if (child) child.parentNode = this;
        return child;
    }
    replaceChildren(...nodes) {
        this.children = [...nodes];
        for (const node of nodes) if (node) node.parentNode = this;
    }
    remove() {
        if (this.parentNode) {
            this.parentNode.children = this.parentNode.children.filter((child) => child !== this);
        }
    }
    cloneNode(deep) {
        const clone = new FakeElement(this.tagName);
        for (const [key, value] of this.attrs) clone.attrs.set(key, value);
        clone._text = this._text;
        clone.hidden = this.hidden;
        clone.disabled = this.disabled;
        clone.title = this.title;
        clone.width = this.width;
        clone.height = this.height;
        clone.dataset = { ...this.dataset };
        for (const [name, value] of this.styleWrites) clone.style[name] = value;
        if (deep) for (const child of this.children) clone.appendChild(child.cloneNode(true));
        return clone;
    }
    addEventListener(type, fn) {
        if (!this.listeners.has(type)) this.listeners.set(type, new Set());
        this.listeners.get(type).add(fn);
    }
    removeEventListener(type, fn) { this.listeners.get(type)?.delete(fn); }
    dispatch(type, event = {}) {
        for (const fn of [...(this.listeners.get(type) || [])]) fn(event);
    }
    querySelectorAll(selector) {
        if (selector === 'i' || selector === 'path') {
            return this.children.filter((child) => child.tagName === selector);
        }
        return [];
    }
    getTotalLength() { return 100; }
    getPointAtLength(length) { return { x: length / 100, y: length / 50 }; }
    getBoundingClientRect() { return { width: 390, height: 844, left: 0, top: 0 }; }
    getContext(type) {
        assert.equal(type, '2d');
        if (!this._ctx) this._ctx = makeContext();
        return this._ctx;
    }
}

function makeContext() {
    return {
        strokes: 0,
        fills: 0,
        clears: 0,
        path: [],
        paths: [],
        globalAlpha: 1,
        strokeStyle: '',
        fillStyle: '',
        lineWidth: 1,
        lineJoin: '',
        lineCap: '',
        gradients: 0,
        drawImages: 0,
        setTransform() {},
        clearRect() { this.clears++; },
        beginPath() { this.path = []; },
        moveTo(x, y) { this.path.push([x, y]); },
        lineTo(x, y) { this.path.push([x, y]); },
        closePath() {},
        clip() {},
        save() {},
        restore() {},
        translate() {},
        scale() {},
        stroke() { this.strokes++; this.paths.push(this.path); },
        arc() {},
        fill() { this.fills++; },
        drawImage() { this.drawImages++; },
        createLinearGradient() {
            this.gradients++;
            return { stops: [], addColorStop(offset, color) { this.stops.push([offset, color]); } };
        },
        createRadialGradient() {
            this.gradients++;
            return { stops: [], addColorStop(offset, color) { this.stops.push([offset, color]); } };
        },
    };
}

function buildRoot() {
    const root = new FakeElement('div');
    root.dataset = { sfView: 'today', sfExpanded: 'false' };
    root.refs = {};
    const keys = [
        'backdrop', 'home', 'stage', 'strings', 'time', 'heading', 'topic', 'sideBox', 'side',
        'sideTag', 'call', 'note', 'why', 'following', 'limitStart', 'limitEnd', 'taskCap',
        'taskAction', 'taskDetail', 'taskIcon', 'footIcon', 'footText', 'task', 'foot', 'steps',
        'stepsLabel', 'stepsArrow', 'stamp', 'brief', 'smallName', 'smallNameFirst',
        'smallNameSuffix', 'name', 'chev', 'inside', 'lead', 'hint', 'end', 'island', 'toggle',
        'stringsDesc', 'live', 'rule', 'notice', 'limits', 'brand', 'date', 'go', 'footChevron',
        'header', 'sunsetCanvas', 'sunsetArrival', 'sunsetAfter', 'sunsetRecords', 'sunsetTitle',
        'sunsetSub',
    ];
    for (const key of keys) {
        const el = new FakeElement('div');
        el.attrs.set('data-sf', key);
        root.refs[key] = el;
    }
    root.refs.time.children = Array.from({ length: 8 }, () => new FakeElement('i'));
    root.querySelectorAll = (selector) => (selector === '[data-sf]' ? Object.values(root.refs) : []);
    root.querySelector = (selector) => {
        const match = /^\[data-sf="([^"]+)"\]$/.exec(selector);
        return match ? root.refs[match[1]] || null : null;
    };
    return root;
}

function createClock(start = 1_000_000) {
    const clock = {
        now: start,
        nextId: 1,
        rafQueue: new Map(),
        timers: new Map(),
        perf: { now: () => clock.now },
        setTimeout(cb, delay = 0) {
            const id = clock.nextId++;
            clock.timers.set(id, { cb, at: clock.now + Math.max(0, Number(delay) || 0) });
            return id;
        },
        clearTimeout(id) { clock.timers.delete(id); },
        requestAnimationFrame(cb) {
            const id = clock.nextId++;
            clock.rafQueue.set(id, cb);
            return id;
        },
        cancelAnimationFrame(id) { clock.rafQueue.delete(id); },
        step(dt) {
            clock.now += dt;
            clock.flushFrame();
        },
        flushFrame() {
            const pending = [...clock.rafQueue.values()];
            clock.rafQueue.clear();
            for (const cb of pending) cb(clock.now);
        },
        runDueTimers() {
            let fired = 0;
            for (let guard = 0; guard < 200; guard++) {
                let best = null;
                for (const [id, timer] of clock.timers) {
                    if (timer.at <= clock.now && (!best || timer.at < best[1].at)) {
                        best = [id, timer];
                    }
                }
                if (!best) break;
                clock.timers.delete(best[0]);
                best[1].cb();
                fired++;
            }
            return fired;
        },
    };
    return clock;
}

function installEnvironment(options = {}) {
    const clock = createClock();
    const media = {
        reduced: !!options.reduced,
        dark: false,
        transparency: false,
    };
    const bridgeMessages = [];
    const mediaListeners = new Map();
    const docListeners = new Map();
    const root = buildRoot();
    const documentElement = new FakeElement('html');
    const body = new FakeElement('body');
    const doc = {
        hidden: false,
        documentElement,
        body,
        fonts: {
            ready: Promise.resolve(),
            addEventListener() {},
            removeEventListener() {},
        },
        createElementNS(ns, tag) { return new FakeElement(tag); },
        createElement(tag) { return new FakeElement(tag); },
        createTextNode(text) {
            const node = new FakeElement('#text');
            node.textContent = text;
            return node;
        },
        addEventListener(type, fn) {
            if (!docListeners.has(type)) docListeners.set(type, new Set());
            docListeners.get(type).add(fn);
        },
        removeEventListener(type, fn) { docListeners.get(type)?.delete(fn); },
        dispatch(type, event = {}) {
            for (const fn of [...(docListeners.get(type) || [])]) fn(event);
        },
    };
    class FakeObserver {
        constructor(cb) { this.cb = cb; }
        observe() {}
        disconnect() {}
    }
    const windowListeners = new Map();
    const bridge = options.bridge === 'throwing'
        ? { postMessage() { throw new Error('bridge unavailable'); } }
        : (options.bridge === 'missing' ? undefined : {
            postMessage(text) { bridgeMessages.push(text); },
        });
    const win = {
        devicePixelRatio: 3,
        StudyOSReminderBridge: bridge,
        matchMedia(query) {
            const key = query.includes('reduced-motion')
                ? 'reduced' : query.includes('reduced-transparency') ? 'transparency' : 'dark';
            const listeners = mediaListeners.get(key) || new Set();
            mediaListeners.set(key, listeners);
            return {
                get matches() { return media[key]; },
                addEventListener(type, fn) { if (type === 'change') listeners.add(fn); },
                removeEventListener(type, fn) { if (type === 'change') listeners.delete(fn); },
            };
        },
        addEventListener(type, fn) {
            if (!windowListeners.has(type)) windowListeners.set(type, new Set());
            windowListeners.get(type).add(fn);
        },
        removeEventListener(type, fn) { windowListeners.get(type)?.delete(fn); },
        ResizeObserver: FakeObserver,
    };
    if (options.merged) {
        win.StudyOSNativeCapabilities = Object.freeze({
            fluidCloudMerged: true, shell: 'studyos-android', version: 2,
        });
    }
    const saved = new Map();
    const keys = [
        'window', 'document', 'navigator', 'getComputedStyle', 'requestAnimationFrame',
        'cancelAnimationFrame', 'setTimeout', 'clearTimeout', 'performance', 'MutationObserver',
        'ResizeObserver',
    ];
    for (const key of keys) saved.set(key, Object.getOwnPropertyDescriptor(globalThis, key));
    const install = (key, value) => {
        Object.defineProperty(globalThis, key, { value, configurable: true, writable: true });
    };
    install('window', win);
    install('document', doc);
    install('navigator', {
        hardwareConcurrency: options.cores ?? 8,
        deviceMemory: options.memory ?? 8,
        connection: options.saveData ? { saveData: true } : null,
    });
    install('getComputedStyle', () => ({
        getPropertyValue(name) {
            if (name === '--suf-paper') return '#f3eee3';
            if (name === '--suf-main-string') return '#b5432c';
            if (name === '--suf-secondary-string') return '#302c26';
            if (name === '--suf-accent-text') return '#9a3620';
            return '';
        },
        fontSize: '40px',
        lineHeight: '46px',
    }));
    install('requestAnimationFrame', clock.requestAnimationFrame);
    install('cancelAnimationFrame', clock.cancelAnimationFrame);
    install('setTimeout', clock.setTimeout);
    install('clearTimeout', clock.clearTimeout);
    install('performance', clock.perf);
    install('MutationObserver', FakeObserver);
    install('ResizeObserver', FakeObserver);
    const calls = [];
    const dotNetRef = {
        invokeMethodAsync(name, ...args) {
            calls.push([name, ...args]);
            return Promise.resolve();
        },
    };
    return {
        clock, media, mediaListeners, bridgeMessages, doc, win, root, calls, dotNetRef,
        ids: [],
        create() {
            const id = createClassroomVisual(root, dotNetRef);
            this.ids.push(id);
            return id;
        },
        disposeAll() {
            for (const id of this.ids.splice(0)) classroomDispose(id);
        },
        restore() {
            this.disposeAll();
            for (const [key, descriptor] of saved) {
                if (descriptor) Object.defineProperty(globalThis, key, descriptor);
                else delete globalThis[key];
            }
        },
    };
}

function withEnvironment(options, body) {
    const env = installEnvironment(options);
    try {
        body(env);
    } finally {
        env.restore();
    }
}

function clearWrites(root) {
    for (const el of Object.values(root.refs)) {
        el.textWrites.length = 0;
        el.attrWrites.length = 0;
        el.styleWrites.length = 0;
        for (const child of el.children) {
            child.textWrites.length = 0;
            child.attrWrites.length = 0;
            child.styleWrites.length = 0;
        }
    }
}

const countStyle = (el, prop) => el.styleWrites.filter(([name]) => name === prop).length;
const countAttr = (el, name) => el.attrWrites.filter(([attr]) => attr === name).length;

test('in-place geometry writers are bit-identical to the array API', () => {
    const out = new Float64Array(2);
    for (let subject = 0; subject < 6; subject++) {
        for (const u of [0, 0.125, 0.37, 0.5, 0.83, 1]) {
            for (const j of [0, 0.25, 0.5, 1]) {
                for (const phase of [0.374, 0.9, 1.2]) {
                    const expected = lesson(subject, u, j, phase);
                    lessonInto(out, subject, u, j, phase);
                    assert.ok(Object.is(out[0], expected[0]));
                    assert.ok(Object.is(out[1], expected[1]));
                }
                const expectedCircle = circle(u, j);
                circleInto(out, u, j);
                assert.ok(Object.is(out[0], expectedCircle[0]));
                assert.ok(Object.is(out[1], expectedCircle[1]));
                for (const on of [true, false]) {
                    const expectedCue = cue(on, u, j);
                    cueInto(out, on, u, j);
                    assert.ok(Object.is(out[0], expectedCue[0]));
                    assert.ok(Object.is(out[1], expectedCue[1]));
                }
            }
        }
    }
});

test('motion policy stops idle/terminal/hidden/reduced rAF and keeps continuous kinds running', () => {
    const base = {
        active: true, view: 'today', documentHidden: false, reduced: false, page: 0,
        pageBusy: false, expandBusy: false, transitionActive: false, tapActive: false,
        bellLive: false, bellElapsed: 0, bellDuration: 4000, kind: 'inClass',
    };
    assert.equal(needsAnimationFrame(base), true);
    for (const kind of ['inClass', 'wrapUp', 'before', 'preparation', 'break', 'lunch']) {
        assert.equal(hasContinuousMotion(kind), true);
        assert.equal(needsAnimationFrame({ ...base, kind }), true);
    }
    for (const kind of ['afterSchool', 'noClass', 'unknown', 'expired', 'mystery']) {
        assert.equal(hasContinuousMotion(kind), false);
        assert.equal(needsAnimationFrame({ ...base, kind }), false);
    }
    assert.equal(needsAnimationFrame({ ...base, view: 'hidden' }), false);
    assert.equal(needsAnimationFrame({ ...base, documentHidden: true }), false);
    assert.equal(needsAnimationFrame({ ...base, active: false }), false);
    assert.equal(needsAnimationFrame({ ...base, reduced: true }), false);
    assert.equal(needsAnimationFrame({ ...base, page: 0.999 }), false);
    assert.equal(needsAnimationFrame({ ...base, page: 0.4 }), true);
    for (const flag of ['pageBusy', 'expandBusy', 'transitionActive', 'tapActive']) {
        assert.equal(needsAnimationFrame({ ...base, kind: 'afterSchool', [flag]: true }), true);
    }
    assert.equal(needsAnimationFrame({
        ...base, kind: 'afterSchool', bellLive: true, bellElapsed: 100,
    }), true);
    assert.equal(bellNeedsFrames(100, 4000, true), false);
    assert.equal(bellNeedsFrames(3120, 4000, true), true);
    assert.equal(bellNeedsFrames(3380, 4000, true), false);
    assert.equal(bellNeedsFrames(4000, 4000, false), false);
    assert.equal(needsAnimationFrame({
        ...base, reduced: true, kind: 'afterSchool',
        bellLive: true, bellElapsed: 3121, bellDuration: 4000,
    }), true);
    assert.equal(needsAnimationFrame({
        ...base, reduced: true, kind: 'afterSchool',
        bellLive: true, bellElapsed: 3390, bellDuration: 4000,
    }), false);
    assert.equal(countdownChangeDelay(0, true, 2000), 1000);
    assert.equal(countdownChangeDelay(250, true, 2000), 750);
    assert.equal(countdownChangeDelay(250, false, 2000), Infinity);
    assert.equal(countdownChangeDelay(250, true, 0), Infinity);
});

test('120 Hz and 90 Hz frames all draw in low power; no sub-30 ms skip remains', () => {
    // Source guard against reintroducing the old every-other-frame / fixed-step throttle.
    assert.equal(/lastPaintPerf/.test(visualSource), false);
    assert.equal(/<\s*30\b/.test(visualSource), false);
    assert.equal(/setInterval\s*\(/.test(visualSource), false);
    assert.equal(/(?:16|33)\s*ms/.test(visualSource), false);
    const hotStart = visualSource.indexOf('paint(ms) {');
    const hotEnd = visualSource.indexOf('spring(key, goal');
    const hot = visualSource.slice(hotStart, hotEnd);
    assert.ok(hot.length > 0);
    assert.equal(/getBoundingClientRect|scrollWidth|clientWidth|offsetWidth|getComputedStyle/.test(hot), false);
    assert.equal(/postMessage|invokeMethodAsync|notify\(/.test(hot), false);
    assert.equal(/createElement|new Array|new Object|\.map\(|\.split\(/.test(hot), false);

    withEnvironment({ cores: 2, memory: 2 }, (env) => {
        const id = env.create();
        const payload = FIXTURE('math-1020');
        classroomSetData(id, payload);
        const ctx = env.root.refs.strings.getContext('2d');
        env.clock.flushFrame(); // initial paint
        let strokes = ctx.strokes;
        let draws = 0;
        for (let frame = 0; frame < 30; frame++) {
            env.clock.step(1000 / 120);
            assert.equal(ctx.strokes - strokes, 9, `120 Hz frame ${frame} drew all eight strings + leader`);
            strokes = ctx.strokes;
            draws++;
            assert.equal(env.clock.rafQueue.size, 1, 'loop keeps one rAF scheduled');
        }
        for (let frame = 0; frame < 12; frame++) {
            env.clock.step(1000 / 90);
            assert.equal(ctx.strokes - strokes, 9, `90 Hz frame ${frame} drew`);
            strokes = ctx.strokes;
        }
        for (let frame = 0; frame < 12; frame++) {
            env.clock.step(1000 / 60);
            assert.equal(ctx.strokes - strokes, 9, `60 Hz frame ${frame} drew`);
            strokes = ctx.strokes;
        }
        assert.equal(draws, 30);
        const info = classroomInspect(id);
        assert.equal(info.motionActive, true);
        assert.equal(info.lowPower, true);
        assert.equal(info.lowCost, true);
        assert.equal(env.root.dataset.sfQuality, 'low');

        // The drawn path is still the approved geometry (first string, j = 7/7).
        const paths = ctx.paths;
        const lastStringPath = paths[paths.length - 2]; // ... 8 strings, then leader, then dot sample
        const phase = classroomInspect(id).planPhase;
        assert.equal(lastStringPath.length, 145); // low-power 144 samples + endpoint
        for (let n = 0; n <= 144; n++) {
            const expected = lesson(1, n / 144, 0, phase);
            assert.ok(Math.abs(lastStringPath[n][0] - expected[0]) < 1e-9);
            assert.ok(Math.abs(lastStringPath[n][1] - expected[1]) < 1e-9);
        }
    });
});

test('continuous frame loop has no layout reads, object/array allocations or bridge calls', () => {
    // The hot functions must keep using scratch plans/typed arrays and cached DOM writes.
    const smooth = visualSource.slice(visualSource.indexOf('frameText(frame) {'),
        visualSource.indexOf('applyHomeAndBackdrop() {'));
    assert.ok(smooth.length > 0);
    assert.equal(/getBoundingClientRect|scrollWidth|clientWidth|offsetWidth|getComputedStyle/.test(smooth), false);
    assert.equal(/postMessage|invokeMethodAsync|\.notify\(/.test(smooth), false);
    assert.equal(/\.split\(|\.replace\(/.test(smooth.slice(0, smooth.indexOf('updateCountdown'))), false);
    const draw = visualSource.slice(visualSource.indexOf('draw(frame) {'),
        visualSource.indexOf('applyHomeAndBackdrop() {'));
    assert.equal(/=>\s*\{/.test(draw), false, 'draw has no per-frame closures');
    assert.equal(/\[[^\]]*\]\s*=\s*(?:sample|curveAt)\(/.test(draw), false, 'draw has no array destructuring');
});

test('terminal scene stops the loop, clears the canvas once and never goes motion-active', () => {
    withEnvironment({}, (env) => {
        const id = env.create();
        const ctx = env.root.refs.strings.getContext('2d');
        classroomSetData(id, FIXTURE('after-school'));
        assert.equal(env.bridgeMessages.length, 0, 'terminal scene never signals motion active');
        assert.equal(env.clock.rafQueue.size, 1, 'one settle paint is scheduled');
        env.clock.flushFrame();
        assert.equal(ctx.strokes, 0, 'no resting ring is painted in the terminal state');
        assert.equal(ctx.clears, 1, 'terminal stop clears the canvas exactly once');
        assert.equal(env.clock.rafQueue.size, 0, 'no rAF remains after the terminal settle frame');
        assert.equal(classroomInspect(id).motionActive, false);
        assert.equal(classroomInspect(id).canvasCleared, true);
        assert.ok(env.clock.timers.size >= 1, 'a timer remains for the next business boundary');
        assert.equal(env.calls.filter(([name]) => name === 'OnClassroomBoundaryReachedAsync').length, 0);

        // A late data refresh on the same terminal scene still schedules/records the boundary once.
        const p = FIXTURE('after-school');
        p.revision = 2;
        p.asOfMs += 500;
        classroomSetData(id, p);
        env.clock.step(1000);
        assert.equal(env.clock.rafQueue.size, 0);
        assert.equal(ctx.strokes, 0);
        assert.equal(ctx.clears, 1, 'draw(skip) is final; no idle repaint');

        // Moving to an active lesson restarts the loop on setData.
        const active = FIXTURE('math-1020');
        active.revision = 3;
        active.asOfMs = p.asOfMs;
        classroomSetData(id, active);
        assert.equal(env.clock.rafQueue.size, 1);
        assert.equal(classroomInspect(id).motionActive, true);
        env.clock.flushFrame();
        assert.ok(ctx.strokes >= 8);

        // Transitioning back to a terminal scene stops rAF and publishes one active=false.
        const terminal = FIXTURE('no-class');
        terminal.revision = 4;
        terminal.asOfMs = active.asOfMs;
        classroomSetData(id, terminal);
        assert.equal(env.clock.rafQueue.size, 1, 'settle frame only');
        assert.equal(classroomInspect(id).motionActive, false);
        env.clock.flushFrame();
        assert.equal(env.clock.rafQueue.size, 0);
        assert.deepEqual(
            env.bridgeMessages.map((text) => JSON.parse(text).active),
            [true, false]);
    });
});

test('hidden view and hidden document cancel rAF/timers and resume cleanly', () => {
    withEnvironment({}, (env) => {
        const id = env.create();
        const ctx = env.root.refs.strings.getContext('2d');
        classroomSetData(id, FIXTURE('math-1020'));
        env.clock.step(1000 / 60);
        assert.equal(env.clock.rafQueue.size, 1);
        assert.equal(classroomInspect(id).motionActive, true);
        assert.equal(env.bridgeMessages.length, 1);
        assert.equal(JSON.parse(env.bridgeMessages[0]).active, true);
        const strokeBefore = ctx.strokes;

        classroomSetUi(id, 'hidden', false);
        assert.equal(env.clock.rafQueue.size, 0, 'hidden view cancels rAF');
        assert.equal(env.clock.timers.size, 0, 'hidden view clears wake timers');
        assert.equal(classroomInspect(id).motionActive, false);
        assert.equal(JSON.parse(env.bridgeMessages.at(-1)).active, false);
        const strokesHidden = ctx.strokes;
        env.clock.step(1000);
        assert.equal(ctx.strokes, strokesHidden, 'no drawing while view is hidden');

        classroomSetUi(id, 'today', false);
        assert.equal(env.clock.rafQueue.size, 1, 'returning to today restarts frames');
        assert.equal(classroomInspect(id).motionActive, true);
        env.clock.step(1000 / 60);
        assert.ok(ctx.strokes > strokesHidden + 8);
        assert.ok(ctx.strokes > strokeBefore);

        // Document hidden -> cancel; document visible -> recalibrated resume without replaying bells.
        env.doc.hidden = true;
        env.doc.dispatch('visibilitychange');
        assert.equal(env.clock.rafQueue.size, 0);
        assert.equal(env.clock.timers.size, 0);
        assert.equal(classroomInspect(id).motionActive, false);
        assert.equal(env.calls.filter(([name]) => name === 'OnClassroomVisibilityChangedAsync').at(-1)[1], false);
        env.clock.now += 5000;
        env.doc.hidden = false;
        env.doc.dispatch('visibilitychange');
        assert.equal(env.calls.filter(([name]) => name === 'OnClassroomVisibilityChangedAsync').at(-1)[1], true);
        assert.equal(env.clock.rafQueue.size, 1);
        assert.equal(classroomInspect(id).motionActive, true);
        env.clock.step(1000 / 60);
        assert.ok(ctx.strokes > strokesHidden + 8);
    });
});

test('expired bell is skipped after resume and its finished callback fires once', () => {
    withEnvironment({}, (env) => {
        const id = env.create();
        const ctx = env.root.refs.strings.getContext('2d');
        classroomSetData(id, FIXTURE('wrapup'));
        env.clock.step(1000 / 60);

        const bellPayload = FIXTURE('timeline-end-bell');
        bellPayload.snap = false; // arrive while the current scene is live, like a real boundary
        bellPayload.asOfMs = bellPayload.bell.startedAtMs;
        env.clock.now = 2_000_000;
        classroomSetData(id, bellPayload);
        env.clock.step(1000 / 60);
        assert.equal(classroomInspect(id).bellActive, true, 'live bell animates before backgrounding');
        const bellStartCalls = env.calls.filter(([name]) => name === 'OnClassroomBellFinishedAsync').length;
        assert.equal(bellStartCalls, 0);

        // Hide the document, let the entire bell expire while paused, then return.
        env.doc.hidden = true;
        env.doc.dispatch('visibilitychange');
        assert.equal(env.clock.rafQueue.size, 0);
        env.clock.now += 6000;
        env.doc.hidden = false;
        env.doc.dispatch('visibilitychange');
        assert.equal(classroomInspect(id).bellActive, false, 'expired bell is not replayed on resume');
        env.clock.step(1000 / 60);
        assert.equal(classroomInspect(id).bellActive, false);
        const finishCalls = env.calls.filter(([name]) => name === 'OnClassroomBellFinishedAsync');
        assert.equal(finishCalls.length, 1);
        assert.equal(finishCalls[0][1], bellPayload.bell.boundaryMs);
        // Still the active wrapUp scene -> continuous frames continue, and no further finish callbacks.
        env.clock.step(1000 / 60);
        env.clock.step(1000 / 60);
        assert.equal(env.calls.filter(([name]) => name === 'OnClassroomBellFinishedAsync').length, 1);
        assert.ok(ctx.strokes > 0);

        // A terminal payload with an already-expired bell settles immediately with one clear and
        // one finished callback, then stops.
        const terminal = FIXTURE('after-school');
        terminal.bell = structuredClone(bellPayload.bell);
        terminal.asOfMs = terminal.bell.startedAtMs + 5000;
        env.clock.now = 3_000_000;
        classroomSetData(id, terminal);
        const clearsBefore = ctx.clears;
        env.clock.flushFrame();
        const finished = env.calls.filter(([name]) => name === 'OnClassroomBellFinishedAsync');
        assert.equal(finished.length, 2);
        assert.equal(finished[1][1], terminal.bell.boundaryMs);
        assert.equal(ctx.clears, clearsBefore + 1);
        assert.equal(env.clock.rafQueue.size, 0);
        assert.equal(classroomInspect(id).bellActive, false);

        // Terminal live bell -> hide mid-bell -> resume after expiry: no animation, one callback,
        // loop stays stopped.
        const liveTerminal = FIXTURE('after-school');
        liveTerminal.revision = 7;
        liveTerminal.asOfMs = liveTerminal.bell?.startedAtMs ?? terminal.asOfMs; // replaced below
        const liveBell = {
            kind: 'end', startedAtMs: 3_100_000, durationMs: 4000,
            previousSubject: '数学', fromRest: false, boundaryMs: 3_100_000,
        };
        liveTerminal.bell = liveBell;
        liveTerminal.asOfMs = liveBell.startedAtMs;
        liveTerminal.snap = false;
        env.clock.now = 4_000_000;
        classroomSetData(id, liveTerminal);
        env.clock.step(1000 / 60);
        assert.equal(classroomInspect(id).bellActive, true);
        env.doc.hidden = true;
        env.doc.dispatch('visibilitychange');
        env.clock.now += 10_000;
        env.doc.hidden = false;
        env.doc.dispatch('visibilitychange');
        assert.equal(classroomInspect(id).bellActive, false);
        env.clock.flushFrame();
        assert.equal(env.clock.rafQueue.size, 0, 'terminal expired-bell resume does not start a loop');
        const finalFinished = env.calls.filter(([name]) => name === 'OnClassroomBellFinishedAsync');
        assert.equal(finalFinished.length, 3);
    });
});

test('reduced motion settles after one paint and ticks the countdown with one-shot timers', () => {
    withEnvironment({ reduced: true }, (env) => {
        const id = env.create();
        const ctx = env.root.refs.strings.getContext('2d');
        const payload = FIXTURE('math-1020');
        payload.asOfMs = payload.scene.countdownEndMs - 1_800_000; // exactly 30:00 remaining
        classroomSetData(id, payload);
        assert.equal(env.clock.rafQueue.size, 1, 'one settle paint');
        assert.equal(env.bridgeMessages.length, 0, 'reduced motion never requests high refresh');
        env.clock.flushFrame();
        assert.equal(env.clock.rafQueue.size, 0, 'no continuous rAF in reduced motion');
        assert.equal(classroomInspect(id).motionActive, false);
        assert.equal(classroomInspect(id).framePending, false);
        assert.equal(classroomInspect(id).lowCost, true);
        assert.equal(env.root.dataset.sfQuality, 'low');
        assert.equal(ctx.strokes, 9, 'static frame still paints all strings at low sample cost');
        assert.equal(env.root.refs.time.children.map((cell) => cell.textContent).join('').replace(/\s/g, ''), '30:00');
        const [timerId, timer] = [...env.clock.timers.entries()][0];
        assert.ok(timerId > 0);
        assert.ok(timer.at - env.clock.now <= 1000 && timer.at - env.clock.now > 0);
        clearWrites(env.root);

        // Advancing without firing timers must not cause frames or text writes.
        env.clock.now += 500;
        assert.equal(env.clock.rafQueue.size, 0);

        // Fire the countdown wake-up ~at the next displayed second.
        env.clock.now = timer.at + 1;
        assert.equal(env.clock.runDueTimers(), 1);
        assert.equal(env.clock.rafQueue.size, 1, 'timer requests one repaint only');
        assert.equal(classroomInspect(id).motionActive, false, 'single countdown paint is not motion-active');
        env.clock.flushFrame();
        assert.equal(env.clock.rafQueue.size, 0, 'countdown tick settles again after one frame');
        assert.equal(env.root.refs.time.children.map((cell) => cell.textContent).join('').replace(/\s/g, ''), '29:59');
        const cellsWritten = env.root.refs.time.children.reduce((sum, cell) => sum + cell.textWrites.length, 0);
        assert.equal(cellsWritten, 4, 'only the four changed glyphs are written');
        assert.equal(countAttr(env.root.refs.time, 'aria-label'), 1, 'ARIA label updates with the second');
        assert.equal(env.bridgeMessages.length, 0);
        assert.equal(env.clock.rafQueue.size, 0);
        assert.ok([...env.clock.timers.values()].some((t) => t.at > env.clock.now));

        // Runtime reduced-motion preference switch settles an already-running loop immediately.
        env.media.reduced = false;
        for (const fn of env.mediaListeners.get('reduced') || []) fn();
        assert.equal(env.clock.rafQueue.size, 1);
        env.clock.flushFrame();
        assert.equal(env.clock.rafQueue.size, 1, 'full motion keeps the continuous loop');
        assert.equal(classroomInspect(id).motionActive, true);
        env.media.reduced = true;
        for (const fn of env.mediaListeners.get('reduced') || []) fn();
        assert.equal(classroomInspect(id).motionActive, false);
        assert.equal(classroomInspect(id).lowCost, true);
        assert.equal(env.clock.rafQueue.size, 1, 'only one settle paint remains');
        env.clock.flushFrame();
        assert.equal(env.clock.rafQueue.size, 0, 'reduced motion settles without continuous animation');
    });
});

test('countdown DOM text/style only updates when the rounded display value changes', () => {
    withEnvironment({ cores: 2, memory: 2 }, (env) => {
        const id = env.create();
        const payload = FIXTURE('math-1020');
        payload.asOfMs = payload.scene.countdownEndMs - 1_800_000;
        classroomSetData(id, payload);
        const ctx = env.root.refs.strings.getContext('2d');
        env.clock.flushFrame(); // settle initial paint
        clearWrites(env.root);
        const strokeBase = ctx.strokes;
        let timeFrames = 0;
        for (let frame = 0; frame < 60; frame++) {
            env.clock.step(1000 / 120); // 0.5 s, no displayed second boundary
            const writes = env.root.refs.time.children.reduce((sum, cell) => sum + cell.textWrites.length, 0);
            if (writes) timeFrames++;
        }
        assert.equal(ctx.strokes - strokeBase, 60 * 9, 'every 120 Hz frame still draws');
        assert.equal(timeFrames, 0, 'countdown glyphs are untouched during unchanged seconds');
        assert.equal(countAttr(env.root.refs.time, 'aria-label'), 0);
        assert.equal(countStyle(env.root.refs.heading, 'opacity'), 0);
        assert.equal(countStyle(env.root.refs.heading, 'transform'), 0);
        assert.equal(env.root.refs.island.styleWrites.length, 0, 'island layout styles are not rewritten');
        assert.equal(countStyle(env.root.refs.island, 'width'), 0);
        assert.equal(countStyle(env.root.refs.island, 'height'), 0);
        assert.equal(countStyle(env.root.refs.island, 'top'), 0);
        assert.equal(countStyle(env.root.refs.time, 'opacity'), 0);
        assert.equal(countStyle(env.root.refs.time, 'visibility'), 0);
        assert.equal(env.root.refs.stringsDesc.textWrites.length, 0, 'rounded percentage unchanged');
        assert.equal(countAttr(env.root.refs.heading, 'aria-hidden'), 0);
        assert.equal(countAttr(env.root.refs.notice, 'aria-hidden'), 0);

        // Cross exactly one second boundary: one text update, on one frame, of changed cells only.
        let textFrames = 0;
        let seenWrites = 0;
        for (let frame = 0; frame < 61; frame++) {
            env.clock.step(1000 / 120);
            const total = env.root.refs.time.children.reduce((sum, cell) => sum + cell.textWrites.length, 0);
            const writes = total - seenWrites;
            seenWrites = total;
            if (writes) {
                textFrames++;
                assert.ok(writes <= 4, `at most the changed glyphs are written, got ${writes}`);
            }
        }
        assert.equal(textFrames, 1);
        assert.equal(countAttr(env.root.refs.time, 'aria-label'), 1);
        assert.equal(env.root.refs.time.children.map((cell) => cell.textContent).join('').replace(/\s/g, ''), '29:59');
    });
});

test('snapshot is read-only, safe and cleared on null payload or dispose', () => {
    withEnvironment({}, (env) => {
        const id = env.create();
        assert.equal(env.win.StudyOSClassroomSnapshot, null);
        const descriptor = Object.getOwnPropertyDescriptor(env.win, 'StudyOSClassroomSnapshot');
        assert.equal(typeof descriptor.get, 'function');
        assert.equal('value' in descriptor, false, 'snapshot is exposed through a read-only getter');

        const payload = FIXTURE('math-1020');
        payload.asOfMs = 1797560400000;
        payload.copy.topic = 'SNEAKY_TOPIC_TEXT';
        payload.copy.side = 'SNEAKY_TEACHER_TEXT';
        classroomSetData(id, payload);
        const snapshot = env.win.StudyOSClassroomSnapshot;
        assert.deepEqual(Object.keys(snapshot).sort(), [
            'asOfMs', 'countdownEndMs', 'hasCountdown', 'kind', 'progressEndMs', 'progressStartMs',
        ]);
        assert.deepEqual({ ...snapshot }, {
            kind: 'inClass',
            progressStartMs: payload.scene.progressStartMs,
            progressEndMs: payload.scene.progressEndMs,
            hasCountdown: true,
            countdownEndMs: payload.scene.countdownEndMs,
            asOfMs: payload.asOfMs,
        });
        assert.equal(Object.isFrozen(snapshot), true);
        const serialized = JSON.stringify(snapshot);
        assert.equal(/SNEAKY|token|立体几何|示例主讲|12\.18|task/i.test(serialized), false);
        assert.throws(() => { env.win.StudyOSClassroomSnapshot = { kind: 'hacked' }; }, TypeError);
        assert.equal(env.win.StudyOSClassroomSnapshot.kind, 'inClass');
        assert.equal(Object.isFrozen(env.win.StudyOSClassroomSnapshot), true);

        const terminal = FIXTURE('after-school');
        classroomSetData(id, terminal);
        assert.deepEqual({ ...env.win.StudyOSClassroomSnapshot }, {
            kind: 'afterSchool',
            progressStartMs: null,
            progressEndMs: null,
            hasCountdown: false,
            countdownEndMs: null,
            asOfMs: terminal.asOfMs,
        });

        classroomSetData(id, null);
        assert.equal(env.win.StudyOSClassroomSnapshot, null);
        assert.equal(classroomInspect(id).motionActive, false);

        classroomSetData(id, FIXTURE('math-1020'));
        assert.equal(env.win.StudyOSClassroomSnapshot.kind, 'inClass');
        classroomDispose(id);
        assert.equal(env.win.StudyOSClassroomSnapshot, null);
        assert.equal(env.win.StudyOSClassroomSnapshot, null);
        env.ids.length = 0;
    });
});

test('motion-state is posted once per real transition and bridge failures are contained', () => {
    withEnvironment({}, (env) => {
        const id = env.create();
        classroomSetData(id, FIXTURE('math-1020'));
        assert.deepEqual(env.bridgeMessages.map((text) => JSON.parse(text)), [
            { v: 1, type: 'motion-state', active: true, reason: 'classroom' },
        ]);
        for (let frame = 0; frame < 40; frame++) env.clock.step(1000 / 120);
        assert.equal(env.bridgeMessages.length, 1, 'no per-frame bridge traffic');

        const again = FIXTURE('math-1020');
        again.revision = 5;
        again.asOfMs += 500;
        classroomSetData(id, again);
        assert.equal(env.bridgeMessages.length, 1, 'still active -> no duplicate signal');
        classroomSetLowPower(id, true);
        assert.equal(env.bridgeMessages.length, 1, 'low power changes cost only, not frame cadence');
        for (let frame = 0; frame < 10; frame++) env.clock.step(1000 / 120);
        assert.equal(env.bridgeMessages.length, 1);

        classroomSetUi(id, 'hidden', false);
        assert.deepEqual(env.bridgeMessages.map((text) => JSON.parse(text).active), [true, false]);
        classroomSetUi(id, 'today', false);
        assert.deepEqual(env.bridgeMessages.map((text) => JSON.parse(text).active), [true, false, true]);
        env.clock.step(1000 / 60);
        classroomDispose(id);
        env.ids.length = 0;
        assert.deepEqual(env.bridgeMessages.map((text) => JSON.parse(text).active), [true, false, true, false]);
        assert.equal(JSON.parse(env.bridgeMessages.at(-1)).reason, 'classroom');
        assert.equal(JSON.parse(env.bridgeMessages.at(-1)).v, 1);
    });

    withEnvironment({ reduced: true }, (env) => {
        const id = env.create();
        classroomSetData(id, FIXTURE('math-1020'));
        env.clock.flushFrame();
        assert.equal(env.bridgeMessages.length, 0, 'settled reduced motion is never active');
    });

    withEnvironment({ bridge: 'throwing' }, (env) => {
        const id = env.create();
        assert.doesNotThrow(() => classroomSetData(id, FIXTURE('math-1020')));
        assert.doesNotThrow(() => env.clock.step(1000 / 60));
        assert.equal(classroomInspect(id).motionActive, true);
        assert.doesNotThrow(() => classroomSetUi(id, 'hidden', false));
        assert.equal(classroomInspect(id).motionActive, false);
    });

    withEnvironment({ bridge: 'missing' }, (env) => {
        const id = env.create();
        assert.doesNotThrow(() => classroomSetData(id, FIXTURE('math-1020')));
        assert.doesNotThrow(() => env.clock.step(1000 / 60));
        assert.doesNotThrow(() => classroomDispose(id));
        env.ids.length = 0;
    });
});

test('timetable spring animates, stops idle rAF and scopes will-change hints', () => {
    // Paint-cost audit: large full-screen layers are only hinted while their spring is moving.
    const backdropBlock = /\.sf-backdrop\s*\{[^}]*\}/.exec(cssSource)?.[0] ?? '';
    const homeBlock = /\.sf-home\s*\{[^}]*\}/.exec(cssSource)?.[0] ?? '';
    assert.ok(backdropBlock && homeBlock);
    assert.equal(/will-change/.test(backdropBlock), false);
    assert.equal(/will-change/.test(homeBlock), false);
    assert.match(cssSource, /\[data-sf-page-moving="true"\] \.sf-backdrop \{ will-change: opacity; \}/);
    assert.match(cssSource, /\[data-sf-page-moving="true"\] \.sf-home \{ will-change: transform, opacity; \}/);
    assert.match(cssSource, /\[data-sf-expand-moving="true"\] \.sf-island \{ will-change: width, height, top; \}/);
    assert.match(cssSource, /\[data-sf-expand-moving="true"\] \.sf-island__inside \{ will-change: opacity, transform; \}/);

    withEnvironment({}, (env) => {
        const id = env.create();
        const ctx = env.root.refs.strings.getContext('2d');
        classroomSetData(id, FIXTURE('math-1020'));
        env.clock.step(1000 / 60);
        assert.equal(classroomInspect(id).motionActive, true);
        classroomSetUi(id, 'timetable', true);
        assert.equal(env.root.dataset.sfPageMoving, 'true');
        assert.equal(env.root.dataset.sfExpandMoving, 'true');
        assert.equal(env.clock.rafQueue.size, 1);
        let settledAt = -1;
        for (let frame = 0; frame < 360; frame++) {
            env.clock.step(1000 / 60);
            const info = classroomInspect(id);
            if (info.page >= 0.999 && info.expand >= 0.999 && env.clock.rafQueue.size === 0) {
                settledAt = frame;
                break;
            }
        }
        assert.ok(settledAt > 0, 'page and expand springs settle within a few seconds');
        assert.equal(env.root.dataset.sfPageMoving, undefined);
        assert.equal(env.root.dataset.sfExpandMoving, undefined);
        assert.equal(classroomInspect(id).motionActive, false, 'settled timetable page is idle even for an active lesson');
        assert.equal(classroomInspect(id).canvasCleared, true);
        assert.equal(ctx.strokes > 0, true);
        const strokesWhenSettled = ctx.strokes;
        env.clock.step(1000);
        assert.equal(ctx.strokes, strokesWhenSettled, 'no idle string drawing in the timetable page');
        assert.deepEqual(env.bridgeMessages.map((text) => JSON.parse(text).active), [true, false]);

        classroomSetUi(id, 'today', false);
        assert.equal(env.clock.rafQueue.size, 1);
        assert.equal(env.root.dataset.sfPageMoving, 'true');
        for (let frame = 0; frame < 360; frame++) env.clock.step(1000 / 60);
        assert.equal(classroomInspect(id).page < 0.001, true);
        assert.equal(env.root.dataset.sfPageMoving, undefined);
        assert.equal(env.root.dataset.sfExpandMoving, undefined);
        assert.equal(classroomInspect(id).motionActive, true, 'home view resumes continuous motion');
        assert.deepEqual(env.bridgeMessages.map((text) => JSON.parse(text).active), [true, false, true]);
    });
});

test('snapshot helper only exposes the six safe fields', () => {
    const snap = classroomSnapshotFromPayload({
        asOfMs: 123,
        revision: 9,
        copy: { topic: 'secret' },
        scene: {
            kind: 'break', progressStartMs: 10, progressEndMs: 20,
            hasCountdown: true, countdownEndMs: 30, lesson: { teacher: 'secret' },
        },
    }, 999);
    assert.deepEqual({ ...snap }, {
        kind: 'break', progressStartMs: 10, progressEndMs: 20,
        hasCountdown: true, countdownEndMs: 30, asOfMs: 123,
    });
    assert.equal(classroomSnapshotFromPayload(null, 1), null);
    assert.equal(classroomSnapshotFromPayload({ asOfMs: 1 }, 2), null);
});

// ── StudyOS · 放学｜落日 ────────────────────────────────────────────────────────────────────

const easeOf = (x) => (x <= 0 ? 0 : x >= 1 ? 1 : x * x * (3 - 2 * x));
const alpha3Of = (x) => Math.round(Math.max(0, Math.min(1, Number(x) || 0)) * 1000) / 1000;

function afterSchoolBellFor(prev, revision) {
    const p = FIXTURE('after-end-bell');
    p.revision = revision;
    p.asOfMs = prev.scene.progressEndMs;
    p.snap = false;
    p.scene.previousLesson = structuredClone(prev.scene.lesson);
    p.targets.taskLesson = structuredClone(prev.scene.lesson);
    p.targets.stepsLesson = structuredClone(prev.scene.lesson);
    p.targets.footLesson = structuredClone(prev.scene.lesson);
    p.bell = {
        kind: 'end',
        startedAtMs: prev.scene.progressEndMs,
        durationMs: 4000,
        previousSubject: prev.scene.lesson.subject,
        fromRest: false,
        boundaryMs: prev.scene.progressEndMs,
    };
    p.copy.bellBrief = prev.scene.lesson.subject + ' 下课';
    return p;
}

function priorOf(env) {
    return env.root.refs.home.children.find((child) => child.className === 'sf-prior') || null;
}

test('sunset geometry matches the approved 落日 background and starts from the real lesson', () => {
    assert.equal(SUNSET_MS, 2800);
    // Final frame from the handoff Day/Night background (main string y at centre x=195).
    assert.ok(Math.abs(sunsetEndY(0.5, 0) - 429.10292779854933) < 1e-9);
    assert.ok(Math.abs(sunsetEndY(0, 0) - 450.11246908698377) < 1e-9);
    assert.ok(Math.abs(sunsetEndY(1, 0) - 434.89749209736766) < 1e-9);
    assert.ok(Math.abs(sunsetEndY(0.5, 1) - 444.7184650837074) < 1e-9);
    // The main point starts at the real progress and returns to the centre by 1.44 s.
    assert.equal(sunsetU(0.98, 0.08), 0.98);
    assert.equal(sunsetU(0.98, 2.8), 0.5);
    assert.ok(Math.abs(sunsetU(1, 1.44) - 0.5) < 1e-12);
    // At s = 0 every wire is exactly the real lesson family (actual subject and phase).
    for (const subject of [0, 1, 2, 3, 4, 5]) {
        for (const u of [0, 0.31, 0.78, 1]) {
            for (const j of [0, 3 / 7, 1]) {
                const expected = lesson(subject, u, j, 0.41);
                assert.ok(Math.abs(sunsetWireY(subject, 0.41, u, j, 0) - expected[1]) < 1e-12);
            }
        }
    }
    // By 1.74 s every wire has relaxed to the approved `end` family.
    for (const j of [0, 0.5, 1]) {
        assert.ok(Math.abs(sunsetWireY(2, 0.4, 0.25, j, 1.74) - sunsetEndY(0.25, j)) < 1e-9);
    }
    const out = new Float64Array(8 * 131 * 2);
    sunsetRowsInto(out, 5, 0.42, 0.98, 2.8, 130);
    for (let i = 0; i < 8; i++) {
        for (const n of [0, 37, 65, 130]) {
            const x = out[(i * 131 + n) * 2];
            const y = out[(i * 131 + n) * 2 + 1];
            assert.ok(Math.abs(x - 390 * n / 130) < 1e-9);
            assert.ok(Math.abs(y - sunsetEndY(n / 130, i / 7)) < 1e-9);
        }
    }
    // Rows at s = 0 are bit-equal to the live lesson rows for the real subject/phase/u0.
    sunsetRowsInto(out, 3, 0.55, 0.72, 0, 130);
    for (let i = 0; i < 8; i++) {
        for (const n of [0, 65, 130]) {
            const expected = lesson(3, n / 130, i / 7, 0.55);
            assert.ok(Math.abs(out[(i * 131 + n) * 2] - expected[0]) < 1e-9);
            assert.ok(Math.abs(out[(i * 131 + n) * 2 + 1] - expected[1]) < 1e-9);
        }
    }
    const tl = {};
    sunsetTimelineInto(tl, 0);
    assert.deepEqual({ ...tl }, { exit: 0, settle: 0, bloom: 0, enter: 0, link: 0, sun: 0 });
    sunsetTimelineInto(tl, 2.8);
    assert.deepEqual({ ...tl }, { exit: 1, settle: 1, bloom: 1, enter: 1, link: 1, sun: 1 });
    assert.equal(sunsetTimelineInto(tl, 0.36).exit, 1, 'prior content leaves by 360 ms');
    assert.equal(sunsetTimelineInto(tl, 0.29).enter, 0, 'title starts at 290 ms');
    assert.equal(sunsetTimelineInto(tl, 1.06).enter, 1, 'title settles at 1060 ms');
    assert.equal(sunsetTimelineInto(tl, 0.84).link, 0, 'record entry starts at 840 ms');
    assert.equal(sunsetTimelineInto(tl, 1.4).link, 1, 'record entry settles at 1400 ms');
    assert.equal(sunsetTimelineInto(tl, 0.43).bloom, 0, 'sun blooms from 430 ms');
    assert.equal(sunsetTimelineInto(tl, 1.53).bloom, 1, 'sun reaches r=50 at 1530 ms');
});

test('motion policy: only a running sunset transition asks for extra frames', () => {
    const base = {
        active: true, view: 'today', documentHidden: false, reduced: false, page: 0,
        pageBusy: false, expandBusy: false, transitionActive: false, tapActive: false,
        bellLive: false, bellElapsed: 0, bellDuration: 4000, kind: 'afterSchool',
    };
    assert.equal(needsAnimationFrame({ ...base, sunsetActive: false }), false);
    assert.equal(needsAnimationFrame({ ...base, sunsetActive: true }), true);
    assert.equal(needsAnimationFrame({ ...base, sunsetActive: true, reduced: true }), false);
    assert.equal(needsAnimationFrame({ ...base, sunsetActive: true, view: 'hidden' }), false);
    assert.equal(needsAnimationFrame({ ...base, sunsetActive: true, documentHidden: true }), false);
});

test('after-school first paint is the static sunset final frame: no transition, no idle loop', () => {
    withEnvironment({}, (env) => {
        const id = env.create();
        const sun = env.root.refs.sunsetCanvas.getContext('2d');
        const main = env.root.refs.strings.getContext('2d');
        classroomSetData(id, FIXTURE('after-school'));
        assert.equal(env.root.dataset.sfState, 'afterSchool');
        assert.equal(env.clock.rafQueue.size, 1, 'exactly one settle paint');
        env.clock.flushFrame();
        const info = classroomInspect(id);
        assert.equal(info.sunsetPresent, true);
        assert.equal(info.sunsetActive, false);
        assert.equal(info.sunsetSeconds, 2.8);
        assert.equal(info.sunsetDrawn, true);
        assert.equal(env.clock.rafQueue.size, 0, 'terminal sunset stops rAF');
        assert.equal(info.motionActive, false);
        assert.equal(env.bridgeMessages.length, 0, 'static sunset never requests high refresh');
        assert.ok(sun.strokes >= 8, 'eight wires are painted on the sunset canvas');
        assert.ok(sun.fills >= 2, 'glow and clipped sun are filled');
        assert.equal(main.strokes, 0);
        assert.equal(main.clears, 1);
        assert.equal(env.root.refs.sunsetArrival.style.opacity, '1');
        assert.equal(env.root.refs.sunsetAfter.style.opacity, '1');
        assert.equal(env.root.refs.sunsetAfter.style.pointerEvents, 'auto');
        assert.equal(env.root.refs.sunsetArrival.style.transform, 'translate3d(0,0px,0)');
        assert.equal(priorOf(env), null, 'no prior snapshot is created for a direct entry');
        const strokes = sun.strokes;
        env.clock.step(1000);
        assert.equal(sun.strokes, strokes, 'settled artwork is cached and never repainted idle');
        assert.equal(env.clock.rafQueue.size, 0);
    });
});

test('last-lesson end plays the sunset transition once from the real last frame and settles static', () => {
    withEnvironment({}, (env) => {
        const id = env.create();
        const sun = env.root.refs.sunsetCanvas.getContext('2d');
        const main = env.root.refs.strings.getContext('2d');
        const prev = FIXTURE('math-1020');
        prev.asOfMs = prev.scene.progressEndMs;
        prev.revision = 20;
        prev.snap = true;
        classroomSetData(id, prev);
        env.clock.flushFrame(); // the real last lesson frame (countdown 00:00)
        assert.ok(main.strokes >= 9);
        const mainClears = main.clears;

        env.clock.now += 16;
        classroomSetData(id, afterSchoolBellFor(prev, 21));
        let info = classroomInspect(id);
        assert.equal(env.root.dataset.sfState, 'afterSchool');
        assert.equal(info.sunsetPresent, true);
        assert.equal(info.sunsetActive, true);
        assert.equal(info.sunsetSubject, 1, 'mathematics from the real last lesson');
        assert.ok(Math.abs(info.sunsetU0 - 1) < 1e-9, 'real progress point at the boundary');
        assert.equal(info.sunsetPrior, true);
        assert.ok(priorOf(env), 'real last frame is captured as the prior overlay');
        assert.equal(env.clock.rafQueue.size, 1);
        assert.equal(info.motionActive, true);
        const context = env.root.refs.sunsetCanvas;
        assert.ok(context.width > 0 && context.height === Math.round(460 * 3), 'sunset canvas sized for the dpr');

        // t = 0: real last frame still visible, arrival/entry not yet started.
        env.clock.flushFrame();
        info = classroomInspect(id);
        assert.equal(info.sunsetSeconds, 0);
        assert.equal(env.root.refs.sunsetArrival.style.opacity, '0');
        assert.equal(env.root.refs.sunsetAfter.style.opacity, '0');
        assert.equal(env.root.refs.sunsetAfter.style.pointerEvents, 'none');
        const firstPrior = priorOf(env);
        assert.equal(firstPrior.style.opacity, '1');
        assert.equal(firstPrior.children[1].getContext('2d').drawImages, 1, 'previous strings bitmap was copied');
        assert.equal(main.clears, mainClears + 1, 'old strings canvas cleared once');
        assert.equal(sun.strokes, 8, 'only the 8 relaxing wires at s=0 (sun/glow not yet visible)');

        // 200 ms: prior is fading, title/entry still absent.
        env.clock.step(200);
        info = classroomInspect(id);
        assert.ok(Math.abs(info.sunsetSeconds - 0.2) < 1e-9);
        assert.equal(env.root.refs.sunsetArrival.style.opacity, '0');
        assert.equal(env.root.refs.sunsetAfter.style.opacity, '0');
        const fading = priorOf(env);
        assert.ok(fading && Number(fading.style.opacity) > 0 && Number(fading.style.opacity) < 1);
        assert.equal(fading.style.transform, `translate3d(0,${Math.round(-10 * easeOf(0.2 / 0.36) * 100) / 100}px,0)`);
        assert.ok(sun.strokes > 8, 'sun appears after 0 ms and wires keep relaxing');

        // 500 ms: prior gone, title floating in, entry not yet.
        env.clock.step(300);
        info = classroomInspect(id);
        assert.ok(Math.abs(info.sunsetSeconds - 0.5) < 1e-9);
        assert.equal(priorOf(env), null, 'prior snapshot is dropped at 360 ms');
        assert.equal(info.sunsetPrior, false);
        const enter500 = alpha3Of(easeOf((0.5 - 0.29) / 0.77));
        assert.equal(env.root.refs.sunsetArrival.style.opacity, String(enter500));
        assert.equal(env.root.refs.sunsetAfter.style.opacity, '0');
        const y500 = Math.round(15 * (1 - easeOf((0.5 - 0.29) / 0.77)) * 100) / 100;
        assert.equal(env.root.refs.sunsetArrival.style.transform, `translate3d(0,${y500}px,0)`);

        // 1000 ms: title almost in, entry rising.
        env.clock.step(500);
        assert.equal(env.root.refs.sunsetArrival.style.opacity, String(alpha3Of(easeOf((1.0 - 0.29) / 0.77))));
        assert.equal(env.root.refs.sunsetAfter.style.opacity, String(alpha3Of(easeOf((1.0 - 0.84) / 0.56))));
        assert.equal(env.root.refs.sunsetAfter.style.pointerEvents, 'none');

        // 1450 ms: title and record entry have settled; background may still be relaxing.
        env.clock.step(450);
        info = classroomInspect(id);
        assert.ok(Math.abs(info.sunsetSeconds - 1.45) < 1e-9);
        assert.equal(info.sunsetActive, true);
        assert.equal(env.root.refs.sunsetArrival.style.opacity, '1');
        assert.equal(env.root.refs.sunsetArrival.style.transform, 'translate3d(0,0px,0)');
        assert.equal(env.root.refs.sunsetAfter.style.opacity, '1');
        assert.equal(env.root.refs.sunsetAfter.style.transform, 'translate3d(0,0px,0)');
        assert.equal(env.root.refs.sunsetAfter.style.pointerEvents, 'auto');

        // 2850 ms: timeline elapsed -> static final frame; the legacy island bell may still be
        // finishing its own icon morph, then the loop stops for good.
        env.clock.step(1400);
        info = classroomInspect(id);
        assert.equal(info.sunsetSeconds, 2.8);
        assert.equal(info.sunsetActive, false);
        assert.equal(info.sunsetDrawn, true);
        env.clock.step(1300);
        assert.equal(env.clock.rafQueue.size, 0, 'no frame loop once sunset and bell are done');
        assert.equal(classroomInspect(id).motionActive, false);
        const strokesStatic = sun.strokes;
        env.clock.step(1000);
        assert.equal(sun.strokes, strokesStatic, 'final sunset artwork is never repainted idle');
        assert.deepEqual(env.bridgeMessages.map((text) => JSON.parse(text).active), [true, false]);
    });
});

test('sunset never replays: snap, same-state refresh, later after-school payloads and reduced motion show the final frame', () => {
    // Reduced motion: a real boundary bell still lands directly on the static background.
    withEnvironment({ reduced: true }, (env) => {
        const id = env.create();
        const prev = FIXTURE('math-1020');
        prev.asOfMs = prev.scene.progressEndMs;
        prev.revision = 30;
        prev.snap = true;
        classroomSetData(id, prev);
        env.clock.flushFrame();
        env.clock.now += 16;
        classroomSetData(id, afterSchoolBellFor(prev, 31));
        const info = classroomInspect(id);
        assert.equal(info.sunsetPresent, true);
        assert.equal(info.sunsetActive, false);
        assert.equal(info.sunsetPrior, false);
        assert.equal(env.clock.rafQueue.size, 1, 'reduced motion: one settle paint only');
        env.clock.flushFrame();
        assert.equal(env.clock.rafQueue.size, 0);
        assert.equal(classroomInspect(id).motionActive, false);
        assert.equal(env.root.refs.sunsetArrival.style.opacity, '1');
        assert.equal(env.root.refs.sunsetAfter.style.pointerEvents, 'auto');
    });

    // Normal motion: first payload after a reload is a snap -> static final, no transition.
    withEnvironment({}, (env) => {
        const id = env.create();
        const prev = FIXTURE('math-1020');
        prev.asOfMs = prev.scene.progressEndMs;
        prev.revision = 40;
        prev.snap = true;
        classroomSetData(id, prev);
        env.clock.flushFrame();
        env.clock.now += 16;
        const snapBell = afterSchoolBellFor(prev, 41);
        snapBell.snap = true; // resume / first load with an unexpired bell record
        classroomSetData(id, snapBell);
        let info = classroomInspect(id);
        assert.equal(info.sunsetActive, false, 'snap never starts the transition');
        assert.equal(info.sunsetPrior, false);
        env.clock.flushFrame();
        info = classroomInspect(id);
        assert.equal(info.sunsetSeconds, 2.8);
        assert.equal(env.root.refs.sunsetArrival.style.opacity, '1');
        assert.equal(env.root.refs.sunsetAfter.style.pointerEvents, 'auto');

        // A later after-school payload of any kind (poll, re-sync, bell key change) stays static.
        const later = afterSchoolBellFor(prev, 42);
        later.bell.startedAtMs += 10;
        later.bell.boundaryMs += 10;
        later.asOfMs = later.bell.startedAtMs;
        classroomSetData(id, later);
        info = classroomInspect(id);
        assert.equal(info.sunsetActive, false);
        assert.equal(priorOf(env), null);
        env.clock.flushFrame();
        assert.equal(classroomInspect(id).sunsetSeconds, 2.8);
    });
});

test('native merged after-school stops frames at 2.8 s even while the bell record is alive, then fires its finish callback', () => {
    withEnvironment({ merged: true }, (env) => {
        const id = env.create();
        const prev = FIXTURE('math-1020');
        prev.asOfMs = prev.scene.progressEndMs;
        prev.revision = 70;
        prev.snap = true;
        classroomSetData(id, prev);
        env.clock.flushFrame();
        env.clock.now += 16;
        const bell = afterSchoolBellFor(prev, 71);
        classroomSetData(id, bell);
        env.clock.flushFrame();
        assert.equal(classroomInspect(id).sunsetActive, true);
        env.clock.step(2800);
        let info = classroomInspect(id);
        assert.equal(info.sunsetActive, false);
        assert.equal(info.sunsetSeconds, 2.8);
        assert.equal(env.clock.rafQueue.size, 0, 'no rAF after the artwork settles in merged mode');
        assert.equal(info.motionActive, false);
        assert.equal(env.calls.filter(([name]) => name === 'OnClassroomBellFinishedAsync').length, 0);
        const wake = [...env.clock.timers.values()].sort((a, b) => a.at - b.at)[0];
        assert.ok(wake && wake.at > env.clock.now, 'a one-shot wake remains for the bell finish');
        env.clock.now = wake.at + 1;
        env.clock.runDueTimers();
        assert.equal(env.clock.rafQueue.size, 1, 'the bell finish callback gets one settle frame');
        env.clock.flushFrame();
        const finished = env.calls.filter(([name]) => name === 'OnClassroomBellFinishedAsync');
        assert.equal(finished.length, 1);
        assert.equal(finished[0][1], bell.bell.boundaryMs);
        assert.equal(env.clock.rafQueue.size, 0, 'no 0 ms wake loop while waiting for the bell record');
        assert.equal(classroomInspect(id).motionActive, false);
    });
});

test('sunset transition is interruptible by a state change and releases on background', () => {
    withEnvironment({}, (env) => {
        const id = env.create();
        const main = env.root.refs.strings.getContext('2d');
        const prev = FIXTURE('math-1020');
        prev.asOfMs = prev.scene.progressEndMs;
        prev.revision = 50;
        prev.snap = true;
        classroomSetData(id, prev);
        env.clock.flushFrame();
        env.clock.now += 16;
        classroomSetData(id, afterSchoolBellFor(prev, 51));
        env.clock.flushFrame();
        env.clock.step(300);
        assert.equal(classroomInspect(id).sunsetActive, true);
        assert.ok(priorOf(env));

        // Interruption: the timetable changes / a lesson comes back while the sunset is running.
        const back = FIXTURE('math-1020');
        back.asOfMs = prev.asOfMs + 300;
        back.revision = 52;
        back.snap = false;
        classroomSetData(id, back);
        let info = classroomInspect(id);
        assert.equal(info.sunsetPresent, false);
        assert.equal(info.sunsetActive, false);
        assert.equal(priorOf(env), null, 'prior snapshot is removed immediately');
        assert.equal(env.root.dataset.sfState, 'inClass');
        const strokesBefore = main.strokes;
        env.clock.step(1000 / 60);
        assert.ok(main.strokes > strokesBefore, 'the normal classroom loop resumes');
        assert.equal(classroomInspect(id).sunsetDrawn, false, 'sunset canvas is cleared when leaving after-school');

        // Background release during a new transition: no off-screen work, no replay on return.
        classroomSetData(id, prev);
        env.clock.flushFrame();
        env.clock.now += 16;
        classroomSetData(id, afterSchoolBellFor(prev, 60));
        env.clock.flushFrame();
        env.clock.step(200);
        assert.equal(classroomInspect(id).sunsetActive, true);
        env.doc.hidden = true;
        env.doc.dispatch('visibilitychange');
        assert.equal(env.clock.rafQueue.size, 0);
        assert.equal(env.clock.timers.size, 0);
        assert.equal(classroomInspect(id).sunsetActive, false, 'background finishes the transition');
        assert.equal(priorOf(env), null);
        env.clock.now += 5000;
        env.doc.hidden = false;
        env.doc.dispatch('visibilitychange');
        // The real store answers a resume with snap=true; the static final frame is painted.
        const resumed = afterSchoolBellFor(prev, 61);
        resumed.snap = true;
        resumed.asOfMs = resumed.bell.startedAtMs + 5200;
        classroomSetData(id, resumed);
        env.clock.flushFrame();
        info = classroomInspect(id);
        assert.equal(info.sunsetActive, false);
        assert.equal(info.sunsetSeconds, 2.8);
        assert.equal(env.root.refs.sunsetArrival.style.opacity, '1');
        env.clock.step(1300);
        assert.equal(env.clock.rafQueue.size, 0);
        assert.equal(classroomInspect(id).motionActive, false);
    });
});
