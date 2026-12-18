// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

import {
    TAU, clamp, mix, ease, lesson, circle, cue, shape, scaled, subjectIndex,
    timeCenter, countdownCells, ICONS, CONTOURS,
    lessonInto, circleInto, cueInto, lessonRowsInto,
} from './geometry.js';
import {
    CLASS_KINDS as CLASS_KIND_LIST, REST_KINDS as REST_KIND_LIST,
    TERMINAL_KINDS as TERMINAL_KIND_LIST, BELL_MS, BELL_HOLD_MS,
    TAP_RIPPLE_MS, hasContinuousMotion, needsAnimationFrame, countdownChangeDelay,
    nextBellWakeDelay, motionStateMessage, classroomSnapshotFromPayload,
} from './motion-policy.js';
import { createLongPressDetector } from './long-press.js';
import {
    SUNSET_MS, sunsetU, sunsetMainY, sunsetTimelineInto, sunsetRowsInto,
} from './sunset.js';

const IN_MS = 910;
const SUNSET_SECONDS = SUNSET_MS / 1000;
const hexRgb = (value, fallback) => {
    const match = /^#([0-9a-f]{3}|[0-9a-f]{6})$/i.exec(String(value || '').trim());
    if (!match) return fallback;
    let hex = match[1];
    if (hex.length === 3) hex = hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2];
    return [parseInt(hex.slice(0, 2), 16), parseInt(hex.slice(2, 4), 16), parseInt(hex.slice(4, 6), 16)];
};
const HOLD_MS = 3120;
const OUT_MS = BELL_MS - HOLD_MS;
const SVG_NS = 'http://www.w3.org/2000/svg';
const CLASS_KINDS = new Set(CLASS_KIND_LIST);
const REST_KINDS = new Set(REST_KIND_LIST);
const TERMINAL_KINDS = new Set(TERMINAL_KIND_LIST);

const setText = (el, value) => {
    if (el && el.textContent !== String(value ?? '')) el.textContent = String(value ?? '');
};
const svgIcon = (key, size, width = 1.8, fill = 'none') => {
    const svg = document.createElementNS(SVG_NS, 'svg');
    svg.setAttribute('width', String(size));
    svg.setAttribute('height', String(size));
    svg.setAttribute('viewBox', '0 0 24 24');
    svg.setAttribute('fill', fill);
    svg.setAttribute('stroke', 'currentColor');
    svg.setAttribute('stroke-width', String(width));
    svg.setAttribute('stroke-linejoin', 'round');
    svg.setAttribute('stroke-linecap', 'round');
    svg.setAttribute('aria-hidden', 'true');
    const path = document.createElementNS(SVG_NS, 'path');
    path.setAttribute('d', ICONS[key] || '');
    svg.appendChild(path);
    return svg;
};
const bellKey = (bell) => bell ? `${bell.kind}:${bell.boundaryMs ?? bell.startedAtMs}:${bell.startedAtMs}` : null;

// Trusted native capability injected at document start. Browsers, PWAs and older APKs lack this
// global and keep the complete legacy island/long-press flow; never sniff the user agent.
function nativeFluidCloudMerged() {
    return !!(typeof window !== 'undefined' && window
        && window.StudyOSNativeCapabilities
        && window.StudyOSNativeCapabilities.fluidCloudMerged === true);
}

// Rounded DOM writes: style/text/attributes are only touched when the rounded value changes.
// Canvas geometry is never quantized and stays numerically identical to the approved formulas.
const q2 = (value) => Math.round(value * 100) / 100;
const q3 = (value) => Math.round(value * 1000) / 1000;
const q4 = (value) => Math.round(value * 10000) / 10000;
const alpha3 = (value) => q3(clamp(Number(value) || 0));

function progressOf(startMs, endMs, nowMs) {
    if (!Number.isFinite(startMs) || !Number.isFinite(endMs) || endMs <= startMs) return 0;
    return clamp((nowMs - startMs) / (endMs - startMs));
}

function setSimplePlan(plan, type, subject, q, phase) {
    plan.type = type;
    if (type === 'lesson') {
        plan.subject = subject;
        plan.q = q;
        plan.phase = phase;
    } else if (type === 'circle') {
        plan.q = q;
        plan.phase = phase;
    } else if (type === 'cue') {
        plan.on = subject;
        plan.phase = phase;
    }
    return plan;
}

function copyPlan(dst, src) {
    dst.type = src.type;
    dst.subject = src.subject ?? 0;
    dst.q = src.q ?? 0;
    dst.phase = src.phase ?? 0;
    dst.on = !!src.on;
    return dst;
}

// Module-level scratch used only synchronously inside draw(); no async boundary can interleave.
const SAMPLE_FROM = new Float64Array(2);
const SAMPLE_TO = new Float64Array(2);
const CURVE_OUT = new Float64Array(2);

function samplePlanInto(out, plan, u, j, phase) {
    if (plan.type === 'lesson') return lessonInto(out, plan.subject, u, j, plan.phase ?? phase);
    if (plan.type === 'circle') return circleInto(out, u, j);
    return cueInto(out, plan.on, u, j);
}

function curveInto(out, plan, u, j, phase, tap, ripple) {
    if (!plan) {
        out[0] = 0;
        out[1] = 0;
        return out;
    }
    let x;
    let y;
    if (plan.type === 'morph') {
        samplePlanInto(SAMPLE_FROM, plan.from, u, j, plan.phase ?? phase);
        samplePlanInto(SAMPLE_TO, plan.to, u, j, plan.phase ?? phase);
        const ax = SAMPLE_FROM[0];
        const ay = SAMPLE_FROM[1];
        const bx = SAMPLE_TO[0];
        const by = SAMPLE_TO[1];
        const a = plan.progress;
        const h = Math.sin(Math.PI * a);
        const offset = h * (0.55 - j) * 0.036;
        const b = clamp(a + offset);
        x = mix(ax, bx, b);
        y = mix(ay, by, b);
        if (plan.mode === 'lesson-to-open') {
            const angle = -2.65 + u * 7.73 + j * 0.16;
            const grow = 0.93 * h * h;
            x = mix(x, 195 + (173 - 11 * j) * Math.cos(angle), grow);
            y = mix(y, 376 + (119 - 29 * j) * Math.sin(angle)
                + 33 * j * Math.cos(angle) - 29 * Math.cos(angle), grow);
        } else if (plan.mode === 'open-to-circle') {
            y += h * 9 * Math.sin(TAU * (3 * u - a) + j) * Math.sin(Math.PI * u);
        } else if (plan.mode === 'circle-to-cross') {
            x += h * 10 * Math.sin(TAU * u);
            y += h * 23 * Math.sin(TAU * 2 * u);
        } else if (plan.mode === 'cross-to-lesson') {
            x -= h * 24 * Math.sin(TAU * u);
            y += h * 68 * Math.cos(TAU * u + 0.25);
        }
    } else {
        samplePlanInto(out, plan, u, j, plan.phase ?? phase);
        x = out[0];
        y = out[1];
    }
    if (tap) {
        const d = ((x - tap.x) ** 2 + (y - tap.y) ** 2) / 5400;
        y += Math.exp(-d - ripple * 4) * Math.sin(17 * ripple) * 25 * (1 - 0.58 * j);
    }
    out[0] = x;
    out[1] = y;
    return out;
}

// Read-only snapshot + motion-state bridge state shared by all controller instances. The product
// mounts exactly one classroom layer; ownership tracking keeps tests / remounts from clearing a
// snapshot that belongs to a newer controller.
let currentSnapshot = null;
let snapshotOwner = null;

function installSnapshotProperty() {
    if (typeof window === 'undefined' || !window) return;
    try {
        Object.defineProperty(window, 'StudyOSClassroomSnapshot', {
            configurable: true,
            enumerable: true,
            get: () => currentSnapshot,
        });
    } catch {
        // Diagnostics are best-effort; never let an exotic host object break the classroom.
    }
}

if (typeof window !== 'undefined' && window) installSnapshotProperty();

export class ClassroomVisualController {
    constructor(root, dotNetRef) {
        installSnapshotProperty();
        this.root = root;
        this.dotNetRef = dotNetRef;
        this.stage = root.querySelector('[data-sf="stage"]') || root;
        this.refs = Object.create(null);
        for (const el of root.querySelectorAll('[data-sf]')) {
            const key = el.getAttribute('data-sf');
            if (key && !(key in this.refs)) this.refs[key] = el;
        }
        this.canvas = this.refs.strings;
        this.ctx = this.canvas ? this.canvas.getContext('2d') : null;
        this.timeCells = this.refs.time ? Array.from(this.refs.time.querySelectorAll('i')) : [];
        // Sunset (放学) artwork: a dedicated canvas inside the same home layer, painted from the
        // same rAF loop and the same Float64Array scratch buffer as the classroom strings.
        this.sunsetCanvas = this.refs.sunsetCanvas || null;
        this.sunsetCtx = this.sunsetCanvas ? this.sunsetCanvas.getContext('2d') : null;
        this.sunset = null;
        this.sunsetPriorRef = null;
        this.sunsetDrawn = false;
        this.sunsetRedraw = false;
        this.sunsetFrame = { s: SUNSET_SECONDS, active: false };
        this.sunsetTimeline = { exit: 1, settle: 1, bloom: 1, enter: 1, link: 1, sun: 1 };
        this.sunsetPalette = null;
        this.sunsetWireGrad = null;

        this.payload = null;
        this.previousPayload = null;
        this.clockPerf = performance.now();
        this.startPerf = this.clockPerf;
        this.lastFramePerf = -1;
        this.frameHandle = 0;
        this.active = true;
        this.fluidCloudMerged = nativeFluidCloudMerged();
        this.view = root.dataset.sfView || 'today';
        this.expanded = !this.fluidCloudMerged && root.dataset.sfExpanded === 'true';
        this.root.dataset.sfView = this.view;
        this.root.dataset.sfExpanded = String(this.expanded);
        this.layers = { page: this.view === 'timetable' ? 1 : 0, expand: 0 };
        this.vel = { page: 0, expand: 0 };
        this.page = this.layers.page;
        this.expand = 0;
        this.metrics = { w: 390, h: 844, sx: 1, sy: 1, s: 1, dpr: 2 };

        this.mqMotion = window.matchMedia('(prefers-reduced-motion: reduce)');
        this.mqScheme = window.matchMedia('(prefers-color-scheme: dark)');
        this.mqTransparency = window.matchMedia('(prefers-reduced-transparency: reduce)');
        this.reduced = this.mqMotion.matches;
        this.root.dataset.sfReduced = this.reduced ? 'true' : 'false';
        const cores = Number(navigator.hardwareConcurrency) || 8;
        const memory = Number(navigator.deviceMemory) || 8;
        this.lowPower = Boolean(navigator.connection && navigator.connection.saveData)
            || this.reduced || cores <= 4 || memory <= 4;
        this.root.dataset.sfQuality = this.lowPower ? 'low' : 'high';
        this.palette = {
            paper: '#f3eee3', main: '#b5432c', secondary: '#302c26', accent: '#9a3620',
        };

        this.transition = null;
        this.bellContext = null;
        this.boundaryRequestedRevision = -1;
        this.boundaryRequestedMs = -1;
        this.bellFinishedFor = null;
        this.ignoreBellKey = null;
        this.payloadBellKey = null;
        this.currentSubject = 1;
        this.previousSubject = 1;
        this.pendingSnap = false;
        this.suppressBell = false;
        this.documentVisible = !document.hidden;
        this.tap = null;
        this.bellCopyActive = false;
        this.timeText = '';
        this.timeLayout = '';
        this.timeAriaLabel = '';
        this.displaySeconds = NaN;
        this.forceTimeRefresh = true;
        this.lastStringsPct = null;
        this.toggleMode = -1;
        this.lastIconK = null;
        this.canvasCleared = false;
        this.lastFitKey = null;
        this.fastRows = new Float64Array(8 * 321 * 2);
        this.motionActive = false;
        this.dirty = false;
        this.wakeTimer = 0;
        this.resizeFrameHandle = 0;
        this.pageMoving = false;
        this.expandMoving = false;
        this.islandLongPress = this.fluidCloudMerged ? null : createLongPressDetector({
            delayMs: 480,
            onLongPress: () => this.onIslandLongPress(),
        });

        // Reused per-frame scratch objects/plans: the hot loop never allocates arrays or objects.
        this.basePlan = { type: 'circle', subject: 0, q: 0, phase: 0 };
        this.sourcePlan = { type: 'circle', subject: 0, q: 0, phase: 0 };
        this.cuePlan = { type: 'cue', on: false, phase: 0 };
        this.ringPlan = { type: 'circle', q: 0, phase: 0 };
        this.morphPlan = {
            type: 'morph', from: null, to: null, progress: 0, mode: 'generic', phase: 0,
        };
        this.transitionFromPlan = { type: 'circle', subject: 0, q: 0, phase: 0 };
        this.baseScratch = {
            plan: this.basePlan, q: 0, subject: 0, lessonLike: false, preview: false, m: 0,
            hasDot: false, leader: false, course: 0, pause: 0, rest: 0, terminal: 0, iconK: 0,
        };
        this.bellScratch = { bell: null, elapsed: 0, duration: 0, inP: 0, outP: 0 };
        this.fallbackBellContext = {
            prevSubject: '', prevSubjectIndex: 1, fromRest: false, prevM: 1,
        };
        this.frameScratch = {
            payload: null, nowMs: 0, perf: 0, phase: 0, base: this.baseScratch, bell: null,
            k: null, plan: this.basePlan, m: 0, hasDot: false, leaderAlpha: 0, restFactor: 0,
            courseAlpha: 0, pauseAlpha: 0, cueAlpha: 0, terminalAlpha: 0, titleAlpha: 0,
            whyAlpha: 0, followingAlpha: 0, limitsAlpha: 0, iconK: 0, seconds: 0,
            sunset: null,
        };
        this.strokeCache = [];
        this.cache = {
            headingOpacity: NaN, headingY: NaN, headingHidden: '',
            noticeOpacity: NaN, noticeY: NaN, noticeScale: NaN, noticeHidden: '',
            ruleOpacity: NaN, limitsOpacity: NaN, followingOpacity: NaN, whyOpacity: NaN,
            whyTransform: '',
            timeAlpha: NaN, timeX: NaN, timeY: NaN, timeScale: NaN, timeStroke: NaN,
            timeColor: '', timeVisibility: '',
            homeOpacity: NaN, homeY: NaN, homeScale: NaN, homeVisibility: '', homePointer: '',
            backdropOpacity: NaN,
            islandTop: NaN, islandWidth: NaN, islandHeight: NaN, islandRadius: NaN,
            stampLeft: NaN, stampTop: NaN, stampShake: NaN,
            briefLeft: NaN, briefTop: NaN, briefOpacity: NaN,
            smallLeft: NaN, smallTop: NaN, smallOpacity: NaN,
            nameLeft: NaN, nameTop: NaN, nameOpacity: NaN,
            chevLeft: NaN, chevTop: NaN, chevOpacity: NaN, chevRotate: NaN,
            insideLeft: NaN, insideTop: NaN, insideOpacity: NaN, insideY: NaN,
            stepsOpacity: NaN, stepsPointer: '', stepsTabIndex: NaN,
            toggleExpanded: '',
            sunsetEnter: NaN, sunsetEnterY: NaN,
            sunsetLink: NaN, sunsetLinkY: NaN, sunsetLinkPointer: '',
            sunsetPriorOpacity: NaN, sunsetPriorY: NaN,
        };

        this.onPointerDown = this.onPointerDown.bind(this);
        this.onVisibility = this.onVisibility.bind(this);
        this.onResize = this.onResize.bind(this);
        this.onMotionPreference = this.onMotionPreference.bind(this);
        this.onSchemePreference = this.onSchemePreference.bind(this);
        this.onTransparencyPreference = this.onTransparencyPreference.bind(this);
        this.onThemeMutation = this.onThemeMutation.bind(this);
        this.onBodyClassMutation = this.onBodyClassMutation.bind(this);
        this.raf = this.raf.bind(this);
        this.onIslandPointerDown = this.onIslandPointerDown.bind(this);
        this.onIslandPointerMove = this.onIslandPointerMove.bind(this);
        this.onIslandPointerUp = this.onIslandPointerUp.bind(this);
        this.onIslandPointerCancel = this.onIslandPointerCancel.bind(this);
        this.onIslandClickCapture = this.onIslandClickCapture.bind(this);
        this.onIslandContextMenu = this.onIslandContextMenu.bind(this);

        this.initIcon();
        this.refreshPalette();
        this.applyStaticIcons();
        this.bindEvents();
        this.resize();
        if (document.fonts?.ready) {
            document.fonts.ready.then(() => {
                if (!this.active) return;
                this.fitTitle();
                this.resize();
            }).catch(() => {});
        }
        this.onThemeMutation();
        this.kick();
    }

