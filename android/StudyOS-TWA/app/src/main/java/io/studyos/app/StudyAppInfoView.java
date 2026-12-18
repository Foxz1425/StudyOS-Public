// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import android.content.Context;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.FrameLayout;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

import androidx.annotation.Nullable;
import androidx.core.view.ViewCompat;

/**
 * Native "应用信息" overlay with three in-place pages: the main card, the real
 * version/connection details and the display refresh-rate details. Back steps to the main page
 * before the host closes the overlay.
 */
public final class StudyAppInfoView extends FrameLayout {

    public interface Listener {
        void onClose();
        void onOpenReminders();
        void onOpenStartup();
        void onReplaySplash();
        void onRefreshRequested();
        void onChangeServer();
    }

    public static final int CONNECTION_UNKNOWN = 0;
    public static final int CONNECTION_CONNECTED = 1;
    public static final int CONNECTION_FAILED = 2;

    /** Values the host reads from the package, WebView and the site version endpoint. */
    public static final class VersionInfo {
        public CharSequence appVersion = "";
        public CharSequence webViewVersion = "";
        @Nullable public String siteVersion;
        public int connection = CONNECTION_UNKNOWN;
        public long lastCheckedAt;
        public boolean checking;
        public long nowMs;
    }

    private enum Page { MAIN, VERSION, RATES }

    private final FrameLayout headerWrap;
    private final ScrollView scroll;
    private final LinearLayout pageContent;
    private StudyPalette palette;
    private Listener listener;
    private Page page = Page.MAIN;
    private VersionInfo versionInfo = new VersionInfo();
    private float[] supportedRates = new float[0];
    private float currentRateHz;
    private CharSequence startupSummary = "";
    private CharSequence serverOrigin = "";
    private boolean startupWarn = true;
    private int insetTopPx;
    private int insetBottomPx;

    private TextView startupRowValue;
    private TextView versionAppValue;
    private TextView versionWebValue;
    private TextView versionSiteValue;
    private TextView versionConnValue;
    private TextView versionCheckedValue;
    private TextView versionRefreshButton;

    public StudyAppInfoView(Context context, StudyPalette palette) {
        super(context);
        this.palette = palette;
        setClickable(true);
        setFocusable(true);
        setVisibility(GONE);

        LinearLayout column = new LinearLayout(context);
        column.setOrientation(LinearLayout.VERTICAL);
        addView(column, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));

