// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import android.content.Context;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.LinearGradient;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.PorterDuff;
import android.graphics.PorterDuffXfermode;
import android.graphics.RadialGradient;
import android.graphics.Shader;
import android.graphics.Typeface;
import android.os.Handler;
import android.os.Looper;
import android.util.TypedValue;
import android.view.Choreographer;
import android.view.View;

import androidx.annotation.Nullable;

/**
 * Native "turn the page into class" launch overlay. One view draws the original dark book tile,
 * the unfolding eight strings, the wordmark, the classroom progress dot and the final live wave
 * target on one Canvas; no video and no second splash layer is involved.
 *
 * <p>All timing is a pure function of a monotonic clock: the first drawn frame after the system
 * starting window hands over is t=0. While the real first screen is not ready the opened book
 * breathes gently; after ~1.3 s the frame cadence drops to a low-rate idle tick and after 9 s the
 * overlay holds a still frame, so a long network wait never holds a 120 Hz request. The moment
 * the host reports a rendered page, the target geometry (or null for the short fallback fade) is
 * latched from the live web layer. With a target the overlay is erased band by band in the
 * reference reveal order while the native strings bend to the real wave; the web canvas itself is
 * restored just before the overlay is removed so the last native frame and the real first frame
 * are continuous.
 */
public final class StudySplashView extends View {

    public interface Listener {
        /** Replay reached its synthetic 650 ms handover point; the host should lock ready now. */
        void onReplayReady();
        /** Restore the live canvas now; it stays covered by the opaque wave band until the end. */
        void onLaunchCanvasRevealReady();
        /** The handover animation reached its last frame (or reduced-motion ready). */
        void onLaunchDone();
        /** Whether the view currently needs a high-refresh window preference. */
        void onLaunchHighRefreshChanged(boolean needed);
    }

    /** The reference video hands off at 650 ms; only the explicit replay entry uses this. */
    public static final long REPLAY_READY_MS = 650L;
    static final long INTRO_CONTINUOUS_MS = 1260L;
    static final long IDLE_TICK_MS = 56L;
    static final long IDLE_STATIC_AFTER_MS = 9000L;
    private static final long REPLAY_WAIT_GRACE_MS = 260L;

    /** System starting-window icon geometry: 288 dp canvas with a 92 dp dark rounded tile. */
    static final float SYSTEM_SPLASH_TILE_DP = 92f;
    static final float SYSTEM_ICON_OFFSET_X_DP = 0f;
    static final float SYSTEM_ICON_OFFSET_Y_DP = 0f;

    private static final float TILE_LEFT = 149f, TILE_TOP = 376f, TILE_RIGHT = 241f,
            TILE_BOTTOM = 468f, TILE_RADIUS = 24f;
    private static final float SIDE_LEFT_X = 162.14f, SIDE_RIGHT_X = 227.86f;
    private static final float SIDE_TOP_Y = 400.97f, SIDE_BOTTOM_Y = 440.40f;
    private static final float SPINE_X = 195f, SPINE_TOP_Y = 411.49f, SPINE_BOTTOM_Y = 448.29f;
    private static final float WAVE_MIN_Y = 321f, WAVE_MAX_Y = 545f;

    private static final int COLOR_TILE = 0xFF191813;
    private static final int COLOR_GOLD = 0xFFEAC599;
    private static final int COLOR_DOT = 0xFFE66D46;
    private static final int COLOR_NIGHT_RIM = 0x4AE6C49D;

    private static final int DAY_RADIAL = 0x27D5BA88;
    private static final int NIGHT_RADIAL = 0x07C3955C;
    private static final int[] DAY_BACK_COLORS =
            {0xFFEAE5D9, 0xFFF7F3E9, 0xFFEFEADE, 0xFFE3DDCF};
    private static final float[] DAY_BACK_STOPS = {0f, 0.42f, 0.74f, 1f};
    private static final int[] NIGHT_BACK_COLORS =
            {0xFF151410, 0xFF1B1A16, 0xFF1A1814, 0xFF151410};
    private static final float[] NIGHT_BACK_STOPS = {0f, 0.41f, 0.75f, 1f};