    bindEvents() {
        this.canvas?.addEventListener('pointerdown', this.onPointerDown);
        document.addEventListener('visibilitychange', this.onVisibility);
        window.addEventListener('resize', this.onResize, { passive: true });
        this.mqMotion.addEventListener('change', this.onMotionPreference);
        this.mqScheme.addEventListener('change', this.onSchemePreference);
        this.mqTransparency.addEventListener('change', this.onTransparencyPreference);
        document.fonts?.addEventListener?.('loadingdone', this.onResize);
        this.themeObserver = new MutationObserver(this.onThemeMutation);
        this.themeObserver.observe(document.documentElement, {
            attributes: true, attributeFilter: ['data-theme'],
        });
        if (document.body) {
            this.bodyObserver = new MutationObserver(this.onBodyClassMutation);
            this.bodyObserver.observe(document.body, { attributes: true, attributeFilter: ['class'] });
        }
        if ('ResizeObserver' in window) {
            this.resizeObserver = new ResizeObserver(this.onResize);
            this.resizeObserver.observe(this.stage);
        }
        const toggle = this.refs.toggle;
        if (!this.fluidCloudMerged && toggle && typeof toggle.addEventListener === 'function') {
            toggle.addEventListener('pointerdown', this.onIslandPointerDown);
            toggle.addEventListener('pointermove', this.onIslandPointerMove);
            toggle.addEventListener('pointerup', this.onIslandPointerUp);
            toggle.addEventListener('pointercancel', this.onIslandPointerCancel);
            toggle.addEventListener('pointerleave', this.onIslandPointerCancel);
            toggle.addEventListener('click', this.onIslandClickCapture, true);
            toggle.addEventListener('contextmenu', this.onIslandContextMenu);
        }
    }

    onIslandPointerDown(event) {
        if (this.fluidCloudMerged || !this.islandLongPress || this.view !== 'today' || !event) return;
        if (event.button !== undefined && event.button !== 0) return;
        if (event.isPrimary === false) return;
        this.islandLongPress.down(event.pointerId ?? 0, event.clientX ?? 0, event.clientY ?? 0);
    }

    onIslandPointerMove(event) {
        if (!this.islandLongPress || !event) return;
        this.islandLongPress.move(event.pointerId ?? 0, event.clientX ?? 0, event.clientY ?? 0);
    }

    onIslandPointerUp(event) {
        if (!this.islandLongPress || !event) return;
        this.islandLongPress.up(event.pointerId ?? 0);
    }

    onIslandPointerCancel() {
        this.islandLongPress?.cancel();
    }

    onIslandClickCapture(event) {
        if (!this.islandLongPress) return;
        if (!this.islandLongPress.consumeClickSuppression()) return;
        if (event && typeof event.preventDefault === 'function') event.preventDefault();
        if (event && typeof event.stopImmediatePropagation === 'function') {
            event.stopImmediatePropagation();
        } else if (event && typeof event.stopPropagation === 'function') {
            event.stopPropagation();
        }
    }

    onIslandContextMenu(event) {
        if (this.fluidCloudMerged || this.view !== 'today') return;
        if (event && typeof event.preventDefault === 'function') event.preventDefault();
    }

    onIslandLongPress() {
        if (this.fluidCloudMerged || this.view !== 'today') return;
        this.notify('OnIslandLongPressAsync');
    }

    onResize() {
        if (!this.active) return;
        // ResizeObserver callbacks run after layout and must not synchronously mutate layout
        // dimensions: doing so makes WebKit/Chromium report "ResizeObserver loop completed with
        // undelivered notifications" during system-bar / viewport changes. Defer one frame; the
        // constructor still measures synchronously for first paint.
        if (this.resizeFrameHandle) return;
        this.resizeFrameHandle = requestAnimationFrame(() => {
            this.resizeFrameHandle = 0;
            if (!this.active) return;
            this.resize();
        });
    }

    onMotionPreference() {
        this.reduced = this.mqMotion.matches;
        this.root.dataset.sfReduced = this.reduced ? 'true' : 'false';
        if (this.reduced) {
            this.transition = null;
            this.layers.page = this.view === 'timetable' ? 1 : 0;
            this.layers.expand = this.expanded ? 1 : 0;
            this.vel.page = 0;
            this.vel.expand = 0;
            this.tap = null;
            // Reduced motion shows the static sunset background immediately: no transition.
            if (this.sunset && this.sunset.active) this.finishSunset();
        }
        // Preference changes may swap the pixel/sample budget (DPR 1 + 144 samples when reduced).
        this.resize();
        this.markDirty();
        this.kick();
    }

    onSchemePreference() {
        this.refreshPalette();
        this.kick();
    }

    onTransparencyPreference() {
        const solid = this.mqTransparency.matches || document.body?.classList.contains('solid');
        const next = solid ? 'true' : 'false';
        if (this.root.dataset.sfSolid !== next) this.root.dataset.sfSolid = next;
    }

    onThemeMutation() {
        this.refreshPalette();
        this.onTransparencyPreference();
        this.kick();
    }

    onBodyClassMutation() {
        this.onTransparencyPreference();
    }

    refreshPalette() {
        const style = getComputedStyle(this.root);
        const read = (name, fallback) => style.getPropertyValue(name).trim() || fallback;
        const next = {
            paper: read('--suf-paper', '#f3eee3'),
            main: read('--suf-main-string', '#b5432c'),
            secondary: read('--suf-secondary-string', '#302c26'),
            accent: read('--suf-accent-text', '#9a3620'),
        };
        const current = this.palette;
        let changed = false;
        for (const key of Object.keys(next)) {
            if (current[key] !== next[key]) { changed = true; break; }
        }
        if (changed) this.palette = next;

        // Sunset-only colours stay theme-driven from CSS tokens (day paper / night voyage).
        const sunsetNext = {
            glow0: read('--suf-sunset-glow-0', 'rgba(246,138,65,0.30)'),
            glow1: read('--suf-sunset-glow-1', 'rgba(255,173,96,0.18)'),
            glow2: read('--suf-sunset-glow-2', 'rgba(246,163,106,0)'),
            sun0: read('--suf-sunset-sun-0', '#ea8955'),
            sun1: read('--suf-sunset-sun-1', '#c04b2e'),
            sun2: read('--suf-sunset-sun-2', '#aa3625'),
        };
        const previousSunset = this.sunsetPalette;
        let sunsetChanged = !previousSunset;
        if (previousSunset) {
            for (const key of Object.keys(sunsetNext)) {
                if (previousSunset[key] !== sunsetNext[key]) { sunsetChanged = true; break; }
            }
        }
        if (sunsetChanged) {
            this.sunsetPalette = sunsetNext;
            this.sunsetWireGrad = null;
            this.sunsetRedraw = true;
            changed = true;
        }
        if (changed) this.markDirty();
    }

    initIcon() {
        const svg = this.refs.stamp;
        if (!svg) {
            // Merged-native mode has no island DOM (and defensive hosts may omit it entirely).
            this.iconSampler = null;
            this.outlines = [];
            this.strokes = [];
            return;
        }
        const sampler = document.createElementNS(SVG_NS, 'svg');
        sampler.setAttribute('aria-hidden', 'true');
        sampler.style.position = 'absolute';
        sampler.style.width = '0';
        sampler.style.height = '0';
        sampler.style.overflow = 'hidden';
        this.root.appendChild(sampler);
        this.iconSampler = sampler;
        this.outlines = CONTOURS.map((kind) => kind.map((d, index) => {
            const path = document.createElementNS(SVG_NS, 'path');
            path.setAttribute('d', d);
            sampler.appendChild(path);
            const length = path.getTotalLength();
            const count = index === 0 ? 76 : 32;
            return Array.from({ length: count + 1 }, (_, n) => {
                const point = path.getPointAtLength(length * n / count);
                return { x: point.x, y: point.y };
            });
        }));
        this.strokeCache = [];
        this.strokes = CONTOURS[0].map((_, index) => {
            const path = document.createElementNS(SVG_NS, 'path');
            path.setAttribute('stroke', 'currentColor');
            path.setAttribute('fill', index === 3 ? 'currentColor' : 'none');
            svg.appendChild(path);
            this.strokeCache.push({ d: '', sw: NaN, fo: NaN, alpha: NaN });
            return path;
        });
        svg.setAttribute('fill', 'none');
        this.morphIcon(0);
    }

    applyStaticIcons() {
        if (this.refs.go) this.refs.go.replaceChildren(svgIcon('go', 18.5, 2.05));
        if (this.refs.chev) this.refs.chev.replaceChildren(svgIcon('down', 15));
        if (this.refs.footChevron) this.refs.footChevron.replaceChildren(svgIcon('next', 14));
        if (this.refs.stepsArrow) this.refs.stepsArrow.replaceChildren(svgIcon('go', 16, 1.8));
    }

    morphIcon(k) {
        const value = clamp(k, 0, 4);
        if (this.lastIconK !== null && Math.abs(value - this.lastIconK) < 0.0005) return;
        this.lastIconK = value;
        const h = value > 2 ? 4 - value : value;
        const ix = Math.min(1, Math.floor(h));
        const a = h - ix;
        const strokes = this.strokes;
        const cache = this.strokeCache;
        for (let index = 0; index < strokes.length; index++) {
            const el = strokes[index];
            const state = cache[index];
            const points = this.outlines[ix][index];
            const other = this.outlines[ix + 1][index];
            let d;
            if (a === 0) d = CONTOURS[ix][index];
            else if (a === 1) d = CONTOURS[ix + 1][index];
            else {
                let path = '';
                for (let l = 0; l < points.length; l++) {
                    const point = points[l];
                    path += (l ? 'L' : 'M')
                        + mix(point.x, other[l].x, a).toFixed(2) + ' '
                        + mix(point.y, other[l].y, a).toFixed(2);
                }
                d = path;
            }
            if (state.d !== d) {
                state.d = d;
                el.setAttribute('d', d);
            }
            const strokeWidth = q2(index === 3
                ? mix(0, 2, Math.min(h, 1)) - (h > 1 ? 0.28 * a : 0)
                : index === 4 || index === 5 ? 1.72 - 0.22 * clamp(h - 1) : 1.72);
            if (state.sw !== strokeWidth) {
                state.sw = strokeWidth;
                el.setAttribute('stroke-width', String(strokeWidth));
            }
            const fillOpacity = alpha3(1 - h * 1.5);
            if (state.fo !== fillOpacity) {
                state.fo = fillOpacity;
                el.setAttribute('fill-opacity', String(fillOpacity));
            }
            const opacity = alpha3(index === 2 ? clamp(2 - h)
                : index === 4 || index === 5 ? clamp(h)
                    : index === 6 ? clamp(h - 1) : 1);
            if (state.alpha !== opacity) {
                state.alpha = opacity;
                el.style.opacity = String(opacity);
            }
        }
    }

