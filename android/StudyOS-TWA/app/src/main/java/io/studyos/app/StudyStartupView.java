// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import android.content.Context;
import android.content.res.ColorStateList;
import android.graphics.Typeface;
import android.text.SpannableStringBuilder;
import android.text.Spanned;
import android.text.style.ForegroundColorSpan;
import android.text.style.StyleSpan;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.Switch;
import android.widget.TextView;

import androidx.annotation.Nullable;
import androidx.core.view.ViewCompat;

import java.util.Map;

import io.studyos.app.bells.ReminderTestScheduler;
import io.studyos.app.bells.ReminderPermissions;
import io.studyos.app.bells.ReminderType;
import io.studyos.app.coreonly.reminders.ClassroomLiveActivity;

/**
 * Native "启动与后台" overlay. Shows live values from
 * {@code ReminderIntegration.shellStatus(context, now)}: background scheduling state, last sync /
 * coverage, last restore record and test status. ColorOS has no public read API for autostart, so
 * that row only opens the system app-details page and the copy says it must be checked manually;
 * "重启后恢复" always stays "待验证". A compact real test card uses the same real notification
 * channel/IDs as the web page, so stage-2 phone checks do not depend on a deployed new Web page.
 */
public final class StudyStartupView extends FrameLayout {

    public interface Listener {
        void onClose();
        void onOpenAppInfo();
        void onOpenSystemSettings();
        void onOpenReminders();
        void onSyncNow();
        void onTestChanged();
    }

    private final FrameLayout headerWrap;
    private final ScrollView scroll;
    private final LinearLayout pageContent;
    private StudyPalette palette;
    private Listener listener;
    private int insetTopPx;
    private int insetBottomPx;

    private StudyReminderStatus lastStatus;
    private boolean lastNetworkAvailable = true;
    private long lastNowMs;
    private boolean hasRefreshed;

    private TextView backgroundRowValue;
    private TextView accessNotificationValue;
    private TextView accessExactAlarmValue;
    private TextView testStatusValue;
    private TextView testCancelButton;
    private TextView testInstantButton;
    private TextView testDelayedButton;
    private TextView syncFeedbackView;
    private LinearLayout statusBox;
    @Nullable private Integer testFeedbackRes;

    private boolean syncWaiting;
    private long syncDeadlineMs;
    private Long baselineSyncedAt;
    private Long baselineCoverageEnd;
    private Long baselineLastSuccessAt;
    private int syncFeedbackRes;

    public StudyStartupView(Context context, StudyPalette palette) {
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

        setBackgroundColor(palette.paper);
    }

    private Context context() {
        return getContext();
    }

    private int dp(float value) {
        return StudyWidgets.dp(getContext(), value);
    }

    private LinearLayout.LayoutParams matchWrap(int topMarginDp) {
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        params.topMargin = dp(topMarginDp);
        return params;
    }

    // ------------------------------------------------------------------ host API

    public void setListener(Listener listener) {
        this.listener = listener;
    }

    public void show() {
        setVisibility(VISIBLE);
        setAlpha(1f);
        renderStatic();
        scroll.scrollTo(0, 0);
        bringToFront();
    }

    public void hide() {
        setVisibility(GONE);
    }

    public boolean isShowing() {
        return getVisibility() == VISIBLE;
    }

    public void applyPalette(StudyPalette next) {
        this.palette = next;
        setBackgroundColor(next.paper);
        if (getVisibility() == VISIBLE) renderStatic();
    }

    public void setSafeInsets(int topPx, int bottomPx) {
        insetTopPx = Math.max(0, topPx);
        insetBottomPx = Math.max(0, bottomPx);
        headerWrap.setPadding(dp(16f), insetTopPx + dp(4f), dp(16f), 0);
        scroll.setPadding(0, 0, 0, insetBottomPx + dp(24f));
    }