    private final StudyLaunchMotion motion = new StudyLaunchMotion();
    private final Paint fillPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint strokePaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint textPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint hintPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint gradientPaint = new Paint();
    private final Paint radialPaint = new Paint();
    private final Paint punchPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final PorterDuffXfermode dstOut = new PorterDuffXfermode(PorterDuff.Mode.DST_OUT);
    private final Path path = new Path();
    private final Choreographer choreographer;
    private final Handler handler;
    private final Choreographer.FrameCallback frameCallback = this::onFrame;
    private final Runnable idleTick = this::onIdleTick;

    private StudyPalette palette;
    private LinearGradient backLinear;
    private int backRadialColor = DAY_RADIAL;
    private int backdropWidth;
    private int backdropHeight;
    private boolean backdropDark;

    private Listener listener;
    @Nullable
    private StudyLaunchTarget target;
    private boolean started;
    private boolean paused;
    private boolean reduced;
    private boolean replay;
    private boolean readyLocked;
    private boolean doneNotified;
    private boolean replayNotified;
    private boolean canvasRevealNotified;
    private boolean framePosted;
    private boolean idleScheduled;
    private boolean highRefresh;
    private long startFrameNanos = -1L;
    private long readyAtMs = -1L;
    private float initialOffsetMs;
    private float pauseElapsedMs;
    private float lastElapsedMs;
    private int insetTopPx;
    private int insetBottomPx;

    public StudySplashView(Context context, StudyPalette palette) {
        super(context);
        this.palette = palette;
        setVisibility(GONE);
        setClickable(true);
        setFocusable(false);
        setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
        strokePaint.setStyle(Paint.Style.STROKE);
        strokePaint.setStrokeCap(Paint.Cap.ROUND);
        strokePaint.setStrokeJoin(Paint.Join.ROUND);
        fillPaint.setStyle(Paint.Style.FILL);
        textPaint.setTextAlign(Paint.Align.CENTER);
        textPaint.setTypeface(Typeface.create("sans-serif", Typeface.BOLD));
        textPaint.setLetterSpacing(-1.9f / 32f);
        hintPaint.setTextAlign(Paint.Align.CENTER);
        hintPaint.setTypeface(Typeface.create("sans-serif", Typeface.NORMAL));
        hintPaint.setLetterSpacing(0.07f);
        gradientPaint.setStyle(Paint.Style.FILL);
        radialPaint.setStyle(Paint.Style.FILL);
        punchPaint.setStyle(Paint.Style.FILL);
        punchPaint.setXfermode(dstOut);
        choreographer = Choreographer.getInstance();
        handler = new Handler(Looper.getMainLooper());
    }

    // ------------------------------------------------------------------ host API

    public void applyPalette(StudyPalette next) {
        if (next == null) return;
        this.palette = next;
        rebuildBackdrop();
        invalidate();
    }

    public void setSafeInsets(int topPx, int bottomPx) {
        this.insetTopPx = Math.max(0, topPx);
        this.insetBottomPx = Math.max(0, bottomPx);
        invalidate();
    }

    /**
     * Starts one launch episode. {@code initialOffsetMs} is 0 for a cold start/replay and ~1300 ms
     * for an error retry, which holds the already opened page instead of replaying the intro.
     */
    public void start(boolean replay, long initialOffsetMs, boolean reducedMotion,
                      @Nullable Listener launchListener) {
        this.replay = replay;
        this.initialOffsetMs = Math.max(0, initialOffsetMs);
        this.pauseElapsedMs = this.initialOffsetMs;
        this.reduced = reducedMotion;
        this.listener = launchListener;
        this.target = null;
        this.started = true;
        this.paused = false;
        this.readyLocked = false;
        this.readyAtMs = -1L;
        this.doneNotified = false;
        this.replayNotified = false;
        this.canvasRevealNotified = false;
        this.framePosted = false;
        this.idleScheduled = false;
        this.startFrameNanos = -1L;
        removeFrame();
        handler.removeCallbacks(idleTick);
        setVisibility(VISIBLE);
        setAlpha(1f);
        setClickable(true);
        this.lastElapsedMs = this.initialOffsetMs;
        updateMotion(this.initialOffsetMs);
        invalidate();
        highRefresh = !reduced;
        if (!reduced) postFrame();
    }

