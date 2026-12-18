// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

import test from 'node:test';
import assert from 'node:assert/strict';
import {
    TAU, SUBJECTS, clamp, mix, ease, subjectIndex, shape, scaled, lesson, circle, cue,
    marker, timeCenter, pad, mmss, countdownCells, CONTOURS, lessonRowsInto, lessonInto,
} from '../../src/StudyLife.Client/wwwroot/js/classroom/geometry.js';
import { geometryForTest } from '../../src/StudyLife.Client/wwwroot/js/classroom/classroom-visual.js';

test('geometry primitives match the finalized handoff formulas', () => {
    assert.equal(clamp(-1), 0);
    assert.equal(clamp(2, 0, 1), 1);
    assert.equal(mix(2, 4, 0.25), 2.5);
    assert.equal(ease(0.5), 0.5);
    assert.equal(pad(3), '03');
    assert.equal(mmss(30 * 60), '30:00');
    assert.equal(mmss(0), '00:00');
    assert.equal(marker(2), 1);
    assert.equal(timeCenter(0), 135);
    assert.equal(timeCenter(0.4), 156);
    assert.equal(timeCenter(0.9), 255);
    assert.equal(TAU, Math.PI * 2);
});

test('countdown keeps the 5-glyph MM:SS layout and widens only above 99 minutes', () => {
    assert.deepEqual(countdownCells(305), { layout: 'ms', text: '05:05', seconds: 305 });
    assert.deepEqual(countdownCells(3599), { layout: 'ms', text: '59:59', seconds: 3599 });
    assert.deepEqual(countdownCells(3600), { layout: 'hms', text: '01:00:00', seconds: 3600 });
    assert.deepEqual(countdownCells(7199), { layout: 'hms', text: '01:59:59', seconds: 7199 });
});

test('all six subjects have distinct, bounded, finite lesson strings', () => {
    const signatures = [];
    for (let subject = 0; subject < 6; subject++) {
        const points = [];
        for (let n = 0; n <= 32; n++) {
            const [x, y] = lesson(subject, n / 32, 0, 0.374);
            assert.ok(Number.isFinite(x) && Number.isFinite(y));
            assert.ok(x >= 0 && x <= 390);
            assert.ok(y > 100 && y < 600);
            points.push(y.toFixed(2));
        }
        signatures.push(points.join(','));
        // Each subject is periodic in phase (phase = one cycle).
        const before = lesson(subject, 0.37, 0.43, 0.374);
        const after = lesson(subject, 0.37, 0.43, 1.374);
        assert.ok(Math.abs(before[0] - after[0]) < 1e-9);
        assert.ok(Math.abs(before[1] - after[1]) < 1e-8);
        assert.ok(Number.isFinite(scaled(subject, 0.2, 0.5, 0.374)));
    }
    assert.equal(new Set(signatures).size, 6);
});

test('subject labels map to the six finalized families', () => {
    assert.deepEqual(SUBJECTS, ['语文', '数学', '英语', '物理', '化学', '生物']);
    for (let i = 0; i < SUBJECTS.length; i++) assert.equal(subjectIndex(SUBJECTS[i]), i);
    assert.equal(subjectIndex('英语（外语）'), 2);
    assert.equal(subjectIndex(''), 1);
});

test('circle and cue stay on the 390 grid and differ between open, closed and cross shapes', () => {
    const c0 = circle(0, 0);
    const c1 = circle(1, 0);
    assert.ok(Math.abs(c0[0] - c1[0]) < 1e-9);
    assert.ok(Math.abs(c0[1] - c1[1]) < 1e-9);
    const open = cue(false, 0.35, 0.3);
    const cross = cue(true, 0.35, 0.3);
    assert.ok(Math.hypot(open[0] - cross[0], open[1] - cross[1]) > 50);
    for (const point of [circle(0.23, 0.7), open, cross]) {
        assert.ok(point.every(Number.isFinite));
    }
});

test('icon contours have one path per morph correspondence', () => {
    assert.equal(CONTOURS.length, 3);
    assert.equal(CONTOURS[0].length, 7);
    assert.equal(CONTOURS[1].length, 7);
    assert.equal(CONTOURS[2].length, 7);
    for (const icon of CONTOURS) {
        for (const path of icon) {
            assert.match(path, /^M/);
            assert.ok(path.length > 5);
        }
    }
    assert.deepEqual(geometryForTest({ type: 'circle' }, 0.5, 0.25), circle(0.5, 0.25));
    assert.deepEqual(geometryForTest({ type: 'lesson', subject: 4 }, 0.2, 0.4, 0.3), lesson(4, 0.2, 0.4, 0.3));
    assert.deepEqual(geometryForTest({ type: 'cue', on: true }, 0.2, 0.4), cue(true, 0.2, 0.4));
});

test('batched lesson sampler stays visually identical to the approved geometry for all six subjects', () => {
    const steps = 320;
    const out = new Float64Array(8 * (steps + 1) * 2);
    let worst = 0;
    for (let subject = 0; subject < 6; subject++) {
        for (const phase of [0, 0.093, 0.374, 0.61, 1.2, 3.7]) {
            lessonRowsInto(out, subject, steps, phase, 8);
            for (let n = 0; n <= steps; n += 17) {
                for (let j = 0; j < 8; j++) {
                    const expected = lessonInto([0, 0], subject, n / steps, j / 7, phase);
                    const index = (j * (steps + 1) + n) * 2;
                    worst = Math.max(worst,
                        Math.abs(out[index] - expected[0]),
                        Math.abs(out[index + 1] - expected[1]));
                }
            }
        }
    }
    // Only floating-point association order differs (power -> three square roots).
    assert.ok(worst < 1e-9, `max absolute error ${worst}`);
});