    resize() {
        if (!this.active) return;
        if (this.view === 'hidden') return;
        this.lastFitKey = null;
        const rect = this.stage.getBoundingClientRect();
        if (!rect.width || !rect.height) return;
        const w = rect.width;
        const h = rect.height;
        const sx = w / 390;
        const sy = h / 844;
        const s = Math.max(0.72, Math.min(1.08, Math.min(sx, sy)));
        this.metrics = { w, h, sx, sy, s, dpr: 1 };
        this.stage.style.setProperty('--sf-sx', sx.toFixed(5));
        this.stage.style.setProperty('--sf-sy', sy.toFixed(5));
        this.stage.style.setProperty('--sf-s', s.toFixed(5));

        // Low-power / reduced-motion reduce resolution and sample count, never frame cadence.
        const dpr = (this.lowPower || this.reduced)
            ? 1 : Math.min(3, Math.max(2, window.devicePixelRatio || 1));
        this.metrics.dpr = dpr;
        const canvasWidth = Math.max(1, Math.round(w * dpr));
        const canvasHeight = Math.max(1, Math.round(445 * sy * dpr));
        if (this.canvas && (this.canvas.width !== canvasWidth || this.canvas.height !== canvasHeight)) {
            this.canvas.width = canvasWidth;
            this.canvas.height = canvasHeight;
        }
        // Sunset artwork spans the glow ellipse (design y 231..627): a 200..660 slice at the same
        // DPR/sample budget as the classroom canvas. The final frame is painted once and cached.
        if (this.sunsetCanvas) {
            const sunsetHeight = Math.max(1, Math.round(460 * sy * dpr));
            if (this.sunsetCanvas.width !== canvasWidth || this.sunsetCanvas.height !== sunsetHeight) {
                this.sunsetCanvas.width = canvasWidth;
                this.sunsetCanvas.height = sunsetHeight;
            }
        }
        this.sunsetDrawn = false;
        this.sunsetRedraw = true;
        if (this.refs.following) {
            this.refs.following.style.left = `${w / 2}px`;
            this.refs.following.style.top = `${385 * sy}px`;
        }
        this.fitTitle();
        this.fitIslandInside();
        this.canvasCleared = false;
        this.markDirty();
        this.kick();
    }

    fitTitle() {
        const heading = this.refs.heading;
        const topic = this.refs.topic;
        const side = this.refs.sideBox;
        if (!heading || !topic || !side) return;
        const metrics = this.metrics;
        const fitKey = [
            this.currentTopic || '', heading.clientWidth, heading.clientHeight,
            side.offsetWidth, metrics.s, metrics.sx, metrics.sy,
            this.fluidCloudMerged ? 1 : 0,
        ].join('|');
        if (fitKey === this.lastFitKey) return;
        this.lastFitKey = fitKey;
        topic.style.fontSize = '';
        topic.style.maxWidth = '';
        const available = Math.max(90, heading.clientWidth - side.offsetWidth - 14 * metrics.s);
        topic.style.maxWidth = `${available}px`;
        let size = parseFloat(getComputedStyle(topic).fontSize) || 40 * metrics.s;
        const min = size * 0.58;
        const heightLimit = this.fluidCloudMerged && heading.clientHeight > 0
            ? heading.clientHeight
            : Infinity;
        let guard = 0;
        while (guard++ < 28) {
            topic.style.fontSize = `${size}px`;
            const lineHeight = parseFloat(getComputedStyle(topic).lineHeight) || size * 1.14;
            const maxHeight = Math.min(lineHeight * 2 + 4, heightLimit);
            if (topic.scrollWidth <= available + 1 && topic.scrollHeight <= maxHeight + 1) break;
            if (size <= min) break;
            size = Math.max(min, size * 0.94);
        }
        topic.title = this.currentTopic || '';
    }

    fitIslandInside() {
        if (this.fluidCloudMerged) return;
        const inside = this.refs.inside;
        const lead = this.refs.lead;
        if (!inside || !lead) return;
        inside.classList.remove('sf-island__inside--two-line');
        // scrollWidth of a nowrap block includes the clipped text, so one layout read decides
        // whether the expanded island needs the 2-line arrangement.
        if (lead.scrollWidth > lead.clientWidth + 1) {
            inside.classList.add('sf-island__inside--two-line');
        }
    }

    onPointerDown(event) {
        if (!this.canvas || this.reduced || !this.payload || this.view !== 'today' || this.page > 0.5) return;
        const rect = this.canvas.getBoundingClientRect();
        if (!rect.width || !rect.height) return;
        this.tap = {
            x: (event.clientX - rect.left) * 390 / rect.width,
            y: 100 + (event.clientY - rect.top) * 445 / rect.height,
            at: performance.now(),
        };
        this.kick();
    }

    onVisibility() {
        if (!this.active) return;
        this.documentVisible = !document.hidden;
        if (!this.documentVisible) {
            this.pendingSnap = true;
            this.suppressBell = true;
            this.tap = null;
            // Background release: the sunset transition never continues off-screen. Returning to
            // an already after-school state paints the static final frame directly (no replay).
            if (this.sunset && this.sunset.active) this.finishSunset();
            this.stopLoop();
            this.updateMotionHints();
            this.setMotionActive(false);
            this.notify('OnClassroomVisibilityChangedAsync', false);
            return;
        }
        this.pendingSnap = true;
        this.suppressBell = true;
        this.lastFramePerf = -1;
        this.notify('OnClassroomVisibilityChangedAsync', true);
        this.markDirty();
        this.kick();
    }

    notify(name, ...args) {
        try {
            const result = this.dotNetRef?.invokeMethodAsync?.(name, ...args);
            if (result && typeof result.catch === 'function') result.catch(() => {});
        } catch {
            // The Blazor circuit can be torn down while the browser is still running a frame.
        }
    }

    markDirty() {
        this.dirty = true;
    }

    ensureFrame() {
        if (this.frameHandle || !this.active || document.hidden || this.view === 'hidden') return;
        this.frameHandle = requestAnimationFrame(this.raf);
    }

    clearWake() {
        if (this.wakeTimer) {
            clearTimeout(this.wakeTimer);
            this.wakeTimer = 0;
        }
    }

    stopLoop() {
        if (this.frameHandle) {
            cancelAnimationFrame(this.frameHandle);
            this.frameHandle = 0;
        }
        this.clearWake();
        this.lastFramePerf = -1;
    }

    postMotionState(active) {
        try {
            const bridge = typeof window !== 'undefined' && window
                ? window.StudyOSReminderBridge : null;
            if (!bridge || typeof bridge.postMessage !== 'function') return;
            bridge.postMessage(motionStateMessage(active));
        } catch {
            // The native shell may be absent, older than the motion protocol, or tearing down.
        }
    }

    setMotionActive(active) {
        const next = !!active;
        if (this.motionActive === next) return;
        this.motionActive = next;
        // The page-level arbiter combines this with touch, scroll momentum, route transitions
        // and sheets into one aggregate per-window request. Keep the direct bridge fallback for
        // isolated unit hosts / older cached pages that do not load motion-activity.js.
        const activity = typeof window !== 'undefined' && window
            ? window.StudyOSMotion : null;
        if (activity && typeof activity.setReason === 'function') {
            activity.setReason('classroom', next);
        } else {
            this.postMotionState(next);
        }
    }

    updateMotionHints() {
        const visible = this.active && this.documentVisible && this.view !== 'hidden';
        const pageGoal = this.view === 'timetable' ? 1 : 0;
        const expandGoal = !this.fluidCloudMerged && this.view === 'timetable' && this.expanded ? 1 : 0;
        const pageMoving = visible && !this.reduced
            && (this.layers.page !== pageGoal || this.vel.page !== 0);
        const expandMoving = visible && !this.reduced
            && (this.layers.expand !== expandGoal || this.vel.expand !== 0);
        if (this.pageMoving !== pageMoving) {
            this.pageMoving = pageMoving;
            if (pageMoving) this.root.dataset.sfPageMoving = 'true';
            else delete this.root.dataset.sfPageMoving;
        }
        if (this.expandMoving !== expandMoving) {
            this.expandMoving = expandMoving;
            if (expandMoving) this.root.dataset.sfExpandMoving = 'true';
            else delete this.root.dataset.sfExpandMoving;
        }
    }

    springsMoving() {
        if (this.reduced) return false;
        const pageGoal = this.view === 'timetable' ? 1 : 0;
        const expandGoal = !this.fluidCloudMerged && this.view === 'timetable' && this.expanded ? 1 : 0;
        return this.layers.page !== pageGoal || this.layers.expand !== expandGoal
            || this.vel.page !== 0 || this.vel.expand !== 0;
    }

    needsFrames(perf) {
        const payload = this.payload;
        if (!payload) return false;
        const nowMs = this.effectiveNow(perf);
        const bell = this.suppressBell ? null : this.bellAt(payload, nowMs);
        const tapActive = !!this.tap && perf - this.tap.at <= TAP_RIPPLE_MS;
        const springing = this.springsMoving();
        const sunsetActive = !!this.sunset && this.sunset.present && this.sunset.active
            && !this.reduced && (nowMs - this.sunset.startMs) < SUNSET_MS;
        // Native merged mode has no in-app island to run the end-bell icon morph on: once the
        // sunset artwork has settled the page is static even while the 4 s bell record is still
        // alive (its finish callback is woken by the existing one-shot bell wake below).
        const bellAnimated = !!bell && !(payload.scene.kind === 'afterSchool' && this.fluidCloudMerged);
        return needsAnimationFrame({
            active: this.active,
            view: this.view,
            documentHidden: !this.documentVisible || document.hidden,
            reduced: this.reduced,
            page: this.page,
            pageBusy: springing,
            expandBusy: springing,
            transitionActive: !!this.transition,
            tapActive,
            bellLive: bellAnimated,
            bellElapsed: bell ? bell.elapsed : 0,
            bellDuration: bell ? bell.duration : 0,
            kind: payload.scene.kind,
            sunsetActive,
        });
    }

    scheduleWake(perf) {
        this.clearWake();
        if (!this.active || !this.payload || !this.documentVisible || document.hidden
            || this.view === 'hidden') return;
        const payload = this.payload;
        const scene = payload.scene;
        const nowMs = this.effectiveNow(perf);
        let delay = Infinity;

        const countdownDelay = countdownChangeDelay(nowMs, scene.hasCountdown, scene.countdownEndMs);
        if (Number.isFinite(countdownDelay)) delay = Math.min(delay, countdownDelay);

        if (payload.nextBoundaryMs && Number.isFinite(payload.nextBoundaryMs)) {
            const already = this.boundaryRequestedRevision === payload.revision
                && this.boundaryRequestedMs === payload.nextBoundaryMs;
            if (!already) delay = Math.min(delay, Math.max(0, payload.nextBoundaryMs - nowMs));
        }

        const bell = payload.bell;
        if (bell) {
            const key = this.payloadBellKey;
            const ignored = this.ignoreBellKey !== null && key === this.ignoreBellKey;
            const suppressed = this.suppressBell || ignored;
            const rawElapsed = nowMs - bell.startedAtMs;
            if (!suppressed) {
                const bellDelay = nextBellWakeDelay(
                    nowMs, bell.startedAtMs, bell.durationMs, this.reduced);
                if (Number.isFinite(bellDelay) && bellDelay > 0) {
                    delay = Math.min(delay, bellDelay);
                } else if (bellDelay === 0 && !this.needsFrames(perf)) {
                    // Reduced-motion fade / finish edge wakes immediately for the settle pass.
                    // Native merged mode's after-school page is deliberately static while the
                    // bell record is still alive: sleep until it really ends, never spin a 0 ms
                    // wake loop.
                    const remainingBell = Math.max(0, bell.durationMs - Math.max(0, rawElapsed));
                    delay = Math.min(delay, this.reduced ? 0 : remainingBell);
                }
            }
            // Suppressed/snapped bells are never animated, but the finished callback still has to
            // fire once the bell's real duration has passed (same contract as before).
            if (this.bellFinishedFor !== key) {
                if (rawElapsed >= bell.durationMs) delay = Math.min(delay, 0);
                else delay = Math.min(delay, Math.max(0, bell.durationMs - rawElapsed));
            }
        }

        if (!Number.isFinite(delay)) return;
        const delayMs = Math.max(0, Math.min(2147483647, delay));
        this.wakeTimer = setTimeout(() => {
            this.wakeTimer = 0;
            this.dirty = true;
            this.kick();
        }, delayMs);
    }

    kick() {
        if (!this.active) return;
        if (document.hidden || this.view === 'hidden') {
            this.stopLoop();
            this.updateMotionHints();
            this.setMotionActive(false);
            return;
        }
        this.updateMotionHints();
        const perf = performance.now();
        if (this.needsFrames(perf)) {
            this.clearWake();
            this.setMotionActive(true);
            this.ensureFrame();
            return;
        }
        this.setMotionActive(false);
        this.updateMotionHints();
        if (this.dirty || this.frameHandle) {
            this.ensureFrame();
            return;
        }
        this.scheduleWake(perf);
    }