    /** Locks the real first-content-frame moment and hands over to the live geometry (or null). */
    public void lockReady(long readyAt, @Nullable StudyLaunchTarget liveTarget) {
        if (!started || doneNotified) return;
        this.readyAtMs = Math.max(0L, readyAt);
        this.target = liveTarget;
        this.readyLocked = true;
        handler.removeCallbacks(idleTick);
        idleScheduled = false;
        removeFrame();
        updateMotion(elapsedNowMs());
        invalidate();
        if (reduced) {
            if (motion.done) notifyDone();
            return;
        }
        setHighRefresh(true);
        postFrame();
    }

    public void pauseAnimation() {
        if (!started) return;
        pauseElapsedMs = elapsedNowMs();
        paused = true;
        removeFrame();
        handler.removeCallbacks(idleTick);
        idleScheduled = false;
        setHighRefresh(false);
    }

    public void resumeAnimation() {
        if (!started || doneNotified) return;
        if (!paused) {
            if (!reduced) postFrame();
            return;
        }
        long base = System.nanoTime() - (long) ((pauseElapsedMs - initialOffsetMs) * 1_000_000f);
        startFrameNanos = base;
        paused = false;
        if (reduced) return;
        postFrame();
    }

    /** Hides the overlay and forgets the episode. The next {@link #start} begins at zero. */
    public void stop() {
        setHighRefresh(false);
        started = false;
        paused = false;
        target = null;
        listener = null;
        readyLocked = false;
        doneNotified = false;
        replayNotified = false;
        canvasRevealNotified = false;
        handler.removeCallbacks(idleTick);
        idleScheduled = false;
        removeFrame();
        setVisibility(GONE);
        setAlpha(1f);
        setClickable(true);
    }

    public boolean isStarted() {
        return started;
    }

    public boolean isReadyLocked() {
        return readyLocked;
    }

    public boolean wantsHighRefresh() {
        return started && highRefresh && !reduced && !paused;
    }

    /** Full monotonic elapsed time including any initial hold offset and excluding paused time. */
    public float elapsedNowMs() {
        if (paused) return pauseElapsedMs;
        if (startFrameNanos < 0L) return initialOffsetMs;
        return initialOffsetMs + (System.nanoTime() - startFrameNanos) / 1_000_000f;
    }

    // ------------------------------------------------------------------ frame loop

    @Override
    protected void onAttachedToWindow() {
        super.onAttachedToWindow();
        if (started && !paused && !reduced) postFrame();
    }

    @Override
    protected void onDetachedFromWindow() {
        removeFrame();
        handler.removeCallbacks(idleTick);
        idleScheduled = false;
        super.onDetachedFromWindow();
    }

    private void postFrame() {
        if (framePosted || !started || paused || reduced || !isAttachedToWindow()) return;
        framePosted = true;
        choreographer.postFrameCallback(frameCallback);
    }

    private void removeFrame() {
        choreographer.removeFrameCallback(frameCallback);
        framePosted = false;
    }

