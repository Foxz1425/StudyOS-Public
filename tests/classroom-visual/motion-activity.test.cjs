// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Interaction refresh arbitration: independent reasons share ONE aggregate per-window request.
const test = require('node:test');
const assert = require('node:assert/strict');
const { createMotionActivity } = require('../../src/StudyLife.Client/wwwroot/js/motion-activity.js');

function harness() {
    let now = 0;
    let id = 0;
    const timers = new Map();
    const posted = [];
    const bridge = { postMessage(text) { posted.push(JSON.parse(text)); } };
    const activity = createMotionActivity({
        bridge,
        now: () => now,
        setTimeout: (fn, ms) => { id++; timers.set(id, { fn, at: now + ms }); return id; },
        clearTimeout: (key) => { timers.delete(key); },
    });
    const advance = (ms) => {
        now += ms;
        for (const [key, timer] of [...timers]) {
            if (timer.at <= now) {
                timers.delete(key);
                timer.fn();
            }
        }
    };
    return { activity, posted, advance };
}

test('independent reasons emit only aggregate transitions and release at the terminal state', () => {
    const { activity, posted } = harness();
    activity.hold('pointer');
    activity.pulse('transition', 300);
    activity.hold('panel');
    assert.equal(posted.length, 1);
    assert.deepEqual(posted[0], { v: 1, type: 'motion-state', active: true, reason: 'classroom' });
    activity.release('pointer');
    assert.equal(posted.length, 1);
    activity.release('panel');
    assert.equal(posted.length, 1); // transition still active
    assert.equal(activity.state().active, true);
});

test('pulses coalesce per reason and expire to a single inactive message', () => {
    const { activity, posted, advance } = harness();
    activity.pulse('scroll', 160);
    advance(100);
    activity.pulse('scroll', 160); // inertia scroll events extend the same reason
    advance(150);
    assert.equal(posted.length, 1);
    advance(20);
    assert.equal(posted.length, 2);
    assert.equal(posted[1].active, false);
    assert.equal(activity.state().active, false);
});

test('hidden clears every reason immediately; resume/reassert never keeps a hidden request', () => {
    const { activity, posted } = harness();
    activity.hold('classroom');
    activity.hold('scroll');
    assert.equal(posted.length, 1);
    activity.setVisible(false);
    assert.equal(posted.length, 2);
    assert.equal(posted[1].active, false);
    assert.equal(activity.state().reasons.length, 0);
    activity.setVisible(true);
    assert.equal(posted.length, 2); // nothing survives the background
    activity.setVisible(false);
    activity.reassert();
    assert.equal(posted.at(-1).active, false);
});

test('missing native bridge is contained and does not change the pure reason state', () => {
    const activity = createMotionActivity({ bridge: null });
    assert.doesNotThrow(() => {
        activity.hold('pointer');
        activity.pulse('scroll', 10);
        activity.clearAll();
    });
    assert.equal(activity.state().active, false);
});
