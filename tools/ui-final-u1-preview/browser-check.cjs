// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Runs the real classroom-visual.js + studyos-final.css in system Edge against the test-only
// harness (outside wwwroot). It never opens the StudyOS server, production, or any real database.
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');

let playwright;
try {
    playwright = require('playwright-core');
} catch {
    playwright = require(process.env.PLAYWRIGHT_CORE_PATH || 'playwright-core');
}

const BASE = process.env.U1_HARNESS_URL
    || 'http://127.0.0.1:54821/tools/ui-final-u1-preview/index.html';
const EVIDENCE = path.resolve(process.env.U1_EVIDENCE_DIR
    || 'tmp/ui-final-evidence/U1');
const EDGE = process.env.U1_EDGE_PATH
    || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe';
const results = [];
let current = 'browser';

function ok(name, condition, detail = '') {
    assert.ok(condition, `${current}: ${name}${detail ? ` (${detail})` : ''}`);
    results.push({ check: current, assertion: name, pass: true });
}
function eq(name, actual, expected) {
    assert.equal(actual, expected, `${current}: ${name} — expected ${expected}, got ${actual}`);
    results.push({ check: current, assertion: name, pass: true, expected });
}
async function shot(page, name) {
    await page.screenshot({ path: path.join(EVIDENCE, name) });
}

function collectErrors(page) {
    const errors = [];
    page.on('pageerror', (error) => errors.push(error.stack || error.message));
    page.on('console', (message) => {
        if (message.type() !== 'error') return;
        const text = message.text();
        if (text.includes('favicon')) return;
        errors.push(`console: ${text}`);
    });
    return errors;
}

async function openPage(browser, options = {}) {
    const width = options.width || 390;
    const height = options.height || 844;
    const theme = options.theme || 'light';
    const dpr = options.dpr || 2;
    const context = await browser.newContext({
        viewport: { width, height },
        deviceScaleFactor: dpr,
        colorScheme: theme === 'dark' ? 'dark' : 'light',
        reducedMotion: options.reducedMotion || 'no-preference',
    });
    const page = await context.newPage();
    const errors = collectErrors(page);
    const query = new URLSearchParams({
        clean: options.clean === false ? '0' : '1',
        theme,
    });
    if (options.mode) query.set('mode', options.mode);
    if (options.scenario) query.set('scenario', options.scenario);
    if (options.view) query.set('view', options.view);
    if (options.expanded) query.set('expanded', '1');
    await page.goto(`${BASE}?${query}`, { waitUntil: 'networkidle' });
    await page.waitForFunction(
        () => document.documentElement.dataset.harnessReady === 'true'
            || document.documentElement.dataset.harnessError,
        null, { timeout: 15000 });
    const harnessError = await page.evaluate(() => document.documentElement.dataset.harnessError || '');
    eq('harness boots without a script error', harnessError, '');
    return { context, page, errors };
}

async function loadFixture(page, id, snap = true) {
    await page.evaluate(async ({ id, snap }) => window.__sfHarness.load(id, { snap }), { id, snap });
    await page.waitForTimeout(260);
}

