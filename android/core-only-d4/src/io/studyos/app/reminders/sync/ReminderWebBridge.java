// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.reminders.sync;

import android.net.Uri;
import android.webkit.WebView;

import androidx.webkit.JavaScriptReplyProxy;
import androidx.webkit.WebMessageCompat;
import androidx.webkit.WebViewCompat;
import androidx.webkit.WebViewFeature;

import java.lang.ref.WeakReference;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.Map;
import java.util.Set;
import java.util.regex.Pattern;

import io.studyos.app.StudyServerConfig;

/**
 * D4 WebView boundary. Uses androidx.webkit's WebMessageListener (not a broad
 * addJavascriptInterface object): the page-visible object exists only in the main frame of the
 * single trusted HTTPS origin, and every message is additionally checked here for origin, frame,
 * size, protocol version and allowed type before it reaches the store.
 *
 * <p>The page never sends a credential: it fetches the snapshot with its existing authenticated
 * HttpClient/fetch, then posts the JSON. The native side never reads localStorage, cookies or
 * the session token. No message content is logged.
 *
 * <p>D6 wires this in the Activity: call {@link #attach(WebView, Host)} after creating the
 * WebView, and call {@link #requestSync()} on resume/connectivity/permission changes. The page
 * side is wwwroot/js/reminder-sync.js (loaded once by D6's shared entry).
 */
public final class ReminderWebBridge implements WebViewCompat.WebMessageListener {

    public static final String JS_OBJECT = "StudyOSReminderBridge";
    public static final int PROTOCOL = 1;
    public static final int MAX_MESSAGE_CHARS = 640 * 1024;

    /** The single origin currently allowed by the runtime server configuration. */
    public static String trustedOrigin() {
        return StudyServerConfig.currentOrigin();
    }

    private static final Pattern REASON = Pattern.compile("[a-z0-9_:-]{1,40}");
    private static final Set<String> PREVIEW_TYPES = new HashSet<>(Arrays.asList(
            "class_start", "class_end", "wrap_up", "preparation", "lunch_end"));
    private static final Set<String> SETTINGS_TARGETS = new HashSet<>(Arrays.asList(
            "notifications", "exact_alarms", "core_channel", "aux_channel", "app_details",
            "battery_optimization"));
    private static final Set<String> MOTION_REASONS = new HashSet<>(Arrays.asList(
            "classroom", "drag"));
    private static final Set<String> NATIVE_TARGETS = new HashSet<>(Arrays.asList(
            "app_info", "startup_background"));
    private static final Set<String> TEST_ACK_FIELDS = new HashSet<>(Arrays.asList(
            "seen", "heard"));
    private static final Set<String> REMINDER_MODES = new HashSet<>(Arrays.asList(
            "home", "library", "silent"));
    private static final Set<String> REMINDER_SCOPES = new HashSet<>(Arrays.asList(
            "always", "today"));

    /** Read-only device credential metadata for the page. The token itself is never included. */
    public static final class DeviceKeyInfo {
        public final String deviceKey;
        public final boolean hasCredential;
        public final long credentialExpiresAtEpochMs;
        public final boolean backgroundScheduled;
        /** True when the user explicitly revoked this device's background authorization (U4). */
        public final boolean backgroundDisabled;

        public DeviceKeyInfo(String deviceKey, boolean hasCredential,
                             long credentialExpiresAtEpochMs, boolean backgroundScheduled,
                             boolean backgroundDisabled) {
            this.deviceKey = deviceKey == null ? "" : deviceKey;
            this.hasCredential = hasCredential;
            this.credentialExpiresAtEpochMs = credentialExpiresAtEpochMs;
            this.backgroundScheduled = backgroundScheduled;
            this.backgroundDisabled = backgroundDisabled;
        }
    }

    /** D6 implements this and forwards to the engine (see docs/core-only/D4.md). */
    public interface Host {
        /** @return a safe outcome token, e.g. "applied" / "rejected_stale"; never snapshot content. */
        String onSnapshot(String snapshotJson, long receivedAtMillis);

        void onSessionEnded(long receivedAtMillis);

        void onSyncFailed(String reason, long receivedAtMillis);

