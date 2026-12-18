// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

import {
    createClassroomVisual, classroomSetData, classroomSetUi, classroomSetLowPower, classroomDispose,
    classroomInspect,
} from '../../src/StudyLife.Client/wwwroot/js/classroom/classroom-visual.js';

const root = document.getElementById('sf');
const params = new URLSearchParams(location.search);
const lab = document.getElementById('lab');
const scenarioSelect = document.getElementById('scenario');
const themeSelect = document.getElementById('theme');
const qualitySelect = document.getElementById('quality');
const solidInput = document.getElementById('solid');
const clean = params.get('clean') === '1';
if (clean) lab.hidden = true;
else lab.hidden = false;

let manifest = null;
let id = 0;
let currentId = null;
let mode = params.get('mode') === 'timeline' ? 'timeline' : 'scenario';
let view = params.get('view') === 'timetable' ? 'timetable' : 'today';
let expanded = params.get('expanded') === '1';
let timer = null;
let timelineStartedAt = 0;

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

const dotNetRef = {
    async invokeMethodAsync(name) {
        if (name === 'OnClassroomBoundaryReachedAsync') {
            if (mode === 'timeline' && currentId === 'timeline-near-end') {
                await load('timeline-end-bell', { snap: false, fromTimeline: true });
            }
        } else if (name === 'OnClassroomBellFinishedAsync') {
            if (mode === 'timeline' && currentId === 'timeline-end-bell') {
                await sleep(650);
                await load('timeline-start-bell', { snap: false, fromTimeline: true });
            }
        }
    },
};

function applyTheme() {
    const theme = themeSelect.value;
    if (theme === 'light' || theme === 'dark') document.documentElement.dataset.theme = theme;
    else document.documentElement.removeAttribute('data-theme');
}

function syncLab() {
    if (scenarioSelect.value !== currentId) scenarioSelect.value = currentId || '';
    document.getElementById('expand').textContent = expanded ? '收起岛' : '展开岛';
    document.getElementById('today').setAttribute('aria-pressed', String(view === 'today'));
    document.getElementById('timetable').setAttribute('aria-pressed', String(view === 'timetable'));
}

async function load(nextId, options = {}) {
    if (!manifest?.payloads?.[nextId]) throw new Error(`Unknown fixture: ${nextId}`);
    currentId = nextId;
    const payload = structuredClone(manifest.payloads[nextId]);
    if (options.snap !== undefined) payload.snap = options.snap;
    classroomSetData(id, payload);
    syncLab();
    return payload;
}

function setView(nextView, nextExpanded = expanded) {
    view = nextView;
    expanded = nextView === 'timetable' ? !!nextExpanded : false;
    classroomSetUi(id, view, expanded);
    syncLab();
}

async function playTimeline() {
    mode = 'timeline';
    view = 'today';
    expanded = false;
    classroomSetUi(id, view, expanded);
    await load('timeline-near-end', { snap: true });
    timelineStartedAt = performance.now();
    syncLab();
}

async function init() {
    manifest = await (await fetch('./fixtures/manifest.json', { cache: 'no-store' })).json();
    for (const [key, label] of Object.entries(manifest.labels)) {
        const option = document.createElement('option');
        option.value = key;
        option.textContent = label;
        scenarioSelect.append(option);
    }
    themeSelect.value = params.get('theme') || 'system';
    applyTheme();
    id = createClassroomVisual(root, dotNetRef);
    expanded = view === 'timetable' && expanded;

    scenarioSelect.addEventListener('change', async () => {
        mode = 'scenario';
        await load(scenarioSelect.value, { snap: true });
    });
    themeSelect.addEventListener('change', applyTheme);
    qualitySelect.addEventListener('change', () => classroomSetLowPower(id, qualitySelect.value === 'low'));
    solidInput.addEventListener('change', () => document.body.classList.toggle('solid', solidInput.checked));
    document.getElementById('today').addEventListener('click', () => setView('today'));
    document.getElementById('timetable').addEventListener('click', () => setView('timetable', false));
    document.getElementById('expand').addEventListener('click', () => {
        if (view !== 'timetable') setView('timetable', true);
        else setView('timetable', !expanded);
    });
    document.getElementById('play').addEventListener('click', playTimeline);
    document.getElementById('reset').addEventListener('click', async () => {
        mode = 'scenario';
        await load(scenarioSelect.value, { snap: true });
    });
    document.querySelector('[data-sf="toggle"]').addEventListener('click', () => {
        if (view === 'today') setView('timetable', false);
        else setView('timetable', !expanded);
    });
    document.querySelector('[data-sf="steps"]').addEventListener('click', () => {
        document.getElementById('live').textContent = '步骤入口点击（由第六组接入详情）';
    });

    classroomSetUi(id, view, view === 'timetable' && expanded);
    if (mode === 'timeline') {
        await playTimeline();
    } else {
        await load(params.get('scenario') || manifest.default || 'math-1020', { snap: true });
    }

    window.__sfHarness = {
        load,
        setView,
        playTimeline,
        setLowPower: (low) => classroomSetLowPower(id, !!low),
        inspect: () => classroomInspect(id),
        manifest,
        get currentId() { return currentId; },
        get mode() { return mode; },
        root,
        onRootSettled: () => ({
            page: Number(getComputedStyle(document.querySelector('[data-sf="home"]')).opacity),
            island: document.querySelector('[data-sf="island"]').getBoundingClientRect(),
        }),
        dispose: () => classroomDispose(id),
    };
    document.documentElement.dataset.harnessReady = 'true';
}

init().catch((error) => {
    console.error(error);
    document.documentElement.dataset.harnessError = String(error?.stack || error);
});
