# D4 native reminder sync (Android side)

This folder is the D4-owned Java code. Its `src` tree is already part of the StudyOS Android
Gradle main source set (configured in `android/StudyOS-TWA/app/build.gradle`) and is wired from
the existing `MainActivity`; there is no copy step. Activity, Manifest, alarm, notification and
permission declarations belong to D3/D6.

## Files

Pure Java (JDK 17 runnable, Android API 24+ compatible; no `java.time`, no third-party JSON):

| File | Role |
| --- | --- |
| `MiniJson.java` | strict minimal JSON codec (objects/arrays/strings/longs/doubles/bools/null; duplicate keys, trailing data, depth > 24 rejected) |
| `Iso8601.java` | strict absolute instant parser/formatter (`...Z` or `±HH:MM`; rejects offset-less local times) |
| `ReminderSnapshot.java` | D4 wire contract parser/validator + stable event identity + content digest |
| `ReminderSyncState.java` | persisted, account-singleton state model (epoch millis, no credentials) |
| `ReminderStore.java` | atomic `state.json` (+ fsync) with last-good `state.json.bak`, corruption quarantine, backup restore |
| `PlanOperation.java` | ADD / UPDATE / REMOVE instruction for D3 |
| `RegistrationReport.java`, `RegistrationResult.java`, `ReminderRegistrationPort.java` | D3 seam: D4 never assumes "registered" without a D3 report |
| `ReminderSyncEngine.java` | validation, merge, diff, version/staleness fences, reconcile, clear, status, validity check |

Android-only:

| File | Role |
| --- | --- |
| `ReminderWebBridge.java` | `androidx.webkit` `WebMessageListener` attached to the runtime-configured HTTPS origin (`StudyServerConfig.currentOrigin()`, main frame only); checks protocol/size/type, exposes only `sync-requested` back to the page |

## D6 wiring sketch (not applied here)

```java
// In MainActivity.onCreate / createWebView, after the WebView exists (UI thread).
File dir = new File(getFilesDir(), "reminder-sync");                 // app-private storage
D3AlarmPort d3Port = new D3AlarmPort(this);                           // D3 implements ReminderRegistrationPort
ReminderSyncEngine engine = new ReminderSyncEngine(new ReminderStore(dir), d3Port, System::currentTimeMillis);
ReminderWebBridge bridge = ReminderWebBridge.attach(webView, new ReminderWebBridge.Host() {
    @Override public String onSnapshot(String json, long at) { return engine.acceptSnapshot(json, at).outcome; }
    @Override public void onSessionEnded(long at) { engine.clearAccount(at); }
    @Override public void onSyncFailed(String reason, long at) { engine.recordSyncFailure(at, reason); }
});
// onResume(): if (bridge != null) bridge.requestSync(); else show "no local reminder support" state.
// D3's BroadcastReceiver before ringing:
//   Validity v = engine.isEventValid(scopeFromIntent, eventKeyFromIntent, System.currentTimeMillis());
//   if (v.valid) ring/post();  // else drop silently
// Any D3 result change (permission granted, channel state): engine.reconcile(now, false);
// After reboot/timezone change/package update: engine.reconcile(now, true) to re-issue every valid future event.
```

The page side is `src/StudyLife.Client/wwwroot/js/reminder-sync.js` (loaded once by D6 from
`wwwroot/index.html`, e.g. `<script src="js/reminder-sync.js"></script>` after `js/interop.js`).
It auto-starts when `window.StudyOSReminderBridge` exists. For logout D6 should call
`window.StudyOSReminderSync.notifySessionEnded()` from `SessionTokenStore.ClearAsync` /
`NotifySessionInvalidated` (or chain `OnLoggedOutAsync`) so the native plan is cleared even
offline. Login needs no call: the next snapshot carries the new `accountScope` and the engine
switches account atomically.

`D3AlarmPort` must map each `PlanOperation.eventKey` to a stable PendingIntent request code
(e.g. first 31 bits of SHA-256 already embedded in the key) and return
`RegistrationResult.REGISTERED` / `CANCELLED` / `FAILED` (with a short detail such as
`permission_denied`) / `PENDING` per key. `UPDATE` for an existing key must be an idempotent
re-registration without an immediate notification. Missing results are treated as PENDING.

## Test

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File android/core-only-d4/run-tests.ps1
```

Runs the 17-group pure-Java suite and, when the local SDK/gradle cache has them, compile-checks
`ReminderWebBridge.java` against `android.jar` + `androidx.webkit 1.12.1`. An APK build and any
real-device/instrumentation check are deliberately **not** done here (D6).