        /** Non-secret device identity + credential metadata; never the device token. */
        DeviceKeyInfo onDeviceKeyRequested();

        /**
         * Validates/encrypts a page-registered device token. Returns a safe ack code on success
         * ({@code credential_stored}) or a safe rejection code ({@code credential_invalid},
         * {@code credential_expired}, ...). Never logs the token.
         */
        String onDeviceCredential(String token, long expiresAtEpochMs, long receivedAtMillis);

        /** Status object with the stable keys native / sync / background / audibility. */
        Map<String, Object> onStatusRequested(long nowMillis);

        /** @return true when the preview notification was actually posted. */
        boolean onPreview(String reminderType);

        /** @return opened / unsupported / failed. */
        String onOpenSettings(String target);

        /**
         * U4 explicit revocation of this device's background authorization from the settings
         * component. Clears local plan/alarms/credential/job and remembers the opt-out so the
         * automatic onboarding on the next page load does not immediately re-register.
         * @return disabled / failed.
         */
        String onBackgroundDisabled(long receivedAtMillis);

        /** Clears the local opt-out; the page then registers a fresh one-time credential. */
        String onBackgroundEnabled();

        /**
         * Explicit "use the new ringtone" action from the settings component. Switches both
         * channel generations to v2 even when a customized legacy channel was being preserved.
         * @return true when both v2 channels exist and are active.
         */
        boolean onChannelUpgrade();

        /**
         * Page motion hint for the shell's per-window adaptive refresh request. The reason
         * ({@code classroom}/{@code drag}) is validated by the bridge before this call.
         */
        default void onMotionState(boolean active) {}

        /** Open a whitelisted native overlay. @return opened / unsupported / failed. */
        default String onOpenNative(String target) {
            return "unsupported";
        }

        /**
         * Schedule the delayed lock-screen test (15/30/60 seconds only).
         * @return scheduled / notifications_disabled / exact_alarm_denied / unsupported_delay /
         *         failed.
         */
        default String onDelayedTest(int delaySeconds) {
            return "unsupported";
        }

        /** Cancel the pending delayed test. @return cancelled / not_scheduled / failed. */
        default String onCancelDelayedTest() {
            return "unsupported";
        }

        /**
         * Explicit user self-report for the last posted test notification.
         * @return recorded / no_test / invalid_field.
         */
        default String onTestAck(String field) {
            return "unsupported";
        }

        /**
         * Persist an explicit reminder mode choice. Must only update the mode preference and
         * ensure mode channels exist; it must never re-register course alarms or post a
         * notification. Both fields were validated by the bridge.
         * @return saved / failed / unsupported.
         */
        default String onReminderModeSet(String mode, String scope) {
            return "unsupported";
        }
    }

    private final Host host;
    private volatile WeakReference<JavaScriptReplyProxy> replyProxy = new WeakReference<>(null);
    private volatile boolean attached;

    private ReminderWebBridge(Host host) {
        this.host = host;
    }

    /**
     * @return the attached bridge, or null when this WebView does not support WebMessageListener
     *         (older than Chromium 88). Callers must treat null as "sync unavailable" - there is
     *         deliberately no fallback to a globally injected JavaScript interface.
     */
    public static ReminderWebBridge attach(WebView webView, Host host) {
        if (webView == null || host == null) return null;
        if (!WebViewFeature.isFeatureSupported(WebViewFeature.WEB_MESSAGE_LISTENER)) return null;
        ReminderWebBridge bridge = new ReminderWebBridge(host);
        WebViewCompat.addWebMessageListener(webView, JS_OBJECT,
                Collections.singleton(trustedOrigin()), bridge);
        bridge.attached = true;
        return bridge;
    }

    public boolean isAttached() {
        return attached;
    }

    /** Ask the trusted page to fetch and post a fresh snapshot (no-op before the page connects). */
    public void requestSync() {
        JavaScriptReplyProxy proxy = replyProxy.get();
        if (proxy == null) return;
        try {
            proxy.postMessage("{\"v\":" + PROTOCOL + ",\"type\":\"sync-requested\"}");
        } catch (RuntimeException ignored) {
            // Page went away between the read and the post; the next page load syncs itself.
        }
    }

