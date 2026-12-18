// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

// R3.1 compact reminder-mode selector. The lens follows the pointer with a compositor-only
// translate3d, snaps on release and commits once through the existing native reminder-mode
// bridge. The outer frosted base expands/collapses from the existing Today entry's rect; the
// minimum sizes live in studyos-final.css.

const MODE_BAR_REDUCE = '(prefers-reduced-motion: reduce)';
const controllers = new Map();
let nextControllerId = 1;

export function reminderModeLensPosition(clientX, rect) {
    if (!rect || !(rect.width > 0)) return 0;
    return Math.max(0, Math.min(2, (clientX - rect.left) / rect.width * 3 - 0.5));
}

function motionPulse(reason, ms) {
    const activity = window.StudyOSMotion;
    if (activity && typeof activity.pulse === 'function') activity.pulse(reason, ms);
}

class ReminderModeBar {
    constructor(overlay, dotNetRef, initial) {
        this.overlay = overlay;
        this.dotNetRef = dotNetRef;
        this.pill = overlay.querySelector('[data-mode-pill]');
        this.base = overlay.querySelector('[data-mode-base]');
        this.lens = overlay.querySelector('[data-mode-lens]');
        this.items = overlay.querySelector('[data-mode-items]');
        this.buttons = Array.from(overlay.querySelectorAll('[data-reminder-mode]'));
        this.modes = this.buttons.map(b => b.getAttribute('data-reminder-mode') || '');
        this.trigger = document.querySelector('[data-sf="modeTrigger"]')
            || document.querySelector('[data-sf="island"]');
        this.reduced = !!(window.matchMedia && window.matchMedia(MODE_BAR_REDUCE).matches);
        this.loading = !!(initial && initial.loading);
        this.unavailable = !!(initial && initial.unavailable);
        // Loading is a JS-owned visual state on the overlay too: the component class attribute is
        // static so Blazor re-renders can never wipe the open/expanded classes.
        this.overlay.classList.toggle('is-loading', this.loading);
        this.phase = 'opening';
        this.closed = false;
        this.destroyed = false;
        this.down = null;
        this.dragX = 0;
        this.autoTimer = 0;
        this.closeTimer = 0;
        this.suppressClick = false;
        this.restoreFocus = false;
        this.historyOwned = false;
        this.openHref = window.location.href;

        const initialMode = initial && initial.mode;
        let selected = this.modes.indexOf(initialMode);
        if (selected < 0) selected = Math.max(0, this.buttons.findIndex(b => b.getAttribute('aria-checked') === 'true'));
        this.selectedIndex = selected;

        this.onClick = this.onClick.bind(this);
        this.onPointerDown = this.onPointerDown.bind(this);
        this.onPointerMove = this.onPointerMove.bind(this);
        this.onPointerUp = this.onPointerUp.bind(this);
        this.onPointerCancel = this.onPointerCancel.bind(this);
        this.onKeyDown = this.onKeyDown.bind(this);
        this.onPopState = this.onPopState.bind(this);
        this.bind();
        this.open();
    }

    bind() {
        this.overlay.addEventListener('click', this.onClick, true);
        this.items.addEventListener('pointerdown', this.onPointerDown, { passive: true });
        this.items.addEventListener('pointermove', this.onPointerMove);
        this.items.addEventListener('pointerup', this.onPointerUp);
        this.items.addEventListener('pointercancel', this.onPointerCancel);
        document.addEventListener('keydown', this.onKeyDown, true);
        window.addEventListener('popstate', this.onPopState);
    }

    anchorRect() {
        if (!this.trigger || !this.trigger.isConnected) return null;
        const r = this.trigger.getBoundingClientRect();
        return r.width > 0 && r.height > 0
            ? { left: r.left, top: r.top, width: r.width, height: r.height } : null;
    }

    pushHistory() {
        try {
            const existing = window.history.state;
            const next = existing && typeof existing === 'object' && !Array.isArray(existing)
                ? Object.assign({}, existing) : {};
            next.__studyosModeBar = (Number(next.__studyosModeBar) || 0) + 1;
            window.history.pushState(next, '', window.location.href);
            this.historyOwned = true;
        } catch (e) {
            this.historyOwned = false;
        }
    }

    releaseHistory() {
        if (!this.historyOwned) return;
        this.historyOwned = false;
        try {
            if (window.history.state && window.history.state.__studyosModeBar) {
                // Same URL: only removes the modal sentinel. Blazor sees the same location and
                // keeps the mounted page; this is what makes Android's Back close just the bar.
                window.history.back();
            }
        } catch (e) { /* history unavailable */ }
    }