    clearCanvasOnce() {
        if (this.canvasCleared) return;
        const canvas = this.canvas;
        const ctx = this.ctx;
        if (canvas && ctx && canvas.width && canvas.height) {
            ctx.setTransform(1, 0, 0, 1, 0, 0);
            ctx.clearRect(0, 0, canvas.width, canvas.height);
        }
        this.canvasCleared = true;
    }

    settleCanvas() {
        if (this.canvasCleared) return;
        const payload = this.payload;
        if (!payload || this.page >= 0.999 || TERMINAL_KINDS.has(payload.scene.kind)) {
            this.clearCanvasOnce();
        }
    }

    effectiveNow(perf) {
        if (!this.payload) return Date.now();
        return this.payload.asOfMs + (perf - this.clockPerf);
    }

    phaseAt(perf, payload) {
        if (this.reduced) {
            return payload && REST_KINDS.has(payload.scene.kind) ? 0.3 : 0.374;
        }
        return 0.374 + (perf - this.startPerf) / 12465;
    }

    baseFor(payload, nowMs, phase, subjectIndexValue) {
        const scene = payload.scene;
        const kind = scene.kind;
        let q = 0;
        if (kind === 'inClass' || kind === 'wrapUp' || kind === 'break' || kind === 'lunch') {
            q = progressOf(scene.progressStartMs, scene.progressEndMs, nowMs);
        }
        const lessonLike = CLASS_KINDS.has(kind);
        const subject = subjectIndexValue;
        const isRest = REST_KINDS.has(kind);
        const base = this.baseScratch;
        if (lessonLike) setSimplePlan(this.basePlan, 'lesson', subject, q, phase);
        else setSimplePlan(this.basePlan, 'circle', 0, isRest ? q : 0, phase);
        base.plan = this.basePlan;
        base.q = q;
        base.subject = subject;
        base.lessonLike = lessonLike;
        base.preview = kind === 'before' || kind === 'preparation';
        base.m = lessonLike ? q : isRest ? q : 0;
        base.hasDot = !TERMINAL_KINDS.has(kind);
        base.leader = lessonLike;
        base.course = lessonLike ? 1 : 0;
        base.pause = isRest ? 1 : 0;
        base.rest = isRest ? 1 : 0;
        base.terminal = TERMINAL_KINDS.has(kind) ? 1 : 0;
        base.iconK = lessonLike ? 0 : 2;
        return base;
    }

    bellAt(payload, nowMs) {
        const bell = payload.bell;
        if (!bell) return null;
        if (this.ignoreBellKey !== null && this.payloadBellKey === this.ignoreBellKey) return null;
        const elapsed = nowMs - bell.startedAtMs;
        if (elapsed < 0 || elapsed >= bell.durationMs) return null;
        const info = this.bellScratch;
        info.bell = bell;
        info.elapsed = elapsed;
        info.duration = bell.durationMs;
        info.inP = clamp(elapsed / IN_MS);
        info.outP = clamp((elapsed - HOLD_MS) / OUT_MS);
        return info;
    }

    publishSnapshot(payload) {
        const next = classroomSnapshotFromPayload(payload, Date.now());
        currentSnapshot = next;
        snapshotOwner = next ? this : null;
    }

    clearSnapshot() {
        if (snapshotOwner === this) {
            currentSnapshot = null;
            snapshotOwner = null;
        }
    }

    setData(payload) {
        if (!payload) {
            this.payload = null;
            this.previousPayload = null;
            this.transition = null;
            this.tap = null;
            this.payloadBellKey = null;
            this.bellFinishedFor = null;
            this.boundaryRequestedRevision = -1;
            this.boundaryRequestedMs = -1;
            this.bellCopyActive = false;
            this.removeSunsetPrior();
            this.sunset = null;
            this.resetSunsetDomCache();
            this.setRootState('');
            this.clearSnapshot();
            this.markDirty();
            this.kick();
            return;
        }
        const perf = performance.now();
        const previous = this.payload;
        const prevBellKey = this.payloadBellKey;
        const prevSubject = this.currentSubject;
        const prevNow = previous ? this.effectiveNow(perf) : 0;
        const prevPhase = previous ? this.phaseAt(perf, previous) : 0;
        const prevBase = previous ? this.baseFor(previous, prevNow, prevPhase, prevSubject) : null;
        const snap = !previous || !!payload.snap || this.pendingSnap || this.reduced;
        const newBellKey = bellKey(payload.bell);
        const newBell = !!payload.bell && newBellKey !== prevBellKey;
        const sameScene = previous
            && previous.scene.kind === payload.scene.kind
            && (previous.scene.lesson?.classId ?? null) === (payload.scene.lesson?.classId ?? null)
            && (previous.scene.nextLesson?.classId ?? null) === (payload.scene.nextLesson?.classId ?? null)
            && previous.scene.hasCountdown === payload.scene.hasCountdown
            && previous.scene.progressStartMs === payload.scene.progressStartMs
            && previous.scene.countdownEndMs === payload.scene.countdownEndMs;

        // ── Sunset (放学｜落日) state ─────────────────────────────────────────────────────────────
        // The page is only the designed sunset when the authoritative scene is afterSchool.
        // The background transition plays exactly once, only when this payload is the real end
        // bell of the last lesson crossing its boundary from an in-class/wrap-up scene. A first
        // load, a resume/snap, reduced motion or any later after-school payload shows the final
        // frame directly. Leaving after-school (timetable edit, new day, offline) aborts at once.
        const isAfterSchool = payload.scene.kind === 'afterSchool';
        this.setRootState(payload.scene.kind || '');
        if (isAfterSchool) {
            const prevLessonScene = previous
                && (previous.scene.kind === 'inClass' || previous.scene.kind === 'wrapUp');
            const arrivedAtLastLessonEnd = newBell && payload.bell
                && payload.bell.kind === 'end' && prevLessonScene && !snap
                && !this.reduced && this.documentVisible && !document.hidden;
            if (arrivedAtLastLessonEnd) {
                // Snapshot the real last frame before applyCopy() replaces the DOM copy with
                // the after-school payload. The snapshot fades out over 0-360 ms.
                this.captureSunsetPrior();
                this.resetSunsetDomCache();
                this.sunset = {
                    present: true,
                    active: true,
                    subject: subjectIndex(previous.scene.lesson?.subject
                        ?? payload.bell.previousSubject ?? payload.scene.previousLesson?.subject),
                    u0: clamp(prevBase?.q ?? 0.98, 0, 1),
                    // The choreography starts with the first frame of the authoritative
                    // after-school payload. Network/SQL latency must not eat the 0-360 ms exit;
                    // at s=0 the geometry is still exactly the real last lesson frame.
                    startMs: payload.asOfMs ?? payload.bell.startedAtMs,
                    prior: this.sunsetPriorRef,
                };
            } else if (this.sunset && this.sunset.present && this.sunset.active && !snap
                       && !this.reduced && this.documentVisible && !document.hidden) {
                // A same-scene refresh (for example a routine poll) neither restarts nor replays
                // the running timeline.
            } else {
                this.removeSunsetPrior();
                if (!this.sunset || !this.sunset.present) {
                    this.resetSunsetDomCache();
                    this.sunset = {
                        present: true, active: false, subject: prevSubject, u0: 1, startMs: 0, prior: null,
                    };
                } else {
                    this.sunset.active = false;
                    this.sunset.prior = null;
                    this.sunsetRedraw = true;
                }
            }
        } else if (this.sunset) {
            this.removeSunsetPrior();
            this.sunset = null;
            this.resetSunsetDomCache();
        }
        if (newBell) {
            const prevKind = previous?.scene.kind;
            this.bellContext = {
                prevSubject: previous?.scene.lesson?.subject ?? payload.bell.previousSubject ?? payload.scene.lesson?.subject,
                prevSubjectIndex: subjectIndex(previous?.scene.lesson?.subject
                    ?? payload.bell.previousSubject ?? payload.scene.lesson?.subject),
                fromRest: previous
                    ? REST_KINDS.has(prevKind) || TERMINAL_KINDS.has(prevKind)
                    : !!payload.bell.fromRest,
                prevM: prevBase?.m ?? 1,
            };
            this.transition = null;
        } else if (!newBell) {
            if (previous && !sameScene && !snap && !this.bellAt(previous, prevNow) && !this.transition) {
                copyPlan(this.transitionFromPlan, prevBase.plan);
                this.transition = {
                    fromPlan: this.transitionFromPlan,
                    fromM: prevBase.m,
                    fromLeader: prevBase.leader ? 1 : 0,
                    fromDot: prevBase.hasDot ? 1 : 0,
                    fromIcon: prevBase.iconK,
                    fromCourse: prevBase.course,
                    fromPause: prevBase.pause,
                    fromRest: prevBase.rest,
                    fromTerminal: prevBase.terminal,
                    startPerf: perf,
                    duration: 820,
                };
            } else if (!previous || snap) {
                this.transition = null;
            }
        }
        // The after-school page owns its own artwork/timeline; the generic 820 ms scene morph
        // must never run underneath it.
        if (isAfterSchool) this.transition = null;

        this.previousPayload = previous;
        this.previousSubject = prevSubject;
        this.payload = payload;
        this.payloadBellKey = newBellKey;
        this.currentSubject = subjectIndex(payload.scene.lesson?.subject ?? payload.scene.nextLesson?.subject);
        if (payload.bell) {
            this.fallbackBellContext.prevSubjectIndex = subjectIndex(
                payload.bell.previousSubject ?? payload.scene.lesson?.subject);
        }
        this.clockPerf = perf;
        this.boundaryRequestedRevision = -1;
        this.boundaryRequestedMs = -1;
        this.bellFinishedFor = null;
        this.pendingSnap = false;
        this.suppressBell = false;
        if (snap && payload.bell) this.ignoreBellKey = newBellKey;
        else if (!payload.bell) this.ignoreBellKey = null;
        this.applyCopy(payload.copy);
        this.applyTargets(payload.targets);
        this.fitTitle();
        this.fitIslandInside();
        this.bellCopyActive = false;
        this.publishSnapshot(payload);
        this.markDirty();
        this.kick();
    }

    setUi(view, expanded) {
        const nextView = view || 'today';
        const wasHidden = this.view === 'hidden';
        if (nextView !== this.view) {
            this.view = nextView;
            this.root.dataset.sfView = nextView;
            if (nextView === 'today') expanded = false;
        }
        this.expanded = !this.fluidCloudMerged && !!expanded;
        this.root.dataset.sfExpanded = String(this.expanded);
        // U6: give the timetable content room beneath the expanded island. U2's stylesheet
        // provides the html.u2-island-open .tf-page rule; toggling it here keeps the shared
        // shell hook while the island's own spring animation stays untouched. Native merged
        // mode has no in-app island/expand shift and always clears that class.
        document.documentElement.classList.toggle(
            'u2-island-open', !this.fluidCloudMerged && this.view === 'timetable' && this.expanded);
        if (nextView === 'hidden') {
            this.tap = null;
            this.stopLoop();
            this.updateMotionHints();
            this.setMotionActive(false);
            this.clearCanvasOnce();
            this.dirty = false;
            return;
        }
        // The stage geometry is identical on Today <-> Timetable. Re-measuring the title/canvas
        // here forced a synchronous layout on every tab switch; ResizeObserver already owns real
        // geometry changes, and a hidden stage is re-measured once when it becomes visible again.
        if (!this.fluidCloudMerged && this.expanded) this.fitIslandInside();
        if (wasHidden) {
            this.resize();
        } else {
            this.markDirty();
            this.kick();
        }
    }

    setLowPower(lowPower) {
        this.lowPower = !!lowPower || this.reduced;
        this.root.dataset.sfQuality = this.lowPower ? 'low' : 'high';
        this.resize();
    }

    applyCopy(copy) {
        if (!copy) return;
        this.copy = copy;
        this.currentTopic = copy.topic || '';
        const r = this.refs;
        setText(r.date, copy.dateLabel);
        setText(r.kicker, copy.kicker);
        setText(r.topic, copy.topic);
        setText(r.side, copy.side);
        setText(r.sideTag, copy.sideTag);
        if (r.sideTag) r.sideTag.hidden = !copy.sideTag;
        setText(r.call, copy.call);
        setText(r.note, copy.note);
        setText(r.why, copy.why);
        setText(r.following, copy.following);
        setText(r.limitStart, copy.limitStart);
        setText(r.limitEnd, copy.limitEnd);
        setText(r.taskCap, copy.taskCap);
        setText(r.taskAction, copy.taskAction);
        setText(r.taskDetail, copy.taskDetail);
        setText(r.brief, copy.brief);
        setText(r.name, copy.islandName);
        if (r.name) r.name.title = copy.islandName || '';
        setText(r.smallNameFirst, copy.islandSmall);
        setText(r.smallNameSuffix, copy.islandSmallSuffix);
        setText(r.lead, copy.islandLead);
        setText(r.hint, copy.islandHint);
        setText(r.end, copy.islandEnd);
        setText(r.stepsLabel, copy.islandSteps);
        setText(r.stringsDesc, copy.stringsDescription);
        setText(r.live, copy.announcement);
        if (r.taskIcon) {
            r.taskIcon.replaceChildren(svgIcon(copy.taskIcon || 'flag', 17, 1.88));
        }
        if (r.footIcon) {
            r.footIcon.hidden = !copy.footIcon;
            r.footIcon.replaceChildren(copy.footIcon ? svgIcon(copy.footIcon, 15, 1.8) : document.createTextNode(''));
        }
        setText(r.footText, copy.foot);
        if (r.steps) r.steps.setAttribute('aria-label', copy.islandSteps || '');
        this.bellCopyActive = false;
        this.currentCopy = copy;
        this.forceTimeRefresh = true;
        this.lastStringsPct = null;
        this.toggleMode = -1;
    }