    @Override
    public void onPostMessage(WebView webView, WebMessageCompat message, Uri sourceOrigin,
                              boolean isMainFrame, JavaScriptReplyProxy replyProxy) {
        this.replyProxy = new WeakReference<>(replyProxy);
        if (!attached || host == null) return;
        if (!isTrusted(sourceOrigin)) {
            reply(replyProxy, "rejected", "untrusted_origin", 0);
            return;
        }
        if (!isMainFrame) {
            reply(replyProxy, "rejected", "not_main_frame", 0);
            return;
        }
        if (message == null || message.getType() != WebMessageCompat.TYPE_STRING) {
            reply(replyProxy, "rejected", "not_text", 0);
            return;
        }
        String data = message.getData();
        if (data == null || data.length() == 0 || data.length() > MAX_MESSAGE_CHARS) {
            reply(replyProxy, "rejected", "message_size", 0);
            return;
        }
        try {
            Map<String, Object> envelope = MiniJson.parseObject(data);
            Object v = envelope.get("v");
            if (!(v instanceof Long) || ((Long) v).longValue() != PROTOCOL) {
                reply(replyProxy, "rejected", "protocol", requestId(envelope));
                return;
            }
            Object type = envelope.get("type");
            long requestId = requestId(envelope);
            if ("snapshot".equals(type)) {
                Object snapshot = envelope.get("snapshot");
                if (!(snapshot instanceof Map)) {
                    reply(replyProxy, "rejected", "snapshot_missing", requestId);
                    return;
                }
                String outcome = host.onSnapshot(MiniJson.stringify(snapshot), System.currentTimeMillis());
                reply(replyProxy, "ack", safeOutcome(outcome), requestId);
            } else if ("session-ended".equals(type)) {
                host.onSessionEnded(System.currentTimeMillis());
                reply(replyProxy, "ack", "cleared", requestId);
            } else if ("sync-failed".equals(type)) {
                Object rawReason = envelope.get("reason");
                String reason = rawReason instanceof String && REASON.matcher((String) rawReason).matches()
                        ? (String) rawReason : "unknown";
                host.onSyncFailed(reason, System.currentTimeMillis());
                reply(replyProxy, "ack", "noted", requestId);
            } else if ("device-key-requested".equals(type)) {
                DeviceKeyInfo info = host.onDeviceKeyRequested();
                if (info == null) {
                    reply(replyProxy, "rejected", "device_key_unavailable", requestId);
                    return;
                }
                Map<String, Object> out = new LinkedHashMap<>();
                out.put("v", PROTOCOL);
                out.put("type", "device-key");
                out.put("requestId", requestId);
                out.put("deviceKey", info.deviceKey);
                out.put("hasCredential", info.hasCredential);
                out.put("credentialExpiresAtEpochMs",
                        info.credentialExpiresAtEpochMs > 0L
                                ? (Object) info.credentialExpiresAtEpochMs : null);
                out.put("backgroundScheduled", info.backgroundScheduled);
                out.put("backgroundDisabled", info.backgroundDisabled);
                post(replyProxy, out);
            } else if ("device-credential".equals(type)) {
                Object rawToken = envelope.get("token");
                Object rawExpiry = envelope.get("expiresAtEpochMs");
                if (!(rawToken instanceof String) || !(rawExpiry instanceof Long)) {
                    reply(replyProxy, "rejected", "credential_invalid", requestId);
                    return;
                }
                String code = safeOutcome(host.onDeviceCredential(
                        (String) rawToken, (Long) rawExpiry, System.currentTimeMillis()));
                if ("credential_stored".equals(code)) {
                    reply(replyProxy, "ack", code, requestId);
                } else {
                    reply(replyProxy, "rejected", code, requestId);
                }
            } else if ("status-requested".equals(type)) {
                Map<String, Object> status = host.onStatusRequested(System.currentTimeMillis());
                if (status == null) {
                    reply(replyProxy, "rejected", "status_unavailable", requestId);
                    return;
                }
                Map<String, Object> out = new LinkedHashMap<>();
                out.put("v", PROTOCOL);
                out.put("type", "native-status");
                out.put("requestId", requestId);
                out.put("status", status);
                post(replyProxy, out);
            } else if ("preview".equals(type)) {
                Object rawType = envelope.get("reminderType");
                if (!(rawType instanceof String) || !PREVIEW_TYPES.contains(rawType)) {
                    reply(replyProxy, "rejected", "reminder_type", requestId);
                    return;
                }
                boolean posted = host.onPreview((String) rawType);
                reply(replyProxy, "ack", posted ? "posted" : "not_posted", requestId);
            } else if ("open-settings".equals(type)) {
                Object rawTarget = envelope.get("target");
                if (!(rawTarget instanceof String) || !SETTINGS_TARGETS.contains(rawTarget)) {
                    reply(replyProxy, "rejected", "settings_target", requestId);
                    return;
                }
                String code = safeOutcome(host.onOpenSettings((String) rawTarget));
                if (!"opened".equals(code) && !"unsupported".equals(code)
                        && !"failed".equals(code)) {
                    code = "failed";
                }
                reply(replyProxy, "ack", code, requestId);
            } else if ("background-disable".equals(type)) {
                String code = safeOutcome(host.onBackgroundDisabled(System.currentTimeMillis()));
                if (!"disabled".equals(code)) code = "failed";
                reply(replyProxy, "ack", code, requestId);
            } else if ("background-enable".equals(type)) {
                String code = safeOutcome(host.onBackgroundEnabled());
                if (!"enabled".equals(code)) code = "failed";
                reply(replyProxy, "ack", code, requestId);
            } else if ("channel-upgrade".equals(type)) {
                boolean upgraded = host.onChannelUpgrade();
                reply(replyProxy, "ack", upgraded ? "channels_upgraded" : "upgrade_failed",
                        requestId);
            } else if ("motion-state".equals(type)) {
                Object rawActive = envelope.get("active");
                Object rawReason = envelope.get("reason");
                if (!isAllowedMotionState(rawActive, rawReason)) {
                    reply(replyProxy, "rejected", "motion_state", requestId);
                    return;
                }
                host.onMotionState(((Boolean) rawActive).booleanValue());
                reply(replyProxy, "ack", "noted", requestId);
            } else if ("open-native".equals(type)) {
                Object rawTarget = envelope.get("target");
                if (!isAllowedNativeTarget(rawTarget)) {
                    reply(replyProxy, "rejected", "native_target", requestId);
                    return;
                }
                String code = safeOutcome(host.onOpenNative((String) rawTarget));
                if (!"opened".equals(code) && !"unsupported".equals(code)
                        && !"failed".equals(code)) {
                    code = "failed";
                }
                reply(replyProxy, "ack", code, requestId);
            } else if ("delayed-test".equals(type)) {
                Object rawDelay = envelope.get("delaySeconds");
                if (!isAllowedDelaySeconds(rawDelay)) {
                    reply(replyProxy, "rejected", "unsupported_delay", requestId);
                    return;
                }
                String code = safeOutcome(
                        host.onDelayedTest((int) ((Long) rawDelay).longValue()));
                if ("scheduled".equals(code)) {
                    reply(replyProxy, "ack", code, requestId);
                } else {
                    if (!"notifications_disabled".equals(code)
                            && !"exact_alarm_denied".equals(code)
                            && !"unsupported_delay".equals(code)) {
                        code = "failed";
                    }
                    reply(replyProxy, "rejected", code, requestId);
                }
            } else if ("delayed-test-cancel".equals(type)) {
                String code = safeOutcome(host.onCancelDelayedTest());
                if (!"cancelled".equals(code) && !"not_scheduled".equals(code)) {
                    code = "failed";
                }
                reply(replyProxy, "ack", code, requestId);
            } else if ("test-ack".equals(type)) {
                Object rawField = envelope.get("field");
                if (!isAllowedTestAckField(rawField)) {
                    reply(replyProxy, "ack", "invalid_field", requestId);
                    return;
                }
                String code = safeOutcome(host.onTestAck((String) rawField));
                if ("recorded".equals(code) || "no_test".equals(code)
                        || "invalid_field".equals(code)) {
                    reply(replyProxy, "ack", code, requestId);
                } else {
                    reply(replyProxy, "rejected", "failed", requestId);
                }
            } else if ("reminder-mode-set".equals(type)) {
                Object rawMode = envelope.get("mode");
                Object rawScope = envelope.get("scope");
                if (!isAllowedReminderMode(rawMode)) {
                    reply(replyProxy, "rejected", "invalid_mode", requestId);
                    return;
                }
                if (!isAllowedReminderScope(rawScope)) {
                    reply(replyProxy, "rejected", "invalid_scope", requestId);
                    return;
                }
                String code = safeOutcome(host.onReminderModeSet(
                        (String) rawMode, (String) rawScope));
                if ("saved".equals(code)) {
                    reply(replyProxy, "ack", code, requestId);
                } else {
                    reply(replyProxy, "rejected", "failed", requestId);
                }
            } else {
                reply(replyProxy, "rejected", "type", requestId);
            }
        } catch (MiniJson.JsonException | RuntimeException e) {
            reply(replyProxy, "rejected", "malformed", 0);
        }
    }