    private void onFrame(long frameTimeNanos) {
        framePosted = false;
        if (!started || paused || !isAttachedToWindow()) return;
        if (startFrameNanos < 0L) startFrameNanos = frameTimeNanos;
        float elapsed = initialOffsetMs + (frameTimeNanos - startFrameNanos) / 1_000_000f;
        updateMotion(elapsed);
        invalidate();

        if (replay && !replayNotified && elapsed >= REPLAY_READY_MS) {
            replayNotified = true;
            if (listener != null) listener.onReplayReady();
        }
        if (readyLocked && target != null && target.lesson && !reduced && !canvasRevealNotified
                && (motion.dock >= 0.96f || motion.done)) {
            canvasRevealNotified = true;
            if (listener != null) listener.onLaunchCanvasRevealReady();
        }
        if (readyLocked) {
            if (motion.done) {
                notifyDone();
                return;
            }
            setHighRefresh(true);
            postFrame();
            return;
        }
        if (replay && elapsed < REPLAY_READY_MS + REPLAY_WAIT_GRACE_MS) {
            setHighRefresh(true);
            postFrame();
            return;
        }
        if (!replay && elapsed < INTRO_CONTINUOUS_MS) {
            setHighRefresh(true);
            postFrame();
            return;
        }
        setHighRefresh(false);
        if (elapsed < IDLE_STATIC_AFTER_MS) {
            scheduleIdleTick();
        }
    }

    private void scheduleIdleTick() {
        if (idleScheduled || !started || paused || readyLocked || reduced) return;
        idleScheduled = true;
        handler.postDelayed(idleTick, IDLE_TICK_MS);
    }

    private void onIdleTick() {
        idleScheduled = false;
        if (!started || paused || readyLocked || reduced || !isAttachedToWindow()) return;
        float elapsed = elapsedNowMs();
        updateMotion(elapsed);
        invalidate();
        if (elapsed < IDLE_STATIC_AFTER_MS) scheduleIdleTick();
    }

    private void updateMotion(float elapsedMs) {
        lastElapsedMs = elapsedMs;
        if (readyLocked && target != null) target.advanceTo(elapsedMs);
        motion.update(elapsedMs, readyLocked ? readyAtMs : -1f, reduced,
                readyLocked ? target : null);
    }

    private void notifyDone() {
        if (doneNotified) return;
        doneNotified = true;
        setHighRefresh(false);
        removeFrame();
        handler.removeCallbacks(idleTick);
        idleScheduled = false;
        if (listener != null) listener.onLaunchDone();
    }

    private void setHighRefresh(boolean needed) {
        boolean next = needed && started && !reduced && !paused;
        if (highRefresh == next) return;
        highRefresh = next;
        if (listener != null) listener.onLaunchHighRefreshChanged(next);
    }

    // ------------------------------------------------------------------ drawing

    @Override
    protected void onSizeChanged(int w, int h, int oldw, int oldh) {
        super.onSizeChanged(w, h, oldw, oldh);
        rebuildBackdrop();
    }

    private void rebuildBackdrop() {
        int w = getWidth();
        int h = getHeight();
        if (w <= 0 || h <= 0 || palette == null) return;
        float density = getResources().getDisplayMetrics().density;
        if (backLinear != null && backdropWidth == w && backdropHeight == h
                && backdropDark == palette.dark) {
            return;
        }
        backdropWidth = w;
        backdropHeight = h;
        backdropDark = palette.dark;
        double angle = Math.toRadians(165.0);
        float dx = (float) Math.sin(angle);
        float dy = (float) -Math.cos(angle);
        float length = Math.abs(w * dx) + Math.abs(h * dy);
        float cx = w / 2f;
        float cy = h / 2f;
        float x0 = cx - dx * length / 2f;
        float y0 = cy - dy * length / 2f;
        float x1 = cx + dx * length / 2f;
        float y1 = cy + dy * length / 2f;
        int[] colors = palette.dark ? NIGHT_BACK_COLORS : DAY_BACK_COLORS;
        float[] stops = palette.dark ? NIGHT_BACK_STOPS : DAY_BACK_STOPS;
        backLinear = new LinearGradient(x0, y0, x1, y1, colors, stops, Shader.TileMode.CLAMP);
        gradientPaint.setShader(backLinear);
        backRadialColor = palette.dark ? NIGHT_RADIAL : DAY_RADIAL;
        int end = backRadialColor & 0x00FFFFFF;
        radialPaint.setShader(new RadialGradient(0f, 0f, 315f * density,
                backRadialColor, end, Shader.TileMode.CLAMP));
    }

