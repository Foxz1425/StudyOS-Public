// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import android.content.Context;
import android.graphics.Typeface;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.FrameLayout;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

import androidx.core.view.ViewCompat;

/**
 * Native loading-failure / session screen. Works fully offline and on the paper (day) or warm
 * night palette: centred 51 dp icon, serif title, explanatory copy and a 58 dp primary pill.
 * The content sits in a fill-viewport ScrollView so 360 dp width, 125% and large system fonts
 * never clip the action.
 */
public final class StudyErrorView extends FrameLayout {

    public interface Listener {
        void onAction(StudyErrorPolicy.Kind kind, boolean expiredSession);
    }

    private final ScrollView scroll;
    private final LinearLayout content;
    private final ImageView icon;
    private final TextView title;
    private final TextView message;
    private final LinearLayout buttonBox;
    private StudyPalette palette;
    private StudyErrorPolicy.Kind kind = StudyErrorPolicy.Kind.GENERIC;
    private boolean expiredSession;
    private Listener listener;

    public StudyErrorView(Context context, StudyPalette palette) {
        super(context);
        this.palette = palette;
        setClickable(true);
        setFocusable(true);
        setVisibility(GONE);

        scroll = new ScrollView(context);
        scroll.setFillViewport(true);
        scroll.setClipToPadding(false);
        scroll.setVerticalScrollBarEnabled(false);
        scroll.setOverScrollMode(View.OVER_SCROLL_IF_CONTENT_SCROLLS);
        addView(scroll, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));

        content = new LinearLayout(context);
        content.setOrientation(LinearLayout.VERTICAL);
        content.setGravity(Gravity.CENTER_VERTICAL | Gravity.CENTER_HORIZONTAL);
        content.setPadding(dp(28f), dp(24f), dp(28f), dp(24f));
        scroll.addView(content, new ScrollView.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));

        icon = new ImageView(context);
        icon.setScaleType(ImageView.ScaleType.FIT_CENTER);
        icon.setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
        LinearLayout.LayoutParams iconParams = new LinearLayout.LayoutParams(dp(51f), dp(51f));
        iconParams.gravity = Gravity.CENTER_HORIZONTAL;
        content.addView(icon, iconParams);

        title = StudyWidgets.serifTitle(context, palette.ink, 34f, "");
        title.setGravity(Gravity.CENTER);
        title.setAccessibilityLiveRegion(ACCESSIBILITY_LIVE_REGION_POLITE);
        ViewCompat.setAccessibilityHeading(title, true);
        LinearLayout.LayoutParams titleParams = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        titleParams.topMargin = dp(25f);
        content.addView(title, titleParams);

        message = StudyWidgets.text(context, "", 16f, palette.muted, Typeface.NORMAL, false);
        message.setGravity(Gravity.CENTER);
        message.setLineSpacing(dp(6f), 1f);
        LinearLayout.LayoutParams messageParams = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        messageParams.topMargin = dp(13f);
        content.addView(message, messageParams);

        buttonBox = new LinearLayout(context);
        buttonBox.setOrientation(LinearLayout.VERTICAL);
        LinearLayout.LayoutParams buttonParams = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        buttonParams.topMargin = dp(34f);
        content.addView(buttonBox, buttonParams);

        applyPalette(palette);
    }

    private int dp(float value) {
        return StudyWidgets.dp(getContext(), value);
    }

    public void applyPalette(StudyPalette next) {
        this.palette = next;
        setBackgroundColor(next.paper);
        icon.setColorFilter(next.mainString);
        title.setTextColor(next.ink);
        message.setTextColor(next.muted);
        if (getVisibility() == VISIBLE) renderAction();
    }

    public void setSafeInsets(int topPx, int bottomPx) {
        scroll.setPadding(0, Math.max(0, topPx), 0, Math.max(0, bottomPx));
    }

    public boolean isShowing() {
        return getVisibility() == VISIBLE;
    }

    public StudyErrorPolicy.Kind kind() {
        return kind;
    }

    public void show(StudyErrorPolicy.Kind errorKind, boolean expired, StudyPalette next,
                     Listener actionListener) {
        this.kind = errorKind == null ? StudyErrorPolicy.Kind.GENERIC : errorKind;
        this.expiredSession = expired;
        this.listener = actionListener;
        applyPalette(next);
        bindText();
        renderAction();
        setVisibility(VISIBLE);
        setAlpha(1f);
        scroll.scrollTo(0, 0);
        bringToFront();
    }

    public void hide() {
        setVisibility(GONE);
        listener = null;
    }

    private void bindText() {
        boolean login = kind == StudyErrorPolicy.Kind.LOGIN_EXPIRED
                || kind == StudyErrorPolicy.Kind.LOGIN_REQUIRED;
        if (login) {
            boolean expired = kind == StudyErrorPolicy.Kind.LOGIN_EXPIRED || expiredSession;
            icon.setImageResource(R.drawable.study_ic_lock);
            title.setText(expired ? R.string.study_login_expired_title
                    : R.string.study_login_needed_title);
            message.setText(expired ? R.string.study_login_expired_message
                    : R.string.study_login_needed_message);
            return;
        }
        switch (kind) {
            case TLS:
                icon.setImageResource(R.drawable.study_ic_lock);
                title.setText(R.string.study_error_tls_title);
                message.setText(R.string.study_error_tls_message);
                break;
            case TIMEOUT:
                icon.setImageResource(R.drawable.study_ic_wifi_off);
                title.setText(R.string.study_error_timeout_title);
                message.setText(R.string.study_error_timeout_message);
                break;
            case NO_NETWORK:
                icon.setImageResource(R.drawable.study_ic_wifi_off);
                title.setText(R.string.study_error_no_network_title);
                message.setText(R.string.study_error_no_network_message);
                break;
            case GENERIC:
            default:
                icon.setImageResource(R.drawable.study_ic_wifi_off);
                title.setText(R.string.study_error_generic_title);
                message.setText(R.string.study_error_generic_message);
                break;
        }
    }

    private void renderAction() {
        buttonBox.removeAllViews();
        boolean login = kind == StudyErrorPolicy.Kind.LOGIN_EXPIRED
                || kind == StudyErrorPolicy.Kind.LOGIN_REQUIRED;
        TextView action = StudyWidgets.pillButton(getContext(), palette,
                getContext().getString(login ? R.string.study_login_action : R.string.study_error_retry),
                login ? R.drawable.study_ic_go : R.drawable.study_ic_sync,
                StudyWidgets.PillStyle.PRIMARY);
        action.setOnClickListener(v -> {
            if (listener != null) listener.onAction(kind, expiredSession);
        });
        buttonBox.addView(action);
    }
}