    applyTargets(targets) {
        if (!targets) return;
        const r = this.refs;
        if (r.task) {
            r.task.disabled = !targets.taskEnabled;
            r.task.setAttribute('aria-disabled', String(!targets.taskEnabled));
        }
        if (r.foot) {
            r.foot.hidden = !targets.footEnabled;
            r.foot.disabled = !targets.footEnabled;
        }
        if (r.steps) {
            r.steps.hidden = !targets.stepsEnabled;
            r.steps.disabled = !targets.stepsEnabled;
        }
        this.targets = targets;
    }

    buildFrame(perf) {
        const payload = this.payload;
        if (!payload) return null;
        const nowMs = this.effectiveNow(perf);
        const phase = this.phaseAt(perf, payload);
        const base = this.baseFor(payload, nowMs, phase, this.currentSubject);
        const bell = this.suppressBell ? null : this.bellAt(payload, nowMs);
        const kind = payload.scene.kind;
        const terminal = TERMINAL_KINDS.has(kind);
        let plan = base.plan;
        let m = base.m;
        let hasDot = base.hasDot;
        let leaderAlpha = base.leader ? 1 : 0;
        let restFactor = base.rest;
        let courseAlpha = base.course;
        let pauseAlpha = base.pause;
        let cueAlpha = 0;
        let terminalAlpha = base.terminal;
        let iconK = base.iconK;
        let k = null;
        let bellInfo = null;

        if (bell) {
            bellInfo = bell;
            const elapsed = bell.elapsed;
            const inP = bell.inP;
            const outP = bell.outP;
            let ctx = this.bellContext;
            if (!ctx) {
                ctx = this.fallbackBellContext;
                ctx.fromRest = !!payload.bell.fromRest;
                ctx.prevM = 1;
            }
            if (payload.bell.kind === 'end') {
                k = elapsed < IN_MS ? ease(inP) : elapsed < HOLD_MS ? 1 : 1 + ease(outP);
                if (this.reduced) {
                    plan = base.plan;
                    m = base.m;
                    hasDot = base.hasDot;
                    leaderAlpha = base.leader ? 1 : 0;
                    restFactor = base.rest;
                    courseAlpha = base.course;
                    pauseAlpha = base.pause;
                    terminalAlpha = base.terminal;
                    iconK = base.iconK;
                    cueAlpha = elapsed < HOLD_MS ? 1 : clamp(1 - (elapsed - HOLD_MS) / 260);
                } else {
                    if (elapsed < IN_MS) {
                        setSimplePlan(this.sourcePlan, 'lesson', ctx.prevSubjectIndex, 1, phase);
                        setSimplePlan(this.cuePlan, 'cue', 0, 0, phase);
                        setSimplePlan(this.morphPlan, 'morph', 0, 0, phase);
                        this.morphPlan.from = this.sourcePlan;
                        this.morphPlan.to = this.cuePlan;
                        this.morphPlan.progress = ease(inP);
                        this.morphPlan.mode = 'lesson-to-open';
                        plan = this.morphPlan;
                        m = 1;
                        leaderAlpha = 1 - clamp(ease(inP) * 2);
                    } else if (elapsed < HOLD_MS) {
                        setSimplePlan(this.cuePlan, 'cue', 0, 0, phase);
                        plan = this.cuePlan;
                        m = 1;
                        leaderAlpha = 0;
                    } else {
                        setSimplePlan(this.cuePlan, 'cue', 0, 0, phase);
                        setSimplePlan(this.ringPlan, 'circle', 0, base.q, phase);
                        setSimplePlan(this.morphPlan, 'morph', 0, 0, phase);
                        this.morphPlan.from = this.cuePlan;
                        this.morphPlan.to = this.ringPlan;
                        this.morphPlan.progress = ease(outP);
                        this.morphPlan.mode = 'open-to-circle';
                        plan = this.morphPlan;
                        m = mix(1, base.m, ease(outP));
                        leaderAlpha = 0;
                    }
                    hasDot = true;
                    restFactor = clamp(1 - Math.abs(k - 2));
                    courseAlpha = 1 - ease(k / 0.42);
                    pauseAlpha = ease((k - 1.57) / 0.43) * (1 - ease((k - 2) / 0.37));
                    cueAlpha = ease((k - 0.12) / 0.66) * (1 - ease((k - 1.08) / 0.46));
                    terminalAlpha = base.terminal ? ease(outP) : 0;
                    iconK = elapsed < IN_MS ? ease(inP) : elapsed < HOLD_MS ? 1 : 1 + ease(outP);
                }
            } else {
                const fromRest = !!ctx.fromRest;
                k = elapsed < IN_MS ? 2 + ease(inP) : elapsed < HOLD_MS ? 3 : 3 + ease(outP);
                if (this.reduced) {
                    plan = base.plan;
                    m = base.m;
                    hasDot = base.hasDot;
                    leaderAlpha = base.leader ? 1 : 0;
                    restFactor = base.rest;
                    courseAlpha = base.course;
                    pauseAlpha = base.pause;
                    terminalAlpha = 0;
                    iconK = base.iconK;
                    cueAlpha = elapsed < HOLD_MS ? 1 : clamp(1 - (elapsed - HOLD_MS) / 260);
                } else {
                    if (elapsed < IN_MS) {
                        if (fromRest) setSimplePlan(this.sourcePlan, 'circle', 0, 0, phase);
                        else setSimplePlan(this.sourcePlan, 'lesson', ctx.prevSubjectIndex, 1, phase);
                        setSimplePlan(this.cuePlan, 'cue', 1, 0, phase);
                        setSimplePlan(this.morphPlan, 'morph', 0, 0, phase);
                        this.morphPlan.from = this.sourcePlan;
                        this.morphPlan.to = this.cuePlan;
                        this.morphPlan.progress = ease(inP);
                        this.morphPlan.mode = fromRest ? 'circle-to-cross' : 'generic';
                        plan = this.morphPlan;
                        m = fromRest ? 0 : mix(ctx.prevM, 0, ease(inP));
                        leaderAlpha = 0;
                    } else if (elapsed < HOLD_MS) {
                        setSimplePlan(this.cuePlan, 'cue', 1, 0, phase);
                        plan = this.cuePlan;
                        m = 0;
                        leaderAlpha = 0;
                    } else {
                        setSimplePlan(this.cuePlan, 'cue', 1, 0, phase);
                        setSimplePlan(this.morphPlan, 'morph', 0, 0, phase);
                        this.morphPlan.from = this.cuePlan;
                        this.morphPlan.to = base.plan;
                        this.morphPlan.progress = ease(outP);
                        this.morphPlan.mode = 'cross-to-lesson';
                        plan = this.morphPlan;
                        m = mix(0, base.m, ease(outP));
                        leaderAlpha = clamp(2 * ease(outP) - 1);
                    }
                    hasDot = true;
                    restFactor = fromRest ? clamp(1 - Math.abs(k - 2)) : 0;
                    courseAlpha = ease((k - 3.5) / 0.42);
                    pauseAlpha = fromRest ? ease((k - 1.57) / 0.43) * (1 - ease((k - 2) / 0.37)) : 0;
                    cueAlpha = ease((k - 2.12) / 0.58) * (1 - ease((k - 3.13) / 0.43));
                    terminalAlpha = 0;
                    iconK = fromRest
                        ? (elapsed < IN_MS ? 2 + ease(inP) : elapsed < HOLD_MS ? 3 : 3 + ease(outP))
                        : (elapsed < IN_MS ? ease(inP) : elapsed < HOLD_MS ? 1 : 1 - ease(outP));
                }
            }
        } else if (this.transition && !this.reduced) {
            const t = this.transition;
            const p = clamp((perf - t.startPerf) / t.duration);
            const e = ease(p);
            setSimplePlan(this.morphPlan, 'morph', 0, 0, phase);
            this.morphPlan.from = t.fromPlan;
            this.morphPlan.to = base.plan;
            this.morphPlan.progress = e;
            this.morphPlan.mode = 'generic';
            plan = this.morphPlan;
            m = mix(t.fromM, base.m, e);
            hasDot = (t.fromDot || (base.hasDot ? 1 : 0)) > 0.5;
            leaderAlpha = mix(t.fromLeader, base.leader ? 1 : 0, e);
            restFactor = mix(t.fromRest, base.rest, e);
            courseAlpha = mix(t.fromCourse, base.course, e);
            pauseAlpha = mix(t.fromPause, base.pause, e);
            terminalAlpha = mix(t.fromTerminal, base.terminal, e);
            iconK = mix(t.fromIcon, base.iconK, e);
            k = null;
            if (p >= 1) this.transition = null;
        } else {
            this.transition = null;
        }

        const titleAlpha = Math.max(courseAlpha, terminalAlpha);
        const whyAlpha = terminal ? 0 : clamp(pauseAlpha + courseAlpha);
        const followingAlpha = terminal ? 0 : clamp(pauseAlpha);
        const noticeAlpha = bell && !this.suppressBell ? cueAlpha : 0;

        const seconds = payload.scene.hasCountdown && Number.isFinite(payload.scene.countdownEndMs)
            ? Math.max(0, Math.ceil((payload.scene.countdownEndMs - nowMs) / 1000))
            : 0;

        const frame = this.frameScratch;
        frame.payload = payload;
        frame.nowMs = nowMs;
        frame.perf = perf;
        frame.phase = phase;
        frame.base = base;
        frame.bell = bellInfo;
        frame.k = k;
        frame.plan = plan;
        frame.m = m;
        frame.hasDot = hasDot;
        frame.leaderAlpha = leaderAlpha;
        frame.restFactor = restFactor;
        frame.courseAlpha = courseAlpha;
        frame.pauseAlpha = pauseAlpha;
        frame.cueAlpha = noticeAlpha;
        frame.terminalAlpha = terminalAlpha;
        frame.titleAlpha = titleAlpha;
        frame.whyAlpha = whyAlpha;
        frame.followingAlpha = followingAlpha;
        frame.limitsAlpha = courseAlpha;
        frame.iconK = iconK;
        frame.seconds = seconds;
        if (this.sunset && this.sunset.present) {
            const st = this.sunset;
            let secondsSinceEnd = SUNSET_SECONDS;
            if (st.active) {
                secondsSinceEnd = Math.max(0, (nowMs - st.startMs) / 1000);
                if (secondsSinceEnd >= SUNSET_SECONDS) {
                    secondsSinceEnd = SUNSET_SECONDS;
                    this.finishSunset();
                }
            }
            this.sunsetFrame.s = secondsSinceEnd;
            this.sunsetFrame.active = st.active;
            frame.sunset = this.sunsetFrame;
        } else {
            frame.sunset = null;
        }
        return frame;
    }

    updateCountdown(seconds, payload, copy) {
        const cells = countdownCells(seconds);
        const time = this.refs.time;
        if (this.timeLayout !== cells.layout) {
            this.timeLayout = cells.layout;
            if (time) time.dataset.layout = cells.layout;
        }
        if (this.timeText !== cells.text) {
            this.timeText = cells.text;
            const text = cells.text;
            const offset = cells.layout === 'hms' ? 0 : 3;
            for (let i = 0; i < this.timeCells.length; i++) {
                const pos = i - offset;
                setText(this.timeCells[i], pos >= 0 && pos < text.length ? text.charAt(pos) : '');
            }
        }
        if (time) {
            const hasCountdown = payload.scene.hasCountdown
                && Number.isFinite(payload.scene.countdownEndMs);
            const label = hasCountdown
                ? `${copy.why || '剩余时间'} ${cells.text}`
                : (payload.scene.kind === 'afterSchool' || payload.scene.kind === 'noClass'
                    ? copy.announcement || '当前没有倒计时'
                    : '当前没有可确认的倒计时');
            if (this.timeAriaLabel !== label) {
                this.timeAriaLabel = label;
                time.setAttribute('aria-label', label);
            }
        }
    }