    /** Live shell status from ReminderIntegration.shellStatus(context, now). */
    public void refresh(@Nullable Map<String, Object> shellStatus, boolean networkAvailable, long nowMs) {
        lastStatus = StudyReminderStatus.from(shellStatus);
        lastNetworkAvailable = networkAvailable;
        lastNowMs = nowMs;
        hasRefreshed = true;
        if (syncWaiting) {
            if (syncAdvanced(lastStatus)) {
                syncWaiting = false;
                syncFeedbackRes = R.string.study_sync_received;
            } else if (nowMs >= syncDeadlineMs) {
                syncWaiting = false;
                syncFeedbackRes = R.string.study_sync_not_received;
            }
        }
        if (getVisibility() == VISIBLE) updateDynamic();
    }

    /** Called by the host right before it asks ReminderIntegration.onForeground() to sync. */
    public void beginSyncRequest(long nowMs) {
        StudyReminderStatus status = lastStatus == null
                ? StudyReminderStatus.from(null) : lastStatus;
        baselineSyncedAt = status.syncedAt;
        baselineCoverageEnd = status.coverageEnd;
        baselineLastSuccessAt = status.lastSuccessAt;
        syncWaiting = true;
        syncDeadlineMs = nowMs + StudyMotion.SYNC_REQUEST_TIMEOUT_MS;
        syncFeedbackRes = R.string.study_sync_requested;
        updateSyncFeedback();
    }

    private static boolean same(Long a, Long b) {
        return a == null ? b == null : a.equals(b);
    }

    private boolean syncAdvanced(StudyReminderStatus status) {
        return !same(baselineSyncedAt, status.syncedAt)
                || !same(baselineCoverageEnd, status.coverageEnd)
                || !same(baselineLastSuccessAt, status.lastSuccessAt);
    }

    // ------------------------------------------------------------------ static structure

    private void renderStatic() {
        headerWrap.removeAllViews();
        View.OnClickListener onBack = v -> { if (listener != null) listener.onClose(); };
        View.OnClickListener onInfo = v -> { if (listener != null) listener.onOpenAppInfo(); };
        FrameLayout bar = StudyWidgets.headerBar(context(), palette, R.drawable.study_ic_info,
                context().getString(R.string.study_app_info_content_desc), onInfo, onBack);
        headerWrap.addView(bar, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, dp(54f)));

        pageContent.removeAllViews();
        backgroundRowValue = null;
        accessNotificationValue = null;
        accessExactAlarmValue = null;
        testStatusValue = null;
        testCancelButton = null;
        testInstantButton = null;
        testDelayedButton = null;
        syncFeedbackView = null;
        statusBox = null;