    @Override
    protected void onDraw(Canvas canvas) {
        super.onDraw(canvas);
        int w = getWidth();
        int h = getHeight();
        if (w <= 0 || h <= 0 || palette == null) return;
        if (backLinear == null || backdropWidth != w || backdropHeight != h
                || backdropDark != palette.dark) {
            rebuildBackdrop();
        }
        float density = getResources().getDisplayMetrics().density;
        float stageWidth = Math.min(w, 430f * density);
        float originX = (w - stageWidth) / 2f;
        float scaleX = stageWidth / 390f;
        float scaleY = h / 844f;

        boolean fadeAll = readyLocked && target == null && !reduced;
        int outerSave = -1;
        if (fadeAll) {
            outerSave = canvas.saveLayerAlpha(0f, 0f, w, h,
                    Math.round(255f * clamp01(motion.fallback)));
        }
        boolean punch = readyLocked && target != null && !reduced
                && (motion.header > 0.001f || motion.title > 0.001f || motion.clock > 0.001f
                || motion.task > 0.001f || motion.dock > 0.001f);
        if (punch) {
            int layer = canvas.saveLayer(0f, 0f, w, h, null);
            drawBackdrop(canvas, w, h, density, motion.gradient);
            drawPunchBands(canvas, w, h);
            canvas.restoreToCount(layer);
        } else {
            drawBackdrop(canvas, w, h, density, motion.gradient);
        }

        int designSave = canvas.save();
        canvas.translate(originX, 0f);
        canvas.scale(scaleX, scaleY);

        // The system starting window shows a 92 dp tile; on narrower screens that is slightly
        // larger than the 390-unit design grid. Ease the calibration away in the first 250 ms.
        float calibrate = 1f - ease(0f, 250f, lastElapsedMs);
        float tilePx = 92f * scaleX;
        float iconScale = tilePx > 0f
                ? 1f + ((SYSTEM_SPLASH_TILE_DP * density / tilePx) - 1f) * calibrate : 1f;
        float offsetX = SYSTEM_ICON_OFFSET_X_DP * density * calibrate / scaleX;
        float offsetY = SYSTEM_ICON_OFFSET_Y_DP * density * calibrate / scaleY;

        int iconSave = canvas.save();
        canvas.translate(195f, 422f);
        canvas.translate(offsetX, offsetY);
        canvas.scale(iconScale, iconScale);
        canvas.translate(-195f, -422f);
        drawIconAndWave(canvas);
        canvas.restoreToCount(iconSave);

        drawWordmark(canvas);
        canvas.restoreToCount(designSave);

        drawHint(canvas, w, h, density);
        if (outerSave >= 0) canvas.restoreToCount(outerSave);
    }

    private void drawBackdrop(Canvas canvas, int w, int h, float density, float strength) {
        fillPaint.setColor(palette.paper);
        fillPaint.setAlpha(255);
        fillPaint.setStyle(Paint.Style.FILL);
        canvas.drawRect(0f, 0f, w, h, fillPaint);
        float s = clamp01(strength);
        if (s <= 0.001f) return;
        int save = -1;
        if (s < 0.999f) {
            save = canvas.saveLayerAlpha(0f, 0f, w, h, Math.round(255f * s));
        }
        canvas.drawRect(0f, 0f, w, h, gradientPaint);
        // radial-gradient(315px 199px at 193px 406px, ...) drawn as a scaled circle.
        int rs = canvas.save();
        canvas.translate(193f * density, 406f * density);
        canvas.scale(1f, 199f / 315f);
        canvas.drawCircle(0f, 0f, 315f * density, radialPaint);
        canvas.restoreToCount(rs);
        if (save >= 0) canvas.restoreToCount(save);
    }