    open() {
        const root = document.documentElement;
        root.classList.add('studyos-mode-open');
        this.pushHistory();
        const anchor = this.anchorRect();
        const width = this.pill.offsetWidth || Math.min(322, window.innerWidth * 0.94);
        const height = this.pill.offsetHeight || 60;
        let top = anchor
            ? anchor.top + anchor.height / 2 - height / 2
            : (window.innerHeight - height) / 2;
        top = Math.max(8, Math.min(window.innerHeight - height - 8, top));
        const left = Math.max(8, (window.innerWidth - width) / 2);
        this.pill.style.left = `${left}px`;
        this.pill.style.top = `${top}px`;
        this.overlay.style.setProperty('--sf-mode-top', `${top}px`);

        this.updateA11y(this.selectedIndex);
        this.lens.style.transform = `translate3d(${this.selectedIndex * 100}%,0,0)`;

        // Keep the actual destination box; the base starts as an exact copy of the existing
        // entry's rect and transitions its inset to the final pill. No page/flow layout moves.
        const pr = this.pill.getBoundingClientRect();
        if (anchor) {
            this.base.style.left = `${anchor.left - pr.left}px`;
            this.base.style.top = `${anchor.top - pr.top}px`;
            this.base.style.width = `${anchor.width}px`;
            this.base.style.height = `${anchor.height}px`;
            this.base.style.borderRadius = `${Math.min(26, anchor.height / 2)}px`;
        }
        this.overlay.classList.add('is-ready');
        if (this.reduced || !anchor) {
            this.base.style.left = '0px';
            this.base.style.top = '0px';
            this.base.style.width = '100%';
            this.base.style.height = '100%';
            this.base.style.borderRadius = '32px';
            this.overlay.classList.add('is-expanded');
            this.phase = 'open';
            this.focusSelected();
            return;
        }
        // Force the collapsed box to be the transition's start value, then expand on the next
        // frame so the browser can interpolate the small base layer (not the text/layout tree).
        void this.base.offsetWidth;
        window.requestAnimationFrame(() => {
            if (this.destroyed || this.closed || this.phase !== 'opening') return;
            this.base.style.left = '0px';
            this.base.style.top = '0px';
            this.base.style.width = '100%';
            this.base.style.height = '100%';
            this.base.style.borderRadius = '32px';
            this.overlay.classList.add('is-expanded');
            this.phase = 'open';
            this.focusSelected();
        });
    }

    updateA11y(index) {
        for (let i = 0; i < this.buttons.length; i++) {
            const selected = i === index;
            this.buttons[i].classList.toggle('is-selected', selected);
            this.buttons[i].setAttribute('aria-checked', selected ? 'true' : 'false');
            this.buttons[i].tabIndex = selected ? 0 : -1;
        }
    }

    focusSelected() {
        const target = this.buttons[this.selectedIndex];
        if (!target || target.disabled) return;
        try { target.focus({ preventScroll: true }); } catch (e) { /* ignore */ }
    }

    clearAutoClose() {
        if (this.autoTimer) {
            clearTimeout(this.autoTimer);
            this.autoTimer = 0;
        }
    }

    scheduleAutoClose(delayMs) {
        this.clearAutoClose();
        if (this.closed || this.destroyed || this.phase === 'closing') return;
        this.autoTimer = window.setTimeout(() => {
            this.autoTimer = 0;
            this.collapse('selection');
        }, delayMs);
    }

    canChoose() {
        return !this.closed && !this.destroyed && !this.loading && !this.unavailable
            && this.phase !== 'closing';
    }

    pickByIndex(index, notify = true) {
        if (!this.canChoose() || index < 0 || index >= this.buttons.length) return;
        const changed = index !== this.selectedIndex;
        this.selectedIndex = index;
        this.updateA11y(index);
        this.pill.classList.remove('is-dragging');
        this.lens.style.transform = `translate3d(${index * 100}%,0,0)`;
        motionPulse('panel', 380);
        if (notify) {
            if (changed) {
                try {
                    const pending = this.dotNetRef && this.dotNetRef.invokeMethodAsync
                        ? this.dotNetRef.invokeMethodAsync('OnModePickedAsync', this.modes[index]) : null;
                    if (pending && pending.catch) pending.catch(() => {});
                } catch (e) { /* component disposed */ }
            }
            this.scheduleAutoClose(410);
        }
    }

