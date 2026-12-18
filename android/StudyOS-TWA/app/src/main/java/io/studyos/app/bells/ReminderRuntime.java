package io.studyos.app.bells;

import android.app.AlarmManager;
import android.app.Notification;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.os.Build;
import android.util.Log;

import androidx.annotation.Nullable;
import androidx.annotation.VisibleForTesting;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import io.studyos.app.MainActivity;
import io.studyos.app.StudyServerConfig;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * Public native entry point owned by D3.
 *
 * <p>D4/D6 wire two things in {@code Application.onCreate()} (or equivalent very early startup):
 * a {@link PlanTruthProvider} that exposes D4's current plan snapshot, and a
 * {@link ReminderRestoreDelegate} that rebuilds/re-syncs the plan and calls back into
 * {@link #applyPlan(Context, ReminderPlan)}. Until those are installed, registration still works
 * for tests but every triggered alarm is dropped as {@code DROP_PLAN_UNAVAILABLE} and no bell is
 * claimed as delivered.
 */
public final class ReminderRuntime {
    private static final String TAG = "StudyOSReminders";
    private static final Object LOCK = new Object();

    public static final String EXTRA_EVENT_KEY = "io.studyos.app.bells.EXTRA_EVENT_KEY";
    public static final String ACTION_REMINDER_ALARM =
            "io.studyos.app.bells.ACTION_REMINDER_ALARM";
    public static final String ACTION_OPEN_REMINDER =
            "io.studyos.app.bells.ACTION_OPEN_REMINDER";
    /** Runtime configured HTTPS origin, shared by notifications, deep links and the bridge. */
    public static String webOrigin() {
        return StudyServerConfig.currentOrigin();
    }

    public static String rootUrl() {
        return StudyServerConfig.rootUrl();
    }

    public static final String RESTORE_REASON_PERMISSION_CHANGED = "PERMISSION_STATE_CHANGED";

    private static final Set<String> LIFECYCLE_ACTIONS = new HashSet<>(Arrays.asList(
            Intent.ACTION_BOOT_COMPLETED,
            Intent.ACTION_MY_PACKAGE_REPLACED,
            Intent.ACTION_TIME_CHANGED,
            Intent.ACTION_TIMEZONE_CHANGED,
            AlarmManager.ACTION_SCHEDULE_EXACT_ALARM_PERMISSION_STATE_CHANGED));

    @Nullable
    private static Context appContext;
    @Nullable
    private static ReminderStateStore store;
    @Nullable
    private static PlanTruthProvider planProvider;
    @Nullable
    private static ReminderRestoreDelegate restoreDelegate;

    private ReminderRuntime() {}

    private static void ensure(Context context) {
        Context app = context.getApplicationContext();
        if (app == null) app = context;
        if (appContext == null || appContext != app) {
            appContext = app;
            store = new ReminderStateStore(app);
        }
    }

    /**
     * Installs D4's truth provider and restore delegate. Safe to call repeatedly. Existing
     * scheduled alarms are not modified here.
     */
    public static void install(Context context,
                               @Nullable PlanTruthProvider provider,
                               @Nullable ReminderRestoreDelegate delegate) {
        synchronized (LOCK) {
            ensure(context);
            planProvider = provider;
            restoreDelegate = delegate;
            ReminderModes.ensureChannels(appContext);
        }
    }

    /** Removes all D3 alarms, notifications and state (test isolation only). */
    @VisibleForTesting
    public static void resetForTests(Context context) {
        synchronized (LOCK) {
            ensure(context);
            cancelAllLocked();
            NotificationManager manager = appContext.getSystemService(NotificationManager.class);
            if (manager != null) manager.cancelAll();
            ReminderTestScheduler.resetForTests(appContext);
            ReminderChannels.resetForTests(appContext);
            ReminderModes.resetSelectionForTests(appContext);
            store.clearAll();
            planProvider = null;
            restoreDelegate = null;
        }
    }

    /**
     * Registers exactly the events in {@code plan}. Also cancels pending alarms from the previous
     * plan that are no longer desired and clears their notifications. Throws nothing; the returned
     * result is also persisted for {@link #getStatus(Context)}.
     */
    public static ReminderApplyResult applyPlan(Context context, @Nullable ReminderPlan plan) {
        synchronized (LOCK) {
            ensure(context);
            long now = System.currentTimeMillis();
            if (plan == null) {
                ReminderApplyResult result = new ReminderApplyResult(now, false, "PLAN_NULL",
                        collectGaps(context), null);
                store.saveLastApply(result);
                return result;
            }
            String planError = plan.validateShape();
            if (planError != null) {
                ReminderApplyResult result = new ReminderApplyResult(now, false, planError,
                        collectGaps(context), null);
                store.saveLastApply(result);
                return result;
            }

            ReminderModes.ensureChannels(appContext);
            List<String> gaps = collectGaps(context);
            Map<String, ReminderEvent> oldPending = store.loadPending();
            Map<String, ReminderStateStore.HandledEntry> handled = store.loadHandled();
            Set<String> consumedKeys = new HashSet<>();
            for (Map.Entry<String, ReminderStateStore.HandledEntry> entry : handled.entrySet()) {
                if (entry.getValue().blocksReschedule()) consumedKeys.add(entry.getKey());
            }
            List<ReminderPolicy.ApplyDecision> decisions =
                    ReminderPolicy.planApply(plan, consumedKeys, now);
            boolean exactAllowed = ReminderPermissions.exactAlarmsAllowed(appContext);

            Map<String, ReminderEvent> newPending = new LinkedHashMap<>();
            List<ReminderApplyResult.Registration> registrations = new ArrayList<>();
            for (ReminderPolicy.ApplyDecision decision : decisions) {
                ReminderEvent event = decision.event;
                String eventKey = event == null ? "" : event.eventKey();
                String type = event == null || event.type == null ? "" : event.type.wireName;
                String subject = event == null ? "" : event.subject;
                long triggerAt = event == null ? 0L : event.triggerAtEpochMs;

                switch (decision.action) {
                    case SET_ALARM_CLOCK:
                    case SET_EXACT_ALLOW_WHILE_IDLE: {
                        if (!exactAllowed) {
                            registrations.add(new ReminderApplyResult.Registration(
                                    eventKey, type, subject, triggerAt,
                                    ReminderApplyResult.STATUS_FAILED_EXACT_PERMISSION,
                                    "canScheduleExactAlarms()==false"));
                            break;
                        }
                        boolean alarmClock = decision.action
                                == ReminderPolicy.ApplyAction.SET_ALARM_CLOCK;
                        ScheduleOutcome outcome = scheduleAlarmLocked(event, alarmClock);
                        if (outcome.ok) {
                            newPending.put(eventKey, event);
                            registrations.add(new ReminderApplyResult.Registration(
                                    eventKey, type, subject, triggerAt,
                                    alarmClock ? ReminderApplyResult.STATUS_ALARM_CLOCK
                                            : ReminderApplyResult.STATUS_ALLOW_WHILE_IDLE,
                                    alarmClock ? "setAlarmClock" : "setExactAndAllowWhileIdle"));
                        } else {
                            registrations.add(new ReminderApplyResult.Registration(
                                    eventKey, type, subject, triggerAt,
                                    outcome.status, outcome.detail));
                        }
                        break;
                    }
                    case SKIP_PAST:
                        registrations.add(registration(event, ReminderApplyResult.STATUS_SKIPPED_PAST,
                                decision.detail));
                        break;
                    case SKIP_ALREADY_HANDLED:
                        registrations.add(registration(event,
                                ReminderApplyResult.STATUS_SKIPPED_ALREADY_HANDLED, decision.detail));
                        break;
                    case SKIP_AUX_SPACING:
                        registrations.add(registration(event,
                                ReminderApplyResult.STATUS_SKIPPED_AUX_SPACING, decision.detail));
                        break;
                    case SKIP_OUTSIDE_COVERAGE:
                        registrations.add(registration(event,
                                ReminderApplyResult.STATUS_SKIPPED_OUTSIDE_COVERAGE, decision.detail));
                        break;
                    case SKIP_DUPLICATE:
                        registrations.add(registration(event,
                                ReminderApplyResult.STATUS_SKIPPED_DUPLICATE, decision.detail));
                        break;
                    case SKIP_INVALID:
                    default:
                        registrations.add(registration(event,
                                ReminderApplyResult.STATUS_SKIPPED_INVALID, decision.detail));
                        break;
                }
            }

            // Anything that was pending before but is not in the new set is cancelled (plan edit,
            // account change, version mismatch, handled/past, or scheduling failure).
            NotificationManager notificationManager = appContext.getSystemService(NotificationManager.class);
            for (Map.Entry<String, ReminderEvent> old : oldPending.entrySet()) {
                if (!newPending.containsKey(old.getKey())) {
                    cancelAlarmLocked(old.getValue());
                    if (notificationManager != null) {
                        notificationManager.cancel(old.getKey(),
                                ReminderChannels.CORE_NOTIFICATION_ID);
                    }
                }
            }

            store.savePending(newPending);
            store.prune(now);
            ReminderApplyResult result = new ReminderApplyResult(
                    now, true, null, gaps, registrations);
            store.saveLastApply(result);
            Log.i(TAG, "D3_APPLY core=" + result.coreScheduled + " aux=" + result.auxScheduled
                    + " skipped=" + result.skipped + " failed=" + result.failed
                    + " gaps=" + gaps.size());
            return result;
        }
    }

    private static ReminderApplyResult.Registration registration(@Nullable ReminderEvent event,
                                                                 String status,
                                                                 @Nullable String detail) {
        if (event == null) {
            return new ReminderApplyResult.Registration("", "", "", 0L, status, detail);
        }
        return new ReminderApplyResult.Registration(
                event.eventKey(),
                event.type == null ? "" : event.type.wireName,
                event.subject,
                event.triggerAtEpochMs,
                status,
                detail);
    }

    /**
     * Cancels all pending D3 alarms and removes their notifications. The handled ledger is kept
     * so re-adding the same plan cannot ring an already delivered event again. D4 should call this
     * on logout, account switch or plan removal.
     */
    public static int cancelAll(Context context) {
        synchronized (LOCK) {
            ensure(context);
            return cancelAllLocked();
        }
    }

    private static int cancelAllLocked() {
        Map<String, ReminderEvent> pending = store.loadPending();
        NotificationManager manager = appContext.getSystemService(NotificationManager.class);
        for (ReminderEvent event : pending.values()) {
            cancelAlarmLocked(event);
            if (manager != null) manager.cancel(event.eventKey(),
                    ReminderChannels.CORE_NOTIFICATION_ID);
        }
        store.savePending(new LinkedHashMap<String, ReminderEvent>());
        store.clearLastApply();
        if (manager != null) {
            for (String key : store.loadHandled().keySet()) {
                manager.cancel(key, ReminderChannels.CORE_NOTIFICATION_ID);
            }
            manager.cancel(ReminderChannels.PREVIEW_TAG_CORE,
                    ReminderChannels.PREVIEW_NOTIFICATION_ID);
            manager.cancel(ReminderChannels.PREVIEW_TAG_AUX,
                    ReminderChannels.PREVIEW_NOTIFICATION_ID);
        }
        Log.i(TAG, "D3_CANCEL_ALL pending=" + pending.size());
        return pending.size();
    }

    /**
     * Trigger entry called by {@link ReminderAlarmReceiver}. Returns a stable outcome string and
     * records timing: triggerAt (scheduled), receivedAt (receiver), postedAt (NotificationManager).
     */
    public static String handleAlarm(Context context, @Nullable Intent intent) {
        synchronized (LOCK) {
            ensure(context);
            long receivedAt = System.currentTimeMillis();
            String key = intent == null ? null : intent.getStringExtra(EXTRA_EVENT_KEY);
            if (key == null || key.isEmpty()) {
                Log.w(TAG, "D3_DISPATCH outcome=DROP_BAD_INTENT");
                return "DROP_BAD_INTENT";
            }
            if (store.getHandled(key) != null) {
                Log.i(TAG, "D3_DISPATCH outcome=DROP_DUPLICATE keyHash="
                        + Integer.toHexString(key.hashCode()));
                return "DROP_DUPLICATE";
            }
            Map<String, ReminderEvent> pending = store.loadPending();
            ReminderEvent event = pending.get(key);
            if (event == null) {
                Log.i(TAG, "D3_DISPATCH outcome=DROP_NOT_SCHEDULED keyHash="
                        + Integer.toHexString(key.hashCode()));
                return "DROP_NOT_SCHEDULED";
            }
            if (receivedAt < event.triggerAtEpochMs) {
                // Do not ring early. Re-arm the same event so a clock adjustment or a stray early
                // broadcast cannot silently consume the real boundary bell.
                if (ReminderPermissions.exactAlarmsAllowed(appContext)) {
                    scheduleAlarmLocked(event, event.type != null && !event.type.auxiliary);
                }
                Log.i(TAG, "D3_DISPATCH outcome=DROP_EARLY triggerAt="
                        + event.triggerAtEpochMs + " receivedAt=" + receivedAt);
                return "DROP_EARLY";
            }

            ReminderPlan plan = currentPlanOrNull();
            ReminderPolicy.Validation validation =
                    ReminderPolicy.validateForDispatch(event, plan, receivedAt);
            if (validation != ReminderPolicy.Validation.OK) {
                String outcome = "DROP_" + validation.name();
                long latency = receivedAt - event.triggerAtEpochMs;
                completeEvent(event, pending, receivedAt, 0L, outcome, latency, -1L);
                Log.i(TAG, "D3_DISPATCH outcome=" + outcome + " triggerAt="
                        + event.triggerAtEpochMs + " receivedAt=" + receivedAt
                        + " latencyMs=" + latency);
                return outcome;
            }

            ReminderModes.ensureChannels(appContext);
            if (!ReminderPermissions.notificationsEnabled(appContext)) {
                long latency = receivedAt - event.triggerAtEpochMs;
                completeEvent(event, pending, receivedAt, 0L,
                        "SUPPRESSED_NOTIFICATIONS_DISABLED", latency, -1L);
                Log.i(TAG, "D3_DISPATCH outcome=SUPPRESSED_NOTIFICATIONS_DISABLED triggerAt="
                        + event.triggerAtEpochMs + " receivedAt=" + receivedAt);
                return "SUPPRESSED_NOTIFICATIONS_DISABLED";
            }
            ReminderMode mode = ReminderModes.currentMode(appContext, receivedAt);
            ReminderModes.ChannelInfo channel =
                    ReminderModes.channelInfo(appContext, mode, event.type);
            if (!channel.exists || channel.blocked) {
                long latency = receivedAt - event.triggerAtEpochMs;
                completeEvent(event, pending, receivedAt, 0L,
                        "SUPPRESSED_CHANNEL_BLOCKED", latency, -1L);
                Log.i(TAG, "D3_DISPATCH outcome=SUPPRESSED_CHANNEL_BLOCKED type="
                        + event.type.wireName + " triggerAt=" + event.triggerAtEpochMs
                        + " receivedAt=" + receivedAt);
                return "SUPPRESSED_CHANNEL_BLOCKED";
            }

            // Claim before posting: a duplicate broadcast racing with us (or a crash after notify)
            // must never ring the same event twice. The ledger is committed before notify().
            long latency = receivedAt - event.triggerAtEpochMs;
            ReminderStateStore.HandledEntry claim = new ReminderStateStore.HandledEntry(
                    event, receivedAt, 0L, "DISPATCHING", latency, -1L);
            store.putHandled(claim);
            pending.remove(key);
            store.savePending(pending);

            long postedAt = 0L;
            String outcome;
            try {
                NotificationManager manager = appContext.getSystemService(NotificationManager.class);
                if (manager == null) throw new IllegalStateException("NotificationManager missing");
                PendingIntent contentIntent = clickPendingIntentLocked(event);
                Notification notification = ReminderNotifications.buildForEvent(
                        appContext, event, contentIntent, mode);
                manager.notify(event.eventKey(), ReminderChannels.CORE_NOTIFICATION_ID,
                        notification);
                postedAt = System.currentTimeMillis();
                // POSTED means the intended delivery for the active mode happened. Library and
                // silent modes intentionally deliver without sound; their channel id and
                // properties are the authoritative evidence of what the system was asked to do.
                outcome = "POSTED";
            } catch (SecurityException e) {
                outcome = "SUPPRESSED_NOTIFICATIONS_DISABLED";
                Log.w(TAG, "notification permission rejected at post time");
            } catch (RuntimeException e) {
                outcome = "FAILED_POST_NOTIFICATION";
                Log.w(TAG, "notification post failed: " + e.getClass().getSimpleName());
            }
            long deliveryLatency = postedAt > 0L ? postedAt - event.triggerAtEpochMs : -1L;
            store.putHandled(new ReminderStateStore.HandledEntry(
                    event, receivedAt, postedAt, outcome, latency, deliveryLatency));
            store.prune(receivedAt);
            Log.i(TAG, "D3_DISPATCH outcome=" + outcome + " triggerAt=" + event.triggerAtEpochMs
                    + " receivedAt=" + receivedAt + " postedAt=" + postedAt
                    + " latencyMs=" + latency + " deliveryLatencyMs=" + deliveryLatency);
            return outcome;
        }
    }

    private static void completeEvent(ReminderEvent event, Map<String, ReminderEvent> pending,
                                      long receivedAt, long postedAt, String outcome,
                                      long latency, long deliveryLatency) {
        store.putHandled(new ReminderStateStore.HandledEntry(
                event, receivedAt, postedAt, outcome, latency, deliveryLatency));
        pending.remove(event.eventKey());
        store.savePending(pending);
    }

    private static final class ScheduleOutcome {
        final boolean ok;
        final String status;
        final String detail;

        ScheduleOutcome(boolean ok, String status, String detail) {
            this.ok = ok;
            this.status = status;
            this.detail = detail;
        }
    }

    private static ScheduleOutcome scheduleAlarmLocked(ReminderEvent event, boolean alarmClock) {
        AlarmManager alarmManager = appContext.getSystemService(AlarmManager.class);
        if (alarmManager == null) {
            return new ScheduleOutcome(false, ReminderApplyResult.STATUS_FAILED_SCHEDULER,
                    "AlarmManager missing");
        }
        try {
            PendingIntent operation = PendingIntent.getBroadcast(
                    appContext, event.requestCode(), alarmIntentLocked(event.eventKey()),
                    PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
            if (alarmClock) {
                PendingIntent showIntent = clickPendingIntentLocked(event);
                alarmManager.setAlarmClock(
                        new AlarmManager.AlarmClockInfo(event.triggerAtEpochMs, showIntent),
                        operation);
            } else {
                alarmManager.setExactAndAllowWhileIdle(
                        AlarmManager.RTC_WAKEUP, event.triggerAtEpochMs, operation);
            }
            return new ScheduleOutcome(true,
                    alarmClock ? ReminderApplyResult.STATUS_ALARM_CLOCK
                            : ReminderApplyResult.STATUS_ALLOW_WHILE_IDLE,
                    alarmClock ? "setAlarmClock" : "setExactAndAllowWhileIdle");
        } catch (SecurityException e) {
            Log.w(TAG, "exact alarm rejected: " + e.getClass().getSimpleName());
            return new ScheduleOutcome(false, ReminderApplyResult.STATUS_FAILED_EXACT_PERMISSION,
                    "SecurityException");
        } catch (RuntimeException e) {
            Log.w(TAG, "alarm schedule failed: " + e.getClass().getSimpleName());
            return new ScheduleOutcome(false, ReminderApplyResult.STATUS_FAILED_SCHEDULER,
                    e.getClass().getSimpleName());
        }
    }

    private static void cancelAlarmLocked(ReminderEvent event) {
        AlarmManager alarmManager = appContext.getSystemService(AlarmManager.class);
        if (alarmManager != null) {
            PendingIntent operation = PendingIntent.getBroadcast(
                    appContext, event.requestCode(), alarmIntentLocked(event.eventKey()),
                    PendingIntent.FLAG_NO_CREATE | PendingIntent.FLAG_IMMUTABLE);
            if (operation != null) {
                alarmManager.cancel(operation);
                operation.cancel();
            }
        }
        PendingIntent click = PendingIntent.getActivity(
                appContext, event.requestCode(), clickIntentLocked(event.eventKey()),
                PendingIntent.FLAG_NO_CREATE | PendingIntent.FLAG_IMMUTABLE);
        if (click != null) click.cancel();
    }

    private static Intent alarmIntentLocked(String eventKey) {
        Intent intent = new Intent(appContext, ReminderAlarmReceiver.class);
        intent.setAction(ACTION_REMINDER_ALARM);
        intent.putExtra(EXTRA_EVENT_KEY, eventKey);
        return intent;
    }

    private static Intent clickIntentLocked(String eventKey) {
        Intent intent = new Intent(appContext, MainActivity.class);
        intent.setAction(ACTION_OPEN_REMINDER);
        intent.putExtra(EXTRA_EVENT_KEY, eventKey);
        intent.addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP | Intent.FLAG_ACTIVITY_CLEAR_TOP);
        return intent;
    }

    private static PendingIntent clickPendingIntentLocked(ReminderEvent event) {
        return PendingIntent.getActivity(
                appContext, event.requestCode(), clickIntentLocked(event.eventKey()),
                PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
    }

    @Nullable
    private static ReminderPlan currentPlanOrNull() {
        if (planProvider == null) return null;
        try {
            return planProvider.currentPlan();
        } catch (RuntimeException e) {
            Log.w(TAG, "plan truth provider failed: " + e.getClass().getSimpleName());
            return null;
        }
    }

    // ------------------------------------------------------------------ lifecycle / permissions

    /** Called by {@link ReminderLifecycleReceiver}; only known system actions are accepted. */
    public static void handleLifecycleBroadcast(Context context, @Nullable String action) {
        if (action == null || !LIFECYCLE_ACTIONS.contains(action)) return;
        requestRestore(context, action);
    }

    /**
     * Invokes D4's restore delegate. For the exact-alarm permission-granted broadcast the
     * permission is re-checked first, as required by the platform docs, because it may already
     * have been revoked again. D4's delegate must rebuild from local state (no network) and call
     * {@link #applyPlan(Context, ReminderPlan)}.
     */
    public static void requestRestore(Context context, String reason) {
        final Context app;
        final ReminderRestoreDelegate delegate;
        final long now = System.currentTimeMillis();
        synchronized (LOCK) {
            ensure(context);
            app = appContext;
            if (AlarmManager.ACTION_SCHEDULE_EXACT_ALARM_PERMISSION_STATE_CHANGED.equals(reason)
                    && !ReminderPermissions.exactAlarmsAllowed(app)) {
                store.saveLastRestore(reason, now, restoreDelegate != null,
                        "EXACT_ALARM_NOT_ALLOWED_AFTER_BROADCAST");
                return;
            }
            delegate = restoreDelegate;
            store.saveLastRestore(reason, now, delegate != null, null);
            store.savePermissionFingerprint(permissionFingerprintLocked());
        }
        Log.i(TAG, "D3_RESTORE requested reason=" + reason + " delegate=" + (delegate != null));
        if (delegate == null) return;
        try {
            delegate.restoreReminders(app, reason);
        } catch (RuntimeException e) {
            Log.w(TAG, "restore delegate failed: " + e.getClass().getSimpleName());
            synchronized (LOCK) {
                ensure(app);
                store.saveLastRestore(reason, now, true, e.getClass().getSimpleName());
            }
        }
    }

    /**
     * MainActivity.onResume entry. Detects notification/exact-alarm/channel changes since the last
     * foreground and asks D4 to restore only when the capability fingerprint changed.
     */
    public static void onAppForeground(Context context) {
        final Context app;
        boolean changed = false;
        synchronized (LOCK) {
            ensure(context);
            app = appContext;
            ReminderModes.ensureChannels(app);
            String fingerprint = permissionFingerprintLocked();
            String previous = store.getPermissionFingerprint();
            if (previous == null) {
                store.savePermissionFingerprint(fingerprint);
            } else if (!previous.equals(fingerprint)) {
                store.savePermissionFingerprint(fingerprint);
                changed = true;
            }
        }
        if (changed) requestRestore(app, RESTORE_REASON_PERMISSION_CHANGED);
    }

    private static String permissionFingerprintLocked() {
        ReminderMode mode = ReminderModes.currentMode(appContext, System.currentTimeMillis());
        ReminderModes.ChannelInfo core =
                ReminderModes.channelInfo(appContext, mode, ReminderType.CLASS_START);
        ReminderModes.ChannelInfo aux =
                ReminderModes.channelInfo(appContext, mode, ReminderType.WRAP_UP);
        return (ReminderPermissions.notificationsEnabled(appContext) ? "1" : "0")
                + ":" + (ReminderPermissions.postNotificationsGranted(appContext) ? "1" : "0")
                + ":" + (ReminderPermissions.exactAlarmsAllowed(appContext) ? "1" : "0")
                + ":" + mode.wireName
                + ":" + core.id + "," + core.exists + "," + core.importance + ","
                + core.soundPresent + "," + core.vibrates
                + ":" + aux.id + "," + aux.exists + "," + aux.importance + ","
                + aux.soundPresent + "," + aux.vibrates;
    }

    private static List<String> collectGaps(Context context) {
        List<String> gaps = new ArrayList<>(ReminderPermissions.permissionGaps(context));
        gaps.addAll(ReminderModes.gaps(context, System.currentTimeMillis()));
        return gaps;
    }

    // ------------------------------------------------------------------ preview + click + status

    /**
     * Posts the instant test notification on the existing preview id 7302/tags and real channel
     * through {@link ReminderTestScheduler}, so it is explicitly labelled as a test, is
     * privacy-safe and records the plan/trigger/post/system-visible/click timeline. No UI is
     * added by D3.
     */
    public static boolean preview(Context context, ReminderType type) {
        return ReminderTestScheduler.OUTCOME_POSTED.equals(
                ReminderTestScheduler.instantTest(context, type));
    }

    /**
     * Resolves a tapped reminder notification to the existing Today entry, or the safe app root.
     * Returns null when the intent is not a reminder click (ordinary deep links are untouched).
     */
    @Nullable
    public static String resolveNotificationClickUrl(Context context, @Nullable Intent intent) {
        if (intent == null || !intent.hasExtra(EXTRA_EVENT_KEY)) return null;
        synchronized (LOCK) {
            ensure(context);
            String key = intent.getStringExtra(EXTRA_EVENT_KEY);
            if (key == null || key.isEmpty()) return rootUrl();
            ReminderEvent event = store.loadPending().get(key);
            boolean posted = false;
            if (event == null) {
                ReminderStateStore.HandledEntry handled = store.getHandled(key);
                if (handled != null && handled.posted()) {
                    event = handled.event;
                    posted = true;
                }
            } else {
                // Pending only exists before the alarm fired; a pending event has no displayed
                // notification to tap. Treat a stray pending click as not-yet-posted.
                posted = false;
            }
            ReminderPlan plan = currentPlanOrNull();
            String path = ReminderPolicy.safeSessionLocatorPath(
                    event, plan, System.currentTimeMillis(), posted);
            if (path == null) {
                Log.i(TAG, "D3_CLICK fallback=ROOT keyHash=" + Integer.toHexString(key.hashCode()));
                return rootUrl();
            }
            Log.i(TAG, "D3_CLICK entry=TODAY keyHash=" + Integer.toHexString(key.hashCode()));
            return webOrigin() + path;
        }
    }

    /** Read-only, queryable state: permissions, channels, pending/handled counts, last timings. */
    public static JSONObject getStatus(Context context) {
        synchronized (LOCK) {
            ensure(context);
            ReminderModes.ensureChannels(appContext);
            try {
                JSONObject status = new JSONObject();
                long now = System.currentTimeMillis();
                status.put("generatedAtEpochMs", now);
                status.put("notificationsEnabled", ReminderPermissions.notificationsEnabled(appContext));
                status.put("postNotificationsGranted",
                        ReminderPermissions.postNotificationsGranted(appContext));
                status.put("exactAlarmsAllowed", ReminderPermissions.exactAlarmsAllowed(appContext));
                JSONArray gaps = new JSONArray();
                for (String gap : collectGaps(context)) gaps.put(gap);
                status.put("gaps", gaps);
                ReminderMode mode = ReminderModes.currentMode(appContext, now);
                status.put("reminderMode", reminderModeJson(appContext, now));
                status.put("coreChannel", channelJson(mode, ReminderType.CLASS_START));
                status.put("auxChannel", channelJson(mode, ReminderType.WRAP_UP));
                JSONObject channelStyle = new JSONObject();
                channelStyle.put("styleName", "居家 / 图书馆 / 静默提醒模式");
                channelStyle.put("mode", mode.wireName);
                status.put("channelStyle", channelStyle);
                // Legacy v1/v2 channels are preserved but no longer used; the old upgrade
                // prompt is not offered by this generation of the app.
                status.put("channelUpgradeAvailable", false);

                Map<String, ReminderEvent> pending = store.loadPending();
                JSONArray pendingArray = new JSONArray();
                for (ReminderEvent event : pending.values()) {
                    JSONObject item = new JSONObject();
                    item.put("eventKey", event.eventKey());
                    item.put("type", event.type == null ? "" : event.type.wireName);
                    item.put("triggerAtEpochMs", event.triggerAtEpochMs);
                    item.put("sessionId", event.sessionId);
                    item.put("subject", event.subject);
                    item.put("topic", event.topic == null ? "" : event.topic);
                    item.put("actionText", event.actionText == null ? "" : event.actionText);
                    item.put("teacher", event.teacher == null ? "" : event.teacher);
                    item.put("title", event.title == null ? "" : event.title);
                    item.put("body", event.body == null ? "" : event.body);
                    item.put("sessionEndEpochMs", event.sessionEndEpochMs);
                    item.put("auxiliary", event.type != null && event.type.auxiliary);
                    pendingArray.put(item);
                }
                status.put("pendingCount", pending.size());
                status.put("pending", pendingArray);

                Map<String, ReminderStateStore.HandledEntry> handled = store.loadHandled();
                status.put("handledCount", handled.size());
                ReminderStateStore.HandledEntry latest = null;
                for (ReminderStateStore.HandledEntry entry : handled.values()) {
                    if (latest == null || entry.handledAtEpochMs > latest.handledAtEpochMs) {
                        latest = entry;
                    }
                }
                status.put("lastDispatch", latest == null ? JSONObject.NULL : latest.toJson());
                ReminderApplyResult lastApply = store.loadLastApply();
                status.put("lastApply", lastApply == null ? JSONObject.NULL : lastApply.toJson());
                JSONObject lastRestore = store.loadLastRestore();
                status.put("lastRestore", lastRestore == null ? JSONObject.NULL : lastRestore);
                status.put("planProviderInstalled", planProvider != null);
                status.put("restoreDelegateInstalled", restoreDelegate != null);
                ReminderPlan plan = currentPlanOrNull();
                if (plan != null) {
                    status.put("planVersion", plan.planVersion);
                    status.put("planValidFromEpochMs", plan.validFromEpochMs);
                    status.put("planValidUntilEpochMs", plan.validUntilEpochMs);
                    status.put("planEventCount", plan.events.size());
                } else {
                    status.put("planVersion", JSONObject.NULL);
                }
                return status;
            } catch (JSONException e) {
                throw new IllegalStateException("Could not build reminder status", e);
            }
        }
    }

    private static JSONObject reminderModeJson(Context context, long now) throws JSONException {
        ReminderModes.State state = ReminderModes.current(context, now);
        JSONObject out = new JSONObject();
        out.put("mode", state.mode.wireName);
        out.put("scope", state.scope);
        out.put("expiresAtEpochMs", state.expiresAtEpochMs);
        out.put("updatedAtEpochMs", state.updatedAtEpochMs);
        out.put("expiredOverride", state.expiredOverride);
        out.put("timezone", ReminderText.DISPLAY_TIME_ZONE);
        return out;
    }

    private static JSONObject channelJson(ReminderMode mode, ReminderType type) throws JSONException {
        ReminderModes.ChannelInfo info = ReminderModes.channelInfo(appContext, mode, type);
        JSONObject channel = new JSONObject();
        channel.put("id", info.id);
        channel.put("supported", info.supported);
        channel.put("exists", info.exists);
        channel.put("blocked", info.blocked);
        channel.put("importance", info.importance);
        channel.put("soundUri", info.soundUri);
        channel.put("soundPresent", info.soundPresent);
        channel.put("vibrates", info.vibrates);
        channel.put("role", info.role);
        return channel;
    }
}