async function snapshot(page) {
    return page.evaluate(() => {
        const root = document.getElementById('sf');
        const $ = (key) => root.querySelector(`[data-sf="${key}"]`);
        const time = $('time');
        const glyphs = Array.from(time.querySelectorAll('i'))
            .filter((node) => getComputedStyle(node).display !== 'none')
            .map((node) => node.textContent).join('');
        const rect = (node) => {
            const box = node.getBoundingClientRect();
            return { x: box.x, y: box.y, width: box.width, height: box.height, cx: box.x + box.width / 2, cy: box.y + box.height / 2 };
        };
        const canvas = $('strings');
        const ctx = canvas.getContext('2d');
        const pixels = ctx.getImageData(0, 0, canvas.width, canvas.height).data;
        let nonEmpty = 0;
        for (let i = 3; i < pixels.length; i += 80) if (pixels[i] !== 0) nonEmpty++;
        const style = getComputedStyle(root);
        const textRange = document.createRange();
        textRange.selectNodeContents($('topic'));
        const topicLines = Array.from(textRange.getClientRects())
            .filter((box) => box.width > 1 && box.height > 1).length;
        const stampPaths = Array.from($('stamp').querySelectorAll('path'));
        let stampHash = 2166136261;
        for (const path of stampPaths) {
            const d = path.getAttribute('d') || '';
            for (let i = 0; i < d.length; i++) {
                stampHash ^= d.charCodeAt(i);
                stampHash = Math.imul(stampHash, 16777619);
            }
        }
        return {
            id: window.__sfHarness.currentId,
            view: root.dataset.sfView,
            topic: $('topic').textContent,
            side: $('side').textContent,
            sideTag: $('sideTag').textContent,
            date: $('date').textContent,
            call: $('call').textContent,
            note: $('note').textContent,
            why: $('why').textContent,
            following: $('following').textContent,
            brief: $('brief').textContent,
            name: $('name').textContent,
            lead: $('lead').textContent,
            hint: $('hint').textContent,
            taskCap: $('taskCap').textContent,
            taskAction: $('taskAction').textContent,
            taskDetail: $('taskDetail').textContent,
            foot: $('footText').textContent,
            glyphs,
            timeLabel: time.getAttribute('aria-label'),
            timeVisibility: getComputedStyle(time).visibility,
            timeOpacity: Number(getComputedStyle(time).opacity),
            timeRect: rect(time),
            islandRect: rect($('island')),
            nameRect: rect($('name')),
            chevronRect: rect($('chev')),
            homeVisibility: getComputedStyle($('home')).visibility,
            homeOpacity: Number(getComputedStyle($('home')).opacity),
            insideOpacity: Number(getComputedStyle($('inside')).opacity),
            stepsTabIndex: $('steps').tabIndex,
            taskDisabled: $('task').disabled,
            footHidden: $('foot').hidden,
            islandCount: document.querySelectorAll('.sf-countdown').length,
            islandElements: document.querySelectorAll('[data-sf="island"]').length,
            timeElements: document.querySelectorAll('[data-sf="time"]').length,
            timeDisplay: getComputedStyle(time).display,
            topicFontSize: parseFloat(getComputedStyle($('topic')).fontSize),
            topicRect: rect($('topic')),
            headingRect: rect($('heading')),
            topicLines,
            sideRect: rect($('sideBox')),
            taskRect: rect($('task')),
            taskScrollHeight: $('taskAction').scrollHeight,
            taskClientHeight: $('taskAction').clientHeight,
            topicScrollHeight: $('topic').scrollHeight,
            topicClientHeight: $('topic').clientHeight,
            watermark: document.documentElement.dataset.harnessReady,
            paper: style.getPropertyValue('--suf-paper').trim(),
            ink: style.getPropertyValue('--suf-ink').trim(),
            mainString: style.getPropertyValue('--suf-main-string').trim(),
            secondaryString: style.getPropertyValue('--suf-secondary-string').trim(),
            canvasRect: rect(canvas),
            nonEmptyCanvasSamples: nonEmpty,
            canvasWidth: canvas.width,
            canvasHeight: canvas.height,
            stageWidth: $('stage').clientWidth,
            stageHeight: $('stage').clientHeight,
            selectedLayout: time.dataset.layout,
            stampPaths: stampPaths.length,
            stampSignature: stampHash >>> 0,
            stringsDesc: $('stringsDesc').textContent,
            liveText: $('live').textContent,
            toggleLabel: $('toggle').getAttribute('aria-label'),
            toggleExpanded: $('toggle').getAttribute('aria-expanded'),
        };
    });
}

async function checkCanvas(page) {
    const info = await snapshot(page);
    ok('canvas drew the strings', info.nonEmptyCanvasSamples > 20, `samples=${info.nonEmptyCanvasSamples}`);
}