    onClick(event) {
        if (this.closed || this.phase === 'closing') return;
        // A click is always the terminal event of a tap (or a synthetic post-drag click). Clear a
        // stale press record here even if a host dropped the pointerup/pointercancel edge, so a
        // later native rejection can still roll the lens/gradient state back.
        if (this.down) {
            if (this.down.button) this.down.button.classList.remove('is-pressed');
            this.down = null;
        }
        const target = event.target;
        const button = target && target.closest ? target.closest('[data-reminder-mode]') : null;
        if (button) {
            event.preventDefault();
            event.stopPropagation();
            if (this.suppressClick) {
                this.suppressClick = false;
                return;
            }
            // stopPropagation above prevents the Blazor bubble @onclick from firing twice; the
            // explicit JSInvokable picks the same C# callback exactly once. The C#
            // OnModePickedAsync -> HandleModeSelectedAsync path also dedupes same-mode repeats
            // (for drag/keyboard hosts and synthetic clicks).
            if (!button.disabled) this.pickByIndex(this.buttons.indexOf(button));
            return;
        }
        if (this.suppressClick) {
            this.suppressClick = false;
            event.preventDefault();
            event.stopPropagation();
            return;
        }
        if (this.pill.contains(target)) {
            // A non-button hit inside the pill: never let the overlay's fallback click handler
            // (used by bUnit / no-JS hosts) dismiss the just-opened selector.
            event.stopPropagation();
            return;
        }
        event.preventDefault();
        event.stopPropagation();
        this.collapse('outside');
    }

    cancelDrag(restore) {
        if (this.down) {
            if (this.down.button) this.down.button.classList.remove('is-pressed');
            if (this.down.moved) {
                this.pill.classList.remove('is-dragging');
                this.suppressClick = true;
                window.setTimeout(() => { this.suppressClick = false; }, 260);
                if (restore !== false) {
                    this.updateA11y(this.selectedIndex);
                    this.lens.style.transform = `translate3d(${this.selectedIndex * 100}%,0,0)`;
                }
            }
        }
        this.down = null;
    }

    onPointerDown(event) {
        if (!this.canChoose()) return;
        if (event.button !== undefined && event.button !== 0) return;
        if (event.isPrimary === false) return;
        const target = event.target;
        const button = target && target.closest ? target.closest('[data-reminder-mode]') : null;
        if (!button || button.disabled) return;
        this.clearAutoClose();
        this.down = {
            id: event.pointerId, x: event.clientX, y: event.clientY,
            moved: false, button, rect: null, value: this.selectedIndex,
        };
        button.classList.add('is-pressed');
        motionPulse('panel', 300);
    }

    onPointerMove(event) {
        const d = this.down;
        if (!d || event.pointerId !== d.id) return;
        const dx = event.clientX - d.x;
        const dy = event.clientY - d.y;
        if (!d.moved) {
            if (Math.abs(dx) < 6 && Math.abs(dy) < 6) return;
            // A vertical gesture belongs to the page; the overlay is dismissed on a clean tap,
            // so this only ends the horizontal capture and restores the committed choice.
            if (Math.abs(dy) > Math.abs(dx)) { this.cancelDrag(true); return; }
            d.moved = true;
            d.rect = this.items.getBoundingClientRect();
            try { this.items.setPointerCapture(event.pointerId); } catch (e) { /* ignore */ }
            this.pill.classList.add('is-dragging');
        }
        d.value = reminderModeLensPosition(event.clientX, d.rect);
        this.lens.style.transform = `translate3d(${d.value * 100}%,0,0)`;
        this.updateA11y(Math.round(d.value));
    }

    onPointerUp(event) {
        const d = this.down;
        if (!d || event.pointerId !== d.id) return;
        if (!d.moved) {
            if (d.button) d.button.classList.remove('is-pressed');
            this.down = null;
            return; // normal click goes through onClick
        }
        this.down = null;
        if (d.button) d.button.classList.remove('is-pressed');
        this.pill.classList.remove('is-dragging');
        this.suppressClick = true;
        window.setTimeout(() => { this.suppressClick = false; }, 260);
        if (event.cancelable) event.preventDefault();
        try { this.items.releasePointerCapture(event.pointerId); } catch (e) { /* ignore */ }
        this.pickByIndex(Math.round(d.value));
    }

    onPointerCancel(event) {
        if (!this.down || (event && event.pointerId !== this.down.id)) return;
        this.cancelDrag(true);
    }