    private static long requestId(Map<String, Object> envelope) {
        Object id = envelope.get("requestId");
        return id instanceof Long && ((Long) id).longValue() >= 0 ? (Long) id : 0L;
    }

    private static String safeOutcome(String outcome) {
        return outcome != null && REASON.matcher(outcome).matches() ? outcome : "unknown";
    }

    /** Strict delayed-test validation: a JSON integer (Long) of exactly 15, 30 or 60 seconds. */
    public static boolean isAllowedDelaySeconds(Object value) {
        if (!(value instanceof Long)) return false;
        long seconds = ((Long) value).longValue();
        return seconds == 15L || seconds == 30L || seconds == 60L;
    }

    /** motion-state requires a JSON boolean and one of the two whitelisted reasons. */
    public static boolean isAllowedMotionState(Object active, Object reason) {
        return active instanceof Boolean && reason instanceof String
                && MOTION_REASONS.contains(reason);
    }

    /** open-native accepts only the two native overlay names owned by the shell. */
    public static boolean isAllowedNativeTarget(Object target) {
        return target instanceof String && NATIVE_TARGETS.contains(target);
    }

    /** test-ack accepts only the two explicit self-report fields. */
    public static boolean isAllowedTestAckField(Object field) {
        return field instanceof String && TEST_ACK_FIELDS.contains(field);
    }