    private void drawPunchBands(Canvas canvas, int w, int h) {
        if (target == null) return;
        float sy = target.stageHeightPx / 844f;
        float top = target.stageTopPx;
        float y100 = top + 100f * sy;
        float y205 = top + 205f * sy;
        float yWave = top + WAVE_MIN_Y * sy;
        float y545 = top + WAVE_MAX_Y * sy;
        float y745 = top + 745f * sy;
        band(canvas, w, 0f, y100, motion.header);
        band(canvas, w, y100, y205, motion.title);
        band(canvas, w, y205, yWave, motion.clock);
        // 321..545 stays covered: the native strings and the live canvas trade there atomically.
        band(canvas, w, y545, y745, motion.task);
        band(canvas, w, y745, h, motion.dock);
    }

    private void band(Canvas canvas, int w, float top, float bottom, float alpha) {
        int h = canvas.getHeight();
        float t = Math.max(0f, Math.min((float) h, top));
        float b = Math.max(0f, Math.min((float) h, bottom));
        if (b <= t) return;
        int a = Math.round(255f * clamp01(alpha));
        if (a <= 0) return;
        punchPaint.setAlpha(a);
        canvas.drawRect(0f, t, w, b, punchPaint);
    }

    private void drawIconAndWave(Canvas canvas) {
        drawTile(canvas);
        // Aux strings first, main string last, exactly as the live classroom canvas.
        for (int k = StudyLaunchMotion.LINES - 1; k >= 0; k--) {
            float alpha = clamp01(motion.alpha[k]);
            float width = motion.stroke[k];
            if (alpha <= 0.001f || width <= 0.001f) continue;
            float[] line = motion.xy[k];
            path.rewind();
            path.moveTo(line[0], line[1]);
            for (int i = 1; i <= StudyLaunchMotion.SAMPLES; i++) {
                path.lineTo(line[i * 2], line[i * 2 + 1]);
            }
            int base = k == 0 ? palette.mainString : palette.line;
            strokePaint.setColor(blend(base, COLOR_GOLD, clamp01(motion.gold)));
            strokePaint.setAlpha(Math.round(255f * alpha));
            strokePaint.setStrokeWidth(width);
            strokePaint.setStyle(Paint.Style.STROKE);
            canvas.drawPath(path, strokePaint);
        }
        if (motion.join > 0.001f && readyLocked && target != null && target.leader) {
            strokePaint.setColor(palette.mainString);
            strokePaint.setAlpha(Math.round(255f * 0.85f * clamp01(motion.join)));
            strokePaint.setStrokeWidth(1.12f);
            float lx = Math.max(42f, Math.min(348f, motion.dotX));
            canvas.drawLine(lx, 319f, motion.dotX, motion.dotY, strokePaint);
        }
        if (motion.spine > 0.001f) {
            strokePaint.setColor(COLOR_GOLD);
            strokePaint.setAlpha(Math.round(255f * clamp01(motion.spine)));
            strokePaint.setStrokeWidth(4.35f);
            canvas.drawLine(SIDE_LEFT_X, SIDE_TOP_Y, SIDE_LEFT_X, SIDE_BOTTOM_Y, strokePaint);
            canvas.drawLine(SIDE_RIGHT_X, SIDE_TOP_Y, SIDE_RIGHT_X, SIDE_BOTTOM_Y, strokePaint);
            canvas.drawLine(SPINE_X, SPINE_TOP_Y, SPINE_X, SPINE_BOTTOM_Y, strokePaint);
        }
        if (motion.dotR > 0.001f) {
            int dotColor = blend(COLOR_DOT, palette.mainString, clamp01(1f - motion.gold));
            // At the last frame the live canvas uses a 0.105 halo; ease the provided 0.17 value
            // toward it so removing the overlay does not change the dot's glow.
            float halo = clamp01(motion.halo) * (1f - 0.382f * clamp01(motion.join));
            if (halo > 0.001f) {
                fillPaint.setColor(dotColor);
                fillPaint.setAlpha(Math.round(255f * halo));
                fillPaint.setStyle(Paint.Style.FILL);
                canvas.drawCircle(motion.dotX, motion.dotY, motion.dotR + 6f, fillPaint);
            }
            if (readyLocked && target != null && motion.join > 0.001f) {
                fillPaint.setColor(palette.paper);
                fillPaint.setAlpha(Math.round(255f * clamp01(motion.join)));
                canvas.drawCircle(motion.dotX, motion.dotY,
                        motion.dotR + 2.07f * clamp01(motion.join), fillPaint);
            }
            fillPaint.setColor(dotColor);
            fillPaint.setAlpha(255);
            canvas.drawCircle(motion.dotX, motion.dotY, motion.dotR, fillPaint);
        }
    }