    onKeyDown(event) {
        if (this.closed || this.destroyed || this.phase === 'closing') return;
        if (event.key === 'Escape') {
            event.preventDefault();
            event.stopPropagation();
            this.collapse('escape');
            return;
        }
        if (event.key === 'Tab') {
            const list = this.buttons.filter(b => !b.disabled);
            if (!list.length) { event.preventDefault(); return; }
            const first = list[0], last = list[list.length - 1];
            const active = document.activeElement;
            if (event.shiftKey && (active === first || !list.includes(active))) {
                event.preventDefault(); last.focus({ preventScroll: true });
            } else if (!event.shiftKey && active === last) {
                event.preventDefault(); first.focus({ preventScroll: true });
            }
            return;
        }
        const keys = ['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'Home', 'End'];
        if (!keys.includes(event.key)) return;
        event.preventDefault();
        event.stopPropagation();
        if (!this.canChoose()) return;
        let next = this.selectedIndex;
        if (event.key === 'ArrowRight' || event.key === 'ArrowDown') next = (next + 1) % this.buttons.length;
        else if (event.key === 'ArrowLeft' || event.key === 'ArrowUp') next = (next + this.buttons.length - 1) % this.buttons.length;
        else if (event.key === 'Home') next = 0;
        else next = this.buttons.length - 1;
        this.pickByIndex(next);
        const target = this.buttons[next];
        if (target) { try { target.focus({ preventScroll: true }); } catch (e) { /* ignore */ } }
    }

    onPopState() {
        if (this.closed || this.destroyed || this.phase === 'closing') return;
        this.historyOwned = false;
        this.collapse('back');
    }

    collapse(reason) {
        if (this.closed || this.destroyed || this.phase === 'closing') return;
        this.clearAutoClose();
        this.cancelDrag(true);
        this.phase = 'closing';
        this.suppressClick = false;
        this.releaseHistory();
        this.overlay.classList.add('is-closing');
        motionPulse('panel', 380);
        const anchor = this.anchorRect();
        if (this.reduced || !anchor) {
            this.finishClose();
            return;
        }
        const pr = this.pill.getBoundingClientRect();
        this.base.style.left = `${anchor.left - pr.left}px`;
        this.base.style.top = `${anchor.top - pr.top}px`;
        this.base.style.width = `${anchor.width}px`;
        this.base.style.height = `${anchor.height}px`;
        this.base.style.borderRadius = `${Math.min(26, anchor.height / 2)}px`;
        this.closeTimer = window.setTimeout(() => {
            this.closeTimer = 0;
            this.finishClose();
        }, 350);
    }

    finishClose() {
        if (this.closed) return;
        this.closed = true;
        this.phase = 'closed';
        this.restoreFocus = true;
        try {
            const pending = this.dotNetRef && this.dotNetRef.invokeMethodAsync
                ? this.dotNetRef.invokeMethodAsync('OnModeBarDismissedAsync') : null;
            if (pending && pending.catch) pending.catch(() => {});
        } catch (e) { /* component disposed */ }
    }

    setState(next) {
        if (!next || this.destroyed) return;
        this.loading = !!next.loading;
        this.unavailable = !!next.unavailable;
        this.overlay.classList.toggle('is-loading', this.loading);
        // A native rejection rolls the lens back and must leave the inline error visible; the
        // normal 410 ms auto-collapse must not hide that required feedback.
        if (next.messageIsError) this.clearAutoClose();
        const index = this.modes.indexOf(next.mode);
        if (index >= 0 && index !== this.selectedIndex
            && !this.down && this.phase !== 'closing' && !this.closed) {
            this.selectedIndex = index;
            this.updateA11y(index);
            this.lens.style.transform = `translate3d(${index * 100}%,0,0)`;
        }
    }

    dispose() {
        if (this.destroyed) return;
        this.destroyed = true;
        const wasClosedByUser = this.closed;
        this.closed = true;
        if (this.autoTimer) { clearTimeout(this.autoTimer); this.autoTimer = 0; }
        if (this.closeTimer) { clearTimeout(this.closeTimer); this.closeTimer = 0; }
        this.overlay.removeEventListener('click', this.onClick, true);
        this.items.removeEventListener('pointerdown', this.onPointerDown);
        this.items.removeEventListener('pointermove', this.onPointerMove);
        this.items.removeEventListener('pointerup', this.onPointerUp);
        this.items.removeEventListener('pointercancel', this.onPointerCancel);
        document.removeEventListener('keydown', this.onKeyDown, true);
        window.removeEventListener('popstate', this.onPopState);
        document.documentElement.classList.remove('studyos-mode-open');
        if (this.historyOwned) {
            this.historyOwned = false;
            try {
                if (window.location.href === this.openHref
                    && window.history.state && window.history.state.__studyosModeBar) {
                    window.history.back();
                }
            } catch (e) { /* ignore */ }
        }
        if (wasClosedByUser && this.restoreFocus && this.trigger && this.trigger.isConnected) {
            try { this.trigger.focus({ preventScroll: true }); } catch (e) { /* ignore */ }
        }
    }
}

export function createReminderModeBar(overlay, dotNetRef, initial) {
    const id = nextControllerId++;
    controllers.set(id, new ReminderModeBar(overlay, dotNetRef, initial || {}));
    return id;
}

export function updateReminderModeBar(id, state) {
    const controller = controllers.get(id);
    if (controller) controller.setState(state);
}

export function disposeReminderModeBar(id) {
    const controller = controllers.get(id);
    if (!controller) return;
    controller.dispose();
    controllers.delete(id);
}