    /** reminder-mode-set accepts only the three product modes. */
    public static boolean isAllowedReminderMode(Object mode) {
        return mode instanceof String && REMINDER_MODES.contains(mode);
    }

    /** reminder-mode-set accepts only always / today. */
    public static boolean isAllowedReminderScope(Object scope) {
        return scope instanceof String && REMINDER_SCOPES.contains(scope);
    }

    /**
     * Pure-JVM-testable trust check used by both the callback and the listener registration.
     * It follows {@link StudyServerConfig#currentOrigin()} exactly, including a custom port.
     */
    public static boolean isTrustedOrigin(String scheme, String host, int port, String userInfo) {
        return StudyServerConfig.isTrustedOrigin(scheme, host, port, userInfo);
    }

    private static boolean isTrusted(Uri origin) {
        if (origin == null) return false;
        return isTrustedOrigin(origin.getScheme(), origin.getHost(), origin.getPort(),
                origin.getUserInfo());
    }

    private static void reply(JavaScriptReplyProxy proxy, String type, String code, long requestId) {
        Map<String, Object> message = new LinkedHashMap<>();
        message.put("v", PROTOCOL);
        message.put("type", type);
        message.put("code", code);
        message.put("requestId", requestId);
        post(proxy, message);
    }

    private static void post(JavaScriptReplyProxy proxy, Map<String, Object> message) {
        if (proxy == null) return;
        try {
            String text = MiniJson.stringify(message);
            if (text.length() > MAX_MESSAGE_CHARS) return;
            proxy.postMessage(text);
        } catch (RuntimeException ignored) {
            // Page gone; nothing to report to.
        }
    }
}
