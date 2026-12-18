// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Trusted-shell client-side navigation helper. It keeps one live WebView/document, one Blazor
// runtime and one history-aware NavigationManager entry (no loadUrl / reload / index.html boot).
// Returns false only when the target is cross-origin or the URL cannot be parsed; the native
// caller then keeps the currently rendered page rather than forcing a full reload.
(function () {
    'use strict';

    function destinationOf(raw) {
        var target = new URL(String(raw || ''), window.location.href);
        if (target.origin !== window.location.origin) return null;
        return target;
    }

    function focusCurrentDetail() {
        try {
            var sheet = document.getElementById('u2-detail-sheet');
            if (!sheet) return;
            var close = sheet.querySelector('.u2-detail-close');
            if (close && typeof close.focus === 'function') close.focus({ preventScroll: true });
            sheet.scrollIntoView({ block: 'nearest' });
        } catch (e) { /* best effort */ }
    }

    window.StudyOSNativeRoute = {
        open: function (rawUrl) {
            try {
                var target = destinationOf(rawUrl);
                if (!target) return false;
                if (target.href === window.location.href) {
                    focusCurrentDetail();
                    return true;
                }
                var dest = target.pathname + target.search + target.hash;
                // Blazor.navigateTo is NavigationManager.NavigateTo(forceLoad:false): a real
                // client-side route, history-aware and without a document reload.
                if (window.Blazor && typeof window.Blazor.navigateTo === 'function') {
                    window.Blazor.navigateTo(dest);
                    return true;
                }
                // Defensive fallback for a runtime that exposes only the History API routing.
                window.history.pushState(window.history.state || {}, '', dest);
                window.dispatchEvent(new PopStateEvent('popstate', { state: window.history.state }));
                return true;
            } catch (e) {
                return false;
            }
        }
    };
})();