    frameText(frame) {
        if (!frame) return;
        const r = this.refs;
        const m = this.metrics;
        const s = m.s;
        const sx = m.sx;
        const sy = m.sy;
        const page = this.page;
        const expand = this.expand;
        const p = frame.payload;
        const copy = p.copy;
        const c = this.cache;
        const bellActive = !!frame.bell;

        if (bellActive !== this.bellCopyActive) {
            this.bellCopyActive = bellActive;
            setText(r.brief, bellActive ? copy.bellBrief : copy.brief);
            setText(r.name, bellActive ? copy.bellIslandName : copy.islandName);
            if (r.name) r.name.title = bellActive ? copy.bellIslandName : copy.islandName;
        }

        const title = alpha3(frame.titleAlpha);
        const cue = alpha3(frame.cueAlpha);
        if (c.headingOpacity !== title) {
            c.headingOpacity = title;
            if (r.heading) r.heading.style.opacity = String(title);
        }
        if (c.noticeOpacity !== cue) {
            c.noticeOpacity = cue;
            if (r.notice) r.notice.style.opacity = String(cue);
        }
        if (c.ruleOpacity !== title) {
            c.ruleOpacity = title;
            if (r.rule) r.rule.style.opacity = String(title);
        }
        const limitsAlpha = alpha3(frame.limitsAlpha);
        if (c.limitsOpacity !== limitsAlpha) {
            c.limitsOpacity = limitsAlpha;
            if (r.limits) r.limits.style.opacity = String(limitsAlpha);
        }
        if (r.heading) {
            const headingY = q2((1 - frame.titleAlpha) * -13 * s);
            if (c.headingY !== headingY) {
                c.headingY = headingY;
                r.heading.style.transform = `translateY(${headingY}px)`;
            }
            const headingHidden = frame.titleAlpha < 0.05 ? 'true' : 'false';
            if (c.headingHidden !== headingHidden) {
                c.headingHidden = headingHidden;
                r.heading.setAttribute('aria-hidden', headingHidden);
            }
        }
        if (r.notice) {
            const noticeY = q2((1 - frame.cueAlpha) * 11 * s);
            const noticeScale = q4(1 + 0.045 * (1 - frame.cueAlpha));
            if (c.noticeY !== noticeY || c.noticeScale !== noticeScale) {
                c.noticeY = noticeY;
                c.noticeScale = noticeScale;
                r.notice.style.transform = `translateY(${noticeY}px) scale(${noticeScale})`;
            }
            const noticeHidden = frame.cueAlpha < 0.05 ? 'true' : 'false';
            if (c.noticeHidden !== noticeHidden) {
                c.noticeHidden = noticeHidden;
                r.notice.setAttribute('aria-hidden', noticeHidden);
            }
        }
        const followingAlpha = alpha3(frame.followingAlpha);
        if (c.followingOpacity !== followingAlpha) {
            c.followingOpacity = followingAlpha;
            if (r.following) r.following.style.opacity = String(followingAlpha);
        }
        const whyAlpha = alpha3(frame.whyAlpha);
        if (c.whyOpacity !== whyAlpha) {
            c.whyOpacity = whyAlpha;
            if (r.why) r.why.style.opacity = String(whyAlpha);
        }

        const ringMix = clamp(frame.pauseAlpha);
        const ringIn = ringMix > 0.5;
        const cx = mix(timeCenter(frame.base.q), 195, ringMix);
        const cy = mix(275, 318, ringMix);
        const time = r.time;
        // Big countdown cells/ARIA are only recomputed when the displayed second (or copy) changes.
        if (this.forceTimeRefresh || this.displaySeconds !== frame.seconds) {
            this.forceTimeRefresh = false;
            this.displaySeconds = frame.seconds;
            this.updateCountdown(frame.seconds, p, copy);
        }
        // The optional HH:MM:SS pre-class layout is wider than the five-cell timer; keep it
        // centred (and its label above it) rather than clipping at the left edge of the stage.
        const timeCx = this.timeLayout === 'hms' ? 195 : cx;
        if (r.why) {
            const whyLeft = q2(timeCx * sx);
            const whyTop = q2(mix(221, 251, ringMix) * sy);
            const whyTransform = `translate3d(${whyLeft}px,${whyTop}px,0) translate(-50%,-50%)`;
            if (c.whyTransform !== whyTransform) {
                c.whyTransform = whyTransform;
                r.why.style.transform = whyTransform;
            }
        }

        const hasCountdown = p.scene.hasCountdown && Number.isFinite(p.scene.countdownEndMs);
        const todayAlpha = clamp(frame.pauseAlpha + frame.courseAlpha);
        // Native merged mode never docks/travels the big Today counter into the system capsule:
        // it stays in its Today position and fades away as the timetable page takes over.
        const rawAlpha = hasCountdown
            ? (this.fluidCloudMerged ? todayAlpha * clamp(1 - page) : mix(todayAlpha, 1, page))
            : 0;
        const hasAlpha = alpha3(rawAlpha);
        if (c.timeAlpha !== hasAlpha) {
            c.timeAlpha = hasAlpha;
            if (time) time.style.opacity = String(hasAlpha);
        }

        const travel = this.fluidCloudMerged ? 0 : 1 - Math.pow(1 - page, 1.22);
        const tsize = mix((ringIn ? 83 : 88) * (0.88 + 0.12 * clamp(frame.pauseAlpha + frame.courseAlpha)),
            mix(15.5, 20, expand), travel);
        const islandX = m.w / 2 + (mix(233, 286, expand) - 195) * s;
        const x = q2(mix(timeCx * sx, islandX, travel) + Math.sin(travel * Math.PI) * 12 * s);
        const y = q2(mix(cy * sy, mix(70, 76, expand) * sy, travel) - Math.sin(travel * Math.PI) * 17 * s);
        const timeScale = q4(tsize / 88);
        if (c.timeX !== x || c.timeY !== y || c.timeScale !== timeScale) {
            c.timeX = x;
            c.timeY = y;
            c.timeScale = timeScale;
            if (time) {
                time.style.transform = `translate3d(${x}px,${y}px,0) scale(${timeScale}) translate(-50%,-50%)`;
            }
        }
        const timeColor = travel > 0.87 ? '#e6c49d' : 'var(--suf-ink)';
        if (c.timeColor !== timeColor) {
            c.timeColor = timeColor;
            if (time) time.style.color = timeColor;
        }
        const timeStroke = q2(travel * 1.85);
        if (c.timeStroke !== timeStroke) {
            c.timeStroke = timeStroke;
            if (time) time.style.webkitTextStroke = `${timeStroke}px`;
        }
        const timeVisibility = rawAlpha <= 0.002 ? 'hidden' : 'visible';
        if (c.timeVisibility !== timeVisibility) {
            c.timeVisibility = timeVisibility;
            if (time) time.style.visibility = timeVisibility;
        }

        // Keep the accessible description in sync only when the rounded percentage changes.
        if (r.stringsDesc) {
            const pct = Math.round(frame.base.q * 100);
            if (pct !== this.lastStringsPct) {
                this.lastStringsPct = pct;
                const desc = (copy.stringsDescription || '')
                    .replace('{percent}', String(pct));
                setText(r.stringsDesc, desc);
            }
        }
    }

    updateIsland(frame) {
        if (!frame || this.fluidCloudMerged) return;
        const r = this.refs;
        const m = this.metrics;
        const s = m.s;
        const sy = m.sy;
        const page = this.page;
        const expand = this.expand;
        const payload = frame.payload;
        const copy = payload.copy;
        const terminal = TERMINAL_KINDS.has(payload.scene.kind);
        const c = this.cache;

        const rest = clamp(frame.restFactor);
        const p = page;
        const e = expand;
        const widthRaw = mix(mix(148 - 20 * rest, 230, p), 358, e) * s;
        const width = q2(widthRaw);
        const height = q2(mix(42 + 2 * p, 181, e) * s);
        const top = q2(mix(49 - p, 46, e) * sy);
        const radius = q2(mix(21 + p, 33, e) * s);
        const island = r.island;
        if (!island) return;
        if (c.islandTop !== top) {
            c.islandTop = top;
            island.style.top = `${top}px`;
        }
        if (c.islandWidth !== width) {
            c.islandWidth = width;
            island.style.width = `${width}px`;
        }
        if (c.islandHeight !== height) {
            c.islandHeight = height;
            island.style.height = `${height}px`;
        }
        if (c.islandRadius !== radius) {
            c.islandRadius = radius;
            island.style.borderRadius = `${radius}px`;
        }

        const centerDesign = mix(21 + p, 30, e);
        const center = centerDesign * s;
        const iconX = q2(mix(mix(24, 23, p), 30, e) * s - 10 * s);
        if (r.stamp) {
            if (c.stampLeft !== iconX) {
                c.stampLeft = iconX;
                r.stamp.style.left = `${iconX}px`;
            }
            const stampTop = q2(center - 10 * s);
            if (c.stampTop !== stampTop) {
                c.stampTop = stampTop;
                r.stamp.style.top = `${stampTop}px`;
            }
            const bellRunning = frame.bell && !this.reduced;
            const shake = q2(bellRunning
                ? Math.sin(23 * (frame.bell.elapsed / 1000))
                    * Math.exp(-Math.max(0, frame.bell.elapsed / 1000 - 0.8) * 2)
                    * 14 * ease(frame.bell.elapsed / 750)
                : 0);
            if (c.stampShake !== shake) {
                c.stampShake = shake;
                r.stamp.style.transform = `rotate(${shake}deg)`;
            }
        }
        this.morphIcon(frame.iconK);

        if (r.brief) {
            const briefLeft = q2((widthRaw / 2) + 13 * s);
            const briefTop = q2(center);
            const briefOpacity = alpha3(1 - 2 * p);
            if (c.briefLeft !== briefLeft) {
                c.briefLeft = briefLeft;
                r.brief.style.left = `${briefLeft}px`;
            }
            if (c.briefTop !== briefTop) {
                c.briefTop = briefTop;
                r.brief.style.top = `${briefTop}px`;
            }
            if (c.briefOpacity !== briefOpacity) {
                c.briefOpacity = briefOpacity;
                r.brief.style.opacity = String(briefOpacity);
            }
        }
        if (r.smallName) {
            const smallLeft = q2(42 * s);
            const smallTop = q2(center);
            const smallOpacity = alpha3((2 * p - 1) * (1 - clamp(2 * e)));
            if (c.smallLeft !== smallLeft) {
                c.smallLeft = smallLeft;
                r.smallName.style.left = `${smallLeft}px`;
            }
            if (c.smallTop !== smallTop) {
                c.smallTop = smallTop;
                r.smallName.style.top = `${smallTop}px`;
            }
            if (c.smallOpacity !== smallOpacity) {
                c.smallOpacity = smallOpacity;
                r.smallName.style.opacity = String(smallOpacity);
            }
        }
        if (r.name) {
            const nameLeft = q2(49 * s);
            const nameTop = q2(center);
            const nameOpacity = alpha3(2 * e - 1);
            if (c.nameLeft !== nameLeft) {
                c.nameLeft = nameLeft;
                r.name.style.left = `${nameLeft}px`;
            }
            if (c.nameTop !== nameTop) {
                c.nameTop = nameTop;
                r.name.style.top = `${nameTop}px`;
            }
            if (c.nameOpacity !== nameOpacity) {
                c.nameOpacity = nameOpacity;
                r.name.style.opacity = String(nameOpacity);
            }
        }
        if (r.chev) {
            const chevLeft = q2((mix(mix(148 - 20 * rest, 230, p), 358, e) - 31 - e * 12) * s);
            const chevTop = q2(center - 7.5 * s);
            const chevOpacity = alpha3(terminal ? 0 : p);
            const chevRotate = q2(180 * e);
            if (c.chevLeft !== chevLeft) {
                c.chevLeft = chevLeft;
                r.chev.style.left = `${chevLeft}px`;
            }
            if (c.chevTop !== chevTop) {
                c.chevTop = chevTop;
                r.chev.style.top = `${chevTop}px`;
            }
            if (c.chevOpacity !== chevOpacity) {
                c.chevOpacity = chevOpacity;
                r.chev.style.opacity = String(chevOpacity);
            }
            if (c.chevRotate !== chevRotate) {
                c.chevRotate = chevRotate;
                r.chev.style.transform = `rotate(${chevRotate}deg)`;
            }
        }
        if (r.inside) {
            const insideLeft = q2(21 * s);
            const insideTop = q2(51 * s);
            const insideOpacity = alpha3((e - 0.48) * 2);
            const insideY = q2(-18 * (1 - e) * s);
            if (c.insideLeft !== insideLeft) {
                c.insideLeft = insideLeft;
                r.inside.style.left = `${insideLeft}px`;
            }
            if (c.insideTop !== insideTop) {
                c.insideTop = insideTop;
                r.inside.style.top = `${insideTop}px`;
            }
            if (c.insideOpacity !== insideOpacity) {
                c.insideOpacity = insideOpacity;
                r.inside.style.opacity = String(insideOpacity);
            }
            if (c.insideY !== insideY) {
                c.insideY = insideY;
                r.inside.style.transform = `translateY(${insideY}px)`;
            }
        }
        if (r.time) {
            // The countdown travels into the island; nothing else owns a second timer.
        }
        const stepsOn = e > 0.8 && this.targets?.stepsEnabled;
        const stepsOpacity = alpha3(stepsOn ? 1 : 0.2);
        if (c.stepsOpacity !== stepsOpacity) {
            c.stepsOpacity = stepsOpacity;
            if (r.steps) r.steps.style.opacity = String(stepsOpacity);
        }
        if (r.steps) {
            const pointer = stepsOn ? 'auto' : 'none';
            if (c.stepsPointer !== pointer) {
                c.stepsPointer = pointer;
                r.steps.style.pointerEvents = pointer;
            }
            const tabIndex = stepsOn ? 0 : -1;
            if (c.stepsTabIndex !== tabIndex) {
                c.stepsTabIndex = tabIndex;
                r.steps.tabIndex = tabIndex;
            }
        }
        if (r.toggle) {
            const expandedAttr = String(this.view !== 'today' && this.expanded && e > 0.5);
            if (c.toggleExpanded !== expandedAttr) {
                c.toggleExpanded = expandedAttr;
                r.toggle.setAttribute('aria-expanded', expandedAttr);
            }
            const mode = p < 0.5
                ? 0 : (e > 0.5 || (this.view === 'timetable' && this.expanded) ? 2 : 1);
            if (this.toggleMode !== mode) {
                this.toggleMode = mode;
                const label = mode === 0
                    ? `${copy.brief || copy.islandName || '课堂'}，查看课表`
                    : `${copy.islandName || '课堂'}，${mode === 2 ? '收起' : '展开'}`;
                r.toggle.setAttribute('aria-label', label);
            }
        }
    }

