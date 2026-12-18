// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import android.content.Context;
import android.graphics.Typeface;
import android.text.InputType;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.view.inputmethod.EditorInfo;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

import androidx.annotation.Nullable;
import androidx.core.view.ViewCompat;

/**
 * Native first-run / change-server screen. It validates through the same pure-Java
 * {@link StudyServerConfig#normalizeOrigin(String)} used by the rest of the app, then hands the
 * canonical origin to the Activity. No network request is made here and nothing is persisted
 * until the user confirms a valid HTTPS origin.
 */
public final class StudyServerSetupView extends FrameLayout {

    public interface Listener {
        void onSaveServer(String normalizedOrigin);

        void onCancelServerChange();
    }

    private final FrameLayout headerWrap;
    private final ScrollView scroll;
    private final LinearLayout pageContent;
    private StudyPalette palette;
    private Listener listener;
    private boolean changeMode;
    private boolean busy;
    private String draft = "";
    private String error = "";
    private int insetTopPx;
    private int insetBottomPx;

    private EditText originInput;
    private TextView errorView;
    private TextView saveButton;
    private TextView cancelButton;

    public StudyServerSetupView(Context context, StudyPalette palette) {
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
        pageContent.setGravity(Gravity.CENTER_HORIZONTAL);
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

    public void setListener(Listener listener) {
        this.listener = listener;
    }

    public void show(boolean changingServer, @Nullable String initialOrigin) {
        changeMode = changingServer;
        busy = false;
        draft = initialOrigin == null ? "" : initialOrigin;
        error = "";
        render();
        setVisibility(VISIBLE);
        setAlpha(1f);
        scroll.scrollTo(0, 0);
        bringToFront();
        if (originInput != null) {
            originInput.requestFocus();
            originInput.setSelection(originInput.getText().length());
        }
    }

    public void hide() {
        setVisibility(GONE);
        busy = false;
    }

    public boolean isShowing() {
        return getVisibility() == VISIBLE;
    }

    public boolean isChangeMode() {
        return changeMode;
    }

    public boolean isBusy() {
        return busy;
    }

    public void applyPalette(StudyPalette next) {
        this.palette = next;
        setBackgroundColor(next.paper);
        if (getVisibility() != VISIBLE) return;
        int selection = -1;
        if (originInput != null) {
            draft = originInput.getText().toString();
            selection = originInput.getSelectionStart();
        }
        render();
        if (originInput != null && selection >= 0) {
            originInput.setSelection(Math.min(selection, originInput.getText().length()));
        }
    }

    public void setSafeInsets(int topPx, int bottomPx) {
        insetTopPx = Math.max(0, topPx);
        insetBottomPx = Math.max(0, bottomPx);
        headerWrap.setPadding(dp(16f), insetTopPx + dp(4f), dp(16f), 0);
        scroll.setPadding(0, 0, 0, insetBottomPx + dp(24f));
    }

    public void setBusy(boolean value) {
        busy = value;
        applyBusyState();
    }

    public void showError(int messageRes) {
        showError(context().getString(messageRes));
    }

    public void showError(CharSequence message) {
        error = message == null ? "" : message.toString();
        if (errorView != null) {
            errorView.setText(error);
            errorView.setVisibility(error.isEmpty() ? GONE : VISIBLE);
        }
    }

    private void submit() {
        if (busy) return;
        String normalized;
        try {
            normalized = StudyServerConfig.normalizeOrigin(
                    originInput == null ? draft : originInput.getText().toString());
        } catch (IllegalArgumentException e) {
            showError(R.string.study_server_invalid);
            if (originInput != null) originInput.requestFocus();
            return;
        }
        error = "";
        if (errorView != null) errorView.setVisibility(GONE);
        if (listener != null) listener.onSaveServer(normalized);
    }

    private void applyBusyState() {
        if (originInput != null) originInput.setEnabled(!busy);
        if (saveButton != null) {
            saveButton.setEnabled(!busy);
            saveButton.setAlpha(busy ? 0.6f : 1f);
            saveButton.setText(busy ? R.string.study_server_saving
                    : changeMode ? R.string.study_server_save_change
                    : R.string.study_server_save_connect);
        }
        if (cancelButton != null) {
            cancelButton.setEnabled(!busy);
            cancelButton.setAlpha(busy ? 0.6f : 1f);
        }
    }

    private void render() {
        headerWrap.removeAllViews();
        View.OnClickListener onBack = v -> {
            if (!busy && listener != null) listener.onCancelServerChange();
        };
        FrameLayout bar = StudyWidgets.headerBar(context(), palette, 0, null, null, onBack);
        headerWrap.addView(bar, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, dp(54f)));

        pageContent.removeAllViews();
        originInput = null;
        errorView = null;
        saveButton = null;
        cancelButton = null;

        TextView title = StudyWidgets.serifTitle(context(), palette.ink, 32f,
                context().getString(changeMode ? R.string.study_server_change_title
                        : R.string.study_server_setup_title));
        ViewCompat.setAccessibilityHeading(title, true);
        pageContent.addView(title, matchWrap(18));

        TextView message = StudyWidgets.text(context(),
                context().getString(changeMode ? R.string.study_server_change_message
                        : R.string.study_server_setup_message),
                16f, palette.muted, Typeface.NORMAL, false);
        message.setLineSpacing(dp(5f), 1f);
        pageContent.addView(message, matchWrap(12));

        LinearLayout card = StudyWidgets.card(context(), palette);
        LinearLayout inner = new LinearLayout(context());
        inner.setOrientation(LinearLayout.VERTICAL);
        inner.setPadding(dp(18f), dp(16f), dp(18f), dp(18f));
        card.addView(inner, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));

