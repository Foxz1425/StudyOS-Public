// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Small, testable long-press detector used by the classroom island. It does not change click or
// expand behavior: a short press is never consumed, while a completed long press marks the
// following click so the controller can suppress only that one click.

export function createLongPressDetector(options = {}) {
    const delayMs = options.delayMs ?? 480;
    const moveTolerance = options.moveTolerance ?? 9;
    const setTimer = options.setTimeout ?? ((fn, ms) => setTimeout(fn, ms));
    const clearTimer = options.clearTimeout ?? ((id) => clearTimeout(id));
    const onLongPress = options.onLongPress ?? (() => {});

    let pending = null;
    let suppressClick = false;
    let suppressionTimer = null;
    let disposed = false;

    function clearSuppressionTimer() {
        if (suppressionTimer !== null) {
            clearTimer(suppressionTimer);
            suppressionTimer = null;
        }
    }

    function cancel() {
        if (!pending) return;
        clearTimer(pending.timer);
        pending = null;
    }

    function trigger(entry) {
        if (pending !== entry) return;
        pending = null;
        if (disposed) return;
        suppressClick = true;
        onLongPress(entry);
    }

    return {
        down(pointerId, x, y) {
            if (disposed) return;
            clearSuppressionTimer();
            cancel();
            suppressClick = false;
            const entry = { pointerId, x, y, timer: 0 };
            entry.timer = setTimer(() => trigger(entry), delayMs);
            pending = entry;
        },
        move(pointerId, x, y) {
            if (!pending || pending.pointerId !== pointerId) return;
            const dx = x - pending.x;
            const dy = y - pending.y;
            if ((dx * dx + dy * dy) > moveTolerance * moveTolerance) cancel();
        },
        up(pointerId) {
            if (pending && pending.pointerId === pointerId) {
                cancel();
                return;
            }
            // A real click is dispatched synchronously after pointerup. Keep the one-click guard
            // just long enough for that click, then clear it so platforms that do not synthesize
            // a click after a long press can never swallow a later normal tap on the island.
            if (suppressClick) {
                clearSuppressionTimer();
                suppressionTimer = setTimer(() => {
                    suppressionTimer = null;
                    suppressClick = false;
                }, 80);
            }
        },
        cancel,
        consumeClickSuppression() {
            clearSuppressionTimer();
            const value = suppressClick;
            suppressClick = false;
            return value;
        },
        isPending() {
            return pending !== null;
        },
        dispose() {
            disposed = true;
            clearSuppressionTimer();
            cancel();
            suppressClick = false;
        },
    };
}
