# StudyOS Android shell

The Android app is a native WebView shell around a StudyOS server chosen by the user. It keeps
the existing package name `io.studyos.app` (a public application identifier, not a server
address), version `5.3.17` / `5317`, and strict HTTPS-only network settings. No author production
host is compiled into a public build.

## Server address

- **Runtime (normal use):** on first launch the app has no saved address and shows a native
  screen asking for the user's StudyOS HTTPS origin. The value is validated, saved in
  app-private SharedPreferences (`studyos_server`), and reused across restarts, including by
  notification alarms, boot restore and the background refresh job. Open **应用信息 → 服务器地址**
  to change it later. Changing the origin clears WebView cookies/storage/cache, the old server's
  local plan/alarms/notifications and the device credential before loading the new server;
  users sign in again. `StudyOSApplication` restores the saved origin before any component runs.
- **Accepted format:** only `https://hostname[:port]` (for example
  `https://study.example.test` or `https://study.example.test:8443`). The scheme and host are
  lower-cased, trailing slashes and an explicit `:443` are removed. HTTP, user info, a path,
  query, fragment, malformed host/port and non-HTTPS schemes are rejected. Exact-origin trust is
  used everywhere (subdomains and other ports stay outside the app). TLS certificate and
  hostname verification are never weakened; cleartext traffic remains disabled. Hostnames and
  IPv4 literals are accepted; IPv6 literals are not.

## Build-time default origin

Public builds default to the clearly unusable placeholder `https://study.example.invalid`.
An operator building their own APK may supply a default origin without changing source:

1. Environment variable `STUDYOS_SERVER_URL` (highest priority), or
2. `android/StudyOS-TWA/local.properties`:

   ```properties
   studyos.server.url=https://study.example.test
   ```

Precedence is environment variable, then `studyos.server.url`, then the reserved placeholder.
Gradle validates the value with the same strict HTTPS-origin rules and injects it as
`BuildConfig.DEFAULT_SERVER_ORIGIN`. It is the fallback for background components and supplies
the deep-link `android:scheme` / `android:host` via `manifestPlaceholders`. A saved runtime
address always overrides it for WebView, notifications, trust checks and refresh URLs. A build
default does not skip the first-run address screen when no address has been saved on the device.

`local.properties` is local-only and ignored by Git. Never commit it, a keystore or signing
properties.

### Deep-link limitation

Android deep-link filters are fixed at build time. The manifest routes links for the build-time
default host (or placeholder); changing the address inside the app does not rewrite the manifest.
Use the app's own address screen for a different server; links for that host need a build made
with that default.

## Test

From `android/StudyOS-TWA`, use JDK 17 and an offline Gradle cache. Set the three environment
variables to your local JDK/SDK/cache paths, and point `STUDYOS_KEYSTORE_PROPS` at a nonexistent
file for test-only builds if you do not want Gradle to read a local signing-properties file.

```powershell
$env:JAVA_HOME = '<JDK 17>'
$env:ANDROID_HOME = '<Android SDK>'
$env:GRADLE_USER_HOME = '<Gradle cache>'
$env:STUDYOS_KEYSTORE_PROPS = 'no-keystore-for-jvm-tests.properties'
./gradlew.bat --offline --console=plain testDebugUnitTest
```

The JVM tests cover origin normalisation and rejection, default/runtime switching, browser,
notification, live-class and background-refresh URLs, and WebView trust origin changes. They do
not replace real-device verification of notifications, boot restore or WebView behaviour.
