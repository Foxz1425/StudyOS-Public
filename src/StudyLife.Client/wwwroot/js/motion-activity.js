// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Interaction refresh arbitration for the native shell. Native only needs to know whether any
// visible interaction currently has a reason to keep the window's adaptive refresh request. This
// module owns those independent reasons (classroom motion, touch, scroll momentum, route
// transition, sheet/detail panel) and posts ONE aggregate state transition, never a message per
// MOVE event. The wire message intentionally stays compatible with older shells that only accept
// the whitelisted `classroom` reason.
(function (root, factory) {
    if (typeof module === 'object' && module.exports) {
        module.exports = factory();
    } else {
        root.StudyOSMotion = factory().install(root, root.document);
    }
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
    'use strict';

    function createMotionActivity(options) {
        options = options || {};
        var bridge = options.bridge;
        if (bridge === undefined) {
            bridge = function () {
                return typeof window !== 'undefined' && window
                    ? window.StudyOSReminderBridge : null;
            };
        }
        var now = options.now || function () { return Date.now(); };
        var setTimer = options.setTimeout || setTimeout;
        var clearTimer = options.clearTimeout || clearTimeout;
        var doc = options.document || null;
        var visible = options.visible === undefined
            ? !(doc && doc.visibilityState === 'hidden')
            : !!options.visible;
        var held = Object.create(null);
        var timers = Object.create(null);
        var sentActive = null;

        function active() {
            if (!visible) return false;
            for (var key in held) {
                if (Object.prototype.hasOwnProperty.call(held, key)) return true;
            }
            return false;
        }

        function post(activeNow) {
            var target = typeof bridge === 'function' ? bridge() : bridge;
            if (!target || typeof target.postMessage !== 'function') return;
            try {
                target.postMessage(JSON.stringify({
                    v: 1,
                    type: 'motion-state',
                    active: !!activeNow,
                    reason: 'classroom'
                }));
            } catch (e) {
                // The native host may be absent, older, or tearing down.
            }
        }

        function emit(force) {
            var next = active();
            if (!force && next === sentActive) return;
            sentActive = next;
            post(next);
        }

        function cancel(reason) {
            var timer = timers[reason];
            if (timer !== undefined) {
                try { clearTimer(timer); } catch (e) { /* ignore */ }
                delete timers[reason];
            }
        }

        function release(reason) {
            if (!Object.prototype.hasOwnProperty.call(held, reason)) return;
            cancel(reason);
            delete held[reason];
            emit();
        }

        function hold(reason) {
            if (!reason) return;
            cancel(reason);
            var was = Object.prototype.hasOwnProperty.call(held, reason);
            held[reason] = true;
            if (!was) emit();
        }

        function pulse(reason, durationMs) {
            if (!reason) return;
            var ms = Math.max(1, Number(durationMs) || 1);
            cancel(reason);
            var was = Object.prototype.hasOwnProperty.call(held, reason);
            held[reason] = true;
            if (!was) emit();
            timers[reason] = setTimer(function () {
                delete timers[reason];
                delete held[reason];
                emit();
            }, ms);
        }

        function setReason(reason, activeNow) {
            if (activeNow) hold(reason);
            else release(reason);
        }

        function clearAll() {
            for (var reason in timers) {
                if (Object.prototype.hasOwnProperty.call(timers, reason)) cancel(reason);
            }
            for (var key in held) {
                if (Object.prototype.hasOwnProperty.call(held, key)) delete held[key];
            }
            emit();
        }

        function setVisible(next) {
            next = !!next;
            if (next === visible) return;
            visible = next;
            if (!visible) {
                clearAll();
            } else {
                // Native released its per-window request while paused. Force a fresh answer
                // for whatever reasons survived (normally none: hidden cleared them above).
                sentActive = null;
                if (active()) emit(true);
                else sentActive = false;
            }
        }

        function reassert() {
            sentActive = null;
            emit();
        }

        function state() {
            var keys = [];
            for (var key in held) {
                if (Object.prototype.hasOwnProperty.call(held, key)) keys.push(key);
            }
            return { visible: visible, active: keys.length > 0, reasons: keys, sent: sentActive };
        }

        return {
            hold: hold,
            release: release,
            pulse: pulse,
            setReason: setReason,
            clearAll: clearAll,
            setVisible: setVisible,
            reassert: reassert,
            state: state,
            now: now
        };
    }

    function install(target, doc) {
        if (!target || !doc) return createMotionActivity();
        if (target.StudyOSMotion && typeof target.StudyOSMotion.hold === 'function') {
            return target.StudyOSMotion;
        }
        var activity = createMotionActivity({ document: doc });
        activity.createMotionActivity = createMotionActivity;
        var onPointerDown = function (event) {
            if (event && event.isPrimary === false) return;
            activity.hold('pointer');
        };
        var onPointerEnd = function () { activity.release('pointer'); };
        var onScroll = function () { activity.pulse('scroll', 160); };
        var onWheel = function () { activity.pulse('scroll', 180); };
        var onVisibility = function () {
            var next = doc.visibilityState !== 'hidden';
            activity.setVisible(next);
            if (next) activity.reassert();
        };
        var onPageShow = function () {
            activity.setVisible(doc.visibilityState !== 'hidden');
            activity.reassert();
        };
        doc.addEventListener('pointerdown', onPointerDown, { capture: true, passive: true });
        target.addEventListener('pointerup', onPointerEnd, { capture: true, passive: true });
        target.addEventListener('pointercancel', onPointerEnd, { capture: true, passive: true });
        target.addEventListener('blur', onPointerEnd);
        doc.addEventListener('scroll', onScroll, { capture: true, passive: true });
        target.addEventListener('wheel', onWheel, { passive: true });
        doc.addEventListener('visibilitychange', onVisibility);
        target.addEventListener('pageshow', onPageShow);
        activity.dispose = function () {
            activity.clearAll();
            doc.removeEventListener('pointerdown', onPointerDown, true);
            target.removeEventListener('pointerup', onPointerEnd, true);
            target.removeEventListener('pointercancel', onPointerEnd, true);
            target.removeEventListener('blur', onPointerEnd);
            doc.removeEventListener('scroll', onScroll, true);
            target.removeEventListener('wheel', onWheel);
            doc.removeEventListener('visibilitychange', onVisibility);
            target.removeEventListener('pageshow', onPageShow);
        };
        return activity;
    }

    return { createMotionActivity: createMotionActivity, install: install };
});
