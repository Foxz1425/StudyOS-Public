// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import android.app.Activity;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.view.Display;
import android.view.Window;
import android.view.WindowManager;

import java.lang.ref.WeakReference;

/**
 * Per-window adaptive high-refresh request for the two native activity sources: the cold native
 * launch transition and the page's active motion (classroom animation / drag).
 *
 * <p>While at least one source is active this asks the window manager for the highest supported
 * display mode whose physical resolution matches the current mode (either orientation) through
 * {@link WindowManager.LayoutParams#preferredDisplayModeId} and
 * {@link WindowManager.LayoutParams#preferredRefreshRate}. The resolution is never changed and
 * the mode is only a per-window preference: the system, battery/temperature policy and the
 * WebView's own renderer may still choose a lower rate. When neither source is active the fields
 * are restored to their DEFAULT values ({@code preferredDisplayModeId = 0},
 * {@code preferredRefreshRate = 0f}) so the window follows the system again.
 *
 * <p>No global settings, ADB, hidden APIs/reflection or forced frame rate are used. Window calls
 * happen on the main thread only; state changes may come from any thread and are posted/coalesced.
 * Activities are held through a WeakReference and a finishing/destroyed/unsupported window is a
 * silent no-op.
 */
public final class AdaptiveRefreshController {
    private final Object lock = new Object();
    private final WeakReference<Activity> activityRef;
    private final Handler mainHandler;
    private boolean launchActive;
    private boolean webActive;
    private boolean applyPending;

    private final Runnable applyRunnable = new Runnable() {
        @Override
        public void run() {
            synchronized (lock) {
                applyPending = false;
            }
            applyNow();
        }
    };

    public AdaptiveRefreshController(Activity activity) {
        if (activity == null) throw new IllegalArgumentException("activity");
        this.activityRef = new WeakReference<>(activity);
        this.mainHandler = new Handler(Looper.getMainLooper());
    }

    /** Cold native launch transition is on screen. */
    public void setLaunchActive(boolean active) {
        synchronized (lock) {
            if (launchActive == active) return;
            launchActive = active;
        }
        requestApply();
    }

    /** The WebView page reports an ongoing animated/dragging scene. */
    public void setWebActive(boolean active) {
        synchronized (lock) {
            if (webActive == active) return;
            webActive = active;
        }
        requestApply();
    }

    /** onPause/onDestroy: drop every source and restore the window default. Reusable on resume. */
    public void releaseAll() {
        synchronized (lock) {
            if (!launchActive && !webActive) return;
            launchActive = false;
            webActive = false;
        }
        requestApply();
    }

    private void requestApply() {
        if (Looper.myLooper() == Looper.getMainLooper()) {
            applyNow();
            return;
        }
        synchronized (lock) {
            if (applyPending) return;
            applyPending = true;
        }
        if (!mainHandler.post(applyRunnable)) {
            synchronized (lock) {
                applyPending = false;
            }
        }
    }

    private void applyNow() {
        if (Looper.myLooper() != Looper.getMainLooper()) {
            requestApply();
            return;
        }
        Activity activity = activityRef.get();
        if (activity == null || activity.isFinishing() || activity.isDestroyed()) return;
        boolean active;
        synchronized (lock) {
            active = launchActive || webActive;
        }
        Window window;
        try {
            window = activity.getWindow();
        } catch (RuntimeException e) {
            return;
        }
        if (window == null) return;

        int desiredModeId = 0;
        float desiredRefreshRate = 0f;
        if (active) {
            if (Build.VERSION.SDK_INT < Build.VERSION_CODES.M) return;
            Display display;
            try {
                WindowManager windowManager = activity.getWindowManager();
                if (windowManager == null) return;
                display = windowManager.getDefaultDisplay();
            } catch (RuntimeException e) {
                return;
            }
            if (display == null) return;
            Display.Mode current;
            Display.Mode[] modes;
            try {
                current = display.getMode();
                modes = display.getSupportedModes();
            } catch (RuntimeException e) {
                return;
            }
            if (current == null || modes == null || modes.length == 0) return;

            int[] ids = new int[modes.length];
            int[] widths = new int[modes.length];
            int[] heights = new int[modes.length];
            float[] rates = new float[modes.length];
            for (int i = 0; i < modes.length; i++) {
                Display.Mode mode = modes[i];
                if (mode == null) {
                    ids[i] = -1;
                    continue;
                }
                ids[i] = mode.getModeId();
                widths[i] = mode.getPhysicalWidth();
                heights[i] = mode.getPhysicalHeight();
                rates[i] = mode.getRefreshRate();
            }
            int index = selectHighestRefreshModeIndex(current.getPhysicalWidth(),
                    current.getPhysicalHeight(), ids, widths, heights, rates);
            if (index < 0) return; // No compatible mode: keep the current/default behaviour.
            Display.Mode chosen = modes[index];
            if (chosen == null) return;
            desiredModeId = chosen.getModeId();
            desiredRefreshRate = chosen.getRefreshRate();
            if (desiredModeId <= 0 || desiredRefreshRate <= 0f) {
                desiredModeId = 0;
                desiredRefreshRate = 0f;
            }
        }

        WindowManager.LayoutParams params;
        try {
            params = window.getAttributes();
        } catch (RuntimeException e) {
            return;
        }
        if (params == null) return;
        if (params.preferredDisplayModeId == desiredModeId
                && Float.compare(params.preferredRefreshRate, desiredRefreshRate) == 0) {
            return;
        }
        params.preferredDisplayModeId = desiredModeId;
        params.preferredRefreshRate = desiredRefreshRate;
        try {
            window.setAttributes(params);
        } catch (RuntimeException ignored) {
            // The window may be detaching or the display may have changed; never crash the UI.
        }
    }

    /**
     * Pure selection helper (JVM-testable): returns the index of the highest-refresh display
     * mode whose physical resolution equals the current one (either orientation), or -1 when
     * none matches. Modes with a different resolution are never selected.
     */
    public static int selectHighestRefreshModeIndex(int currentWidth, int currentHeight,
                                                    int[] modeIds, int[] widths, int[] heights,
                                                    float[] refreshRates) {
        if (currentWidth <= 0 || currentHeight <= 0 || modeIds == null || widths == null
                || heights == null || refreshRates == null) {
            return -1;
        }
        int count = Math.min(Math.min(modeIds.length, widths.length),
                Math.min(heights.length, refreshRates.length));
        int best = -1;
        float bestRate = -1f;
        for (int i = 0; i < count; i++) {
            int id = modeIds[i];
            int width = widths[i];
            int height = heights[i];
            float rate = refreshRates[i];
            if (id <= 0 || width <= 0 || height <= 0 || Float.isNaN(rate)
                    || Float.isInfinite(rate) || rate <= 0f) {
                continue;
            }
            boolean sameResolution = (width == currentWidth && height == currentHeight)
                    || (width == currentHeight && height == currentWidth);
            if (!sameResolution) continue;
            if (rate > bestRate + 0.01f) {
                bestRate = rate;
                best = i;
            }
        }
        return best;
    }
}