async function main() {
    await fs.mkdir(EVIDENCE, { recursive: true });
    const browser = await playwright.chromium.launch({
        executablePath: EDGE,
        headless: true,
        args: ['--disable-background-timer-throttling', '--disable-renderer-backgrounding'],
    });

    try {
        // ---- Daylight and night state gallery at the 390 x 844 design viewport ----
        current = 'scenario-gallery-390';
        {
            const { context, page, errors } = await openPage(browser, { theme: 'light', scenario: 'math-1020' });
            await page.waitForTimeout(280);
            let info = await snapshot(page);
            eq('math topic', info.topic, '立体几何');
            eq('math teacher comes from data', info.side, '示例主讲');
            eq('math state', info.brief, '数学 · 上课中');
            eq('math why', info.why, '距下课');
            eq('math start limit', info.taskCap, '第一步');
            eq('math next lesson foot', info.foot, '下一节 10:55 英语');
            eq('one countdown exists', info.timeElements, 1);
            eq('one island exists', info.islandElements, 1);
            eq('morph icon starts with seven corresponding SVG paths', info.stampPaths, 7);
            ok('screen-reader strings description is populated', info.stringsDesc.includes('八条弦'));
            ok('live status announces the real class state', info.liveText.includes('数学') && info.liveText.includes('距下课'));
            ok('math glyphs are five-cell MM:SS', /^\d{2}:\d{2}$/.test(info.glyphs), info.glyphs);
            ok('math 390 layout fits the viewport', info.taskRect.x >= 19 && info.taskRect.x + info.taskRect.width <= 371.5);
            await checkCanvas(page);
            await shot(page, '01-math-light-390.png');

            await loadFixture(page, 'wrapup');
            info = await snapshot(page);
            eq('wrap-up tag', info.sideTag, '收尾');
            eq('wrap-up brief', info.brief, '数学 · 收尾中');
            eq('wrap-up why', info.why, '距下课');

            await loadFixture(page, 'break-1051');
            info = await snapshot(page);
            eq('break brief', info.brief, '课间休息');
            eq('break why', info.why, '距上课');
            eq('break following', info.following, '10:55 英语');
            eq('break preview cap', info.taskCap, '下一节 10:55–11:30');
            eq('break make-up foot', info.foot, '补记上节 数学');
            eq('break uses record foot', info.footHidden, false);
            eq('break island small', info.timeLabel.includes('距上课'), true);
            await checkCanvas(page);
            await shot(page, '02-break-light-390.png');

            await loadFixture(page, 'english-1056');
            info = await snapshot(page);
            eq('english topic', info.topic, '词汇与应用文');
            eq('english unverified candidate is labelled', info.side, '候选 周老师（待核实）');
            eq('english brief', info.brief, '英语 · 上课中');
            eq('english has no next lesson so the foot becomes its make-up entry',
                info.foot, '补记本节 英语');
            eq('english make-up entry is visible', info.footHidden, false);
            await shot(page, '03-english-light-390.png');

            await loadFixture(page, 'before-class');
            info = await snapshot(page);
            eq('before-class uses the real upcoming lesson', info.topic, '立体几何');
            eq('before-class tag', info.sideTag, '课前');
            eq('before-class brief', info.brief, '数学 · 课前');
            eq('before-class counts to its start', info.why, '距上课');
            await shot(page, '03b-before-class-light-390.png');

            await loadFixture(page, 'before-long');
            info = await snapshot(page);
            eq('three-hour pre-class counter uses the widened layout', info.selectedLayout, 'hms');
            ok('three-hour pre-class counter still shows every digit',
                /^\d{2}:\d{2}:\d{2}$/.test(info.glyphs), info.glyphs);
            eq('three-hour pre-class counter stays inside 390', info.timeRect.x >= 0 && info.timeRect.x + info.timeRect.width <= 390.5, true);
            await shot(page, '03c-before-long-hms-390.png');

            await loadFixture(page, 'preparation');
            info = await snapshot(page);
            eq('preparation topic', info.topic, '力学');
            eq('preparation tag', info.sideTag, '预备');
            eq('preparation brief', info.brief, '物理 · 预备');
            eq('preparation countdown target label', info.why, '距上课');
            await shot(page, '04-preparation-light-390.png');

            await loadFixture(page, 'lunch');
            info = await snapshot(page);
            eq('lunch brief', info.brief, '午休');
            eq('lunch following', info.following, '13:55 化学');
            eq('lunch why', info.why, '距上课');
            await shot(page, '05-lunch-light-390.png');

            await loadFixture(page, 'lunch-last');
            info = await snapshot(page);
            eq('lunch without next uses lunch end', info.why, '距午休结束');
            eq('lunch island end', info.name, '午休');
            eq('lunch without next has an honest lead', info.lead, '午休');
            eq('lunch without next has a matching task action', info.taskAction, '午休中');
            eq('lunch without next has no task target', info.taskDisabled, true);
            eq('lunch without next still offers the real previous lesson make-up', info.foot, '补记上节 数学');
            eq('lunch without next keeps that make-up entry visible', info.footHidden, false);

            await loadFixture(page, 'after-school');
            info = await snapshot(page);
            eq('after-school topic', info.topic, '放学');
            eq('after-school task cap', info.taskCap, '今日回顾');
            eq('after-school foot', info.foot, '补记上节 英语');
            eq('after-school hides countdown', info.timeVisibility, 'hidden');
            eq('after-school quiets the strings instead of drawing them over the heading', info.nonEmptyCanvasSamples, 0);
            await shot(page, '06-after-school-light-390.png');

            await loadFixture(page, 'no-class');
            info = await snapshot(page);
            eq('no-class topic', info.topic, '今日无课');
            eq('no-class has no countdown', info.timeVisibility, 'hidden');
            eq('no-class disables task', info.taskDisabled, true);
            eq('no-class hides foot', info.footHidden, true);
            await shot(page, '07-no-class-light-390.png');

            await loadFixture(page, 'unknown');
            info = await snapshot(page);
            eq('unknown topic', info.topic, '课堂状态未知');
            eq('unknown has no fake countdown', info.timeVisibility, 'hidden');
            eq('unknown disables task', info.taskDisabled, true);
            await shot(page, '08-unknown-light-390.png');

            await loadFixture(page, 'expired');
            info = await snapshot(page);
            eq('expired topic', info.topic, '课表已过期');
            eq('expired has no countdown', info.timeVisibility, 'hidden');
            eq('expired disables steps affordance', info.taskDisabled, true);
            await shot(page, '09-expired-light-390.png');

            eq('no browser errors in the light gallery', errors.join('\n'), '');
            await context.close();
        }

        // ---- Night-voyage palette and dark state ----
        current = 'theme-night';
        {
            const { context, page, errors } = await openPage(browser, { theme: 'dark', scenario: 'math-1020' });
            await page.waitForTimeout(300);
            const info = await snapshot(page);
            eq('night paper colour', info.paper.toLowerCase(), '#1a1814');
            eq('night ink colour', info.ink.toLowerCase(), '#f0efe9');
            eq('night main string', info.mainString.toLowerCase(), '#e0b487');
            eq('night secondary string', info.secondaryString.toLowerCase(), '#e5dfd6');
            await shot(page, '10-math-dark-390.png');
            await loadFixture(page, 'english-1056');
            await shot(page, '11-english-dark-390.png');
            eq('no browser errors in night mode', errors.join('\n'), '');
            await context.close();
        }

        // ---- 360-wide layout, long title/first step and root font scaling ----
        current = 'responsive-360';
        {
            const { context, page, errors } = await openPage(browser, { width: 360, height: 800, scenario: 'long-title' });
            await page.waitForTimeout(300);
            let info = await snapshot(page);
            eq('360 still uses the real topic', info.topic, '立体几何中的空间向量与二面角综合应用');
            ok('360 topic does not overlap the teacher column',
                info.topicRect.x + info.topicRect.width <= info.sideRect.x + 1,
                `${info.topicRect.x + info.topicRect.width} > ${info.sideRect.x}`);
            ok('360 task card stays inside the viewport',
                info.taskRect.x >= 0 && info.taskRect.x + info.taskRect.width <= 360.5,
                JSON.stringify(info.taskRect));
            ok('360 long topic was fitted inside two lines',
                info.topicLines <= 2 && info.topicRect.y + info.topicRect.height <= info.headingRect.y + info.headingRect.height + 1,
                `lines=${info.topicLines}`);
            ok('360 countdown stays inside the viewport',
                info.timeRect.x >= 0 && info.timeRect.x + info.timeRect.width <= 360.5,
                JSON.stringify(info.timeRect));
            await shot(page, '12-long-title-light-360.png');

            await loadFixture(page, 'math-1020');
            info = await snapshot(page);
            ok('360 normal math layout fits',
                info.taskRect.x >= 0 && info.taskRect.x + info.taskRect.width <= 360.5);
            eq('360 still has exactly one island', info.islandElements, 1);
            await shot(page, '13-math-light-360.png');

            await page.evaluate(() => { document.documentElement.style.fontSize = '20px'; });
            await page.waitForTimeout(250);
            info = await snapshot(page);
            ok('font scaling: teacher column no longer overlaps the title',
                info.topicRect.x + info.topicRect.width <= info.sideRect.x + 2,
                `${info.topicRect.x + info.topicRect.width} > ${info.sideRect.x}`);
            ok('font scaling: title stays within two lines',
                info.topicLines <= 2 && info.topicRect.y + info.topicRect.height <= info.headingRect.y + info.headingRect.height + 1,
                `lines=${info.topicLines}`);
            await page.evaluate(() => { document.documentElement.style.fontSize = ''; });
            eq('no browser errors at 360', errors.join('\n'), '');
            await context.close();
        }

        // ---- Single shared island/countdown: Today -> Timetable compact -> expanded -> Today ----
        current = 'shared-island';
        {
            const { context, page, errors } = await openPage(browser, { theme: 'light', scenario: 'math-1020' });
            await page.waitForTimeout(300);
            const start = await snapshot(page);
            await page.locator('[data-sf="toggle"]').click();
            await page.waitForTimeout(900);
            const compact = await snapshot(page);
            eq('compact: still exactly one timer', compact.timeElements, 1);
            eq('compact: still exactly one island', compact.islandElements, 1);
            eq('compact: Today surface is hidden', compact.homeVisibility, 'hidden');
            eq('compact: view changed without remount', compact.view, 'timetable');
            ok('compact: countdown lives inside the island',
                compact.timeRect.x >= compact.islandRect.x - 2
                && compact.timeRect.x + compact.timeRect.width <= compact.islandRect.x + compact.islandRect.width + 2
                && compact.timeRect.cy > compact.islandRect.y
                && compact.timeRect.cy < compact.islandRect.y + compact.islandRect.height,
                JSON.stringify({ time: compact.timeRect, island: compact.islandRect }));
            ok('compact: island collapses to 230 x 44', Math.abs(compact.islandRect.width - 230) < 2 && Math.abs(compact.islandRect.height - 44) < 2,
                JSON.stringify(compact.islandRect));
            await shot(page, '14-timetable-compact-390.png');

            await page.locator('[data-sf="toggle"]').click();
            await page.waitForTimeout(600);
            const expanded = await snapshot(page);
            eq('expanded: still one timer', expanded.timeElements, 1);
            ok('expanded: island expands to 358 x 181', Math.abs(expanded.islandRect.width - 358) < 2 && Math.abs(expanded.islandRect.height - 181) < 3,
                JSON.stringify(expanded.islandRect));
            ok('expanded: inside content becomes visible', expanded.insideOpacity > 0.85, String(expanded.insideOpacity));
            eq('expanded: steps becomes keyboard reachable', expanded.stepsTabIndex, 0);
            eq('expanded: toggle reports expanded', expanded.toggleExpanded, 'true');
            ok('expanded: lead and countdown use real copy', expanded.lead.includes('三道错题') && expanded.glyphs.length === 5);
            await shot(page, '15-timetable-expanded-390.png');

            await page.locator('[data-sf="toggle"]').click();
            await page.waitForTimeout(450);
            await page.evaluate(() => window.__sfHarness.setView('today'));
            await page.waitForTimeout(950);
            const returned = await snapshot(page);
            eq('return: still one timer', returned.timeElements, 1);
            eq('return: Today surface visible again', returned.homeVisibility, 'visible');
            ok('return: countdown expands to the same Today position',
                Math.abs(returned.timeRect.cx - start.timeRect.cx) < 3
                && Math.abs(returned.timeRect.cy - start.timeRect.cy) < 3,
                JSON.stringify({ start: start.timeRect, returned: returned.timeRect }));
            ok('return: countdown did not reset to the old state',
                returned.glyphs !== '00:00' && returned.glyphs !== start.glyphs,
                `${start.glyphs} -> ${returned.glyphs}`);
            eq('one persistent countdown element at the end', returned.islandCount, 1);
            await loadFixture(page, 'long-title');
            await page.evaluate(() => window.__sfHarness.setView('timetable', true));
            await page.waitForTimeout(800);
            const longIsland = await snapshot(page);
            ok('expanded long title ends before the countdown',
                longIsland.nameRect.x + longIsland.nameRect.width <= longIsland.timeRect.x - 2,
                JSON.stringify({ name: longIsland.nameRect, time: longIsland.timeRect }));
            ok('expanded countdown ends before the chevron',
                longIsland.timeRect.x + longIsland.timeRect.width <= longIsland.chevronRect.x - 2,
                JSON.stringify({ time: longIsland.timeRect, chevron: longIsland.chevronRect }));
            await shot(page, '15b-timetable-long-title-390.png');
            eq('no browser errors across view switches', errors.join('\n'), '');
            await context.close();
        }

        // ---- Automatic boundary + continuous bell/morph sequence ----
        current = 'timeline';
        {
            const { context, page, errors } = await openPage(browser, {
                theme: 'light', mode: 'timeline',
            });
            await page.waitForTimeout(350);
            let info = await snapshot(page);
            eq('timeline starts in real wrap-up near 10:50', info.id, 'timeline-near-end');
            eq('timeline start shows the math topic', info.topic, '立体几何');
            const initialStamp = info.stampSignature;

            await page.waitForFunction(() => window.__sfHarness.currentId === 'timeline-end-bell', null, { timeout: 9000 });
            // Let the 0.91 s lesson->open-ring morph settle enough for the bell notice to lead.
            await page.waitForTimeout(450);
            info = await snapshot(page);
            eq('boundary: auto-updated to the break state without a click', info.id, 'timeline-end-bell');
            eq('end bell: real call text', info.call, '下课');
            eq('end bell: real break note', info.note, '休息 5 分钟');
            eq('end bell: island names the ended subject', info.brief, '数学下课');
            eq('end bell: timer is hidden on Today while ringing', info.timeVisibility, 'hidden');
            ok('end bell: the icon contours morphed away from the book', info.stampSignature !== initialStamp);
            await checkCanvas(page);

            await page.waitForFunction(() => window.__sfHarness.currentId === 'timeline-start-bell', null, { timeout: 9000 });
            await page.waitForTimeout(380);
            info = await snapshot(page);
            eq('start boundary: automatic switch again without a click', info.id, 'timeline-start-bell');
            eq('start bell: real call text', info.call, '上课');
            eq('start bell: real end time note', info.note, '11:30 下课');
            eq('start bell: island shows English 10:55', info.brief, '英语 10:55');
            ok('start bell: icon contours changed again for the bell', info.stampSignature !== initialStamp);

            await page.waitForFunction(
                () => document.querySelector('[data-sf="brief"]').textContent === '英语 · 上课中',
                null, { timeout: 7000 });
            await page.waitForTimeout(150);
            info = await snapshot(page);
            eq('after both bells: English lesson is current', info.topic, '词汇与应用文');
            eq('after both bells: island returns to the course label', info.brief, '英语 · 上课中');
            eq('after both bells: five-glyph countdown is visible', info.glyphs.length, 5);
            ok('after both bells: countdown reflects the real 11:30 end',
                /^34:\d\d$/.test(info.glyphs) || /^33:\d\d$/.test(info.glyphs), info.glyphs);
            ok('after both bells: no duplicate timer appeared', info.timeElements === 1 && info.islandElements === 1);
            await checkCanvas(page);
            await shot(page, '20-timeline-english-390.png');
            eq('no browser errors in the automatic timeline', errors.join('\n'), '');
            await context.close();
        }

        // ---- Fixed capture pass for the bell morph frames (no timing assertions on screenshots) ----
        current = 'timeline-captures';
        {
            const { context, page, errors } = await openPage(browser, {
                theme: 'light', scenario: 'wrapup',
            });
            await loadFixture(page, 'timeline-end-bell', false);
            await page.waitForTimeout(300);
            await shot(page, '16-timeline-end-morph-390.png');
            await page.waitForTimeout(650);
            await shot(page, '17-timeline-end-bell-390.png');

            await loadFixture(page, 'break-1051', true);
            await loadFixture(page, 'timeline-start-bell', false);
            await page.waitForTimeout(300);
            await shot(page, '18-timeline-start-morph-390.png');
            await page.waitForTimeout(650);
            await shot(page, '19-timeline-start-bell-390.png');
            eq('no browser errors while capturing bell frames', errors.join('\n'), '');
            await context.close();
        }

        // ---- Reduced motion, reduced transparency and low-power canvas fallback ----
        current = 'fallbacks';
        {
            const { context, page, errors } = await openPage(browser, {
                theme: 'light', scenario: 'math-1020', reducedMotion: 'reduce',
            });
            await page.waitForTimeout(300);
            const before = await page.evaluate(() => window.__sfHarness.inspect());
            await page.waitForTimeout(900);
            const after = await page.evaluate(() => window.__sfHarness.inspect());
            eq('reduced motion: engine reports the OS preference', before.reduced, true);
            eq('reduced motion: wave phase is static', before.framePhase, after.framePhase);
            eq('reduced motion: plan phase is static', before.planPhase, after.planPhase);
            ok('reduced motion: only the real progress marker advances', after.planQ > before.planQ);
            ok('reduced motion: countdown still shows the real time', (await snapshot(page)).glyphs.length === 5);

            await page.evaluate(() => window.__sfHarness.setLowPower(true));
            await page.waitForTimeout(250);
            let info = await snapshot(page);
            ok('low power: DPR fallback reduces canvas backing size',
                Math.abs(info.canvasWidth - info.stageWidth) <= 1, `${info.canvasWidth} vs ${info.stageWidth}`);
            eq('low power: quality mode is observable (static canvas still crisp)',
                await page.locator('#sf').getAttribute('data-sf-quality'), 'low');
            await page.evaluate(() => window.__sfHarness.setLowPower(false));
            await page.evaluate(() => document.body.classList.add('solid'));
            await page.waitForTimeout(200);
            info = await snapshot(page);
            eq('reduced transparency: solid surface attribute follows', await page.locator('#sf').getAttribute('data-sf-solid'), 'true');
            await shot(page, '21-solid-fallback-390.png');
            eq('no browser errors in fallback modes', errors.join('\n'), '');
            await context.close();
        }

        // ---- Pointer press is accepted without breaking the clock ----
        current = 'pointer';
        {
            const { context, page, errors } = await openPage(browser, { theme: 'light', scenario: 'math-1020' });
            await page.waitForTimeout(300);
            const before = await page.evaluate(() => document.querySelector('[data-sf="strings"]').toDataURL());
            await page.mouse.move(195, 320);
            await page.mouse.down();
            await page.waitForTimeout(120);
            await page.mouse.up();
            const after = await page.evaluate(() => document.querySelector('[data-sf="strings"]').toDataURL());
            ok('touching the strings redraws the local field', before !== after);
            const info = await snapshot(page);
            eq('touching does not reset the timer', /^\d{2}:\d{2}$/.test(info.glyphs), true);
            eq('no browser errors from pointer press', errors.join('\n'), '');
            await context.close();
        }
    } finally {
        await browser.close();
        await fs.writeFile(path.join(EVIDENCE, 'browser-check.json'), JSON.stringify({
            harness: 'tools/ui-final-u1-preview/index.html',
            browser: EDGE,
            checks: results.length,
            results,
        }, null, 2));
    }
    process.stdout.write(`Browser checks passed: ${results.length}\n`);
}

main().catch((error) => {
    process.stderr.write(`BROWSER CHECK FAILED [${current}]\n${error.stack || error}\n`);
    process.exitCode = 1;
});