        TextView label = StudyWidgets.text(context(),
                context().getString(R.string.study_server_input_label), 14f, palette.muted,
                Typeface.NORMAL, false);
        inner.addView(label);

        EditText input = new EditText(context());
        input.setSingleLine(true);
        input.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI);
        input.setImeOptions(EditorInfo.IME_ACTION_DONE);
        input.setTextSize(TypedValue.COMPLEX_UNIT_SP, 17f);
        input.setTextColor(palette.ink);
        input.setHintTextColor(palette.muted);
        input.setHint(R.string.study_server_input_hint);
        input.setBackground(StudyWidgets.rounded(palette.paper, dp(16f), dp(1f), palette.rim()));
        input.setPadding(dp(14f), dp(12f), dp(14f), dp(12f));
        input.setSelectAllOnFocus(false);
        input.setText(draft);
        input.setContentDescription(context().getString(R.string.study_server_input_label));
        input.setOnEditorActionListener((v, actionId, event) -> {
            if (actionId == EditorInfo.IME_ACTION_DONE) {
                submit();
                return true;
            }
            return false;
        });
        LinearLayout.LayoutParams inputParams = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        inputParams.topMargin = dp(10f);
        inner.addView(input, inputParams);
        originInput = input;
        pageContent.addView(card, matchWrap(22));

        errorView = StudyWidgets.text(context(), error, 14f, palette.emphasis,
                Typeface.NORMAL, false);
        errorView.setLineSpacing(dp(3f), 1f);
        errorView.setAccessibilityLiveRegion(ACCESSIBILITY_LIVE_REGION_POLITE);
        errorView.setVisibility(error.isEmpty() ? GONE : VISIBLE);
        pageContent.addView(errorView, matchWrap(14));

        saveButton = StudyWidgets.pillButton(context(), palette,
                context().getString(changeMode ? R.string.study_server_save_change
                        : R.string.study_server_save_connect),
                0, StudyWidgets.PillStyle.PRIMARY);
        saveButton.setOnClickListener(v -> submit());
        pageContent.addView(saveButton, matchWrap(26));

        cancelButton = StudyWidgets.pillButton(context(), palette,
                context().getString(R.string.study_server_cancel), 0,
                StudyWidgets.PillStyle.GHOST);
        cancelButton.setOnClickListener(v -> {
            if (!busy && listener != null) listener.onCancelServerChange();
        });
        cancelButton.setVisibility(changeMode ? VISIBLE : GONE);
        LinearLayout.LayoutParams cancelParams = matchWrap(10);
        cancelParams.bottomMargin = dp(6f);
        pageContent.addView(cancelButton, cancelParams);

        TextView note = StudyWidgets.text(context(),
                context().getString(changeMode ? R.string.study_server_change_note
                        : R.string.study_server_setup_note),
                13f, palette.muted, Typeface.NORMAL, false);
        note.setLineSpacing(dp(4f), 1f);
        pageContent.addView(note, matchWrap(18));

        applyBusyState();
    }
}
