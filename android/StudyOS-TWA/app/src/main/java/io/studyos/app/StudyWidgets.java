// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import android.content.Context;
import android.content.res.ColorStateList;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.Drawable;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.InsetDrawable;
import android.graphics.drawable.StateListDrawable;
import android.text.TextUtils;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.FrameLayout;
import android.widget.ImageButton;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.TextView;

import androidx.annotation.Nullable;
import androidx.core.content.ContextCompat;

/**
 * Small view factory for the native StudyOS screens. Everything is built from the resolved
 * {@link StudyPalette} (day values/study_colors.xml, night values-night/study_colors.xml) so the shell-native
 * pages stay visually consistent with the paper / night-voyage design and never depend on the
 * platform default widget colours.
 */
final class StudyWidgets {

    static final String TAG_BACK = "studyos.back";
    static final String TAG_HEADER_ACTION = "studyos.headerAction";
    static final String TAG_HEADER_TITLE = "studyos.headerTitle";
    static final String TAG_ROW_LABEL = "studyos.rowLabel";
    static final String TAG_ROW_VALUE = "studyos.rowValue";

    static final float ROW_MIN_HEIGHT_DP = 64f;
    static final float TOUCH_DP = 48f;
    static final float PILL_HEIGHT_DP = 58f;

    private StudyWidgets() {}

    static int dp(Context context, float value) {
        return Math.round(value * context.getResources().getDisplayMetrics().density);
    }

    static int withAlpha(int color, int alpha) {
        return (color & 0x00FFFFFF) | ((Math.max(0, Math.min(255, alpha))) << 24);
    }

    static int blend(int from, int to, float amount) {
        float t = Math.max(0f, Math.min(1f, amount));
        int a = Math.round(Color.alpha(from) + (Color.alpha(to) - Color.alpha(from)) * t);
        int r = Math.round(Color.red(from) + (Color.red(to) - Color.red(from)) * t);
        int g = Math.round(Color.green(from) + (Color.green(to) - Color.green(from)) * t);
        int b = Math.round(Color.blue(from) + (Color.blue(to) - Color.blue(from)) * t);
        return Color.argb(a, r, g, b);
    }

    static GradientDrawable rounded(int fill, float radiusPx, int strokeWidthPx, int strokeColor) {
        GradientDrawable drawable = new GradientDrawable();
        drawable.setShape(GradientDrawable.RECTANGLE);
        drawable.setColor(fill);
        drawable.setCornerRadius(radiusPx);
        if (strokeWidthPx > 0) drawable.setStroke(strokeWidthPx, strokeColor);
        return drawable;
    }

    static StateListDrawable pressed(int normalFill, int pressedFill, float radiusPx,
                                     int strokeWidthPx, int strokeColor) {
        StateListDrawable states = new StateListDrawable();
        states.addState(new int[]{android.R.attr.state_pressed},
                rounded(pressedFill, radiusPx, strokeWidthPx, strokeColor));
        states.addState(new int[]{}, rounded(normalFill, radiusPx, strokeWidthPx, strokeColor));
        return states;
    }

    static TextView text(Context context, CharSequence text, float sp, int color, int style,
                         boolean serif) {
        TextView view = new TextView(context);
        view.setText(text);
        view.setTextSize(TypedValue.COMPLEX_UNIT_SP, sp);
        view.setTextColor(color);
        view.setIncludeFontPadding(false);
        if (serif) {
            view.setTypeface(Typeface.create("serif", style));
        } else {
            view.setTypeface(Typeface.create("sans-serif", style));
        }
        return view;
    }

    static TextView serifTitle(Context context, int color, float sp, CharSequence text) {
        TextView title = text(context, text, sp, color, Typeface.BOLD, true);
        title.setLetterSpacing(-0.025f);
        title.setLineSpacing(dp(context, 2f), 1f);
        return title;
    }

    static TextView wordmark(Context context, int color, float sp) {
        TextView wordmark = text(context, context.getString(R.string.study_brand), sp, color,
                Typeface.BOLD, false);
        wordmark.setLetterSpacing(-0.055f);
        wordmark.setMaxLines(1);
        return wordmark;
    }

    static ImageView icon(Context context, int drawableRes, int tint, float sizeDp) {
        ImageView view = new ImageView(context);
        view.setImageResource(drawableRes);
        view.setColorFilter(tint);
        view.setScaleType(ImageView.ScaleType.FIT_CENTER);
        view.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        view.setLayoutParams(new LinearLayout.LayoutParams(dp(context, sizeDp), dp(context, sizeDp)));
        return view;
    }