        // Heading + "本机" badge.
        LinearLayout headingBlock = new LinearLayout(context());
        headingBlock.setOrientation(LinearLayout.VERTICAL);
        LinearLayout headingRow = new LinearLayout(context());
        headingRow.setOrientation(LinearLayout.HORIZONTAL);
        headingRow.setGravity(Gravity.BOTTOM);
        TextView title = StudyWidgets.serifTitle(context(), palette.ink, 38f,
                context().getString(R.string.study_startup_title));
        ViewCompat.setAccessibilityHeading(title, true);
        headingRow.addView(title, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        TextView badge = StudyWidgets.text(context(), context().getString(R.string.study_startup_badge),
                15f, palette.muted, Typeface.NORMAL, false);
        LinearLayout.LayoutParams badgeParams = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        badgeParams.setMarginStart(dp(12f));
        badgeParams.bottomMargin = dp(6f);
        headingRow.addView(badge, badgeParams);
        headingBlock.addView(headingRow);
        View headingDivider = StudyWidgets.divider(context(), palette);
        LinearLayout.LayoutParams headingDividerParams = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(0.6f)));
        headingDividerParams.topMargin = dp(16f);
        headingBlock.addView(headingDivider, headingDividerParams);
        pageContent.addView(headingBlock, matchWrap(16));

        TextView copy = StudyWidgets.text(context(),
                context().getString(R.string.study_copy_auto_restore), 16f, palette.muted,
                Typeface.NORMAL, false);
        copy.setLineSpacing(dp(5f), 1f);
        pageContent.addView(copy, matchWrap(20));

        LinearLayout card = StudyWidgets.card(context(), palette);
        card.addView(StudyWidgets.row(context(), palette, R.drawable.study_ic_sync,
                context().getString(R.string.study_row_autostart),
                context().getString(R.string.study_row_autostart_value), true, true, 150,
                v -> { if (listener != null) listener.onOpenSystemSettings(); }),
                new LinearLayout.LayoutParams(
                        ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        card.addView(StudyWidgets.divider(context(), palette), new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(0.6f))));
        LinearLayout backgroundRow = StudyWidgets.row(context(), palette, R.drawable.study_ic_clock,
                context().getString(R.string.study_row_background_sync),
                context().getString(R.string.study_value_unknown), true, true, 150,
                v -> { if (listener != null) listener.onOpenReminders(); });
        backgroundRowValue = StudyWidgets.rowValue(backgroundRow);
        card.addView(backgroundRow, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        card.addView(StudyWidgets.divider(context(), palette), new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(0.6f))));
        card.addView(StudyWidgets.row(context(), palette, R.drawable.study_ic_phone,
                context().getString(R.string.study_row_restore),
                context().getString(R.string.study_row_restore_value), true, false, 150, null),
                new LinearLayout.LayoutParams(
                        ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        pageContent.addView(card, matchWrap(22));

        // Optional classroom live activity. Default off; the user must enable it explicitly.
        LinearLayout liveCard = StudyWidgets.card(context(), palette);
        LinearLayout liveRow = new LinearLayout(context());
        liveRow.setOrientation(LinearLayout.HORIZONTAL);
        liveRow.setGravity(Gravity.CENTER_VERTICAL);
        liveRow.setPadding(dp(18f), dp(14f), dp(12f), dp(14f));
        LinearLayout liveText = new LinearLayout(context());
        liveText.setOrientation(LinearLayout.VERTICAL);
        TextView liveTitle = StudyWidgets.text(context(),
                context().getString(R.string.study_live_class_title),
                15f, palette.ink, Typeface.BOLD, false);
        liveText.addView(liveTitle);
        TextView liveDesc = StudyWidgets.text(context(),
                context().getString(R.string.study_live_class_desc),
                12.5f, palette.muted, Typeface.NORMAL, false);
        liveDesc.setLineSpacing(dp(3f), 1f);
        liveText.addView(liveDesc, matchWrap(4));
        liveRow.addView(liveText, new LinearLayout.LayoutParams(
                0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        Switch liveSwitch = new Switch(context());
        liveSwitch.setChecked(ClassroomLiveActivity.isEnabled(context()));
        liveSwitch.setContentDescription(context().getString(R.string.study_live_class_title));
        liveSwitch.setThumbTintList(ColorStateList.valueOf(palette.emphasis));
        liveSwitch.setOnCheckedChangeListener((buttonView, isChecked) ->
                ClassroomLiveActivity.setEnabled(context(), isChecked));
        liveRow.addView(liveSwitch, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        liveCard.addView(liveRow, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        pageContent.addView(liveCard, matchWrap(12));

        // System access check. Android exposes notification permission and exact-alarm access,
        // which are read live below. ColorOS-only states (ring/silent, lock-screen visibility and
        // battery policy) have no reliable public read API, so they are explicitly "待核实"
        // instead of being reported as fine. Every row opens the matching system screen.
        LinearLayout accessCard = StudyWidgets.card(context(), palette);
        LinearLayout accessNotificationRow = StudyWidgets.row(context(), palette,
                R.drawable.study_ic_bell,
                context().getString(R.string.study_access_notifications),
                context().getString(R.string.study_value_unknown), true, true, 150,
                v -> openAppNotificationSettings());
        accessNotificationValue = StudyWidgets.rowValue(accessNotificationRow);
        accessCard.addView(accessNotificationRow, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        accessCard.addView(StudyWidgets.divider(context(), palette), new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(0.6f))));
        LinearLayout accessRingRow = StudyWidgets.row(context(), palette,
                R.drawable.study_ic_bell,
                context().getString(R.string.study_access_ring),
                context().getString(R.string.study_access_unverified), true, true, 150,
                v -> openAppNotificationSettings());
        StudyWidgets.rowValue(accessRingRow).setTextColor(palette.emphasis);
        accessCard.addView(accessRingRow, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        accessCard.addView(StudyWidgets.divider(context(), palette), new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(0.6f))));
        LinearLayout accessLockRow = StudyWidgets.row(context(), palette,
                R.drawable.study_ic_bell,
                context().getString(R.string.study_access_lock_screen),
                context().getString(R.string.study_access_unverified), true, true, 150,
                v -> openAppNotificationSettings());
        StudyWidgets.rowValue(accessLockRow).setTextColor(palette.emphasis);
        accessCard.addView(accessLockRow, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        accessCard.addView(StudyWidgets.divider(context(), palette), new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(0.6f))));
        LinearLayout accessAlarmRow = StudyWidgets.row(context(), palette,
                R.drawable.study_ic_clock,
                context().getString(R.string.study_access_exact_alarm),
                context().getString(R.string.study_value_unknown), true, true, 150,
                v -> openExactAlarmSettings());
        accessExactAlarmValue = StudyWidgets.rowValue(accessAlarmRow);
        accessCard.addView(accessAlarmRow, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        accessCard.addView(StudyWidgets.divider(context(), palette), new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(0.6f))));
        LinearLayout accessBatteryRow = StudyWidgets.row(context(), palette,
                R.drawable.study_ic_phone,
                context().getString(R.string.study_access_battery),
                context().getString(R.string.study_access_unverified), true, true, 150,
                v -> { if (listener != null) listener.onOpenSystemSettings(); });
        StudyWidgets.rowValue(accessBatteryRow).setTextColor(palette.emphasis);
        accessCard.addView(accessBatteryRow, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        pageContent.addView(accessCard, matchWrap(22));
        TextView accessCaption = StudyWidgets.text(context(),
                context().getString(R.string.study_access_caption), 12.5f, palette.muted,
                Typeface.NORMAL, false);
        accessCaption.setLineSpacing(dp(3f), 1f);
        pageContent.addView(accessCaption, matchWrap(8));

        statusBox = new LinearLayout(context());
        statusBox.setOrientation(LinearLayout.VERTICAL);
        pageContent.addView(statusBox, matchWrap(18));

        syncFeedbackView = StudyWidgets.text(context(), "", 14f, palette.emphasis,
                Typeface.BOLD, false);
        syncFeedbackView.setLineSpacing(dp(4f), 1f);
        LinearLayout.LayoutParams feedbackParams = matchWrap(10);
        feedbackParams.leftMargin = dp(2f);
        feedbackParams.rightMargin = dp(2f);
        pageContent.addView(syncFeedbackView, feedbackParams);

        // Compact real test card (same channels / notification IDs as the production reminders).
        LinearLayout testCard = StudyWidgets.card(context(), palette);
        LinearLayout testInner = new LinearLayout(context());
        testInner.setOrientation(LinearLayout.VERTICAL);
        testInner.setPadding(dp(18f), dp(18f), dp(18f), dp(18f));
        testCard.addView(testInner, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        TextView testTitle = StudyWidgets.text(context(), context().getString(R.string.study_test_card_title),
                15f, palette.emphasis, Typeface.BOLD, false);
        testInner.addView(testTitle);
        TextView testDesc = StudyWidgets.text(context(), context().getString(R.string.study_test_card_desc),
                13f, palette.muted, Typeface.NORMAL, false);
        testDesc.setLineSpacing(dp(3f), 1f);
        testInner.addView(testDesc, matchWrap(6));
        testStatusValue = StudyWidgets.text(context(), "", 13f, palette.ink, Typeface.NORMAL, false);
        testStatusValue.setLineSpacing(dp(3f), 1f);
        testInner.addView(testStatusValue, matchWrap(10));

        LinearLayout testRow = new LinearLayout(context());
        testRow.setOrientation(LinearLayout.HORIZONTAL);
        testRow.setBaselineAligned(false);
        testInstantButton = StudyWidgets.pillButton(context(), palette,
                context().getString(R.string.study_test_instant), 0, StudyWidgets.PillStyle.COMPACT);
        testInstantButton.setOnClickListener(v -> runTestAction(0));
        LinearLayout.LayoutParams instantParams = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f);
        testRow.addView(testInstantButton, instantParams);
        View gap = new View(context());
        testRow.addView(gap, new LinearLayout.LayoutParams(dp(10f), 1));
        testDelayedButton = StudyWidgets.pillButton(context(), palette,
                context().getString(R.string.study_test_delay_15), 0, StudyWidgets.PillStyle.COMPACT);
        testDelayedButton.setOnClickListener(v -> runTestAction(1));
        testRow.addView(testDelayedButton, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        testInner.addView(testRow, matchWrap(14));

        testCancelButton = StudyWidgets.pillButton(context(), palette,
                context().getString(R.string.study_test_cancel), 0, StudyWidgets.PillStyle.COMPACT);
        testCancelButton.setOnClickListener(v -> runTestAction(2));
        testCancelButton.setVisibility(GONE);
        testInner.addView(testCancelButton, matchWrap(10));
        pageContent.addView(testCard, matchWrap(18));

        TextView syncButton = StudyWidgets.pillButton(context(), palette,
                context().getString(R.string.study_sync_now), R.drawable.study_ic_sync,
                StudyWidgets.PillStyle.PRIMARY);
        syncButton.setOnClickListener(v -> { if (listener != null) listener.onSyncNow(); });
        pageContent.addView(syncButton, matchWrap(24));

        TextView caption = StudyWidgets.text(context(),
                context().getString(R.string.study_autostart_caption), 13f, palette.muted,
                Typeface.NORMAL, false);
        caption.setGravity(Gravity.CENTER);
        caption.setLineSpacing(dp(3f), 1f);
        pageContent.addView(caption, matchWrap(12));

        updateDynamic();
    }

    private void openAppNotificationSettings() {
        try {
            context().startActivity(ReminderPermissions.notificationSettingsIntent(context()));
        } catch (RuntimeException e) {
            if (listener != null) listener.onOpenSystemSettings();
        }
    }

    private void openExactAlarmSettings() {
        try {
            context().startActivity(ReminderPermissions.exactAlarmSettingsIntent(context()));
        } catch (RuntimeException e) {
            if (listener != null) listener.onOpenSystemSettings();
        }
    }

    // ------------------------------------------------------------------ dynamic values

    private void updateDynamic() {
        StudyReminderStatus status = lastStatus == null
                ? StudyReminderStatus.from(null) : lastStatus;
        Context c = context();
        if (accessNotificationValue != null) {
            boolean granted = ReminderPermissions.postNotificationsGranted(c);
            boolean enabled = ReminderPermissions.notificationsEnabled(c);
            if (!granted) {
                accessNotificationValue.setText(R.string.study_access_not_granted);
            } else if (!enabled) {
                accessNotificationValue.setText(R.string.study_access_notifications_off);
            } else {
                accessNotificationValue.setText(R.string.study_access_allowed);
            }
            accessNotificationValue.setTextColor(enabled ? palette.muted : palette.emphasis);
        }
        if (accessExactAlarmValue != null) {
            boolean allowed = ReminderPermissions.exactAlarmsAllowed(c);
            accessExactAlarmValue.setText(allowed
                    ? R.string.study_access_allowed : R.string.study_access_not_allowed);
            accessExactAlarmValue.setTextColor(allowed ? palette.muted : palette.emphasis);
        }
        if (backgroundRowValue != null) {
            if (status.backgroundEnabled == null) {
                backgroundRowValue.setText(R.string.study_value_unknown);
                backgroundRowValue.setTextColor(palette.emphasis);
            } else {
                boolean enabled = status.backgroundEnabled;
                backgroundRowValue.setText(enabled ? R.string.study_enabled : R.string.study_disabled);
                backgroundRowValue.setTextColor(enabled ? palette.muted : palette.emphasis);
            }
        }
        updateTestUi(status, c);
        updateSyncFeedback();
        rebuildStatus(status, c);
    }

    private void updateTestUi(StudyReminderStatus status, Context c) {
        Map<String, Object> test = status.test;
        Boolean pending = test == null ? null : StudyStatusText.asBool(test.get("pending"));
        if (testCancelButton != null) {
            testCancelButton.setVisibility(Boolean.TRUE.equals(pending) ? VISIBLE : GONE);
        }
        if (testStatusValue != null) {
            StudyStatusText.TestSummary summary = StudyStatusText.testSummary(test);
            String text = c.getString(testSummaryRes(summary.code));
            if (summary.atEpochMs != null && summary.code != StudyStatusText.TestCode.NONE) {
                text = text + " · " + StudyStatusText.formatBeijingWithSeconds(summary.atEpochMs,
                        lastNowMs > 0L ? lastNowMs : System.currentTimeMillis());
            }
            testStatusValue.setText(text);
            testStatusValue.setTextColor(summary.code == StudyStatusText.TestCode.BLOCKED
                    ? palette.emphasis : palette.muted);
        }
    }

    private static int testSummaryRes(StudyStatusText.TestCode code) {
        switch (code) {
            case PENDING: return R.string.study_test_pending;
            case WAITING_CONFIRM: return R.string.study_test_waiting_confirm;
            case CONFIRMED: return R.string.study_test_confirmed;
            case SEEN_ONLY: return R.string.study_test_seen_only;
            case HEARD_ONLY: return R.string.study_test_heard_only;
            case CLICKED: return R.string.study_test_clicked;
            case BLOCKED: return R.string.study_test_blocked;
            case CANCELLED: return R.string.study_test_cancelled;
            case NONE:
            default: return R.string.study_test_none;
        }
    }

    private void updateSyncFeedback() {
        if (syncFeedbackView == null) return;
        if (syncWaiting) {
            syncFeedbackRes = R.string.study_sync_requested;
        }
        if (syncFeedbackRes != 0) {
            syncFeedbackView.setText(syncFeedbackRes);
            syncFeedbackView.setVisibility(VISIBLE);
        } else if (testFeedbackRes != null) {
            syncFeedbackView.setText(testFeedbackRes.intValue());
            syncFeedbackView.setVisibility(VISIBLE);
        } else {
            syncFeedbackView.setVisibility(GONE);
        }
    }

    /** Appends one labelled line: accent bold label + muted value. */
    private void addStatusLine(LinearLayout box, int labelRes, CharSequence value) {
        Context c = context();
        SpannableStringBuilder sb = new SpannableStringBuilder();
        String label = c.getString(labelRes);
        sb.append(label);
        sb.setSpan(new ForegroundColorSpan(palette.emphasis), 0, label.length(),
                Spanned.SPAN_EXCLUSIVE_EXCLUSIVE);
        sb.setSpan(new StyleSpan(Typeface.BOLD), 0, label.length(), Spanned.SPAN_EXCLUSIVE_EXCLUSIVE);
        sb.append("　").append(value == null ? "" : value);
        TextView line = StudyWidgets.text(c, sb, 14f, palette.muted, Typeface.NORMAL, false);
        line.setLineSpacing(dp(5f), 1f);
        line.setPadding(dp(2f), dp(2f), dp(2f), dp(2f));
        box.addView(line, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
    }

    private void rebuildStatus(StudyReminderStatus status, Context c) {
        if (statusBox == null) return;
        statusBox.removeAllViews();
        long now = lastNowMs > 0L ? lastNowMs : System.currentTimeMillis();
        addStatusLine(statusBox, R.string.study_label_last_sync,
                status.syncedAt == null ? c.getString(R.string.study_not_synced)
                        : StudyStatusText.formatBeijing(status.syncedAt, now));
        Long coverage = status.coverageEnd != null ? status.coverageEnd : status.validUntil;
        String coverageValue;
        if (coverage == null) {
            coverageValue = c.getString(R.string.study_no_coverage);
        } else if (status.coverageExpired) {
            coverageValue = c.getString(R.string.study_coverage_expired_value,
                    StudyStatusText.formatBeijing(coverage, now));
        } else {
            coverageValue = StudyStatusText.formatBeijing(coverage, now);
        }
        addStatusLine(statusBox, R.string.study_label_coverage, coverageValue);

        if (status.available) {
            if (Boolean.FALSE.equals(status.backgroundEnabled)) {
                addReasonLine(statusBox, R.string.study_reason_background_disabled);
            } else if (Boolean.FALSE.equals(status.credentialPresent)) {
                addReasonLine(statusBox, R.string.study_reason_no_credential);
            }
            if (status.coverageExpired) addReasonLine(statusBox, R.string.study_reason_coverage_expired);
            else if (status.syncedAt != null && !status.hasValidPlan) {
                addReasonLine(statusBox, R.string.study_reason_no_plan);
            }
            if (!lastNetworkAvailable) addReasonLine(statusBox, R.string.study_reason_offline);
        }

        StudyStatusText.TestSummary summary = StudyStatusText.testSummary(status.test);
        String testText = c.getString(testSummaryRes(summary.code));
        addStatusLine(statusBox, R.string.study_label_test, testText);

        if (status.lastRestore != null) {
            Long requestedAt = StudyStatusText.asPositiveLong(status.lastRestore.get("requestedAtEpochMs"));
            if (requestedAt != null) {
                String reasonCode = StudyStatusText.restoreReasonCode(
                        StudyStatusText.asString(status.lastRestore.get("reason")));
                String restore = StudyStatusText.formatBeijing(requestedAt, now) + " · "
                        + c.getString(restoreReasonLabel(reasonCode)) + " · "
                        + c.getString(R.string.study_restore_disclaimer);
                addStatusLine(statusBox, R.string.study_label_last_restore, restore);
            }
        }

        TextView note = StudyWidgets.text(c, c.getString(R.string.study_autostart_note), 13f,
                palette.muted, Typeface.NORMAL, false);
        note.setLineSpacing(dp(4f), 1f);
        note.setPadding(dp(2f), dp(6f), dp(2f), 0);
        statusBox.addView(note, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
    }

    private void addReasonLine(LinearLayout box, int textRes) {
        TextView reason = StudyWidgets.text(context(), context().getString(textRes), 14f,
                palette.emphasis, Typeface.NORMAL, false);
        reason.setLineSpacing(dp(4f), 1f);
        reason.setPadding(dp(2f), dp(2f), dp(2f), dp(2f));
        box.addView(reason, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
    }

    private static int restoreReasonLabel(String code) {
        switch (code) {
            case "boot": return R.string.study_restore_reason_boot;
            case "update": return R.string.study_restore_reason_update;
            case "time": return R.string.study_restore_reason_time;
            case "timezone": return R.string.study_restore_reason_timezone;
            case "exact_alarm": return R.string.study_restore_reason_exact_alarm;
            default: return R.string.study_restore_reason_other;
        }
    }

    // ------------------------------------------------------------------ real test actions

    /** 0 = instant test on the current core channel, 1 = 15 s delayed, 2 = cancel delayed. */
    private void runTestAction(int which) {
        String outcome;
        try {
            if (which == 0) {
                outcome = ReminderTestScheduler.instantTest(context(), ReminderType.CLASS_START);
            } else if (which == 1) {
                outcome = ReminderTestScheduler.scheduleDelayed(context(), 15);
            } else {
                outcome = ReminderTestScheduler.cancelDelayed(context());
            }
        } catch (RuntimeException e) {
            outcome = "failed";
        }
        if (!syncWaiting) syncFeedbackRes = 0;
        testFeedbackRes = Integer.valueOf(feedbackForOutcome(outcome));
        updateSyncFeedback();
        if (listener != null) listener.onTestChanged();
    }

    private static int feedbackForOutcome(String outcome) {
        if (outcome == null) return R.string.study_test_feedback_failed;
        switch (outcome) {
            case "posted": return R.string.study_test_feedback_posted;
            case "scheduled": return R.string.study_test_feedback_scheduled;
            case "cancelled": return R.string.study_test_feedback_cancelled;
            case "not_scheduled": return R.string.study_test_feedback_not_scheduled;
            case "notifications_disabled":
                return R.string.study_test_feedback_notifications_disabled;
            case "channel_blocked": return R.string.study_test_feedback_channel_blocked;
            case "exact_alarm_denied": return R.string.study_test_feedback_exact_alarm_denied;
            case "unsupported_delay": return R.string.study_test_feedback_unsupported_delay;
            default: return R.string.study_test_feedback_failed;
        }
    }
}