    draw(frame) {
        const canvas = this.canvas;
        const ctx = this.ctx;
        if (!canvas || !ctx) return;
        if (!canvas.width || !canvas.height) return;
        if (frame && frame.sunset) {
            // Sunset (放学): the regular eight strings are not painted on this canvas. The real
            // last frame lives in the prior snapshot for 0-360 ms; the dedicated sunset canvas
            // (same loop, same scratch buffer) draws the relaxing wires, sun and glow. Once the
            // artwork has settled it is cached: later bell/route frames do not repaint it.
            this.clearCanvasOnce();
            if (frame.sunset.active || !this.sunsetDrawn || this.sunsetRedraw) {
                this.sunsetRedraw = false;
                this.drawSunset(frame);
            }
            return;
        }
        this.clearSunsetOnce();
        // The approved end/unknown states are quiet: no resting ring is painted over the
        // status heading. A ring is still shown while the final class-end bell is running.
        if (!frame || this.page >= 0.999 || this.view === 'hidden'
            || (TERMINAL_KINDS.has(frame.payload.scene.kind) && !frame.bell)) {
            // Clear the bitmap at most once when settling into an empty/terminal canvas.
            this.clearCanvasOnce();
            return;
        }
        const m = this.metrics;
        ctx.setTransform(1, 0, 0, 1, 0, 0);
        ctx.clearRect(0, 0, canvas.width, canvas.height);
        this.canvasCleared = false;
        const sx = m.sx;
        const sy = m.sy;
        const dpr = m.dpr;
        ctx.setTransform(sx * dpr, 0, 0, sy * dpr, 0, -100 * sy * dpr);
        ctx.lineJoin = 'round';
        ctx.lineCap = 'round';
        // Low-power / reduced-motion cut resolution and sample count, never the frame cadence.
        const steps = (this.lowPower || this.reduced) ? 144 : 320;
        const palette = this.palette;
        let ripple = 2;
        let tap = null;
        if (this.tap) {
            ripple = Math.max(0, (frame.perf - this.tap.at) / 1000);
            if (ripple > 1.2) this.tap = null;
            else tap = this.tap;
        }
        const plan = frame.plan;
        const out = CURVE_OUT;
        const phase = frame.phase;

        const fastLesson = plan.type === 'lesson' && !tap
            && plan.subject >= 0 && plan.subject <= 5;
        if (fastLesson) {
            const rows = lessonRowsInto(this.fastRows, plan.subject, steps,
                plan.phase ?? phase, 8);
            const stride = (steps + 1) * 2;
            for (let i = 7; i >= 0; i--) {
                const base = i * stride;
                ctx.beginPath();
                ctx.moveTo(rows[base], rows[base + 1]);
                for (let n = 1; n <= steps; n++) {
                    const index = base + n * 2;
                    ctx.lineTo(rows[index], rows[index + 1]);
                }
                const j = i / 7;
                ctx.globalAlpha = i ? 0.94 - 0.61 * j : 1;
                ctx.strokeStyle = i ? palette.secondary : palette.main;
                ctx.lineWidth = i ? 1.1 + 0.47 * (1 - j) : 2.45;
                ctx.stroke();
            }
        } else {
            for (let i = 7; i >= 0; i--) {
                const j = i / 7;
                ctx.beginPath();
                for (let n = 0; n <= steps; n++) {
                    curveInto(out, plan, n / steps, j, phase, tap, ripple);
                    if (n) ctx.lineTo(out[0], out[1]); else ctx.moveTo(out[0], out[1]);
                }
                ctx.globalAlpha = i ? 0.94 - 0.61 * j : 1;
                ctx.strokeStyle = i ? palette.secondary : palette.main;
                ctx.lineWidth = i ? 1.1 + 0.47 * (1 - j) : 2.45;
                ctx.stroke();
            }
        }

        curveInto(out, plan, frame.m, 0, phase, tap, ripple);
        const px = out[0];
        const py = out[1];
        if (frame.leaderAlpha > 0) {
            ctx.globalAlpha = 0.85 * clamp(frame.leaderAlpha);
            ctx.strokeStyle = palette.main;
            ctx.lineWidth = 1.12;
            ctx.beginPath();
            ctx.moveTo(clamp(px, 42, 348), 319);
            ctx.lineTo(px, py);
            ctx.stroke();
        }
        if (frame.hasDot) {
            ctx.beginPath();
            ctx.arc(px, py, 10.6, 0, TAU);
            ctx.globalAlpha = 0.105;
            ctx.fillStyle = palette.main;
            ctx.fill();
            ctx.beginPath();
            ctx.arc(px, py, 6.47, 0, TAU);
            ctx.globalAlpha = 1;
            ctx.fillStyle = palette.paper;
            ctx.fill();
            ctx.beginPath();
            ctx.arc(px, py, 4.4, 0, TAU);
            ctx.globalAlpha = 1;
            ctx.fillStyle = palette.main;
            ctx.fill();
        }
        ctx.globalAlpha = 1;
    }

    applyHomeAndBackdrop() {
        const c = this.cache;
        const home = this.refs.home;
        const backdrop = this.refs.backdrop;
        const opacity = q3(1 - ease(clamp(this.page / 0.78)));
        if (home) {
            if (c.homeOpacity !== opacity) {
                c.homeOpacity = opacity;
                home.style.opacity = String(opacity);
            }
            const y = q2(-26 * this.page * this.metrics.s);
            const scale = q4(1 - this.page * 0.09);
            if (c.homeY !== y || c.homeScale !== scale) {
                c.homeY = y;
                c.homeScale = scale;
                home.style.transform = `translateY(${y}px) scale(${scale})`;
            }
            const visibility = this.page >= 0.999 ? 'hidden' : 'visible';
            if (c.homeVisibility !== visibility) {
                c.homeVisibility = visibility;
                home.style.visibility = visibility;
            }
            const pointer = this.page < 0.5 ? 'auto' : 'none';
            if (c.homePointer !== pointer) {
                c.homePointer = pointer;
                home.style.pointerEvents = pointer;
            }
        }
        if (backdrop && c.backdropOpacity !== opacity) {
            c.backdropOpacity = opacity;
            backdrop.style.opacity = String(opacity);
        }
    }

    // ── Sunset (放学｜落日) ──────────────────────────────────────────────────────────────────

    setRootState(kind) {
        const next = kind || '';
        const current = this.root.dataset.sfState;
        if (next) {
            if (current !== next) this.root.dataset.sfState = next;
        } else if (current !== undefined) {
            delete this.root.dataset.sfState;
        }
    }

    resetSunsetDomCache() {
        const c = this.cache;
        c.sunsetEnter = NaN;
        c.sunsetEnterY = NaN;
        c.sunsetLink = NaN;
        c.sunsetLinkY = NaN;
        c.sunsetLinkPointer = '';
        c.sunsetPriorOpacity = NaN;
        c.sunsetPriorY = NaN;
    }

    removeSunsetPrior() {
        const prior = this.sunsetPriorRef;
        this.sunsetPriorRef = null;
        if (prior && typeof prior.remove === 'function') prior.remove();
        if (this.sunset && this.sunset.prior) this.sunset.prior = null;
    }

    /**
     * Freezes the real last classroom frame as a disposable DOM overlay. It is captured BEFORE
     * applyCopy() swaps in the after-school copy, so the 0-360 ms exit is the actual previous
     * lesson (title, teacher, 00:00, task card, eight strings), not the new page fading out.
     */
    captureSunsetPrior() {
        this.removeSunsetPrior();
        const home = this.refs.home;
        if (!home || typeof home.cloneNode !== 'function' || typeof document === 'undefined'
            || typeof document.createElement !== 'function') return;
        try {
            const prior = document.createElement('div');
            prior.className = 'sf-prior';
            prior.setAttribute('aria-hidden', 'true');
            const parts = [this.refs.header, this.canvas, this.refs.time, this.refs.task, this.refs.foot];
            for (let p = 0; p < parts.length; p++) {
                const source = parts[p];
                if (!source || typeof source.cloneNode !== 'function') continue;
                let clone = null;
                try { clone = source.cloneNode(true); } catch { clone = null; }
                if (!clone) continue;
                prior.appendChild(clone);
                if (source === this.canvas) {
                    try {
                        const copyCtx = clone.getContext('2d');
                        if (copyCtx && typeof copyCtx.drawImage === 'function'
                            && this.canvas.width && this.canvas.height) {
                            copyCtx.drawImage(this.canvas, 0, 0);
                        }
                    } catch { /* the fade still works with a blank wire snapshot */ }
                }
            }
            home.appendChild(prior);
            this.sunsetPriorRef = prior;
        } catch {
            this.sunsetPriorRef = null;
        }
    }

    /** Ends the sunset timeline now (elapsed, hidden, reduced motion or interrupted). */
    finishSunset() {
        if (this.sunset) {
            this.sunset.active = false;
            this.sunset.prior = null;
            this.sunsetRedraw = true; // the next paint must land the true final frame
        }
        this.removeSunsetPrior();
    }

    updateSunset(frame) {
        const arrival = this.refs.sunsetArrival;
        const after = this.refs.sunsetAfter;
        const prior = this.sunsetPriorRef;
        if (!frame || !frame.sunset) return;
        const c = this.cache;
        const scale = this.metrics.s;
        const tl = sunsetTimelineInto(this.sunsetTimeline, frame.sunset.s);
        if (arrival) {
            const opacity = alpha3(tl.enter);
            const y = q2(15 * (1 - tl.enter) * scale);
            if (c.sunsetEnter !== opacity) {
                c.sunsetEnter = opacity;
                arrival.style.opacity = String(opacity);
            }
            if (c.sunsetEnterY !== y) {
                c.sunsetEnterY = y;
                arrival.style.transform = `translate3d(0,${y}px,0)`;
            }
        }
        if (after) {
            const opacity = alpha3(tl.link);
            const y = q2(8 * (1 - tl.link) * scale);
            if (c.sunsetLink !== opacity) {
                c.sunsetLink = opacity;
                after.style.opacity = String(opacity);
            }
            if (c.sunsetLinkY !== y) {
                c.sunsetLinkY = y;
                after.style.transform = `translate3d(0,${y}px,0)`;
            }
            const pointer = tl.link >= 1 ? 'auto' : 'none';
            if (c.sunsetLinkPointer !== pointer) {
                c.sunsetLinkPointer = pointer;
                after.style.pointerEvents = pointer;
            }
        }
        if (prior && tl.exit >= 1) {
            // 0-360 ms exit is complete: drop the disposable snapshot from the DOM.
            this.removeSunsetPrior();
        } else if (prior) {
            const opacity = alpha3(1 - tl.exit);
            const y = q2(-10 * tl.exit * scale);
            if (c.sunsetPriorOpacity !== opacity) {
                c.sunsetPriorOpacity = opacity;
                prior.style.opacity = String(opacity);
            }
            if (c.sunsetPriorY !== y) {
                c.sunsetPriorY = y;
                prior.style.transform = `translate3d(0,${y}px,0)`;
            }
        }
    }

    makeSunsetWireGradient(ctx, style, secondaryHex, mainHex) {
        const secondary = hexRgb(secondaryHex, [48, 44, 38]);
        const main = hexRgb(mainHex, [181, 67, 44]);
        const edge = q3(mix(1, 0.34, style));
        const near = q3(mix(1, 0.78, style));
        const cr = Math.round(mix(secondary[0], main[0], style));
        const cg = Math.round(mix(secondary[1], main[1], style));
        const cb = Math.round(mix(secondary[2], main[2], style));
        const g = ctx.createLinearGradient(0, 0, 390, 0);
        g.addColorStop(0, `rgba(${secondary[0]},${secondary[1]},${secondary[2]},${edge})`);
        g.addColorStop(0.32, `rgba(${secondary[0]},${secondary[1]},${secondary[2]},${near})`);
        g.addColorStop(0.5, `rgba(${cr},${cg},${cb},1)`);
        g.addColorStop(0.68, `rgba(${secondary[0]},${secondary[1]},${secondary[2]},${near})`);
        g.addColorStop(1, `rgba(${secondary[0]},${secondary[1]},${secondary[2]},${edge})`);
        return g;
    }

