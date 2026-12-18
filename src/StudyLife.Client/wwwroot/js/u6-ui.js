// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

// U6 shell interop. Small, classic script (CSP-safe) shared by the final integration:
// - On a phone the persistent classroom layer already surfaces the active class, so the
//   old automatic redirect to the legacy /focus page must not hijack the new Today home.
// - Desktop keeps the original auto-focus behaviour (read here, not guessed in C#).
(function () {
    'use strict';

    window.u6IsMobileViewport = function () {
        if (window.matchMedia) return window.matchMedia('(max-width: 768px)').matches;
        return window.innerWidth <= 768;
    };
}());
