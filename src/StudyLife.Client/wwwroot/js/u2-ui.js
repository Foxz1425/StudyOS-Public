/*
  SPDX-FileCopyrightText: 2026 StudyOS contributors
  SPDX-License-Identifier: AGPL-3.0-only

  U2 mobile chrome helpers: detail FLIP/gestures/focus trap, scroll preservation,
  the persistent-island route transition hooks and the more-sheet focus handling.
  No timer, bell or data write lives here - the shell's ClassroomClockStore owns the one clock.
*/
(function () {
    'use strict';

    var root = document.documentElement;
    var reduced = function () {
        return !!(window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches);
    };
    var invoke = function (target, method) {
        if (!target) return;
        try {
            var p = target.invokeMethodAsync(method);
            if (p && p.catch) p.catch(function () { });
        } catch (e) { /* component disposed during navigation */ }
    };
    var pulseMotion = function (reason, ms) {
        var activity = window.StudyOSMotion;
        if (activity && typeof activity.pulse === 'function') activity.pulse(reason, ms);
    };
    var motionReason = function (reason, active) {
        var activity = window.StudyOSMotion;
        if (activity && typeof activity.setReason === 'function') activity.setReason(reason, active);
    };

    /* ---- scroll helpers (the app scrolls inside .main-content) ---- */
    function getScroll() {
        var main = document.querySelector('.main-content');
        return { main: main ? main.scrollTop : 0, win: window.scrollY || 0 };
    }
    window.u2GetScroll = function () { return getScroll(); };
    window.u2SetScroll = function (state) {
        if (!state) return;
        var main = document.querySelector('.main-content');
        if (main) main.scrollTop = state.main || 0;
        window.scrollTo(0, state.win || 0);
    };

    /* ---- more sheet ---- */
    var chromeDotNet = null;
    var moreOpen = false;
    var lastMoreFocus = null;
    window.u2InitChrome = function (dotNet) {
        chromeDotNet = dotNet;
        if (window.__u2ChromeKeys) return;
        window.__u2ChromeKeys = true;
        document.addEventListener('keydown', function (e) {
            if (!moreOpen) return;
            if (e.key === 'Escape') {
                e.preventDefault();
                invoke(chromeDotNet, 'OnMoreEscape');
                return;
            }
            if (e.key !== 'Tab') return;
            var sheet = document.querySelector('.u2-more-sheet.is-open');
            if (!sheet) return;
            var items = Array.prototype.filter.call(
                sheet.querySelectorAll('a[href],button:not([disabled])'),
                function (el) { return el.offsetParent !== null; });
            if (!items.length) return;
            var first = items[0], last = items[items.length - 1];
            if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last.focus(); }
            else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
        });
    };
    window.u2SetMoreOpen = function (open) {
        moreOpen = !!open;
        pulseMotion('panel', 460);
        root.classList.toggle('u2-more-open', moreOpen);
        if (moreOpen) {
            lastMoreFocus = document.activeElement;
            window.setTimeout(function () {
                var target = document.querySelector('.u2-more-close');
                if (target) target.focus({ preventScroll: true });
            }, 60);
        } else if (lastMoreFocus && lastMoreFocus.isConnected) {
            try { lastMoreFocus.focus({ preventScroll: true }); } catch (e) { }
            lastMoreFocus = null;
        }
    };
    window.u2CurrentTheme = function () {
        var explicit = root.getAttribute('data-theme');
        if (explicit === 'light' || explicit === 'dark') return explicit;
        return (window.matchMedia && window.matchMedia('(prefers-color-scheme: light)').matches) ? 'light' : 'dark';
    };

    /* ---- shared island route + visibility hooks ---- */
    window.u2SetIslandOpen = function (open) {
        root.classList.toggle('u2-island-open', !!open);
    };
    var visibilityHost = null;
    var visibilityBound = false;
    window.u2RegisterVisibilityRefresh = function (dotNet) {
        visibilityHost = dotNet;
        if (visibilityBound) return;
        visibilityBound = true;
        var notify = function () {
            if (!document.hidden) invoke(visibilityHost, 'OnAppVisible');
        };
        document.addEventListener('visibilitychange', notify);
        window.addEventListener('pageshow', notify);
        window.addEventListener('focus', notify);
    };

    /* ---- today ↔ timetable continuous transition hooks ---- */
    var homeCountdown = null;
    window.u2CaptureHomeCountdown = function () {
        homeCountdown = null;
        var el = document.querySelector('[data-u2-home-countdown]');
        if (!el) return false;
        var r = el.getBoundingClientRect();
        if (!r.width || !r.height) return false;
        var cs = window.getComputedStyle(el);
        homeCountdown = {
            rect: { left: r.left, top: r.top, width: r.width, height: r.height },
            text: (el.textContent || '').trim(),
            color: cs.color,
            fontFamily: cs.fontFamily,
            fontSize: cs.fontSize,
            fontWeight: cs.fontWeight,
            letterSpacing: cs.letterSpacing
        };
        return true;
    };
    function spawnMorph(fromRect, toRect, styleText, toColor) {
        if (reduced()) return;
        var ghost = document.createElement('span');
        ghost.className = 'u2-morph-dot';
        ghost.textContent = styleText.text;
        ghost.setAttribute('aria-hidden', 'true');
        ghost.style.left = fromRect.left + 'px';
        ghost.style.top = fromRect.top + 'px';
        ghost.style.width = fromRect.width + 'px';
        ghost.style.height = fromRect.height + 'px';
        ghost.style.color = styleText.color;
        ghost.style.fontFamily = styleText.fontFamily;
        ghost.style.fontWeight = styleText.fontWeight;
        ghost.style.letterSpacing = styleText.letterSpacing;
        // Keep the text legible while it shrinks: clamp to a size that still has room.
        var fromSize = parseFloat(styleText.fontSize) || 88;
        ghost.style.fontSize = Math.min(fromSize, fromRect.height * 0.72) + 'px';
        ghost.style.transformOrigin = 'center center';
        document.body.appendChild(ghost);
        var dx = (toRect.left + toRect.width / 2) - (fromRect.left + fromRect.width / 2);
        var dy = (toRect.top + toRect.height / 2) - (fromRect.top + fromRect.height / 2);
        var scale = Math.max(0.18, Math.min(toRect.height / fromRect.height, toRect.width / fromRect.width));
        var anim = ghost.animate([
            { transform: 'translate(0,0) scale(1)', opacity: 1, color: styleText.color },
            { transform: 'translate(' + dx * .68 + 'px,' + dy * .68 + 'px) scale(' + (1 - (1 - scale) * .55) + ')', opacity: .88, offset: .58 },
            { transform: 'translate(' + dx + 'px,' + dy + 'px) scale(' + scale + ')', opacity: .15, color: toColor || styleText.color }
        ], { duration: 620, easing: 'cubic-bezier(.22,.8,.23,1)' });
        var done = function () { if (ghost.parentNode) ghost.parentNode.removeChild(ghost); };
        anim.finished.then(done, done);
    }
    window.u2RunRouteTransition = function (fromTab, toTab) {
        pulseMotion('transition', 760);
        window.requestAnimationFrame(function () {
            window.requestAnimationFrame(function () {
                pulseMotion('transition', 760);
                root.dataset.u2Route = String(fromTab) + '-' + String(toTab);
                window.setTimeout(function () {
                    if (root.dataset.u2Route === String(fromTab) + '-' + String(toTab)) delete root.dataset.u2Route;
                }, 700);
                var island = document.querySelector('.u2-island');
                if (island && homeCountdown) {
                    var ir = island.getBoundingClientRect();
                    if (fromTab === 0 && toTab === 1 && ir.width > 0) {
                        var cs = window.getComputedStyle(island);
                        spawnMorph(homeCountdown.rect, ir, homeCountdown,
                            cs.getPropertyValue('--sf-island-icon') || '#e6c49d');
                    } else if (fromTab === 1 && toTab === 0) {
                        var target = document.querySelector('[data-u2-home-countdown]');
                        if (target) {
                            var tr = target.getBoundingClientRect();
                            var tcs = window.getComputedStyle(target);
                            if (tr.width > 0) {
                                spawnMorph(ir, tr, {
                                    text: (target.textContent || '').trim(),
                                    color: tcs.color,
                                    fontFamily: tcs.fontFamily,
                                    fontSize: tcs.fontSize,
                                    fontWeight: tcs.fontWeight,
                                    letterSpacing: tcs.letterSpacing
                                }, '#292922');
                            }
                        }
                    }
                }
                homeCountdown = null;
            });
        });
    };

    /* ---- course detail: FLIP, gestures, focus trap ---- */
    var detailOrigin = null;
    var detail = null;
    window.u2CaptureDetailOrigin = function (lessonId) {
        detailOrigin = null;
        var el = document.querySelector('[data-u2-lesson="' + String(lessonId) + '"]');
        if (!el) return false;
        var r = el.getBoundingClientRect();
        if (!r.width || !r.height) return false;
        detailOrigin = { left: r.left, top: r.top, width: r.width, height: r.height };
        return true;
    };
    window.u2AnimateDetailIn = function () {
        var sheet = document.getElementById('u2-detail-sheet');
        pulseMotion('panel', 420);
        if (!sheet) return;
        if (reduced() || !detailOrigin || !sheet.animate) {
            sheet.style.transform = 'none';
            sheet.style.opacity = '1';
            return;
        }
        var r = sheet.getBoundingClientRect();
        if (!r.width || !r.height) return;
        var o = detailOrigin;
        var sx = Math.max(.15, Math.min(1, o.width / r.width));
        var sy = Math.max(.15, Math.min(1, o.height / r.height));
        var tx = o.left - r.left;
        var ty = o.top - r.top;
        var anim = sheet.animate([
            { transform: 'translate(' + tx + 'px,' + ty + 'px) scale(' + sx + ',' + sy + ')', opacity: .26 },
            { transform: 'translate(0,0) scale(1,1)', opacity: 1 }
        ], { duration: 380, easing: 'cubic-bezier(.22,.8,.23,1)' });
        anim.finished.catch(function () { });
    };
    window.u2AnimateDetailOut = function () {
        var sheet = document.getElementById('u2-detail-sheet');
        pulseMotion('panel', 300);
        if (!sheet || reduced() || !sheet.animate) return Promise.resolve();
        var o = detailOrigin;
        var kf;
        if (o) {
            var r = sheet.getBoundingClientRect();
            var sx = Math.max(.15, Math.min(1, o.width / Math.max(1, r.width)));
            var sy = Math.max(.15, Math.min(1, o.height / Math.max(1, r.height)));
            var tx = o.left - r.left;
            var ty = o.top - r.top;
            kf = { transform: 'translate(' + tx + 'px,' + ty + 'px) scale(' + sx + ',' + sy + ')', opacity: .12 };
        } else {
            kf = { transform: 'translateY(56px) scale(.94)', opacity: .2 };
        }
        var anim = sheet.animate([
            {
                transform: getComputedStyle(sheet).transform === 'none' ? 'translate(0,0) scale(1,1)' : getComputedStyle(sheet).transform,
                opacity: getComputedStyle(sheet).opacity
            },
            kf
        ], { duration: 260, easing: 'cubic-bezier(.36,0,.25,1)' });
        return anim.finished.catch(function () { });
    };
    window.u2ActivateDetail = function (dotNet, lessonId) {
        var sheet = document.getElementById('u2-detail-sheet');
        if (!sheet) return;
        window.u2DeactivateDetail(lessonId, true);
        var handle = sheet.querySelector('[data-u2-detail-handle]');
        var drag = null;
        var lastFocus = document.activeElement;
        root.classList.add('u2-detail-open');

        var canStart = function (target) {
            if (target.closest('button,a,input,textarea,select')) return false;
            return !!(target.closest('[data-u2-detail-handle]') || target.closest('.u2-detail-head'));
        };
        var onDown = function (e) {
            if (e.button !== undefined && e.button !== 0) return;
            if (!canStart(e.target)) return;
            drag = { id: e.pointerId, x: e.clientX, y: e.clientY, at: performance.now(), dx: 0, dy: 0, moved: false };
            try { sheet.setPointerCapture(e.pointerId); } catch (err) { }
            sheet.style.transition = 'none';
            motionReason('panel-drag', true);
        };
        var onMove = function (e) {
            if (!drag || e.pointerId !== drag.id) return;
            var rx = e.clientX - drag.x, ry = e.clientY - drag.y;
            if (!drag.moved && Math.hypot(rx, ry) < 5) return;
            drag.moved = true;
            var dy = ry >= 0 ? ry : ry * .16;
            var dx = rx * .72;
            drag.dx = dx; drag.dy = dy;
            var scale = 1 - Math.min(Math.abs(dy) / 1600, .12);
            sheet.style.transform = 'translate(' + dx + 'px,' + dy + 'px) scale(' + scale + ')';
            sheet.style.opacity = String(1 - Math.min(Math.max(dy, 0) / 1000, .2));
            if (e.cancelable && Math.abs(ry) > Math.abs(rx)) e.preventDefault();
        };
        var onUp = function (e) {
            if (!drag) return;
            if (e && e.pointerId !== undefined && e.pointerId !== drag.id) return;
            var d = drag; drag = null;
            motionReason('panel-drag', false);
            try { sheet.releasePointerCapture(d.id); } catch (err) { }
            var elapsed = Math.max(1, performance.now() - d.at);
            var velocity = d.dy / elapsed;
            var dismiss = d.moved && (d.dy > 96 || (d.dy > 24 && velocity > .55));
            sheet.style.transition = '';
            if (dismiss) {
                invoke(detail && detail.dotNet, 'OnDetailDismissRequested');
                return;
            }
            if (d.moved && sheet.animate) {
                var from = window.getComputedStyle(sheet).transform;
                var anim = sheet.animate([
                    { transform: from, opacity: window.getComputedStyle(sheet).opacity },
                    { transform: 'none', opacity: 1 }
                ], { duration: 280, easing: 'cubic-bezier(.18,.86,.22,1.05)' });
                anim.finished.catch(function () { });
            }
            sheet.style.transform = '';
            sheet.style.opacity = '';
        };
        var onKey = function (e) {
            if (!detail) return;
            if (e.key === 'Escape') {
                e.preventDefault();
                invoke(detail.dotNet, 'OnDetailDismissRequested');
                return;
            }
            if (e.key !== 'Tab') return;
            var items = Array.prototype.filter.call(
                sheet.querySelectorAll('a[href],button:not([disabled]),[tabindex]:not([tabindex="-1"])'),
                function (el) { return el.offsetParent !== null; });
            if (!items.length) { e.preventDefault(); sheet.focus(); return; }
            var first = items[0], last = items[items.length - 1];
            if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last.focus(); }
            else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
            else if (!sheet.contains(document.activeElement)) { e.preventDefault(); first.focus(); }
        };
        sheet.addEventListener('pointerdown', onDown);
        sheet.addEventListener('pointermove', onMove);
        sheet.addEventListener('pointerup', onUp);
        sheet.addEventListener('pointercancel', onUp);
        document.addEventListener('keydown', onKey, true);
        detail = {
            dotNet: dotNet, lessonId: lessonId, sheet: sheet, lastFocus: lastFocus,
            onDown: onDown, onMove: onMove, onUp: onUp, onKey: onKey
        };
        window.setTimeout(function () {
            try {
                var target = sheet.querySelector('.u2-detail-close') || sheet;
                target.focus({ preventScroll: true });
            } catch (e) { }
        }, 40);
    };
    window.u2DeactivateDetail = function (lessonId, keepOrigin) {
        if (!detail) return;
        var d = detail;
        detail = null;
        root.classList.remove('u2-detail-open');
        d.sheet.removeEventListener('pointerdown', d.onDown);
        d.sheet.removeEventListener('pointermove', d.onMove);
        d.sheet.removeEventListener('pointerup', d.onUp);
        d.sheet.removeEventListener('pointercancel', d.onUp);
        document.removeEventListener('keydown', d.onKey, true);
        d.sheet.style.transform = '';
        d.sheet.style.opacity = '';
        motionReason('panel-drag', false);
        var target = null;
        if (lessonId !== null && lessonId !== undefined) {
            target = document.querySelector('[data-u2-lesson="' + String(lessonId) + '"]')
                || document.querySelector('.tf-list .tf-card-main')
                || document.querySelector('.tf-titlebar h1');
        } else if (d.lastFocus && d.lastFocus.isConnected) {
            target = d.lastFocus;
        }
        if (target) {
            try { target.focus({ preventScroll: true }); } catch (e) { }
        }
        if (!keepOrigin) detailOrigin = null;
    };
    window.u2ClearDetailOrigin = function () { detailOrigin = null; };

    // Arm the geometry read synchronously on pointerdown, before Blazor's click handler runs.
    // The click-to-open path therefore does not depend on an extra JS round trip; keyboard
    // activation still uses the explicit capture call from U2Timetable.
    document.addEventListener('pointerdown', function (e) {
        if (!e || e.isPrimary === false) return;
        var target = e.target;
        if (!target || typeof target.closest !== 'function') return;
        var lesson = target.closest('[data-u2-lesson]');
        if (lesson) window.u2CaptureDetailOrigin(lesson.getAttribute('data-u2-lesson'));
        var dock = target.closest('.u2-dock-btn');
        if (dock && dock.getAttribute('data-tab') === '1') window.u2CaptureHomeCountdown();
    }, { capture: true, passive: true });

    /* ---- keep visual viewport / soft keyboard reasonable while a sheet is open ---- */
    if (window.visualViewport) {
        window.visualViewport.addEventListener('resize', function () {
            root.style.setProperty('--u2-vvh', window.visualViewport.height + 'px');
        });
    }
})();