    drawSunset(frame) {
        const canvas = this.sunsetCanvas;
        const ctx = this.sunsetCtx;
        if (!canvas || !ctx || !frame || !frame.sunset) return;
        if (!canvas.width || !canvas.height) return;
        if (this.view === 'hidden' || this.page >= 0.999) return;
        const m = this.metrics;
        const sx = m.sx;
        const sy = m.sy;
        const dpr = m.dpr;
        const st = this.sunset;
        const subject = st ? st.subject : 1;
        const u0 = st ? st.u0 : 0.98;
        const s = frame.sunset.s;
        const phase = frame.phase;
        const timeline = sunsetTimelineInto(this.sunsetTimeline, s);
        const bloom = timeline.bloom;
        const steps = (this.lowPower || this.reduced) ? 144 : 320;
        ctx.setTransform(1, 0, 0, 1, 0, 0);
        ctx.clearRect(0, 0, canvas.width, canvas.height);
        this.sunsetDrawn = true;
        ctx.setTransform(sx * dpr, 0, 0, sy * dpr, 0, -200 * sy * dpr);
        ctx.lineJoin = 'round';
        ctx.lineCap = 'round';
        const rows = sunsetRowsInto(this.fastRows, subject, phase, u0, s, steps);
        const palette = this.palette;
        const colors = this.sunsetPalette;
        const stride = (steps + 1) * 2;
        const u = sunsetU(u0, s);
        const mainX = u * 390;
        const mainY = sunsetMainY(subject, phase, u, s);

        // 1. Warm glow (opacity = bloom), centred on the main string at x = 195.
        if (bloom > 0.0005 && colors && typeof ctx.createRadialGradient === 'function') {
            ctx.save();
            ctx.globalAlpha = bloom;
            ctx.translate(195, mainY);
            ctx.scale(264, 198);
            const glow = ctx.createRadialGradient(0, 0, 0, 0, 0, 1);
            glow.addColorStop(0, colors.glow0);
            glow.addColorStop(0.44, colors.glow1);
            glow.addColorStop(1, colors.glow2);
            ctx.fillStyle = glow;
            ctx.beginPath();
            ctx.arc(0, 0, 1, 0, TAU);
            ctx.fill();
            ctx.restore();
        }

        // 2. Sun: r 5 -> 50, rising a touch then settling; clipped below by the main string.
        const sunOpacity = timeline.sun;
        if (sunOpacity > 0.0005 && colors && typeof ctx.createLinearGradient === 'function') {
            const sunX = mainX;
            const sunY = mainY - 5 * bloom - 18 * Math.sin(bloom * Math.PI);
            ctx.save();
            ctx.beginPath();
            ctx.moveTo(rows[0], rows[1]);
            for (let n = 1; n <= steps; n++) ctx.lineTo(rows[n * 2], rows[n * 2 + 1]);
            ctx.lineTo(390, 0);
            ctx.lineTo(0, 0);
            ctx.closePath();
            ctx.clip();
            ctx.globalAlpha = sunOpacity;
            // Full-width crop, never squash the sun: the horizon clip uses the design grid,
            // then the sun itself is painted as a true circle in CSS pixel space with the same
            // uniform scale the typography/icons use (not the anisotropic sx/sy grid).
            const radiusPx = (5 + 45 * bloom) * m.s;
            // Canvas-local CSS pixels: the canvas starts at design y = 200 (top = 200 * sy).
            const sunXpx = sunX * sx;
            const sunYpx = (sunY - 200) * sy;
            ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
            const sun = ctx.createLinearGradient(0, sunYpx - radiusPx, 0, sunYpx + radiusPx);
            sun.addColorStop(0, colors.sun0);
            sun.addColorStop(0.75, colors.sun1);
            sun.addColorStop(1, colors.sun2);
            ctx.fillStyle = sun;
            ctx.beginPath();
            ctx.arc(sunXpx, sunYpx, radiusPx, 0, TAU);
            ctx.fill();
            ctx.restore();
        }

        // 3. Eight strings: 7..1 (secondary, gradient) then the main string 0 on top. Widths and
        // opacity blend from the classroom look to the sunset look over the relaxation.
        const style = ease(clamp(s / 1.2));
        const secondaryHex = palette.secondary;
        const mainHex = palette.main;
        let wireGradient;
        if (style >= 0.999) {
            if (!this.sunsetWireGrad) {
                this.sunsetWireGrad = this.makeSunsetWireGradient(ctx, 1, secondaryHex, mainHex);
            }
            wireGradient = this.sunsetWireGrad;
        } else {
            wireGradient = this.makeSunsetWireGradient(ctx, style, secondaryHex, mainHex);
        }
        for (let i = 7; i >= 1; i--) {
            const j = i / 7;
            ctx.globalAlpha = mix(0.94 - 0.61 * j, 0.64 - 0.047 * j, style);
            ctx.strokeStyle = wireGradient;
            ctx.lineWidth = mix(1.1 + 0.47 * (1 - j), 0.92, style);
            ctx.beginPath();
            const base = i * stride;
            ctx.moveTo(rows[base], rows[base + 1]);
            for (let n = 1; n <= steps; n++) ctx.lineTo(rows[base + n * 2], rows[base + n * 2 + 1]);
            ctx.stroke();
        }
        ctx.globalAlpha = 1;
        ctx.strokeStyle = mainHex;
        ctx.lineWidth = mix(2.45, 1.95, style);
        ctx.beginPath();
        ctx.moveTo(rows[0], rows[1]);
        for (let n = 1; n <= steps; n++) ctx.lineTo(rows[n * 2], rows[n * 2 + 1]);
        ctx.stroke();

        // 4. The main-string time point: the real classroom dot at (u, y) fades into the sun.
        const dotFade = 1 - sunOpacity;
        if (dotFade > 0.0005) {
            ctx.beginPath();
            ctx.arc(mainX, mainY, 10.6, 0, TAU);
            ctx.globalAlpha = 0.105 * dotFade;
            ctx.fillStyle = mainHex;
            ctx.fill();
            ctx.beginPath();
            ctx.arc(mainX, mainY, 6.47, 0, TAU);
            ctx.globalAlpha = dotFade;
            ctx.fillStyle = palette.paper;
            ctx.fill();
            ctx.beginPath();
            ctx.arc(mainX, mainY, 4.4, 0, TAU);
            ctx.globalAlpha = dotFade;
            ctx.fillStyle = mainHex;
            ctx.fill();
        }
        ctx.globalAlpha = 1;
    }

    clearSunsetOnce() {
        if (!this.sunsetDrawn) return;
        const canvas = this.sunsetCanvas;
        const ctx = this.sunsetCtx;
        if (canvas && ctx && canvas.width && canvas.height) {
            ctx.setTransform(1, 0, 0, 1, 0, 0);
            ctx.clearRect(0, 0, canvas.width, canvas.height);
        }
        this.sunsetDrawn = false;
    }

    paint(ms) {
        this.nowPerf = ms;
        const dt = this.lastFramePerf < 0 ? 0 : Math.max(0, Math.min(0.1, (ms - this.lastFramePerf) / 1000));
        this.lastFramePerf = ms;

        const pageGoal = this.view === 'timetable' ? 1 : 0;
        const expandGoal = this.view === 'timetable' && this.expanded ? 1 : 0;
        this.layers.page = this.spring('page', pageGoal, dt, 15);
        this.layers.expand = this.spring('expand', expandGoal, dt, 21);
        this.page = this.layers.page;
        this.expand = this.layers.expand;
        this.applyHomeAndBackdrop();

        const frame = this.buildFrame(ms);
        if (frame) {
            this.frameText(frame);
            this.updateIsland(frame);
            this.updateSunset(frame);
            this.draw(frame);
            this.updateCallbacks(frame);
        } else {
            this.draw(null);
        }
    }

    raf(ms) {
        this.frameHandle = 0;
        if (!this.active || document.hidden || this.view === 'hidden') {
            this.stopLoop();
            this.updateMotionHints();
            this.setMotionActive(false);
            return;
        }
        this.clearWake();
        this.dirty = false;
        try {
            this.paint(ms);
        } catch (error) {
            this.stopLoop();
            this.setMotionActive(false);
            throw error;
        }
        this.updateMotionHints();
        const animating = this.dirty || this.needsFrames(ms);
        if (animating) {
            this.setMotionActive(true);
            this.ensureFrame();
            return;
        }
        this.setMotionActive(false);
        this.lastFramePerf = -1;
        this.settleCanvas();
        this.scheduleWake(ms);
    }

    spring(key, goal, dt, rate) {
        let v = this.vel[key];
        let x = this.layers[key];
        const dx = x - goal;
        const s = Math.exp(-rate * dt);
        const w = (v + rate * dx) * dt;
        x = goal + (dx + w) * s;
        v = (v - w * rate) * s;
        if (this.reduced || (Math.abs(x - goal) < 0.0003 && Math.abs(v) < 0.006)) {
            v = 0;
            x = goal;
        }
        this.vel[key] = v;
        this.layers[key] = x;
        return x;
    }

    updateCallbacks(frame) {
        if (!this.payload || this.view === 'hidden') return;
        const p = frame.payload;
        if (p.nextBoundaryMs && frame.nowMs >= p.nextBoundaryMs) {
            if (this.boundaryRequestedRevision !== p.revision
                || this.boundaryRequestedMs !== p.nextBoundaryMs) {
                this.boundaryRequestedRevision = p.revision;
                this.boundaryRequestedMs = p.nextBoundaryMs;
                this.notify('OnClassroomBoundaryReachedAsync', p.nextBoundaryMs);
            }
        }
        if (p.bell) {
            const rawElapsed = frame.nowMs - p.bell.startedAtMs;
            if (rawElapsed >= p.bell.durationMs && this.bellFinishedFor !== this.payloadBellKey) {
                this.bellFinishedFor = this.payloadBellKey;
                this.bellCopyActive = false;
                this.notify('OnClassroomBellFinishedAsync', p.bell.boundaryMs ?? p.bell.startedAtMs);
            }
        }
    }

    dispose() {
        if (!this.active) return;
        this.active = false;
        this.stopLoop();
        if (this.resizeFrameHandle) {
            cancelAnimationFrame(this.resizeFrameHandle);
            this.resizeFrameHandle = 0;
        }
        this.updateMotionHints();
        this.setMotionActive(false);
        this.clearSnapshot();
        this.removeSunsetPrior();
        this.sunset = null;
        this.canvas?.removeEventListener('pointerdown', this.onPointerDown);
        document.removeEventListener('visibilitychange', this.onVisibility);
        window.removeEventListener('resize', this.onResize);
        this.mqMotion.removeEventListener('change', this.onMotionPreference);
        this.mqScheme.removeEventListener('change', this.onSchemePreference);
        this.mqTransparency.removeEventListener('change', this.onTransparencyPreference);
        document.fonts?.removeEventListener?.('loadingdone', this.onResize);
        this.themeObserver?.disconnect();
        this.bodyObserver?.disconnect();
        this.resizeObserver?.disconnect();
        this.iconSampler?.remove();
        document.documentElement.classList.remove('u2-island-open');
        const toggle = this.refs.toggle;
        if (toggle && typeof toggle.removeEventListener === 'function') {
            toggle.removeEventListener('pointerdown', this.onIslandPointerDown);
            toggle.removeEventListener('pointermove', this.onIslandPointerMove);
            toggle.removeEventListener('pointerup', this.onIslandPointerUp);
            toggle.removeEventListener('pointercancel', this.onIslandPointerCancel);
            toggle.removeEventListener('pointerleave', this.onIslandPointerCancel);
            toggle.removeEventListener('click', this.onIslandClickCapture, true);
            toggle.removeEventListener('contextmenu', this.onIslandContextMenu);
        }
        this.islandLongPress?.dispose();
        this.islandLongPress = null;
        this.dotNetRef = null;
    }
}

const controllers = new Map();
let nextControllerId = 1;

export function createClassroomVisual(root, dotNetRef) {
    const id = nextControllerId++;
    controllers.set(id, new ClassroomVisualController(root, dotNetRef));
    return id;
}

/** Trusted native-capability probe used by ClassroomExperience before mounting the controller. */
export function isNativeFluidCloudMerged() {
    return nativeFluidCloudMerged();
}

export function classroomSetData(id, payload) {
    controllers.get(id)?.setData(payload);
}

export function classroomSetUi(id, view, expanded) {
    controllers.get(id)?.setUi(view, expanded);
}

export function classroomSetLowPower(id, lowPower) {
    controllers.get(id)?.setLowPower(lowPower);
}

export function classroomDispose(id) {
    const controller = controllers.get(id);
    if (!controller) return;
    controller.dispose();
    controllers.delete(id);
}

/** Read-only diagnostics for browser acceptance tests; never used by production code. */
export function classroomInspect(id) {
    const controller = controllers.get(id);
    if (!controller) return null;
    const frame = controller.buildFrame(performance.now());
    return {
        reduced: controller.reduced,
        page: controller.page,
        expand: controller.expand,
        tap: controller.tap,
        revision: controller.payload?.revision ?? null,
        lowPower: controller.lowPower,
        phase: controller.payload ? controller.phaseAt(performance.now(), controller.payload) : null,
        framePhase: frame?.phase ?? null,
        planType: frame?.plan?.type ?? null,
        planPhase: frame?.plan?.phase ?? null,
        planQ: frame?.plan?.q ?? null,
        bellActive: !!frame?.bell,
        seconds: frame?.seconds ?? 0,
        motionActive: controller.motionActive,
        framePending: !!controller.frameHandle,
        wakePending: !!controller.wakeTimer,
        canvasCleared: controller.canvasCleared,
        lowCost: controller.lowPower || controller.reduced,
        curve: frame?.plan?.type === 'lesson'
            ? lesson(frame.plan.subject, 0.25, 0.5, frame.plan.phase)
            : null,
        // Sunset (放学) diagnostics for the Node acceptance tests; never used by production code.
        sunsetPresent: !!controller.sunset && controller.sunset.present,
        sunsetActive: !!controller.sunset && controller.sunset.active,
        sunsetSeconds: frame?.sunset?.s ?? null,
        sunsetSubject: controller.sunset?.subject ?? null,
        sunsetU0: controller.sunset?.u0 ?? null,
        sunsetPrior: !!controller.sunsetPriorRef,
        sunsetDrawn: controller.sunsetDrawn,
        sunsetCanvasWidth: controller.sunsetCanvas?.width ?? 0,
        sunsetCanvasHeight: controller.sunsetCanvas?.height ?? 0,
    };
}

/** Pure geometry entry point used by the Node tests and the browser controller through `draw`. */
export function geometryForTest(plan, u, j, phase) {
    if (plan.type === 'lesson') return lesson(plan.subject, u, j, phase);
    if (plan.type === 'circle') return circle(u, j);
    if (plan.type === 'cue') return cue(plan.on, u, j);
    return null;
}

export { shape, scaled };