    /**
     * 48 dp touch target around a 42 dp circular visual, using the card fill + rim rule. The
     * content description is required so every icon-only control has a spoken name.
     */
    static ImageButton circleButton(Context context, StudyPalette palette, int iconRes,
                                    CharSequence contentDescription) {
        ImageButton button = new ImageButton(context);
        button.setImageResource(iconRes);
        button.setColorFilter(palette.ink);
        button.setScaleType(ImageView.ScaleType.CENTER_INSIDE);
        button.setPadding(0, 0, 0, 0);
        button.setMinimumWidth(0);
        button.setMinimumHeight(0);
        button.setContentDescription(contentDescription);
        button.setFocusable(true);
        button.setClickable(true);
        int touch = dp(context, TOUCH_DP);
        int inset = dp(context, 3f);
        StateListDrawable states = pressed(palette.card,
                blend(palette.card, palette.ink, 0.10f), touch / 2f, dp(context, 1f), palette.rim());
        button.setBackground(new InsetDrawable(states, inset, inset, inset, inset));
        button.setLayoutParams(new FrameLayout.LayoutParams(touch, touch));
        return button;
    }

    enum PillStyle { PRIMARY, GHOST, COMPACT }

    /**
     * Pill action: 58 dp tall for primary/ghost (design "主按钮高 58 dp"), 48 dp for compact
     * secondary actions. Text wraps and the pill grows instead of clipping at large font scales.
     */
    static TextView pillButton(Context context, StudyPalette palette, CharSequence label,
                               int iconRes, PillStyle style) {
        TextView button = new TextView(context);
        button.setText(label);
        button.setTextSize(TypedValue.COMPLEX_UNIT_SP, style == PillStyle.COMPACT ? 15f : 17f);
        button.setTypeface(Typeface.create("sans-serif", Typeface.BOLD));
        button.setGravity(Gravity.CENTER);
        button.setIncludeFontPadding(false);
        button.setFocusable(true);
        button.setClickable(true);
        boolean primary = style == PillStyle.PRIMARY;
        int textColor = primary ? palette.paper : palette.ink;
        button.setTextColor(textColor);
        button.setLineSpacing(dp(context, 2f), 1f);
        int height = style == PillStyle.COMPACT ? dp(context, TOUCH_DP) : dp(context, PILL_HEIGHT_DP);
        button.setMinHeight(height);
        button.setMinimumHeight(height);
        button.setPadding(dp(context, 20f), dp(context, 9f), dp(context, 20f), dp(context, 9f));
        float radius = style == PillStyle.COMPACT ? dp(context, 24f) : dp(context, 34f);
        int normal;
        int pressed;
        int strokeWidth;
        int strokeColor;
        if (primary) {
            normal = palette.ink;
            pressed = blend(palette.ink, palette.paper, 0.14f);
            strokeWidth = 0;
            strokeColor = Color.TRANSPARENT;
        } else if (style == PillStyle.GHOST) {
            normal = palette.card;
            pressed = blend(palette.card, palette.ink, 0.08f);
            strokeWidth = dp(context, 1f);
            strokeColor = palette.rim();
        } else {
            normal = palette.paper;
            pressed = blend(palette.paper, palette.ink, 0.08f);
            strokeWidth = dp(context, 1f);
            strokeColor = palette.rim();
        }
        button.setBackground(pressed(normal, pressed, radius, strokeWidth, strokeColor));
        if (iconRes != 0) {
            Drawable icon = ContextCompat.getDrawable(context, iconRes);
            if (icon != null) {
                icon = icon.mutate();
                int iconSize = dp(context, 21f);
                icon.setBounds(0, 0, iconSize, iconSize);
                icon.setTint(primary ? palette.primaryIcon() : palette.ink);
                button.setCompoundDrawablesRelative(icon, null, null, null);
                button.setCompoundDrawablePadding(dp(context, 10f));
            }
        }
        button.setLayoutParams(new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        return button;
    }

    /** Vertical card with the 26 dp radius, hairline rim and soft elevation from the design. */
    static LinearLayout card(Context context, StudyPalette palette) {
        LinearLayout card = new LinearLayout(context);
        card.setOrientation(LinearLayout.VERTICAL);
        card.setBackground(rounded(palette.card, dp(context, 26f), dp(context, 1f), palette.rim()));
        card.setElevation(dp(context, 1.5f));
        return card;
    }

    static View divider(Context context, StudyPalette palette) {
        View divider = new View(context);
        divider.setBackgroundColor(palette.rule());
        divider.setLayoutParams(new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(context, 0.6f))));
        return divider;
    }

    /** One status/settings row: accent icon, label, right value and optional chevron. */
    static LinearLayout row(Context context, StudyPalette palette, int iconRes,
                            CharSequence label, CharSequence value, boolean valueWarn,
                            boolean showChevron, int valueMaxWidthDp,
                            @Nullable View.OnClickListener onClick) {
        LinearLayout row = new LinearLayout(context);
        row.setOrientation(LinearLayout.HORIZONTAL);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setMinimumHeight(dp(context, ROW_MIN_HEIGHT_DP));
        row.setPadding(dp(context, 18f), dp(context, 10f), dp(context, 18f), dp(context, 10f));
        row.setBaselineAligned(false);

        ImageView leading = icon(context, iconRes, palette.emphasis, 21f);
        LinearLayout.LayoutParams iconParams = (LinearLayout.LayoutParams) leading.getLayoutParams();
        iconParams.setMarginEnd(dp(context, 12f));
        row.addView(leading);

        TextView labelView = text(context, label, 16f, palette.ink, Typeface.NORMAL, false);
        labelView.setTag(TAG_ROW_LABEL);
        labelView.setLayoutParams(new LinearLayout.LayoutParams(
                0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        labelView.setLineSpacing(dp(context, 2f), 1f);
        row.addView(labelView);

        if (!TextUtils.isEmpty(value)) {
            TextView valueView = text(context, value, 14f, valueWarn ? palette.emphasis : palette.muted,
                    Typeface.NORMAL, false);
            valueView.setTag(TAG_ROW_VALUE);
            valueView.setGravity(Gravity.END);
            valueView.setLineSpacing(dp(context, 2f), 1f);
            LinearLayout.LayoutParams valueParams = new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT);
            valueParams.setMarginStart(dp(context, 10f));
            valueView.setMaxWidth(dp(context, valueMaxWidthDp));
            row.addView(valueView, valueParams);
            if (showChevron) {
                ImageView chevron = icon(context, R.drawable.study_ic_chevron, palette.muted, 17f);
                LinearLayout.LayoutParams chevronParams = new LinearLayout.LayoutParams(
                        dp(context, 17f), dp(context, 17f));
                chevronParams.setMarginStart(dp(context, 6f));
                row.addView(chevron, chevronParams);
            }
        }
        if (onClick != null) {
            row.setClickable(true);
            row.setFocusable(true);
            row.setOnClickListener(onClick);
            row.setBackground(pressed(Color.TRANSPARENT, withAlpha(palette.ink, palette.dark ? 20 : 12),
                    dp(context, 20f), 0, Color.TRANSPARENT));
        }
        return row;
    }

    @Nullable
    static TextView rowValue(LinearLayout row) {
        View value = row.findViewWithTag(TAG_ROW_VALUE);
        return value instanceof TextView ? (TextView) value : null;
    }

    /**
     * Top bar: circular back on the start side, centred StudyOS wordmark and an optional circular
     * action on the end side. Height 54 dp; the overlay parent adds the status-bar inset.
     */
    static FrameLayout headerBar(Context context, StudyPalette palette, int rightIconRes,
                                 @Nullable CharSequence rightDescription,
                                 @Nullable View.OnClickListener onRight,
                                 View.OnClickListener onBack) {
        FrameLayout bar = new FrameLayout(context);
        bar.setLayoutParams(new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, dp(context, 54f)));

        ImageButton back = circleButton(context, palette, R.drawable.study_ic_back,
                context.getString(R.string.study_back));
        back.setTag(TAG_BACK);
        back.setOnClickListener(onBack);
        FrameLayout.LayoutParams backParams = new FrameLayout.LayoutParams(
                dp(context, TOUCH_DP), dp(context, TOUCH_DP), Gravity.START | Gravity.CENTER_VERTICAL);
        bar.addView(back, backParams);

        TextView title = wordmark(context, palette.ink, 18f);
        title.setTag(TAG_HEADER_TITLE);
        title.setGravity(Gravity.CENTER);
        FrameLayout.LayoutParams titleParams = new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT,
                Gravity.CENTER);
        titleParams.leftMargin = dp(context, 60f);
        titleParams.rightMargin = dp(context, 60f);
        bar.addView(title, titleParams);

        if (rightIconRes != 0 && onRight != null) {
            ImageButton action = circleButton(context, palette, rightIconRes,
                    rightDescription == null ? "" : rightDescription);
            action.setTag(TAG_HEADER_ACTION);
            action.setOnClickListener(onRight);
            FrameLayout.LayoutParams actionParams = new FrameLayout.LayoutParams(
                    dp(context, TOUCH_DP), dp(context, TOUCH_DP), Gravity.END | Gravity.CENTER_VERTICAL);
            bar.addView(action, actionParams);
        }
        return bar;
    }
}
