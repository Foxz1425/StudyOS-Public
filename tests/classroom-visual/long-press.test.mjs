// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

import test from 'node:test';
import assert from 'node:assert/strict';
import { createLongPressDetector } from '../../src/StudyLife.Client/wwwroot/js/classroom/long-press.js';

function clockHarness() {
    let now = 0;
    let nextId = 1;
    const timers = new Map();
    return {
        setTimeout(fn, ms) {
            const id = nextId++;
            timers.set(id, { at: now + ms, fn });
            return id;
        },
        clearTimeout(id) { timers.delete(id); },
        advance(ms) {
            now += ms;
            for (const [id, timer] of [...timers].sort((a, b) => a[1].at - b[1].at)) {
                if (timer.at <= now) {
                    timers.delete(id);
                    timer.fn();
                }
            }
        },
        pendingCount() { return timers.size; },
    };
}

test('long press triggers exactly once after the threshold and suppresses one click', () => {
    const clock = clockHarness();
    let calls = 0;
    const detector = createLongPressDetector({
        delayMs: 480, setTimeout: clock.setTimeout, clearTimeout: clock.clearTimeout,
        onLongPress: () => { calls++; },
    });
    detector.down(1, 100, 20);
    clock.advance(479);
    assert.equal(calls, 0);
    assert.equal(detector.isPending(), true);
    clock.advance(1);
    assert.equal(calls, 1);
    assert.equal(detector.isPending(), false);
    assert.equal(detector.consumeClickSuppression(), true);
    assert.equal(detector.consumeClickSuppression(), false);
    detector.up(1);
    clock.advance(2000);
    assert.equal(calls, 1);
});

test('short tap and cancelled pointer never trigger or suppress the normal click', () => {
    const clock = clockHarness();
    let calls = 0;
    const detector = createLongPressDetector({
        delayMs: 480, setTimeout: clock.setTimeout, clearTimeout: clock.clearTimeout,
        onLongPress: () => { calls++; },
    });
    detector.down(7, 40, 40);
    clock.advance(120);
    detector.up(7);
    clock.advance(1000);
    assert.equal(calls, 0);
    assert.equal(detector.consumeClickSuppression(), false);

    detector.down(8, 40, 40);
    clock.advance(300);
    detector.cancel();
    clock.advance(1000);
    assert.equal(calls, 0);
    assert.equal(detector.consumeClickSuppression(), false);
});

test('moving beyond the tolerance cancels the pending long press', () => {
    const clock = clockHarness();
    let calls = 0;
    const detector = createLongPressDetector({
        delayMs: 480, moveTolerance: 9,
        setTimeout: clock.setTimeout, clearTimeout: clock.clearTimeout,
        onLongPress: () => { calls++; },
    });
    detector.down(2, 100, 100);
    detector.move(2, 107, 105); // distance 8.6 <= 9, still pending
    assert.equal(detector.isPending(), true);
    detector.move(2, 110, 100); // distance 10 > 9, cancel
    assert.equal(detector.isPending(), false);
    clock.advance(1000);
    assert.equal(calls, 0);
    assert.equal(detector.consumeClickSuppression(), false);
});

test('another pointer id cannot release the active pointer', () => {
    const clock = clockHarness();
    let calls = 0;
    const detector = createLongPressDetector({
        delayMs: 480, setTimeout: clock.setTimeout, clearTimeout: clock.clearTimeout,
        onLongPress: () => { calls++; },
    });
    detector.down(3, 0, 0);
    detector.move(99, 80, 80);
    detector.up(99);
    assert.equal(detector.isPending(), true);
    clock.advance(480);
    assert.equal(calls, 1);
    detector.up(3);
    assert.equal(detector.consumeClickSuppression(), true);
});

test('a new press clears stale suppression and dispose cancels pending work', () => {
    const clock = clockHarness();
    let calls = 0;
    const detector = createLongPressDetector({
        delayMs: 480, setTimeout: clock.setTimeout, clearTimeout: clock.clearTimeout,
        onLongPress: () => { calls++; },
    });
    detector.down(1, 0, 0);
    clock.advance(480);
    assert.equal(detector.consumeClickSuppression(), true);
    detector.down(2, 0, 0);
    clock.advance(480);
    assert.equal(detector.consumeClickSuppression(), true);
    assert.equal(calls, 2);
    detector.down(3, 0, 0);
    detector.dispose();
    assert.equal(clock.pendingCount(), 0);
    assert.equal(detector.isPending(), false);
    clock.advance(1000);
    assert.equal(calls, 2);
    assert.equal(detector.consumeClickSuppression(), false);
});

test('suppression expires shortly after pointerup so a later normal tap is never swallowed', () => {
    const clock = clockHarness();
    const detector = createLongPressDetector({
        delayMs: 480, setTimeout: clock.setTimeout, clearTimeout: clock.clearTimeout,
    });
    detector.down(1, 10, 10);
    clock.advance(480);
    // The platform that produced the long press may not synthesize a click at all.
    detector.up(1);
    clock.advance(119);
    assert.equal(detector.consumeClickSuppression(), false,
        'the guard must not survive until an unrelated later tap');

    // When the browser does synthesize a click right after pointerup, it is still consumed.
    detector.down(2, 10, 10);
    clock.advance(480);
    detector.up(2);
    assert.equal(detector.consumeClickSuppression(), true);
});
