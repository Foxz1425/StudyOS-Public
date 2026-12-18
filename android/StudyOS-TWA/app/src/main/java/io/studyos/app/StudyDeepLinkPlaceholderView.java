// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import android.content.Context;
import android.graphics.Canvas;
import android.graphics.Paint;
import android.graphics.RectF;
import android.graphics.Typeface;
import android.view.View;

/**
 * Lightweight in-theme static placeholder for a cold notification/live-update entry straight into
 * the timetable. It does not replay the desktop page-turn splash, show a spinner, brand wordmark,
 * loading copy or invented progress. Only the real route's overall timetable layout is echoed
 * until the page's ready probe hands over to the actual WebView content.
 */
public final class StudyDeepLinkPlaceholderView extends View {

    private StudyPalette palette;
    private int insetTopPx;
    private int insetBottomPx;
    private final Paint fill = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint stroke = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint text = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final RectF rect = new RectF();

    public StudyDeepLinkPlaceholderView(Context context, StudyPalette palette) {
        super(context);
        this.palette = palette;
        setVisibility(GONE);
        setClickable(false);
        setFocusable(false);
        setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO_HIDE_DESCENDANTS);
        stroke.setStyle(Paint.Style.STROKE);
        stroke.setStrokeWidth(dp(1f));
        text.setTypeface(Typeface.create("serif", Typeface.BOLD));
        text.setTextAlign(Paint.Align.LEFT);
    }

    public void applyPalette(StudyPalette next) {
        if (next == null) return;
        palette = next;
        invalidate();
    }

    public void setSafeInsets(int topPx, int bottomPx) {
        insetTopPx = Math.max(0, topPx);
        insetBottomPx = Math.max(0, bottomPx);
        invalidate();
    }

    private float dp(float value) {
        return value * getResources().getDisplayMetrics().density;
    }

    private void roundRect(Canvas c, float left, float top, float right, float bottom,
                           float radius, Paint paint) {
        rect.set(left, top, right, bottom);
        c.drawRoundRect(rect, radius, radius, paint);
    }

    @Override
    protected void onDraw(Canvas canvas) {
        super.onDraw(canvas);
        if (palette == null) return;
        final float width = getWidth();
        final float height = getHeight();
        if (width <= 0f || height <= 0f) return;
        canvas.drawColor(palette.paper);

        final float stageWidth = Math.min(width, dp(430f));
        final float originX = (width - stageWidth) / 2f;
        final float sx = stageWidth / 390f;
        final float sy = height / 844f;
        final float s = Math.max(0.72f, Math.min(1.08f, Math.min(sx, sy)));
        final float top = insetTopPx;
        final float x = originX;
        final float usableBottom = height - insetBottomPx;

        // Header: the real screen title plus muted structural placeholders (not progress).
        text.setTextSize(32f * s);
        text.setColor(palette.ink);
        canvas.drawText("课表", x + 26f * sx, top + 52f * sy, text);
        fill.setColor(StudyWidgets.withAlpha(palette.muted, 0x55));
        roundRect(canvas, x + 112f * sx, top + 40f * sy, x + 164f * sx, top + 49f * sy,
                5f * s, fill);

        // Day/week segmented pill at the right.
        final float segLeft = x + 252f * sx;
        final float segTop = top + 23f * sy;
        final float segRight = x + 365f * sx;
        final float segBottom = top + 61f * sy;
        fill.setColor(palette.card);
        roundRect(canvas, segLeft, segTop, segRight, segBottom, 19f * s, fill);
        stroke.setColor(palette.rule());
        roundRect(canvas, segLeft, segTop, segRight, segBottom, 19f * s, stroke);
        fill.setColor(StudyWidgets.withAlpha(palette.muted, 0x66));
        roundRect(canvas, segLeft + 4f * s, segTop + 5f * s,
                segLeft + 62f * sx, segBottom - 5f * s, 15f * s, fill);

        // Seven-day strip with the selected day.
        final float stripTop = top + 100f * sy;
        final float dotY = stripTop + 32f * sy;
        for (int i = 0; i < 7; i++) {
            final float cx = x + (60f + i * 45f) * sx;
            if (i == 4) {
                fill.setColor(palette.ink);
                roundRect(canvas, cx - 23f * sx, dotY - 28f * s, cx + 23f * sx,
                        dotY + 29f * s, 20f * s, fill);
                fill.setColor(palette.paper);
            } else {
                fill.setColor(StudyWidgets.withAlpha(palette.muted, 0x55));
            }
            roundRect(canvas, cx - 8f * sx, dotY - 7f * s, cx + 8f * sx, dotY + 7f * s,
                    6f * s, fill);
        }
        stroke.setColor(palette.rule());
        canvas.drawLine(x + 25f * sx, top + 166f * sy, x + 365f * sx, top + 166f * sy, stroke);

        // Three real card-shaped skeletons matching the timetable timeline.
        final float listTop = top + 220f * sy;
        final float cardLeft = x + 91f * sx;
        final float cardRight = x + 365f * sx;
        final float cardHeight = 112f * sy;
        for (int i = 0; i < 3; i++) {
            final float cy = listTop + i * (cardHeight + 38f * sy);
            if (cy + cardHeight > usableBottom - 24f * sy) break;
            fill.setColor(StudyWidgets.withAlpha(palette.ink, palette.dark ? 0x10 : 0x12));
            roundRect(canvas, cardLeft, cy, cardRight, cy + cardHeight, 23f * s, fill);
            stroke.setColor(palette.rule());
            roundRect(canvas, cardLeft, cy, cardRight, cy + cardHeight, 23f * s, stroke);
            fill.setColor(StudyWidgets.withAlpha(palette.muted, 0x60));
            roundRect(canvas, cardLeft + 18f * sx, cy + 20f * sy,
                    cardLeft + 82f * sx, cy + 29f * sy, 4f * s, fill);
            fill.setColor(StudyWidgets.withAlpha(palette.ink, 0x24));
            roundRect(canvas, cardLeft + 18f * sx, cy + 42f * sy,
                    cardRight - (i == 1 ? 42f : 70f) * sx, cy + 62f * sy, 7f * s, fill);
            fill.setColor(StudyWidgets.withAlpha(palette.muted, 0x4A));
            roundRect(canvas, cardLeft + 18f * sx, cy + 76f * sy,
                    cardLeft + 126f * sx, cy + 85f * sy, 4f * s, fill);
            fill.setColor(StudyWidgets.withAlpha(palette.muted, 0x48));
            roundRect(canvas, x + 25f * sx, cy + 20f * sy,
                    x + 70f * sx, cy + 29f * sy, 4f * s, fill);
            roundRect(canvas, x + 79f * sx, cy + 28f * sy,
                    x + 87f * sx, cy + 41f * sy, 4f * s, fill);
        }
    }
}