        headerWrap = new FrameLayout(context);
        headerWrap.setPadding(dp(16f), 0, dp(16f), 0);
        column.addView(headerWrap, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));

        scroll = new ScrollView(context);
        scroll.setFillViewport(true);
        scroll.setClipToPadding(false);
        scroll.setVerticalScrollBarEnabled(false);
        scroll.setOverScrollMode(View.OVER_SCROLL_IF_CONTENT_SCROLLS);
        column.addView(scroll, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f));

        pageContent = new LinearLayout(context);
        pageContent.setOrientation(LinearLayout.VERTICAL);
        pageContent.setPadding(dp(24f), dp(4f), dp(24f), dp(16f));
        scroll.addView(pageContent, new ScrollView.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));

        applyPalette(palette);
    }

    private Context context() {
        return getContext();
    }

    private int dp(float value) {
        return StudyWidgets.dp(getContext(), value);
    }

    // ------------------------------------------------------------------ host API

    public void setListener(Listener listener) {
        this.listener = listener;
    }

    public void show() {
        page = Page.MAIN;
        setVisibility(VISIBLE);
        setAlpha(1f);
        renderAll();
        scroll.scrollTo(0, 0);
        bringToFront();
    }

    public void hide() {
        setVisibility(GONE);
    }

    public boolean isShowing() {
        return getVisibility() == VISIBLE;
    }

    /** Returns true when the overlay consumed back (stepped from a detail page to the main page). */
    public boolean handleBack() {
        if (page != Page.MAIN) {
            page = Page.MAIN;
            renderAll();
            scroll.scrollTo(0, 0);
            return true;
        }
        return false;
    }

    public void applyPalette(StudyPalette next) {
        this.palette = next;
        setBackgroundColor(next.paper);
        if (getVisibility() == VISIBLE) renderAll();
    }

    public void setSafeInsets(int topPx, int bottomPx) {
        insetTopPx = Math.max(0, topPx);
        insetBottomPx = Math.max(0, bottomPx);
        headerWrap.setPadding(dp(16f), insetTopPx + dp(4f), dp(16f), 0);
        scroll.setPadding(0, 0, 0, insetBottomPx + dp(24f));
    }

    public void setVersionInfo(VersionInfo info) {
        this.versionInfo = info == null ? new VersionInfo() : info;
        if (page == Page.VERSION && versionRefreshButton != null) updateVersionRows();
    }

    public void setStartupSummary(CharSequence value, boolean warn) {
        this.startupSummary = value == null ? "" : value;
        this.startupWarn = warn;
        if (startupRowValue != null) {
            startupRowValue.setText(startupSummary);
            startupRowValue.setTextColor(warn ? palette.emphasis : palette.muted);
        }
    }

    public void setServerOrigin(CharSequence value) {
        CharSequence next = value == null ? "" : value;
        if (serverOrigin.toString().equals(next.toString())) {
            serverOrigin = next;
            return;
        }
        this.serverOrigin = next;
        if (page == Page.MAIN && getVisibility() == VISIBLE) renderAll();
    }

    /** Real display modes reported by the platform, used on the 刷新率 detail page. */
    public void setDisplayRates(float[] supported, float currentHz) {
        this.supportedRates = supported == null ? new float[0] : supported;
        this.currentRateHz = currentHz;
        if (page == Page.RATES && getVisibility() == VISIBLE) renderAll();
    }

    // ------------------------------------------------------------------ rendering

    private void renderAll() {
        headerWrap.removeAllViews();
        int rightIcon = page == Page.RATES ? 0 : R.drawable.study_ic_sync;
        CharSequence rightDesc = page == Page.RATES ? null
                : context().getString(R.string.study_refresh_content_desc);
        View.OnClickListener onRight = page == Page.RATES ? null
                : v -> { if (listener != null) listener.onRefreshRequested(); };
        View.OnClickListener onBack = v -> {
            if (page != Page.MAIN) {
                page = Page.MAIN;
                renderAll();
                scroll.scrollTo(0, 0);
            } else if (listener != null) {
                listener.onClose();
            }
        };
        FrameLayout bar = StudyWidgets.headerBar(context(), palette, rightIcon, rightDesc, onRight, onBack);
        headerWrap.addView(bar, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, dp(54f)));

        pageContent.removeAllViews();
        startupRowValue = null;
        versionAppValue = null;
        versionWebValue = null;
        versionSiteValue = null;
        versionConnValue = null;
        versionCheckedValue = null;
        versionRefreshButton = null;
        switch (page) {
            case VERSION:
                buildVersionPage();
                break;
            case RATES:
                buildRatesPage();
                break;
            case MAIN:
            default:
                buildMainPage();
                break;
        }
    }

    private LinearLayout.LayoutParams matchWrap(int topMarginDp) {
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        params.topMargin = dp(topMarginDp);
        return params;
    }

    private void addHeading(int titleRes, int trailingRes) {
        LinearLayout block = new LinearLayout(context());
        block.setOrientation(LinearLayout.VERTICAL);
        LinearLayout row = new LinearLayout(context());
        row.setOrientation(LinearLayout.HORIZONTAL);
        row.setGravity(Gravity.BOTTOM);
        TextView title = StudyWidgets.serifTitle(context(), palette.ink, 38f,
                context().getString(titleRes));
        ViewCompat.setAccessibilityHeading(title, true);
        row.addView(title, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        if (trailingRes != 0) {
            TextView trailing = StudyWidgets.text(context(), context().getString(trailingRes),
                    15f, palette.muted, Typeface.NORMAL, false);
            trailing.setGravity(Gravity.END);
            LinearLayout.LayoutParams trailingParams = new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT);
            trailingParams.setMarginStart(dp(12f));
            trailingParams.bottomMargin = dp(6f);
            row.addView(trailing, trailingParams);
        }
        block.addView(row, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        View divider = StudyWidgets.divider(context(), palette);
        LinearLayout.LayoutParams dividerParams = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(0.6f)));
        dividerParams.topMargin = dp(16f);
        block.addView(divider, dividerParams);
        pageContent.addView(block, matchWrap(16));
    }

    private LinearLayout addRow(LinearLayout card, int iconRes, int labelRes, CharSequence value,
                                boolean warn, boolean chevron, int valueMaxWidthDp,
                                @Nullable View.OnClickListener onClick) {
        LinearLayout row = StudyWidgets.row(context(), palette, iconRes,
                context().getString(labelRes), value, warn, chevron, valueMaxWidthDp, onClick);
        card.addView(row, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        return row;
    }

    private ImageView logoView(int sizeDp) {
        ImageView logo = new ImageView(context());
        logo.setImageResource(R.drawable.study_logo);
        logo.setScaleType(ImageView.ScaleType.FIT_CENTER);
        logo.setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
        if (palette.dark) {
            GradientDrawable rim = StudyWidgets.rounded(Color.TRANSPARENT,
                    dp(sizeDp * 25.2f / 98f), dp(1.5f), 0x4AE6C49D);
            logo.setBackground(rim);
        }
        return logo;
    }

    private void addNote(int res) {
        TextView note = StudyWidgets.text(context(), context().getString(res), 14f, palette.muted,
                Typeface.NORMAL, false);
        note.setLineSpacing(dp(4f), 1f);
        note.setPadding(dp(2f), 0, dp(2f), 0);
        pageContent.addView(note, matchWrap(18));
    }

    // ------------------------------------------------------------------ main page

    private void buildMainPage() {
        addHeading(R.string.study_app_info_title, R.string.study_app_info_platform);

        LinearLayout identity = new LinearLayout(context());
        identity.setOrientation(LinearLayout.HORIZONTAL);
        identity.setGravity(Gravity.CENTER_VERTICAL);
        ImageView logo = logoView(68);
        identity.addView(logo, new LinearLayout.LayoutParams(dp(68f), dp(68f)));
        LinearLayout texts = new LinearLayout(context());
        texts.setOrientation(LinearLayout.VERTICAL);
        LinearLayout.LayoutParams textsParams = new LinearLayout.LayoutParams(
                0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f);
        textsParams.setMarginStart(dp(18f));
        identity.addView(texts, textsParams);
        TextView word = StudyWidgets.wordmark(context(), palette.ink, 23f);
        texts.addView(word);
        TextView version = StudyWidgets.text(context(), versionInfo.appVersion, 13f, palette.muted,
                Typeface.NORMAL, false);
        LinearLayout.LayoutParams versionParams = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        versionParams.topMargin = dp(4f);
        texts.addView(version, versionParams);
        pageContent.addView(identity, matchWrap(26));

        LinearLayout card = StudyWidgets.card(context(), palette);
        addRow(card, R.drawable.study_ic_info, R.string.study_row_version,
                context().getString(R.string.study_row_version_value), false, true, 130,
                v -> {
                    page = Page.VERSION;
                    renderAll();
                    scroll.scrollTo(0, 0);
                });
        card.addView(StudyWidgets.divider(context(), palette), new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(0.6f))));
        addRow(card, R.drawable.study_ic_sync, R.string.study_row_server,
                serverOrigin, false, true, 170,
                v -> { if (listener != null) listener.onChangeServer(); });
        card.addView(StudyWidgets.divider(context(), palette), new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(0.6f))));
        addRow(card, R.drawable.study_ic_bell, R.string.study_row_reminders,
                context().getString(R.string.study_row_reminders_value), false, true, 130,
                v -> { if (listener != null) listener.onOpenReminders(); });
        card.addView(StudyWidgets.divider(context(), palette), new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(0.6f))));
        LinearLayout startupRow = addRow(card, R.drawable.study_ic_sync,
                R.string.study_row_startup_background, startupSummary, startupWarn, true, 130,
                v -> { if (listener != null) listener.onOpenStartup(); });
        startupRowValue = StudyWidgets.rowValue(startupRow);
        card.addView(StudyWidgets.divider(context(), palette), new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(0.6f))));
        addRow(card, R.drawable.study_ic_phone, R.string.study_row_refresh_rate,
                context().getString(R.string.study_row_refresh_rate_value), false, true, 130,
                v -> {
                    page = Page.RATES;
                    renderAll();
                    scroll.scrollTo(0, 0);
                });
        pageContent.addView(card, matchWrap(26));

        addNote(R.string.study_info_motion_note);

        TextView replay = StudyWidgets.pillButton(context(), palette,
                context().getString(R.string.study_replay_splash), 0, StudyWidgets.PillStyle.GHOST);
        replay.setOnClickListener(v -> { if (listener != null) listener.onReplaySplash(); });
        LinearLayout.LayoutParams replayParams = matchWrap(28);
        replayParams.bottomMargin = dp(8f);
        pageContent.addView(replay, replayParams);
    }

    // ------------------------------------------------------------------ version / connection page

    private void buildVersionPage() {
        addHeading(R.string.study_version_page_title, 0);
        LinearLayout card = StudyWidgets.card(context(), palette);
        String placeholder = context().getString(R.string.study_value_unknown);
        LinearLayout row = addRow(card, R.drawable.study_ic_info, R.string.study_row_app_version,
                placeholder, false, false, 190, null);
        versionAppValue = StudyWidgets.rowValue(row);
        card.addView(StudyWidgets.divider(context(), palette), new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(0.6f))));
        row = addRow(card, R.drawable.study_ic_phone, R.string.study_row_webview_version,
                placeholder, false, false, 190, null);
        versionWebValue = StudyWidgets.rowValue(row);
        card.addView(StudyWidgets.divider(context(), palette), new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(0.6f))));
        row = addRow(card, R.drawable.study_ic_sync, R.string.study_row_site_version,
                placeholder, false, false, 190, null);
        versionSiteValue = StudyWidgets.rowValue(row);
        card.addView(StudyWidgets.divider(context(), palette), new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(0.6f))));
        row = addRow(card, R.drawable.study_ic_info, R.string.study_row_connection,
                placeholder, false, false, 190, null);
        versionConnValue = StudyWidgets.rowValue(row);
        card.addView(StudyWidgets.divider(context(), palette), new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(0.6f))));
        row = addRow(card, R.drawable.study_ic_clock, R.string.study_row_last_checked,
                placeholder, false, false, 190, null);
        versionCheckedValue = StudyWidgets.rowValue(row);
        pageContent.addView(card, matchWrap(22));

        addNote(R.string.study_version_note);

        versionRefreshButton = StudyWidgets.pillButton(context(), palette,
                context().getString(R.string.study_recheck), R.drawable.study_ic_sync,
                StudyWidgets.PillStyle.PRIMARY);
        versionRefreshButton.setOnClickListener(v -> {
            if (listener != null) listener.onRefreshRequested();
        });
        pageContent.addView(versionRefreshButton, matchWrap(26));
        updateVersionRows();
    }

    private void updateVersionRows() {
        Context c = context();
        String unknown = c.getString(R.string.study_value_unknown);
        if (versionAppValue != null) {
            CharSequence app = versionInfo.appVersion;
            versionAppValue.setText(app == null || app.length() == 0 ? unknown : app);
        }
        if (versionWebValue != null) {
            CharSequence web = versionInfo.webViewVersion;
            versionWebValue.setText(web == null || web.length() == 0 ? unknown : web);
        }
        if (versionSiteValue != null) {
            String site = versionInfo.siteVersion;
            versionSiteValue.setText(site == null || site.trim().isEmpty() ? unknown : site.trim());
        }
        if (versionConnValue != null) {
            int res;
            int color;
            if (versionInfo.connection == CONNECTION_CONNECTED) {
                res = R.string.study_connection_connected;
                color = palette.ink;
            } else if (versionInfo.connection == CONNECTION_FAILED) {
                res = R.string.study_connection_failed;
                color = palette.emphasis;
            } else {
                res = R.string.study_value_unknown;
                color = palette.muted;
            }
            versionConnValue.setText(res);
            versionConnValue.setTextColor(color);
        }
        if (versionCheckedValue != null) {
            versionCheckedValue.setText(versionInfo.lastCheckedAt > 0L
                    ? StudyStatusText.formatBeijing(versionInfo.lastCheckedAt, versionInfo.nowMs)
                    : c.getString(R.string.study_not_checked));
        }
        if (versionRefreshButton != null) {
            boolean checking = versionInfo.checking;
            versionRefreshButton.setText(checking ? R.string.study_checking : R.string.study_recheck);
            versionRefreshButton.setEnabled(!checking);
            versionRefreshButton.setAlpha(checking ? 0.6f : 1f);
        }
    }

    // ------------------------------------------------------------------ refresh rate page

    private void buildRatesPage() {
        addHeading(R.string.study_rate_page_title, R.string.study_row_refresh_rate_value);
        Context c = context();
        String unknown = c.getString(R.string.study_value_unknown);
        String current = currentRateHz > 0f
                ? c.getString(R.string.study_rate_hz, StudyDisplayRates.formatRate(currentRateHz))
                : unknown;
        float[] rates = StudyDisplayRates.uniqueSortedRates(supportedRates);
        String supported = rates.length == 0 ? unknown
                : c.getString(R.string.study_rate_hz, StudyDisplayRates.formatRateList(rates));

        LinearLayout card = StudyWidgets.card(context(), palette);
        addRow(card, R.drawable.study_ic_phone, R.string.study_row_current_mode,
                current, false, false, 190, null);
        card.addView(StudyWidgets.divider(context(), palette), new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(0.6f))));
        addRow(card, R.drawable.study_ic_info, R.string.study_row_supported_rates,
                supported, false, false, 190, null);
        pageContent.addView(card, matchWrap(22));
        addNote(R.string.study_rate_note);
    }
}