    private void drawTile(Canvas canvas) {
        if (motion.tile <= 0.001f) return;
        float a = clamp01(motion.tile);
        fillPaint.setColor(COLOR_TILE);
        fillPaint.setAlpha(Math.round(255f * a));
        fillPaint.setStyle(Paint.Style.FILL);
        canvas.drawRoundRect(TILE_LEFT, TILE_TOP, TILE_RIGHT, TILE_BOTTOM,
                TILE_RADIUS, TILE_RADIUS, fillPaint);
        if (palette.dark) {
            strokePaint.setColor(COLOR_NIGHT_RIM);
            strokePaint.setAlpha(Math.round(Color.alpha(COLOR_NIGHT_RIM) * a));
            strokePaint.setStrokeWidth(1.4f);
            canvas.drawRoundRect(TILE_LEFT + 0.7f, TILE_TOP + 0.7f,
                    TILE_RIGHT - 0.7f, TILE_BOTTOM - 0.7f,
                    TILE_RADIUS - 0.7f, TILE_RADIUS - 0.7f, strokePaint);
        }
    }

    private void drawWordmark(Canvas canvas) {
        if (motion.word <= 0.001f) return;
        textPaint.setColor(palette.ink);
        textPaint.setAlpha(Math.round(255f * clamp01(motion.word)));
        textPaint.setTextSize(32f);
        canvas.drawText("StudyOS", 195f, motion.wordY, textPaint);
    }

    private void drawHint(Canvas canvas, int w, int h, float density) {
        if (motion.hint <= 0.001f) return;
        String caption = getResources().getString(R.string.study_loading_caption);
        float size = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_SP, 15f,
                getResources().getDisplayMetrics());
        hintPaint.setTextSize(size);
        hintPaint.setColor(palette.muted);
        hintPaint.setAlpha(Math.round(255f * clamp01(motion.hint)));
        float available = Math.max(1f, w - 48f * density);
        float measured = hintPaint.measureText(caption)
                + hintPaint.getLetterSpacing() * size * Math.max(0, caption.length() - 1);
        if (measured > available) {
            hintPaint.setTextSize(Math.max(10f * density, size * available / measured));
        }
        float baseline = h - insetBottomPx - 58f * density;
        baseline = Math.max(size + insetTopPx + 12f * density, baseline);
        canvas.drawText(caption, w / 2f, baseline, hintPaint);
    }

    // ------------------------------------------------------------------ helpers

    private static float ease(float a, float b, float time) {
        float t = clamp01((time - a) / (b - a));
        return t * t * t * (10f + t * (-15f + 6f * t));
    }

    private static float clamp01(float v) {
        if (!(v > 0f)) return 0f;
        return Math.min(v, 1f);
    }

    private static int blend(int from, int to, float amount) {
        float t = clamp01(amount);
        int a = Math.round(Color.alpha(from) + (Color.alpha(to) - Color.alpha(from)) * t);
        int r = Math.round(Color.red(from) + (Color.red(to) - Color.red(from)) * t);
        int g = Math.round(Color.green(from) + (Color.green(to) - Color.green(from)) * t);
        int b = Math.round(Color.blue(from) + (Color.blue(to) - Color.blue(from)) * t);
        return Color.argb(a, r, g, b);
    }

}
