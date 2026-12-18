package io.studyos.app;

import android.annotation.SuppressLint;
import android.app.Activity;
import android.content.ActivityNotFoundException;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageInfo;
import android.content.res.Configuration;
import android.graphics.Color;
import android.graphics.drawable.ColorDrawable;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.provider.Settings;
import android.util.Log;
import android.view.Gravity;
import android.view.Display;
import android.view.View;
import android.view.ViewGroup;
import android.view.Window;
import android.view.inputmethod.InputMethodManager;
import android.webkit.CookieManager;
import android.webkit.SslErrorHandler;
import android.webkit.ValueCallback;
import android.webkit.WebBackForwardList;
import android.webkit.WebChromeClient;
import android.webkit.WebResourceError;
import android.webkit.WebResourceRequest;
import android.webkit.WebResourceResponse;
import android.webkit.WebSettings;
import android.webkit.WebStorage;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.FrameLayout;
import android.widget.ImageButton;
import android.widget.Toast;

import androidx.annotation.NonNull;
import androidx.annotation.Nullable;
import androidx.core.graphics.Insets;
import androidx.core.view.ViewCompat;
import androidx.core.view.WindowCompat;
import androidx.core.view.WindowInsetsCompat;
import androidx.core.view.WindowInsetsControllerCompat;
import androidx.webkit.WebViewCompat;
import androidx.webkit.WebViewFeature;

import io.studyos.app.bells.ReminderRuntime;
import io.studyos.app.bells.ReminderTestScheduler;
import io.studyos.app.coreonly.reminders.ClassroomLiveActivity;
import io.studyos.app.coreonly.reminders.ReminderIntegration;

import org.json.JSONObject;
import org.json.JSONTokener;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.util.Collections;
import java.util.Locale;
import java.util.Map;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * StudyOS Android shell.
 *
 * <p>Renders the existing StudyOS web client inside an in-process WebView. The shell adds the
 * native pieces a WebView does not provide: the paper/night system splash hand-off, a native
 * cold-start loading overlay driven by Choreographer, offline/TLS/session failure screens, an
 * App Info page (real app/WebView/site versions, connection, display modes), a Startup &amp;
 * Background page (live reminder status, autostart settings entry, real test actions) and a
 * fallback info entry over the legacy /reminders page. Security settings stay unchanged: trusted
 * host only, invalid certificates cancelled, external links handed to the system, file chooser,
 * popup routing, service-worker purge, zh-CN document-start pin and existing app-version label.
 */
public class MainActivity extends Activity {

    private static final String TAG = "StudyOS";

    // All WebView, notification and version URLs come from the runtime StudyServerConfig.

    private static final String PREFS = "studyos-shell";
    private static final String KEY_SERVER_BUILD = "server-build";
    private static final String KEY_CLASSROOM_SNAPSHOT = "classroom-snapshot";
    private static final String KEY_HAD_SESSION = "had-session";
    private static final String KEY_THEME_SOURCE = "shell-theme-source";
    private static final String THEME_SOURCE_APP = "app";
    private static final String THEME_SOURCE_SYSTEM = "system";

    private static final int FILE_CHOOSER_REQUEST = 4301;
    private static final int VERSION_CONNECT_TIMEOUT_MS = 4000;
    private static final int VERSION_READ_TIMEOUT_MS = 4000;
    private static final int VERSION_BODY_LIMIT = 32 * 1024;
    private static final long LAUNCH_TARGET_PROBE_TIMEOUT_MS = 240L;

    private static final Pattern VERSION_JSON =
            Pattern.compile("\"version\"\\s*:\\s*\"([^\"]+)\"");
    private static final Pattern CHROME_UA =
            Pattern.compile("Chrome/([0-9]+(?:\\.[0-9]+)*)");

    /**
     * Runs before any page script (androidx.webkit document-start hook, WebView 105+): pins
     * Chinese by default (same one-time I18nText migration as before) and disables service worker
     * registration so a stale PWA precache can never outlive a cloud deployment.
     */
    private static final String DOCUMENT_START_SCRIPT =
            "(function(){try{"
                    + "var ZH='zh-CN';"
                    + "try{Object.defineProperty(navigator,'language',{get:function(){return ZH;},configurable:true});}catch(e){}"
                    + "try{Object.defineProperty(navigator,'languages',{get:function(){return [ZH,'zh'];},configurable:true});}catch(e){}"
                    + "var K='Toolbelt.Blazor.I18nText.CurrentLanguage',F='studyos.shell.lang.zh.v1';"
                    + "if(!localStorage.getItem(F)){localStorage.setItem(F,'1');localStorage.setItem(K,'zh');"
                    + "try{sessionStorage.setItem(K,'zh');}catch(e){}}"
                    + "}catch(e){}"
                    + "try{var c=navigator.serviceWorker;if(c){"
                    + "var no=function(){var p=Promise.reject(new Error('service worker disabled in the StudyOS app'));"
                    + "p.catch(function(){});return p;};"
                    + "try{Object.defineProperty(c,'register',{value:no,writable:false,configurable:false});}"
                    + "catch(e){try{c.register=no;}catch(e2){}}}}catch(e){}"
                    + "})();";

    /**
     * Trusted native capability signal for the merged web UI. It runs at document start before
     * any page script, but only in the top/main frame of the trusted StudyOS origin: subframes
     * and any other origin return before touching window or <html>. documentElement may not
     * exist yet when a document-start script runs, so a childList observer adds the class as
     * soon as <html> appears. Older APKs never expose either signal, so the web UI must not use
     * user-agent sniffing to decide whether the native shell is merged.
     */
    private static String nativeCapabilityScript() {
        return "(function(){try{"
                + "if(window.top!==window)return;"
                + "if(location.origin!==" + JSONObject.quote(StudyServerConfig.currentOrigin()) + ")return;"
                + "window.StudyOSNativeCapabilities=Object.freeze({fluidCloudMerged:true,shell:'studyos-android',version:2});"
                + "var a=function(){try{var e=document.documentElement;if(e){e.classList.add('studyos-native-merged');return true;}}catch(x){}return false;};"
                + "if(!a()){try{var m=new MutationObserver(function(){if(a()){m.disconnect();}});m.observe(document,{childList:true});}catch(x){}"
                + "try{document.addEventListener('DOMContentLoaded',a);}catch(x){}}"
                + "}catch(e){}})();";
    }

    /** True only when the boot screen is gone and an actual rendered app/public login card exists. */
    private static final String READY_PROBE_JS =
            "(function(){try{"
                    + "var d=document,boot=d.querySelector('.boot-screen');"
                    + "var bootVisible=false;if(boot){var cs=getComputedStyle(boot);"
                    + "bootVisible=(cs.display!=='none'&&cs.visibility!=='hidden'&&boot.getClientRects().length>0);}"
                    + "var path=location.pathname||'/';"
                    + "var pub=/^\\/(login|register|link|forgot-password|reset-password)(\\/|$)/.test(path);"
                    + "var visible=false;"
                    + "if(pub){var card=d.querySelector('.progress-share-card, main form, form');"
                    + "visible=!!(card&&card.getClientRects().length>0);}"
                    + "else{var shell=d.querySelector('.app-shell .main-content');"
                    + "var exp=d.querySelector('.sf-experience');"
                    + "var home=(path==='/'||path==='/today'||path==='/today/');"
                    + "if(home){var cv=exp?exp.querySelector('canvas.sf-strings, [data-sf=\"strings\"]'):null;"
                    + "var snap=window.StudyOSClassroomSnapshot;"
                    + "var brief=exp?exp.querySelector('[data-sf=\"brief\"]'):null;"
                    + "var busy=brief&&(brief.textContent||'').trim()==='正在同步';"
                    + "var settled=!!(snap&&typeof snap==='object'&&typeof snap.kind==='string'"
                    + "&&(snap.kind!=='unknown'||!busy));"
                    + "visible=!!(shell&&shell.getClientRects().length>0&&exp&&exp.getClientRects().length>0"
                    + "&&(exp.dataset.sfView||'today')==='today'&&cv&&cv.width>0&&cv.height>0"
                    + "&&settled);}"
                    + "else{visible=!!(shell&&shell.getClientRects().length>0&&exp);}}"
                    + "var err=d.querySelector('#blazor-error-ui');"
                    + "var errVisible=!!(err&&getComputedStyle(err).display!=='none');"
                    + "var vis=(d.visibilityState!=='hidden');"
                    + "return JSON.stringify({ready:!bootVisible&&visible&&!errVisible&&vis,pub:pub,path:path});"
                    + "}catch(e){return JSON.stringify({ready:false});}})()";

    /**
     * Live state poll (~1 Hz while visible): computed effective theme, safe classroom snapshot,
     * and whether /reminders is the legacy page without a web-owned info entry. On the legacy
     * page it also reserves top-right space for the native 48 dp info button so text is not
     * covered; that compatibility class/style is removed on the new page or any other route.
     */
    private static final String STATE_PROBE_JS =
            "(function(){try{"
                    + "var d=document,root=d.documentElement;"
                    + "var explicit=root?root.getAttribute('data-theme'):null;"
                    + "var prefersLight=!!(window.matchMedia&&window.matchMedia('(prefers-color-scheme: light)').matches);"
                    + "var snap=(window.StudyOSClassroomSnapshot&&typeof window.StudyOSClassroomSnapshot==='object')?window.StudyOSClassroomSnapshot:null;"
                    + "var path=location.pathname||'/';"
                    + "var onRem=(path==='/reminders'||path==='/reminders/');"
                    + "var marker=false;"
                    + "if(onRem){var el=d.querySelector('[data-studyos-native-entry=\"info\"]');"
                    + "marker=!!(el&&el.getClientRects().length>0);}"
                    + "if(root){"
                    // CSP here forbids inline <style> elements (style-src-elem 'self') but permits
                    // style attributes. Use scoped inline properties and restore them when the
                    // new web page (which owns its info button) is shown.
                    + "var applied=root.classList.contains('studyos-native-info');"
                    + "var sty=d.getElementById('studyos-native-info-style');if(sty&&sty.parentNode)sty.parentNode.removeChild(sty);"
                    + "var top=d.querySelector('.u2-topbar'),dock=d.querySelector('.u2-dock'),mc=d.querySelector('.main-content'),rt=d.querySelector('.rs-page-top');"
                    + "if(onRem&&!marker){"
                    + "root.classList.add('studyos-native-info');"
                    + "root.style.setProperty('--sf-safe-top','var(--safe-top,0px)');"
                    + "root.style.setProperty('--sf-safe-bottom','var(--safe-bottom,0px)');"
                    + "if(top)top.style.setProperty('display','none','important');"
                    + "if(dock)dock.style.setProperty('display','none','important');"
                    + "if(mc){mc.style.setProperty('padding-top','0','important');mc.style.setProperty('padding-bottom','28px','important');}"
                    + "if(rt){rt.style.setProperty('padding-top','calc(var(--safe-top,0px) + 12px)','important');rt.style.setProperty('padding-right','58px','important');rt.style.setProperty('min-height','52px');}"
                    + "}else if(applied){"
                    + "root.classList.remove('studyos-native-info');"
                    + "root.style.removeProperty('--sf-safe-top');root.style.removeProperty('--sf-safe-bottom');"
                    + "if(top)top.style.removeProperty('display');if(dock)dock.style.removeProperty('display');"
                    + "if(mc){mc.style.removeProperty('padding-top');mc.style.removeProperty('padding-bottom');}"
                    + "if(rt){rt.style.removeProperty('padding-top');rt.style.removeProperty('padding-right');rt.style.removeProperty('min-height');}"
                    + "}}"
                    + "return JSON.stringify({explicit:explicit,prefersLight:prefersLight,snap:snap,onRem:onRem,marker:marker,path:path});"
                    + "}catch(e){return JSON.stringify({});}})()";

    private final Handler ui = new Handler(Looper.getMainLooper());

    private FrameLayout root;
    private WebView webView;
    private StudySplashView splashView;
    private StudyErrorView errorView;
    private StudyAppInfoView appInfoView;
    private StudyStartupView startupView;
    private StudyServerSetupView serverSetupView;
    private StudyDeepLinkPlaceholderView deepLinkPlaceholder;
    private ImageButton remindersInfoButton;
    private AdaptiveRefreshController adaptive;
    private ReminderIntegration.ShellListener shellListener;

    private ValueCallback<Uri[]> filePathCallback;
    private SharedPreferences prefs;
    private StudyPalette palette;
    private boolean darkTheme;
    private String appVersionLabel = "StudyOS";
    private String appVersionName = "";
    private long appVersionCode = 0L;
    private boolean packageVersionKnown = false;
    private String webViewVersionLabel = "未知";
    private int safeTopDp = 0;
    private int safeBottomDp = 0;
    private int insetTopPx = 0;
    private int insetBottomPx = 0;

    // ---- overlay / lifecycle state
    private boolean activityPaused = false;
    private boolean destroyed = false;
    private boolean splashActive = false;
    private boolean splashReplay = false;
    private boolean splashHandoff = false;
    private boolean reducedMotionActive = false;
    private boolean splashReadyRequested = false;
    private long splashReadyAtMs = -1L;
    private boolean webCanvasHiddenByLaunch = false;
    private boolean launchFinishScheduled = false;
    private long launchCanvasRestoreAtMs = 0L;
    private boolean pendingLoginGate = false;
    private boolean pendingLoginExpired = false;
    private boolean loginGateDismissed = false;
    private boolean loginGateEpisodeShown = false;
    private boolean hadSession = false;

    // ---- web page state
    private boolean awaitingPage = false;
    private boolean pageReady = false;
    private boolean webPageRendered = false;
    private boolean loadTimeoutShown = false;
    private long pageLoadStartedAtMs = 0L;
    private String lastUrl = "";
    /** Latest trusted notification/deep-link target while the live page is still becoming ready. */
    @Nullable
    private String pendingRouteUrl;
    private boolean remindersMarkerKnown = false;
    private boolean remindersWebEntryHasMarker = false;
    private boolean webMotionActive = false;

    // ---- ready polling / tickers
    private boolean readyPollScheduled = false;
    private boolean pageTickerScheduled = false;
    private boolean startupTickerScheduled = false;

    // ---- site version / connection (App Info)
    private String siteVersion;
    private int siteConnection = StudyAppInfoView.CONNECTION_UNKNOWN;
    private long siteLastCheckedAt = 0L;
    private boolean versionCheckRunning = false;
    private boolean versionCheckQueued = false;

    private final Runnable readyPollRunnable = new Runnable() {
        @Override
        public void run() {
            readyPollScheduled = false;
            if (destroyed || activityPaused || webView == null || errorView == null) return;
            if (errorView.isShowing() || splashReplay) return;
            if (!awaitingPage || webPageRendered) return;
            long elapsed = SystemClock.uptimeMillis() - pageLoadStartedAtMs;
            if (!loadTimeoutShown && elapsed >= StudyMotion.READY_TIMEOUT_MS) {
                loadTimeoutShown = true;
                showNativeError(StudyErrorPolicy.Kind.TIMEOUT, false, true);
                return;
            }
            webView.evaluateJavascript(READY_PROBE_JS, value -> onReadyProbeValue(value));
            scheduleReadyPolling();
        }
    };

    private final Runnable pageTickerRunnable = new Runnable() {
        @Override
        public void run() {
            pageTickerScheduled = false;
            if (destroyed || activityPaused) return;
            requestPageStatePoll();
            pageTickerScheduled = true;
            ui.postDelayed(this, StudyMotion.STATUS_REFRESH_MS);
        }
    };

    private final Runnable startupTickerRunnable = new Runnable() {
        @Override
        public void run() {
            startupTickerScheduled = false;
            if (destroyed || activityPaused) return;
            if (startupView == null || !startupView.isShowing()) return;
            refreshStartupStatus();
            startupTickerScheduled = true;
            ui.postDelayed(this, StudyMotion.STATUS_REFRESH_MS);
        }
    };

    private enum SplashMode { COLD, REPLAY, RETRY }

    /** If a synchronous read-only probe never calls back, hand over with the short fade. */
    private final Runnable splashTargetTimeoutRunnable = new Runnable() {
        @Override
        public void run() {
            if (destroyed || !splashActive || splashHandoff || !splashReadyRequested) return;
            Log.i(TAG, "launch target probe timeout");
            completeSplashReady(null);
        }
    };

    /** Lets the WebView paint its restored canvas before the native overlay is removed. */
    private final Runnable splashFinishRunnable = new Runnable() {
        @Override
        public void run() {
            launchFinishScheduled = false;
            if (destroyed || !splashActive) return;
            finishSplashHandoff();
        }
    };

    private final StudySplashView.Listener splashListener = new StudySplashView.Listener() {
        @Override
        public void onReplayReady() {
            if (destroyed || !splashActive || !splashReplay || splashHandoff
                    || splashReadyRequested) return;
            splashReadyAtMs = StudySplashView.REPLAY_READY_MS;
            splashReadyRequested = true;
            ui.removeCallbacks(splashTargetTimeoutRunnable);
            ui.postDelayed(splashTargetTimeoutRunnable, LAUNCH_TARGET_PROBE_TIMEOUT_MS);
            requestSplashTarget();
        }

        @Override
        public void onLaunchCanvasRevealReady() {
            if (destroyed) return;
            restoreWebCanvas();
            launchCanvasRestoreAtMs = SystemClock.uptimeMillis();
        }

        @Override
        public void onLaunchDone() {
            onSplashMotionDone();
        }

        @Override
        public void onLaunchHighRefreshChanged(boolean needed) {
            if (destroyed) return;
            syncAdaptiveState();
        }
    };

    private final StudyErrorView.Listener errorActionListener = (kind, expired) -> {
        if (destroyed) return;
        if (kind == StudyErrorPolicy.Kind.LOGIN_REQUIRED
                || kind == StudyErrorPolicy.Kind.LOGIN_EXPIRED) {
            revealLogin();
        } else {
            retryLoadFromError();
        }
    };

    /**
     * StudyOS is a Chinese study app: pin the app's resource locale to zh-CN so the system
     * WebView reports zh-CN and native screens stay Chinese on every phone locale.
     */
    @Override
    protected void attachBaseContext(Context newBase) {
        Locale.setDefault(Locale.SIMPLIFIED_CHINESE);
        Configuration config = new Configuration(newBase.getResources().getConfiguration());
        config.setLocale(Locale.SIMPLIFIED_CHINESE);
        super.attachBaseContext(newBase.createConfigurationContext(config));
    }

    @Override
    protected void onCreate(@Nullable Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);

        // Upgrade hygiene: removes a stale Chrome Custom Tab left below this task by the retired
        // TWA shell, exactly as before.
        if (!isTaskRoot()) {
            Intent relaunch = new Intent(this, MainActivity.class);
            relaunch.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_CLEAR_TASK);
            startActivity(relaunch);
            finish();
            return;
        }

        prefs = getSharedPreferences(PREFS, MODE_PRIVATE);
        readPackageVersion();
        hadSession = prefs.getBoolean(KEY_HAD_SESSION, false);

        boolean systemNight = (getResources().getConfiguration().uiMode
                & Configuration.UI_MODE_NIGHT_MASK) == Configuration.UI_MODE_NIGHT_YES;
        darkTheme = StudyThemeChoice.initialDark(prefs.getString(StudyThemeChoice.KEY_THEME, null),
                systemNight);
        palette = StudyPalette.of(this, darkTheme);

        Window window = getWindow();
        window.setBackgroundDrawable(new ColorDrawable(palette.paper));
        window.setStatusBarColor(Color.TRANSPARENT);
        window.setNavigationBarColor(Color.TRANSPARENT);
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            window.setNavigationBarContrastEnforced(false);
            window.setStatusBarContrastEnforced(false);
        }
        WindowCompat.setDecorFitsSystemWindows(window, false);

        root = new FrameLayout(this);
        root.setBackgroundColor(palette.paper);
        setContentView(root, new ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));

        deepLinkPlaceholder = new StudyDeepLinkPlaceholderView(this, palette);
        addOverlay(deepLinkPlaceholder);
        createRemindersInfoButton();
        splashView = new StudySplashView(this, palette);
        addOverlay(splashView);
        errorView = new StudyErrorView(this, palette);
        addOverlay(errorView);
        appInfoView = new StudyAppInfoView(this, palette);
        appInfoView.setListener(appInfoListener);
        addOverlay(appInfoView);
        startupView = new StudyStartupView(this, palette);
        startupView.setListener(startupListener);
        addOverlay(startupView);
        serverSetupView = new StudyServerSetupView(this, palette);
        serverSetupView.setListener(serverSetupListener);
        addOverlay(serverSetupView);

        adaptive = new AdaptiveRefreshController(this);
        shellListener = new ReminderIntegration.ShellListener() {
            @Override
            public void onOpenNative(String target) {
                ui.post(() -> {
                    if (!destroyed) handleOpenNativeTarget(target);
                });
            }

            @Override
            public void onMotionActiveChanged(boolean active) {
                ui.post(() -> {
                    if (destroyed) return;
                    webMotionActive = active;
                    syncAdaptiveState();
                });
            }
        };
        ReminderIntegration.setShellListener(shellListener);

        applyWindowInsets();
        applySystemBarAppearance();
        updateRemindersInfoButtonVisibility();

        if (StudyServerConfig.isUserConfigured()) {
            initializeWebShell(savedInstanceState);
        } else {
            openServerSetup(false);
        }
    }

    /** Creates the WebView for the current configured origin and applies the launch routing. */
    private void initializeWebShell(@Nullable Bundle savedInstanceState) {
        if (destroyed) return;
        if (webView == null) createWebView();
        boolean restored = false;
        if (savedInstanceState != null) {
            restored = webView.restoreState(savedInstanceState) != null;
        }
        String clickUrl = resolveNotificationClickUrl(getIntent());
        String initialUrl = null;
        if (clickUrl != null) {
            Log.i(TAG, "onCreate notification load " + clickUrl);
            initialUrl = clickUrl;
        } else if (!restored) {
            String startUrl = startUrlFromIntent(getIntent());
            initialUrl = startUrl == null ? StudyServerConfig.rootUrl() : startUrl;
            Log.i(TAG, "onCreate load " + initialUrl);
        }
        if (restored) {
            Log.i(TAG, "onCreate restored state: " + webView.getUrl());
            // Warm restore: the WebView already has its rendered page, so no cold splash.
            webPageRendered = true;
            pageReady = true;
            awaitingPage = false;
            lastUrl = webView.getUrl() == null ? "" : webView.getUrl();
            if (clickUrl != null) pendingRouteUrl = clickUrl;
        } else if (initialUrl != null) {
            // Cold start from the launcher plays the launch motion once. A notification tap or
            // an external deep link goes straight to its target without replaying the intro.
            pageLoadStartedAtMs = SystemClock.uptimeMillis();
            awaitingPage = true;
            pageReady = false;
            webPageRendered = false;
            loadTimeoutShown = false;
            boolean directDeepLink = clickUrl != null || startUrlFromIntent(getIntent()) != null;
            if (directDeepLink) {
                Log.i(TAG, "direct launch without animation " + initialUrl);
                if (webView != null) webView.setVisibility(View.VISIBLE);
                showDeepLinkPlaceholderFor(initialUrl);
            } else {
                beginLoadingOverlay(SplashMode.COLD);
            }
            webView.loadUrl(initialUrl);
        }

        requestVersionCheck();
        if (restored && clickUrl != null) consumePendingRouteIfReady();
    }

    private void addOverlay(View view) {
        root.addView(view, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));
    }

    // ---------------------------------------------------------------- WebView

    @SuppressLint("SetJavaScriptEnabled")
    private void createWebView() {
        webView = new WebView(this);
        webView.setBackgroundColor(palette.paper);
        webView.setOverScrollMode(View.OVER_SCROLL_NEVER);
        webView.setVerticalScrollBarEnabled(false);
        webView.setHorizontalScrollBarEnabled(false);
        webView.setFocusable(true);
        webView.setFocusableInTouchMode(true);

        WebSettings s = webView.getSettings();
        s.setJavaScriptEnabled(true);
        s.setDomStorageEnabled(true);
        s.setDatabaseEnabled(true);
        s.setUseWideViewPort(true);
        s.setLoadWithOverviewMode(true);
        s.setSupportZoom(false);
        s.setBuiltInZoomControls(false);
        s.setDisplayZoomControls(false);
        s.setMediaPlaybackRequiresUserGesture(true);
        s.setMixedContentMode(WebSettings.MIXED_CONTENT_NEVER_ALLOW);
        s.setAllowFileAccess(false);
        s.setAllowContentAccess(false);
        s.setGeolocationEnabled(false);
        s.setJavaScriptCanOpenWindowsAutomatically(false);
        s.setSupportMultipleWindows(true);
        s.setSaveFormData(false);
        s.setCacheMode(WebSettings.LOAD_DEFAULT);
        s.setUserAgentString(s.getUserAgentString() + " StudyOSApp/" + appVersionLabel);

        CookieManager.getInstance().setAcceptCookie(true);
        if (WebViewFeature.isFeatureSupported(WebViewFeature.DOCUMENT_START_SCRIPT)) {
            WebViewCompat.addDocumentStartJavaScript(
                    webView, documentStartScript(), Collections.singleton("*"));
        }
        webView.setWebViewClient(new ShellWebViewClient());
        webView.setWebChromeClient(new ShellChromeClient());

        // Isolated debug acceptance only: debuggable variants expose WebView DevTools for local
        // inspection; release builds keep it off.
        if ((getApplicationInfo().flags & ApplicationInfo.FLAG_DEBUGGABLE) != 0) {
            WebView.setWebContentsDebuggingEnabled(true);
        }

        // Keep the WebView below every native overlay even though it is created after them.
        root.addView(webView, 0, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));
        // D6/D4 bridge: only the configured HTTPS origin's main frame receives the restricted
        // WebMessageListener object. Unsupported WebViews get no JS-interface fallback.
        ReminderIntegration.attachToWebView(webView);
        webViewVersionLabel = resolveWebViewVersion();
    }

    private String resolveWebViewVersion() {
        try {
            PackageInfo info = WebViewCompat.getCurrentWebViewPackage(this);
            if (info != null && info.versionName != null && !info.versionName.trim().isEmpty()) {
                return getString(R.string.study_webview_chromium, info.versionName.trim());
            }
        } catch (RuntimeException ignored) {
            // fall through to user agent parsing
        }
        try {
            String ua = webView == null ? "" : webView.getSettings().getUserAgentString();
            Matcher matcher = CHROME_UA.matcher(ua == null ? "" : ua);
            if (matcher.find()) {
                return getString(R.string.study_webview_chromium, matcher.group(1));
            }
        } catch (RuntimeException ignored) {
            // unknown below
        }
        return getString(R.string.study_value_unknown);
    }

    /**
     * The existing document-start script plus a first-paint theme hint. The web client loads its
     * saved theme only after WASM/settings arrive; without the hint an explicitly chosen night
     * theme would paint light (system preference) for a few frames when the native overlay is
     * already revealing real content. The hint uses only the shell's last confirmed explicit theme
     * and the web's own applyTheme will still overwrite/remove it when its settings load.
     */
    private String documentStartScript() {
        String stored = prefs == null ? null
                : StudyThemeChoice.normalize(prefs.getString(StudyThemeChoice.KEY_THEME, null));
        String source = prefs == null ? null : prefs.getString(KEY_THEME_SOURCE, null);
        if (!THEME_SOURCE_APP.equals(source) || stored == null) {
            return nativeCapabilityScript() + DOCUMENT_START_SCRIPT;
        }
        String hint = "(function(){try{var T='" + stored + "';"
                + "function a(){try{if(document.documentElement){"
                + "document.documentElement.setAttribute('data-theme',T);return true;}}catch(e){}return false;}"
                + "if(!a()){try{var o=new MutationObserver(function(){if(a())o.disconnect();});"
                + "o.observe(document,{childList:true});}catch(e){}"
                + "try{document.addEventListener('DOMContentLoaded',a);}catch(e){}}}catch(e){}})();";
        return nativeCapabilityScript() + hint + DOCUMENT_START_SCRIPT;
    }

    private final class ShellWebViewClient extends WebViewClient {

        @Override
        public boolean shouldOverrideUrlLoading(@NonNull WebView view,
                                                @NonNull WebResourceRequest request) {
            Uri uri = request.getUrl();
            if (uri == null) return false;
            String scheme = uri.getScheme() == null ? "" : uri.getScheme().toLowerCase(Locale.ROOT);
            if ("http".equals(scheme) || "https".equals(scheme)) {
                if ("https".equals(scheme) && StudyServerConfig.isTrustedUrl(uri.toString())) {
                    return false; // StudyOS stays in the app.
                }
                return openExternally(uri);
            }
            if ("about".equals(scheme) || "blob".equals(scheme) || "data".equals(scheme)
                    || "javascript".equals(scheme)) {
                return false;
            }
            return openExternally(uri);
        }

        @Nullable
        @Override
        public WebResourceResponse shouldInterceptRequest(@NonNull WebView view,
                                                          @NonNull WebResourceRequest request) {
            Uri uri = request.getUrl();
            if (uri == null) return null;
            if (StudyServerConfig.isTrustedUrl(uri.toString())
                    && "/service-worker.js".equals(uri.getPath())) {
                Log.i(TAG, "service worker request blocked");
                return new WebResourceResponse("application/javascript", "utf-8",
                        404, "Not Found", null, new ByteArrayInputStream(new byte[0]));
            }
            return null;
        }

        @Override
        public void onPageStarted(WebView view, String url, android.graphics.Bitmap favicon) {
            Log.i(TAG, "page started " + url);
            onMainFrameStarted(url);
            pushSafeAreaToPage();
            injectAppVersionLabel();
        }

        @Override
        public void onPageFinished(WebView view, String url) {
            Log.i(TAG, "page finished " + url);
            if (url != null) lastUrl = url;
            if (!StudyPaths.isSignIn(url)) {
                loginGateDismissed = false;
                loginGateEpisodeShown = false;
            }
            pushSafeAreaToPage();
            injectAppVersionLabel();
            installLaunchProbe();
            updateSystemBarAppearance();
            webView.evaluateJavascript(
                    "(function(){var s=getComputedStyle(document.documentElement);" +
                            "return JSON.stringify({top:s.getPropertyValue('--safe-top').trim()," +
                            "bottom:s.getPropertyValue('--safe-bottom').trim()," +
                            "iw:innerWidth,ih:innerHeight," +
                            "lang:navigator.language," +
                            "stored:localStorage.getItem('Toolbelt.Blazor.I18nText.CurrentLanguage')," +
                            "html:document.documentElement.lang," +
                            "sw:(navigator.serviceWorker&&navigator.serviceWorker.controller)?'yes':'no'});})()",
                    value -> Log.i(TAG, "page metrics " + value));
            purgeLegacyServiceWorker();
            // onPageFinished fires before WASM has rendered; do not hand off here. Trigger the
            // real ready probe and the live state poll instead.
            if (awaitingPage && !webPageRendered) {
                webView.evaluateJavascript(READY_PROBE_JS, value -> onReadyProbeValue(value));
                scheduleReadyPolling();
            }
            requestPageStatePoll();
        }

        @Override
        public void doUpdateVisitedHistory(WebView view, String url, boolean isReload) {
            // Blazor uses the History API for in-app navigation; this is the only hook that sees
            // every SPA route change (no full page load, no onPageFinished).
            if (url != null) lastUrl = url;
            if (!isReload) {
                pushSafeAreaToPage();
                injectAppVersionLabel();
                onRouteVisited(url);
            }
            updateSystemBarAppearance();
            requestPageStatePoll();
        }

        @Override
        public void onReceivedError(@NonNull WebView view, @NonNull WebResourceRequest request,
                                    @NonNull WebResourceError error) {
            if (!request.isForMainFrame()) return;
            if (destroyed || isFinishing()) return;
            CharSequence desc = error.getDescription();
            String description = desc == null ? "" : desc.toString();
            if (description.contains("ERR_ABORTED")) return;
            Log.w(TAG, "main-frame error " + error.getErrorCode() + ": " + description);
            StudyErrorPolicy.Kind kind = StudyErrorPolicy.classifyWebError(
                    error.getErrorCode(), isNetworkAvailable());
            showNativeError(kind, false, false);
        }

        @Override
        public void onReceivedHttpError(@NonNull WebView view,
                                        @NonNull WebResourceRequest request,
                                        @NonNull WebResourceResponse errorResponse) {
            if (!request.isForMainFrame() || destroyed || isFinishing()) return;
            int status = errorResponse.getStatusCode();
            if (status == 401) {
                showNativeError(hadSession ? StudyErrorPolicy.Kind.LOGIN_EXPIRED
                        : StudyErrorPolicy.Kind.LOGIN_REQUIRED, hadSession, false);
                return;
            }
            StudyErrorPolicy.Kind kind = StudyErrorPolicy.classifyHttpStatus(status);
            if (kind != null) showNativeError(kind, false, false);
        }

        @Override
        public void onReceivedSslError(WebView view, SslErrorHandler handler,
                                       android.net.http.SslError error) {
            // Never "proceed": the study app is HTTPS-only, a broken chain is not a warning.
            handler.cancel();
            if (!destroyed) showNativeError(StudyErrorPolicy.Kind.TLS, false, false);
        }
    }

    private final class ShellChromeClient extends WebChromeClient {

        @Override
        public boolean onShowFileChooser(WebView view, ValueCallback<Uri[]> callback,
                                         FileChooserParams params) {
            if (filePathCallback != null) {
                filePathCallback.onReceiveValue(null);
            }
            filePathCallback = callback;

            Intent intent = new Intent(Intent.ACTION_GET_CONTENT);
            intent.addCategory(Intent.CATEGORY_OPENABLE);
            intent.setType("*/*");
            if (params != null && params.getMode() == FileChooserParams.MODE_OPEN_MULTIPLE) {
                intent.putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true);
            }
            try {
                startActivityForResult(
                        Intent.createChooser(intent, getString(R.string.choose_file)),
                        FILE_CHOOSER_REQUEST);
                return true;
            } catch (ActivityNotFoundException e) {
                filePathCallback = null;
                Toast.makeText(MainActivity.this, R.string.no_file_picker, Toast.LENGTH_SHORT).show();
                return false;
            }
        }

        @Override
        public void onPermissionRequest(android.webkit.PermissionRequest request) {
            // The app requests no camera/microphone: deny instead of silently granting.
            request.deny();
        }

        @Override
        public boolean onCreateWindow(WebView view, boolean isDialog, boolean isUserGesture,
                                      android.os.Message resultMsg) {
            final WebView popup = new WebView(MainActivity.this);
            popup.setWebViewClient(new WebViewClient() {
                @Override
                public boolean shouldOverrideUrlLoading(WebView v, WebResourceRequest request) {
                    Uri uri = request.getUrl();
                    if (uri != null) routePopup(uri);
                    ui.postDelayed(() -> {
                        try {
                            popup.stopLoading();
                            popup.destroy();
                        } catch (Exception ignored) {
                            // Already gone.
                        }
                    }, 800);
                    return true;
                }
            });
            WebView.WebViewTransport transport = (WebView.WebViewTransport) resultMsg.obj;
            transport.setWebView(popup);
            resultMsg.sendToTarget();
            return true;
        }

        @Override
        public boolean onConsoleMessage(android.webkit.ConsoleMessage message) {
            if (message != null && message.messageLevel() == android.webkit.ConsoleMessage.MessageLevel.ERROR) {
                Log.w(TAG, "web: " + message.message());
            }
            return true;
        }
    }

    // ---------------------------------------------------------------- page readiness / polling

    private void onMainFrameStarted(@Nullable String url) {
        lastUrl = url == null ? "" : url;
        awaitingPage = true;
        pageReady = false;
        webPageRendered = false;
        loadTimeoutShown = false;
        pageLoadStartedAtMs = SystemClock.uptimeMillis();
        remindersMarkerKnown = false;
        remindersWebEntryHasMarker = false;
        if (!StudyPaths.isSignIn(url)) {
            loginGateDismissed = false;
            loginGateEpisodeShown = false;
        }
        if (errorView != null && errorView.isShowing()) {
            errorView.hide();
            if (webView != null) webView.setVisibility(View.VISIBLE);
        }
        updateRemindersInfoButtonVisibility();
        if (!splashActive) scheduleReadyPolling();
    }

    private void scheduleReadyPolling() {
        if (readyPollScheduled || destroyed || activityPaused || webView == null) return;
        readyPollScheduled = true;
        ui.postDelayed(readyPollRunnable, StudyMotion.READY_POLL_MS);
    }

    private void onReadyProbeValue(String value) {
        if (destroyed || webView == null || activityPaused) return;
        if (errorView.isShowing() || splashReplay) return;
        JSONObject o = parseJsObject(value);
        if (o == null || !o.optBoolean("ready", false)) return;
        if (!awaitingPage && webPageRendered) return;

        boolean pub = o.optBoolean("pub", false);
        String path = o.optString("path", "/");
        awaitingPage = false;
        webPageRendered = true;
        pageReady = true;
        loadTimeoutShown = false;

        if (pub) {
            if (StudyPaths.isLogin(path) && !loginGateDismissed && !loginGateEpisodeShown) {
                boolean expired = hadSession;
                if (splashActive && !splashHandoff) {
                    pendingLoginGate = true;
                    pendingLoginExpired = expired;
                } else {
                    showLoginGate(expired);
                }
            }
        } else {
            hadSession = true;
            prefs.edit().putBoolean(KEY_HAD_SESSION, true).apply();
            loginGateDismissed = false;
            loginGateEpisodeShown = false;
        }

        startPageTicker();
        hideDeepLinkPlaceholder();
        if (!pub) consumePendingRouteIfReady();
        if (splashActive && !splashHandoff && !splashReplay) onWebReadyForSplash();
        updateRemindersInfoButtonVisibility();
        requestPageStatePoll();
    }

    /** Route changed by History API: update session/reminders entry state for the new path. */
    private void onRouteVisited(@Nullable String url) {
        if (url == null) return;
        if (!StudyPaths.isSignIn(url)) {
            loginGateDismissed = false;
            loginGateEpisodeShown = false;
        }
        if (!StudyPaths.isReminders(url)) {
            remindersMarkerKnown = false;
            remindersWebEntryHasMarker = false;
        }
        // SPA transition onto the login route (rare; sign-in normally force-loads).
        if (StudyPaths.isLogin(url) && webPageRendered && !loginGateDismissed
                && !loginGateEpisodeShown && !splashActive && !errorView.isShowing()) {
            showLoginGate(hadSession);
        }
        if (!StudyPaths.isSignIn(url)) consumePendingRouteIfReady();
        updateRemindersInfoButtonVisibility();
    }

    // ---------------------------------------------------------------- cold splash / replay / handoff

    /** Shows the native loading overlay; caller has already set pageReady/awaitingPage for retries. */
    /**
     * Shows the native launch overlay. Caller has already set pageReady/awaitingPage for retries.
     * COLD plays the full "turn the page" intro once; REPLAY is the explicit App Info demo (no
     * reload, synthetic 650 ms handover only); RETRY holds the opened page while reloading.
     */
    private void beginLoadingOverlay(SplashMode mode) {
        boolean replay = mode == SplashMode.REPLAY;
        reducedMotionActive = isReducedMotion();
        if (appInfoView != null) appInfoView.hide();
        if (startupView != null) startupView.hide();
        stopStartupTicker();
        if (errorView != null) errorView.hide();
        ui.removeCallbacks(splashTargetTimeoutRunnable);
        ui.removeCallbacks(splashFinishRunnable);
        launchFinishScheduled = false;
        restoreWebCanvas();
        launchCanvasRestoreAtMs = 0L;
        pendingLoginGate = false;
        splashActive = true;
        splashReplay = replay;
        splashHandoff = false;
        splashReadyRequested = false;
        splashReadyAtMs = -1L;
        // Keep the WebView visible underneath the fully opaque overlay so the real first screen is
        // already painted when the overlay starts revealing it (no blank gap on slower devices).
        if (webView != null) webView.setVisibility(View.VISIBLE);
        if (splashView != null) {
            splashView.setClickable(true);
            splashView.setSafeInsets(insetTopPx, insetBottomPx);
            long offset = mode == SplashMode.RETRY ? 1300L : 0L;
            splashView.start(replay, offset, reducedMotionActive, splashListener);
        }
        syncAdaptiveState();
        updateRemindersInfoButtonVisibility();
        if (!replay) scheduleReadyPolling();
    }

    /** First usable content frame for the launch overlay: latch the ready time once. */
    private void onWebReadyForSplash() {
        if (destroyed || !splashActive || splashHandoff || splashReplay) return;
        if (splashReadyRequested || errorView.isShowing() || !pageReady) return;
        splashReadyRequested = true;
        splashReadyAtMs = splashView == null ? 0L
                : Math.max(0L, Math.round(splashView.elapsedNowMs()));
        Log.i(TAG, "launch content ready at " + splashReadyAtMs + "ms");
        ui.removeCallbacks(splashTargetTimeoutRunnable);
        ui.postDelayed(splashTargetTimeoutRunnable, LAUNCH_TARGET_PROBE_TIMEOUT_MS);
        requestSplashTarget();
    }

    /**
     * Reads the live classroom geometry once from the rendered page (never per frame). If the
     * read-only helper is missing (old web, login page, terminal scene, morph/bell) the probe
     * returns null and the overlay takes the short fade-out path instead of inventing a target.
     */
    private void requestSplashTarget() {
        if (!splashActive || splashHandoff || !splashReadyRequested) return;
        if (webView == null || destroyed) {
            completeSplashReady(null);
            return;
        }
        webView.evaluateJavascript(StudyLaunchWeb.READ_JS, value -> {
            if (destroyed || !splashActive || splashHandoff || !splashReadyRequested) return;
            JSONObject o = parseJsObject(value);
            if (o != null && o.optInt("v", -1) == 0) {
                // The document-start module import has not resolved yet: retry briefly instead
                // of giving up on the live target (bounded by the existing 160 ms timeout).
                ui.postDelayed(this::requestSplashTarget, 16L);
                return;
            }
            if (o != null && o.optInt("v", -1) < 0) {
                String reason = o.optString("reason", "");
                if ("noController".equals(reason) || "noStage".equals(reason)
                        || "stageSize".equals(reason) || "viewport".equals(reason)) {
                    ui.postDelayed(this::requestSplashTarget, 16L);
                    return;
                }
                Log.i(TAG, "launch target fallback reason=" + reason);
            }
            StudyLaunchTarget live = null;
            if (o != null && o.optInt("v", -1) == 1 && splashView != null) {
                float density = getResources().getDisplayMetrics().density;
                int w = splashView.getWidth();
                int h = splashView.getHeight();
                if (w > 0 && h > 0) {
                    float stageWidth = Math.min(w, 430f * density);
                    float originX = (w - stageWidth) / 2f;
                    live = StudyLaunchTarget.parse(o, splashView.elapsedNowMs(),
                            originX, 0f, stageWidth / 390f, h / 844f, w, h);
                }
            }
            completeSplashReady(live);
        });
    }

    private void completeSplashReady(@Nullable StudyLaunchTarget liveTarget) {
        if (destroyed || !splashActive || splashHandoff || !splashReadyRequested) return;
        if (activityPaused) {
            // A late callback must never start the join while the Activity is in the background.
            splashReadyRequested = false;
            splashReadyAtMs = -1L;
            ui.removeCallbacks(splashTargetTimeoutRunnable);
            return;
        }
        ui.removeCallbacks(splashTargetTimeoutRunnable);
        long readyAt = splashReadyAtMs < 0L
                ? (splashView == null ? 0L : Math.max(0L, Math.round(splashView.elapsedNowMs())))
                : splashReadyAtMs;
        if (reducedMotionActive || splashView == null) {
            finishSplashHandoff();
            return;
        }
        if (liveTarget != null) hideWebCanvas();
        splashHandoff = true;
        Log.i(TAG, "launch target " + (liveTarget == null ? "fallback"
                : (liveTarget.lesson ? "lesson/" + liveTarget.subject : "circle")
                + " q=" + liveTarget.markerU() + " readyAt=" + readyAt + "ms"));
        // Real content is already interactive underneath: never let the overlay eat taps.
        splashView.setClickable(false);
        splashView.lockReady(readyAt, liveTarget);
        syncAdaptiveState();
        updateRemindersInfoButtonVisibility();
    }

    /** Called once from the overlay's final frame. */
    private void onSplashMotionDone() {
        if (destroyed || !splashActive || !splashHandoff) return;
        Log.i(TAG, "launch motion done");
        boolean restored = false;
        if (webCanvasHiddenByLaunch) {
            // The frame jumped straight to done: restore now and still give the WebView a moment.
            restoreWebCanvas();
            launchCanvasRestoreAtMs = SystemClock.uptimeMillis();
            restored = true;
        }
        long sinceRestore = launchCanvasRestoreAtMs <= 0L ? Long.MAX_VALUE
                : SystemClock.uptimeMillis() - launchCanvasRestoreAtMs;
        if (!launchFinishScheduled && (restored || sinceRestore < 24L)) {
            launchFinishScheduled = true;
            long wait = restored ? 36L : Math.max(0L, 24L - sinceRestore);
            ui.postDelayed(splashFinishRunnable, wait);
            return;
        }
        finishSplashHandoff();
    }

    private void hideWebCanvas() {
        if (webView == null) return;
        webView.evaluateJavascript(StudyLaunchWeb.HIDE_CANVAS_JS, null);
        webCanvasHiddenByLaunch = true;
    }

    private void restoreWebCanvas() {
        if (!webCanvasHiddenByLaunch) return;
        webCanvasHiddenByLaunch = false;
        if (webView != null) {
            webView.evaluateJavascript(StudyLaunchWeb.SHOW_CANVAS_JS, null);
        }
    }

    private void installLaunchProbe() {
        if (webView == null) return;
        webView.evaluateJavascript(StudyLaunchWeb.INSTALL_JS, null);
    }

    private void finishSplashHandoff() {
        if (destroyed) return;
        ui.removeCallbacks(splashTargetTimeoutRunnable);
        ui.removeCallbacks(splashFinishRunnable);
        launchFinishScheduled = false;
        restoreWebCanvas();
        splashView.animate().cancel();
        boolean wasReplay = splashReplay;
        splashActive = false;
        splashHandoff = false;
        splashReplay = false;
        splashReadyRequested = false;
        splashReadyAtMs = -1L;
        launchCanvasRestoreAtMs = 0L;
        splashView.stop();
        Log.i(TAG, "launch handoff finished");
        syncAdaptiveState();
        if (webView != null && errorView != null && !errorView.isShowing()) {
            webView.setVisibility(View.VISIBLE);
        }
        if (pendingLoginGate) {
            pendingLoginGate = false;
            boolean expired = pendingLoginExpired;
            pendingLoginExpired = false;
            showLoginGate(expired);
        } else if (!wasReplay && errorView != null && !errorView.isShowing() && webView != null
                && appInfoView != null && !appInfoView.isShowing()
                && startupView != null && !startupView.isShowing()) {
            webView.requestFocus();
        }
        updateRemindersInfoButtonVisibility();
    }

    private void startReplaySplash() {
        if (webView == null) return;
        if (!webPageRendered || errorView.isShowing()) {
            onOverlayClosed();
            return;
        }
        beginLoadingOverlay(SplashMode.REPLAY);
    }

    private boolean isReducedMotion() {
        try {
            float scale = Settings.Global.getFloat(getContentResolver(),
                    Settings.Global.ANIMATOR_DURATION_SCALE, 1f);
            return StudyMotion.isReducedMotion(scale);
        } catch (RuntimeException e) {
            return false;
        }
    }

    // ---------------------------------------------------------------- live state poll (theme / snapshot / reminders marker)

    private void startPageTicker() {
        if (pageTickerScheduled || destroyed || activityPaused) return;
        pageTickerScheduled = true;
        ui.postDelayed(pageTickerRunnable, StudyMotion.STATUS_REFRESH_MS);
    }

    private void stopPageTicker() {
        pageTickerScheduled = false;
        ui.removeCallbacks(pageTickerRunnable);
    }

    private void requestPageStatePoll() {
        if (destroyed || activityPaused || webView == null || !webPageRendered) return;
        webView.evaluateJavascript(STATE_PROBE_JS, value -> onStateProbeValue(value));
    }

    private void onStateProbeValue(String value) {
        if (destroyed || activityPaused) return;
        JSONObject o = parseJsObject(value);
        if (o == null || !o.has("path")) return;

        // Effective web theme: explicit data-theme, else prefers-color-scheme (same as u2CurrentTheme).
        String explicit = o.isNull("explicit") ? null : o.optString("explicit", null);
        boolean prefersLight = o.optBoolean("prefersLight", !darkTheme);
        String effective = StudyThemeChoice.effective(explicit, prefersLight);
        String stored = prefs.getString(StudyThemeChoice.KEY_THEME, null);
        String source = prefs.getString(KEY_THEME_SOURCE, null);
        String newSource = explicit != null ? THEME_SOURCE_APP : THEME_SOURCE_SYSTEM;
        if (!effective.equals(stored) || !newSource.equals(source)) {
            prefs.edit().putString(StudyThemeChoice.KEY_THEME, effective)
                    .putString(KEY_THEME_SOURCE, newSource).apply();
        }
        // Keep the application's own night mode aligned with the last confirmed effective theme
        // so the next system starting window (Android 12+) resolves the same paper/night resources.
        StudyAppNightMode.sync(this, THEME_SOURCE_APP.equals(newSource),
                StudyThemeChoice.DARK.equals(effective));
        boolean webDark = StudyThemeChoice.DARK.equals(effective);
        if (webDark != darkTheme) applyNativeTheme(webDark);

        // Cached, whitelisted classroom snapshot for the next cold splash alignment.
        Object snap = o.opt("snap");
        if (snap instanceof JSONObject) {
            String storage = StudySplashModel.storageJsonFromPage(snap.toString(),
                    System.currentTimeMillis());
            if (storage != null && !storage.equals(prefs.getString(KEY_CLASSROOM_SNAPSHOT, null))) {
                prefs.edit().putString(KEY_CLASSROOM_SNAPSHOT, storage).apply();
            }
        }

        // /reminders fallback info entry: only when the page has no web-owned info button.
        boolean onRem = o.optBoolean("onRem", false);
        if (onRem) {
            remindersWebEntryHasMarker = o.optBoolean("marker", false);
            remindersMarkerKnown = true;
        } else {
            remindersWebEntryHasMarker = false;
            remindersMarkerKnown = false;
        }
        updateRemindersInfoButtonVisibility();
    }

    private void applyNativeTheme(boolean dark) {
        if (destroyed) return;
        darkTheme = dark;
        palette = StudyPalette.of(this, dark);
        Window window = getWindow();
        window.setBackgroundDrawable(new ColorDrawable(palette.paper));
        root.setBackgroundColor(palette.paper);
        if (webView != null) webView.setBackgroundColor(palette.paper);
        if (splashView != null) splashView.applyPalette(palette);
        if (errorView != null) errorView.applyPalette(palette);
        if (appInfoView != null) appInfoView.applyPalette(palette);
        if (startupView != null) startupView.applyPalette(palette);
        if (serverSetupView != null) serverSetupView.applyPalette(palette);
        if (deepLinkPlaceholder != null) deepLinkPlaceholder.applyPalette(palette);
        createRemindersInfoButton();
        updateRemindersInfoButtonVisibility();
        applySystemBarAppearance();
    }

    private void applySystemBarAppearance() {
        Window window = getWindow();
        WindowInsetsControllerCompat controller =
                WindowCompat.getInsetsController(window, window.getDecorView());
        boolean lightBackground = !darkTheme;
        controller.setAppearanceLightStatusBars(lightBackground);
        controller.setAppearanceLightNavigationBars(lightBackground);
        window.setStatusBarColor(Color.TRANSPARENT);
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O && lightBackground) {
            // API 24-25 cannot draw dark navigation icons; use an ink bar instead of white-on-paper.
            window.setNavigationBarColor(palette.ink);
        } else {
            window.setNavigationBarColor(Color.TRANSPARENT);
        }
    }

    // ---------------------------------------------------------------- /reminders fallback info entry

    private void createRemindersInfoButton() {
        if (root == null || palette == null) return;
        if (remindersInfoButton != null) {
            root.removeView(remindersInfoButton);
        }
        ImageButton button = StudyWidgets.circleButton(this, palette, R.drawable.study_ic_info,
                getString(R.string.study_app_info_content_desc));
        button.setOnClickListener(v -> openAppInfo());
        button.setVisibility(View.GONE);
        root.addView(button);
        remindersInfoButton = button;
        updateRemindersInfoButtonLayout();
        updateRemindersInfoButtonVisibility();
    }

    private void updateRemindersInfoButtonLayout() {
        if (remindersInfoButton == null) return;
        ViewGroup.LayoutParams raw = remindersInfoButton.getLayoutParams();
        FrameLayout.LayoutParams lp;
        if (raw instanceof FrameLayout.LayoutParams) {
            lp = (FrameLayout.LayoutParams) raw;
        } else {
            lp = new FrameLayout.LayoutParams(dp(48f), dp(48f));
        }
        lp.gravity = Gravity.TOP | Gravity.END;
        lp.width = dp(48f);
        lp.height = dp(48f);
        lp.topMargin = insetTopPx + dp(8f);
        lp.rightMargin = dp(10f);
        remindersInfoButton.setLayoutParams(lp);
    }

    private void updateRemindersInfoButtonVisibility() {
        if (remindersInfoButton == null) return;
        boolean show = webView != null && webPageRendered && pageReady && !splashActive
                && !splashHandoff && errorView != null && !errorView.isShowing()
                && appInfoView != null && !appInfoView.isShowing()
                && startupView != null && !startupView.isShowing()
                && StudyPaths.isReminders(lastUrl)
                && remindersMarkerKnown && !remindersWebEntryHasMarker;
        remindersInfoButton.setVisibility(show ? View.VISIBLE : View.GONE);
    }

    // ---------------------------------------------------------------- native overlay actions

    private final StudyAppInfoView.Listener appInfoListener = new StudyAppInfoView.Listener() {
        @Override
        public void onClose() {
            closeAppInfo();
        }

        @Override
        public void onOpenReminders() {
            openRemindersPage();
        }

        @Override
        public void onOpenStartup() {
            openStartup();
        }

        @Override
        public void onReplaySplash() {
            if (appInfoView.isShowing()) appInfoView.hide();
            startReplaySplash();
        }

        @Override
        public void onRefreshRequested() {
            requestVersionCheck();
        }

        @Override
        public void onChangeServer() {
            openServerSetup(true);
        }
    };

    private final StudyServerSetupView.Listener serverSetupListener =
            new StudyServerSetupView.Listener() {
                @Override
                public void onSaveServer(String normalizedOrigin) {
                    switchServer(normalizedOrigin);
                }

                @Override
                public void onCancelServerChange() {
                    if (serverSetupView != null && serverSetupView.isBusy()) return;
                    if (serverSetupView != null && serverSetupView.isChangeMode()) {
                        closeServerSetup();
                    } else {
                        finish();
                    }
                }
            };

    private final StudyStartupView.Listener startupListener = new StudyStartupView.Listener() {
        @Override
        public void onClose() {
            closeStartup();
        }

        @Override
        public void onOpenAppInfo() {
            openAppInfo();
        }

        @Override
        public void onOpenSystemSettings() {
            openAppSystemSettings();
        }

        @Override
        public void onOpenReminders() {
            openRemindersPage();
        }

        @Override
        public void onSyncNow() {
            syncNowFromNative();
        }

        @Override
        public void onTestChanged() {
            refreshStartupStatus();
        }
    };

    private void handleOpenNativeTarget(@Nullable String target) {
        if (target == null) return;
        if (splashActive) return;
        switch (target) {
            case "app_info":
                openAppInfo();
                break;
            case "startup_background":
                openStartup();
                break;
            default:
                Log.i(TAG, "open-native target ignored: " + target);
                break;
        }
    }

    private void hideImeAndWebFocus() {
        if (webView == null) return;
        try {
            InputMethodManager imm = getSystemService(InputMethodManager.class);
            if (imm != null) imm.hideSoftInputFromWindow(webView.getWindowToken(), 0);
        } catch (RuntimeException ignored) {
            // keyboard is not essential for opening a native page
        }
        webView.clearFocus();
    }

    private void openAppInfo() {
        if (destroyed || appInfoView == null || webView == null) return;
        if (splashActive) return;
        if (appInfoView.isShowing()) {
            updateAppInfoVersionInfo();
            requestVersionCheck();
            return;
        }
        appInfoView.hide(); // no-op guard
        startupView.hide();
        stopStartupTicker();
        hideImeAndWebFocus();
        webView.setVisibility(View.INVISIBLE);
        refreshStartupSummary(lastShellStatus());
        updateAppInfoVersionInfo();
        refreshDisplayRates();
        appInfoView.show();
        requestVersionCheck();
        updateRemindersInfoButtonVisibility();
        syncAdaptiveState();
    }

    private void closeAppInfo() {
        if (appInfoView == null) return;
        appInfoView.hide();
        onOverlayClosed();
    }

    private void openStartup() {
        if (destroyed || startupView == null || webView == null) return;
        if (splashActive) return;
        if (startupView.isShowing()) {
            refreshStartupStatus();
            startStartupTicker();
            return;
        }
        appInfoView.hide();
        hideImeAndWebFocus();
        webView.setVisibility(View.INVISIBLE);
        startupView.show();
        refreshStartupStatus();
        startStartupTicker();
        updateRemindersInfoButtonVisibility();
        syncAdaptiveState();
    }

    private void closeStartup() {
        if (startupView == null) return;
        startupView.hide();
        stopStartupTicker();
        refreshStartupSummary(lastShellStatus());
        onOverlayClosed();
    }

    /** Reveals the WebView again after a native page closes (unless an error/splash covers it). */
    private void onOverlayClosed() {
        if (destroyed || webView == null) return;
        if (errorView != null && !errorView.isShowing() && !splashActive) {
            webView.setVisibility(View.VISIBLE);
            webView.requestFocus();
        }
        updateRemindersInfoButtonVisibility();
        syncAdaptiveState();
    }

    private void openRemindersPage() {
        if (destroyed || webView == null) return;
        appInfoView.hide();
        startupView.hide();
        stopStartupTicker();
        if (errorView.isShowing()) errorView.hide();
        webView.setVisibility(View.VISIBLE);
        String current = webView.getUrl();
        if (!StudyPaths.isReminders(current)) {
            webView.loadUrl(StudyServerConfig.url("/reminders"));
        } else {
            webView.requestFocus();
        }
        updateRemindersInfoButtonVisibility();
        syncAdaptiveState();
    }

    private void openAppSystemSettings() {
        try {
            Intent intent = new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
                    Uri.fromParts("package", getPackageName(), null));
            startActivity(intent);
        } catch (ActivityNotFoundException | SecurityException e) {
            Toast.makeText(this, R.string.study_autostart_note, Toast.LENGTH_LONG).show();
        }
    }

    private void syncNowFromNative() {
        if (startupView == null) return;
        long now = System.currentTimeMillis();
        startupView.beginSyncRequest(now);
        try {
            ReminderIntegration.onForeground();
        } catch (RuntimeException e) {
            Log.w(TAG, "foreground sync request failed: " + e.getClass().getSimpleName());
        }
        refreshStartupStatus();
        startStartupTicker();
    }

    // ---------------------------------------------------------------- server address

    /** Shows the native server form. In first-run mode there is no WebView instantiated yet. */
    private void openServerSetup(boolean changingServer) {
        if (destroyed || serverSetupView == null) return;
        hideImeAndWebFocus();
        serverSetupView.show(changingServer,
                changingServer ? StudyServerConfig.currentOrigin() : "");
        updateRemindersInfoButtonVisibility();
        syncAdaptiveState();
    }

    private void closeServerSetup() {
        if (serverSetupView == null) return;
        serverSetupView.hide();
        if (appInfoView != null && appInfoView.isShowing()) {
            appInfoView.bringToFront();
        } else {
            onOverlayClosed();
        }
        updateRemindersInfoButtonVisibility();
        syncAdaptiveState();
    }

    /**
     * Persists and activates a validated origin. Switching clears every login-, plan- and
     * credential-bearing store before the first request to the new server, then rebuilds the
     * Activity (and therefore the WebView and bridge) against the new origin.
     */
    private void switchServer(String normalizedOrigin) {
        if (destroyed || serverSetupView == null) return;
        String target;
        try {
            target = StudyServerConfig.normalizeOrigin(normalizedOrigin);
        } catch (IllegalArgumentException e) {
            serverSetupView.showError(R.string.study_server_invalid);
            return;
        }
        if (StudyServerConfig.isUserConfigured()
                && target.equals(StudyServerConfig.currentOrigin())) {
            closeServerSetup();
            return;
        }
        serverSetupView.setBusy(true);
        try {
            // Clears any old or legacy state (including data left by an older build that had no
            // saved origin): local plan, alarms, notifications, device credential and job.
            ReminderIntegration.onServerChanged(this);
        } catch (RuntimeException e) {
            Log.w(TAG, "native reminder cleanup failed: " + e.getClass().getSimpleName());
        }
        if (!StudyServerStore.save(this, target)) {
            serverSetupView.setBusy(false);
            serverSetupView.showError(R.string.study_server_save_failed);
            return;
        }
        StudyServerConfig.setOrigin(target);
        // The server build marker, classroom snapshot and had-session flag describe the old
        // server only. Theme choice is server-independent and stays.
        if (prefs != null) {
            prefs.edit().remove(KEY_SERVER_BUILD).remove(KEY_CLASSROOM_SNAPSHOT)
                    .remove(KEY_HAD_SESSION).commit();
        }
        hadSession = false;
        clearWebViewDataAndRestart();
    }

    /**
     * Clears cookies, WebStorage/local storage, cache and form state of the previous origin,
     * then starts a fresh Activity task. Removing all cookies is deliberate: only one origin is
     * ever configured, and no cookie/session may be shared with the next server.
     */
    private void clearWebViewDataAndRestart() {
        try {
            if (webView != null) {
                webView.stopLoading();
                webView.clearCache(true);
                webView.clearHistory();
                webView.clearFormData();
            }
        } catch (RuntimeException ignored) {
            // Continue with the profile-wide cleanup below.
        }
        try {
            WebStorage.getInstance().deleteAllData();
        } catch (RuntimeException ignored) {
            // Continue: CookieManager still clears the session below.
        }
        try {
            CookieManager cookies = CookieManager.getInstance();
            cookies.removeAllCookies(cleared -> {
                cookies.flush();
                ui.post(this::restartForServerChange);
            });
        } catch (RuntimeException e) {
            restartForServerChange();
        }
    }

    private void restartForServerChange() {
        if (destroyed || isFinishing()) return;
        Intent restart = new Intent(this, MainActivity.class);
        restart.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_CLEAR_TASK);
        startActivity(restart);
        finish();
    }

    // ---------------------------------------------------------------- startup / background status

    @Nullable
    private Map<String, Object> lastShellStatus() {
        try {
            return ReminderIntegration.shellStatus(this, System.currentTimeMillis());
        } catch (RuntimeException e) {
            Log.w(TAG, "shellStatus failed: " + e.getClass().getSimpleName());
            return null;
        }
    }

    private void refreshStartupStatus() {
        long now = System.currentTimeMillis();
        Map<String, Object> status = lastShellStatus();
        if (startupView != null && startupView.isShowing()) {
            startupView.refresh(status, isNetworkAvailable(), now);
        }
        refreshStartupSummary(status);
    }

    private void refreshStartupSummary(@Nullable Map<String, Object> status) {
        if (appInfoView == null) return;
        StudyReminderStatus parsed = StudyReminderStatus.from(status);
        CharSequence value = getString(R.string.study_row_restore_value);
        if (parsed.available && Boolean.FALSE.equals(parsed.backgroundEnabled)) {
            value = getString(R.string.study_disabled);
        }
        appInfoView.setStartupSummary(value, true);
    }

    private void startStartupTicker() {
        if (startupTickerScheduled || destroyed || activityPaused) return;
        if (startupView == null || !startupView.isShowing()) return;
        startupTickerScheduled = true;
        ui.postDelayed(startupTickerRunnable, StudyMotion.STATUS_REFRESH_MS);
    }

    private void stopStartupTicker() {
        startupTickerScheduled = false;
        ui.removeCallbacks(startupTickerRunnable);
    }

    // ---------------------------------------------------------------- error / session screens

    private void showLoginGate(boolean expired) {
        if (destroyed || errorView == null) return;
        hideDeepLinkPlaceholder();
        loginGateEpisodeShown = true;
        if (webView != null) webView.setVisibility(View.INVISIBLE);
        errorView.show(expired ? StudyErrorPolicy.Kind.LOGIN_EXPIRED
                : StudyErrorPolicy.Kind.LOGIN_REQUIRED, expired, palette, errorActionListener);
        updateRemindersInfoButtonVisibility();
        syncAdaptiveState();
    }

    private void showNativeError(StudyErrorPolicy.Kind kind, boolean expired, boolean fromTimeout) {
        if (destroyed || errorView == null) return;
        hideDeepLinkPlaceholder();
        if (splashActive) {
            ui.removeCallbacks(splashTargetTimeoutRunnable);
            ui.removeCallbacks(splashFinishRunnable);
            launchFinishScheduled = false;
            restoreWebCanvas();
            launchCanvasRestoreAtMs = 0L;
            splashActive = false;
            splashHandoff = false;
            splashReplay = false;
            splashReadyRequested = false;
            splashReadyAtMs = -1L;
            splashView.animate().cancel();
            splashView.stop();
        }
        pendingLoginGate = false;
        if (appInfoView != null) appInfoView.hide();
        if (startupView != null) startupView.hide();
        stopStartupTicker();
        awaitingPage = false;
        pageReady = false;
        webPageRendered = false;
        remindersMarkerKnown = false;
        loadTimeoutShown = false;
        if (fromTimeout && webView != null) {
            try {
                webView.stopLoading();
            } catch (RuntimeException ignored) {
                // already stopped
            }
        }
        if (webView != null) webView.setVisibility(View.INVISIBLE);
        errorView.show(kind, expired, palette, errorActionListener);
        updateRemindersInfoButtonVisibility();
        syncAdaptiveState();
    }

    private void revealLogin() {
        if (destroyed || webView == null) return;
        hideDeepLinkPlaceholder();
        errorView.hide();
        loginGateDismissed = true;
        loginGateEpisodeShown = true;
        webView.setVisibility(View.VISIBLE);
        String url = webView.getUrl();
        boolean onLogin = StudyPaths.isLogin(url);
        if (!onLogin) {
            webView.loadUrl(StudyServerConfig.url("/login"));
        } else {
            // The Web login page is already loaded and rendered; just reveal it without a reload.
            awaitingPage = false;
            pageReady = true;
            webPageRendered = true;
            requestPageStatePoll();
        }
        webView.requestFocus();
        updateRemindersInfoButtonVisibility();
        syncAdaptiveState();
    }

    private void retryLoadFromError() {
        if (destroyed || webView == null) return;
        // Keep cookies, localStorage and caches: a retry only reloads the page.
        errorView.hide();
        awaitingPage = true;
        pageReady = false;
        webPageRendered = false;
        loadTimeoutShown = false;
        pageLoadStartedAtMs = SystemClock.uptimeMillis();
        beginLoadingOverlay(SplashMode.RETRY);
        webView.reload();
    }

    // ---------------------------------------------------------------- navigation

    @Override
    public void onBackPressed() {
        if (serverSetupView != null && serverSetupView.isShowing()) {
            if (serverSetupView.isBusy()) return;
            if (serverSetupView.isChangeMode()) {
                closeServerSetup();
            } else {
                finish();
            }
            return;
        }
        if (splashActive) {
            if (splashReplay) {
                finishSplashHandoff();
            } else {
                finish();
            }
            return;
        }
        if (appInfoView != null && appInfoView.isShowing()) {
            if (appInfoView.handleBack()) return;
            closeAppInfo();
            return;
        }
        if (startupView != null && startupView.isShowing()) {
            closeStartup();
            return;
        }
        if (errorView != null && errorView.isShowing()) {
            StudyErrorPolicy.Kind kind = errorView.kind();
            boolean login = kind == StudyErrorPolicy.Kind.LOGIN_REQUIRED
                    || kind == StudyErrorPolicy.Kind.LOGIN_EXPIRED;
            errorView.hide();
            if (login) {
                loginGateDismissed = true;
                loginGateEpisodeShown = true;
            }
            if (webView != null) {
                webView.setVisibility(View.VISIBLE);
                if (webView.canGoBack()) {
                    webView.goBack();
                } else {
                    finish();
                }
            } else {
                finish();
            }
            updateRemindersInfoButtonVisibility();
            return;
        }
        if (webView != null && webView.canGoBack()) {
            // Never walk back into the sign-in flow: after a forceLoad sign-in the login page is
            // still a history entry, and back at the app root must leave the app.
            WebBackForwardList history = webView.copyBackForwardList();
            int index = history.getCurrentIndex();
            if (index > 0) {
                String previous = history.getItemAtIndex(index - 1).getUrl();
                if (isSignInUrl(previous)) {
                    finish();
                    return;
                }
            }
            webView.goBack();
            return;
        }
        super.onBackPressed();
    }

    private static boolean isSignInUrl(@Nullable String url) {
        return StudyPaths.isSignIn(url);
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        if (webView == null || destroyed) return;
        String notificationUrl = resolveNotificationClickUrl(intent);
        if (notificationUrl != null) {
            Log.i(TAG, "onNewIntent notification route");
            handleIncomingRoute(notificationUrl);
            return;
        }
        String url = startUrlFromIntent(intent);
        if (url != null) {
            Log.i(TAG, "onNewIntent deep-link route");
            handleIncomingRoute(url);
        }
    }

    private void closeOverlaysForNavigation() {
        if (appInfoView != null) appInfoView.hide();
        if (startupView != null) startupView.hide();
        stopStartupTicker();
        if (errorView != null) errorView.hide();
        if (splashActive) finishSplashHandoff();
        if (webView != null && !splashActive) webView.setVisibility(View.VISIBLE);
    }

    @Nullable
    private String resolveNotificationClickUrl(@Nullable Intent intent) {
        if (intent == null) return null;
        try {
            String testUrl = ReminderTestScheduler.resolveClickUrl(this, intent);
            if (testUrl != null) return testUrl;
        } catch (RuntimeException e) {
            Log.w(TAG, "test click resolve failed: " + e.getClass().getSimpleName());
        }
        try {
            String reminderUrl = ReminderRuntime.resolveNotificationClickUrl(this, intent);
            if (reminderUrl != null) return reminderUrl;
        } catch (RuntimeException e) {
            Log.w(TAG, "notification click resolve failed: " + e.getClass().getSimpleName());
        }
        try {
            return ClassroomLiveActivity.resolveClickUrl(this, intent);
        } catch (RuntimeException e) {
            Log.w(TAG, "live notification click resolve failed: " + e.getClass().getSimpleName());
            return null;
        }
    }

    @Override
    protected void onSaveInstanceState(@NonNull Bundle outState) {
        if (webView != null) webView.saveState(outState);
        super.onSaveInstanceState(outState);
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, @Nullable Intent data) {
        if (requestCode == FILE_CHOOSER_REQUEST) {
            if (filePathCallback != null) {
                Uri[] result = null;
                if (resultCode == RESULT_OK) {
                    result = WebChromeClient.FileChooserParams.parseResult(resultCode, data);
                }
                filePathCallback.onReceiveValue(result);
                filePathCallback = null;
            }
            return;
        }
        super.onActivityResult(requestCode, resultCode, data);
    }

    @Override
    protected void onResume() {
        super.onResume();
        activityPaused = false;
        if (webView != null) webView.onResume();
        if (webView != null && !splashActive) {
            // Idempotent recovery in case a hide from an interrupted handover was deferred.
            webView.evaluateJavascript(StudyLaunchWeb.SHOW_CANVAS_JS, null);
            if (webPageRendered) {
                // Native released every per-window source in onPause. Force one fresh aggregate
                // answer from the page after resume so active interaction reasons recalibrate.
                webView.evaluateJavascript(
                        "(function(){try{if(window.StudyOSMotion&&StudyOSMotion.reassert)"
                                + "StudyOSMotion.reassert();}catch(e){}})()", null);
            }
        }
        boolean serverSetupShowing = serverSetupView != null && serverSetupView.isShowing();
        if (!serverSetupShowing) {
            ReminderRuntime.onAppForeground(this);
            ReminderIntegration.onForeground();
        }
        if (splashView != null) splashView.resumeAnimation();
        if (awaitingPage) {
            // Give a resumed load a fresh timeout window and resume the 100 ms ready probes.
            pageLoadStartedAtMs = SystemClock.uptimeMillis();
            loadTimeoutShown = false;
            scheduleReadyPolling();
        }
        if (webView != null && webPageRendered && !errorView.isShowing()) {
            requestPageStatePoll();
        }
        startPageTicker();
        applySystemBarAppearance();
        if (!serverSetupShowing && appInfoView != null && appInfoView.isShowing()) {
            refreshStartupSummary(lastShellStatus());
            updateAppInfoVersionInfo();
            refreshDisplayRates();
            requestVersionCheck();
        } else {
            refreshStartupSummary(lastShellStatus());
        }
        if (startupView != null && startupView.isShowing()) {
            refreshStartupStatus();
            startStartupTicker();
        }
        updateRemindersInfoButtonVisibility();
        if (splashActive && !splashHandoff && pageReady && !splashReplay) onWebReadyForSplash();
        consumePendingRouteIfReady();
        syncAdaptiveState();
    }

    @Override
    protected void onPause() {
        activityPaused = true;
        readyPollScheduled = false;
        ui.removeCallbacks(readyPollRunnable);
        stopPageTicker();
        stopStartupTicker();
        if (splashHandoff || splashReplay) finishSplashHandoff();
        if (splashActive) {
            ui.removeCallbacks(splashTargetTimeoutRunnable);
            splashReadyRequested = false;
            splashReadyAtMs = -1L;
        }
        if (splashView != null) splashView.pauseAnimation();
        if (adaptive != null) adaptive.releaseAll();
        if (webView != null) webView.onPause();
        super.onPause();
    }

    @Override
    public void onConfigurationChanged(@NonNull Configuration newConfig) {
        super.onConfigurationChanged(newConfig);
        boolean systemNight = (newConfig.uiMode & Configuration.UI_MODE_NIGHT_MASK)
                == Configuration.UI_MODE_NIGHT_YES;
        String source = prefs == null ? null : prefs.getString(KEY_THEME_SOURCE, null);
        // An explicit web/app choice wins; a system-following session follows the live system.
        if (!THEME_SOURCE_APP.equals(source) && prefThemeAbsentOrSystem(source)) {
            if (systemNight != darkTheme) {
                if (prefs != null) {
                    prefs.edit().putString(StudyThemeChoice.KEY_THEME,
                            systemNight ? StudyThemeChoice.DARK : StudyThemeChoice.LIGHT).apply();
                }
                applyNativeTheme(systemNight);
            }
        }
        updateSystemBarAppearance();
        if (splashActive && splashView != null) {
            splashView.setSafeInsets(insetTopPx, insetBottomPx);
            splashView.invalidate();
        }
    }

    private boolean prefThemeAbsentOrSystem(@Nullable String source) {
        return source == null || THEME_SOURCE_SYSTEM.equals(source);
    }

    @Override
    protected void onDestroy() {
        destroyed = true;
        stopPageTicker();
        stopStartupTicker();
        readyPollScheduled = false;
        ui.removeCallbacks(readyPollRunnable);
        ui.removeCallbacksAndMessages(null);
        if (shellListener != null) {
            ReminderIntegration.clearShellListener(shellListener);
            shellListener = null;
        }
        if (adaptive != null) adaptive.releaseAll();
        if (splashView != null) {
            splashView.animate().cancel();
            splashView.stop();
        }
        webCanvasHiddenByLaunch = false;
        if (webView != null) {
            root.removeView(webView);
            webView.stopLoading();
            webView.destroy();
            webView = null;
        }
        super.onDestroy();
    }

    private void syncAdaptiveState() {
        if (adaptive == null) return;
        if (destroyed || activityPaused) {
            adaptive.releaseAll();
            return;
        }
        adaptive.setLaunchActive(splashActive && splashView != null && splashView.wantsHighRefresh());
        adaptive.setWebActive(webMotionActive && webPageRendered && !splashActive
                && errorView != null && !errorView.isShowing());
    }

    /**
     * Handles a live-update / external same-host route. With a live, rendered page the target is
     * applied through the existing Blazor NavigationManager (no WebView.loadUrl, no boot screen,
     * no second document). While the page is still starting, only the latest target is retained
     * and consumed once after the real page reports ready.
     */
    private void handleIncomingRoute(@Nullable String rawUrl) {
        if (destroyed || rawUrl == null || !isTrustedAppUrl(rawUrl)) return;
        boolean wasError = errorView != null && errorView.isShowing();
        closeOverlaysForNavigation();
        if (webView == null) return;
        if (wasError) {
            // An explicitly failed/expired page has no usable document to route in. This is the
            // only retry path: load the trusted target itself (placeholder stays until real ready),
            // never a home-page bounce and never an unconditional reload of a live page.
            pendingRouteUrl = null;
            showDeepLinkPlaceholderFor(rawUrl);
            webView.setVisibility(View.VISIBLE);
            webView.loadUrl(rawUrl);
            return;
        }
        String current = webView.getUrl();
        boolean authPage = StudyPaths.isSignIn(current);
        boolean liveReady = webPageRendered && pageReady && !awaitingPage && !activityPaused
                && errorView != null && !errorView.isShowing() && !splashActive && !authPage;
        if (liveReady) {
            pendingRouteUrl = null;
            hideDeepLinkPlaceholder();
            Log.i(TAG, "live document route reuse");
            openRouteInApp(rawUrl);
            return;
        }
        pendingRouteUrl = rawUrl;
        Log.i(TAG, "route latched until page ready");
        if (!authPage && errorView != null && !errorView.isShowing()) {
            webView.setVisibility(View.VISIBLE);
            showDeepLinkPlaceholderFor(rawUrl);
        }
        consumePendingRouteIfReady();
    }

    private void consumePendingRouteIfReady() {
        if (pendingRouteUrl == null || destroyed || activityPaused || webView == null
                || !webPageRendered || awaitingPage || splashActive
                || errorView == null || errorView.isShowing()) return;
        String current = webView.getUrl();
        // Wait behind the sign-in page; the post-login SPA route into the app consumes the
        // retained target. A login screen is never covered by the timetable placeholder.
        if (current == null || !isTrustedAppUrl(current) || StudyPaths.isSignIn(current)) return;
        String target = pendingRouteUrl;
        pendingRouteUrl = null;
        hideDeepLinkPlaceholder();
        Log.i(TAG, "pending route consumed after ready");
        openRouteInApp(target);
    }

    private void openRouteInApp(@Nullable String rawUrl) {
        if (destroyed || webView == null || rawUrl == null) return;
        String quoted = JSONObject.quote(rawUrl);
        String js = "(function(){try{var u=" + quoted + ";"
                + "if(window.StudyOSNativeRoute&&window.StudyOSNativeRoute.open(u))return true;"
                + "if(window.Blazor&&typeof window.Blazor.navigateTo==='function'){"
                + "var t=new URL(u,location.href);if(t.origin!==location.origin)return false;"
                + "if(t.href===location.href){var d=document.getElementById('u2-detail-sheet');"
                + "if(d){var c=d.querySelector('.u2-detail-close');if(c)c.focus({preventScroll:true});}return true;}"
                + "window.Blazor.navigateTo(t.pathname+t.search+t.hash);return true;}"
                + "return false;}catch(e){return false;}})()";
        webView.evaluateJavascript(js, value -> {
            if (destroyed) return;
            if ("true".equals(value) || "\"true\"".equals(value)) {
                Log.i(TAG, "in-app route reused live document");
            } else {
                // Never turn a helper failure into a whole-document reload. The current real
                // page remains usable; the target query is still retained for the next ready
                // transition (for example after the login flow) only when applicable.
                Log.w(TAG, "in-app route helper unavailable; live document retained");
            }
        });
    }

    private static boolean isTrustedAppUrl(@Nullable String rawUrl) {
        return StudyServerConfig.isTrustedUrl(rawUrl);
    }

    private void showDeepLinkPlaceholderFor(@Nullable String rawUrl) {
        if (destroyed || deepLinkPlaceholder == null || rawUrl == null) return;
        try {
            Uri uri = Uri.parse(rawUrl);
            String path = uri.getPath();
            if (!isTrustedAppUrl(rawUrl) || path == null
                    || !(path.equals("/timetable") || path.startsWith("/timetable/"))) return;
            deepLinkPlaceholder.applyPalette(palette);
            deepLinkPlaceholder.setSafeInsets(insetTopPx, insetBottomPx);
            deepLinkPlaceholder.setVisibility(View.VISIBLE);
        } catch (RuntimeException ignored) {
            // A malformed intent never breaks the already running Activity.
        }
    }

    private void hideDeepLinkPlaceholder() {
        if (deepLinkPlaceholder != null && deepLinkPlaceholder.getVisibility() != View.GONE) {
            deepLinkPlaceholder.setVisibility(View.GONE);
        }
    }

    @Nullable
    private static String startUrlFromIntent(@Nullable Intent intent) {
        if (intent == null) return null;
        Uri data = intent.getData();
        if (data == null) return null;
        if (!StudyServerConfig.isTrustedUrl(data.toString())) return null;
        return data.toString();
    }

    private boolean openExternally(Uri uri) {
        try {
            Intent intent = new Intent(Intent.ACTION_VIEW, uri);
            intent.addCategory(Intent.CATEGORY_BROWSABLE);
            startActivity(intent);
        } catch (ActivityNotFoundException | SecurityException e) {
            Log.w(TAG, "no handler for " + uri);
            Toast.makeText(this, R.string.no_app_for_link, Toast.LENGTH_SHORT).show();
        }
        return true;
    }

    private void routePopup(Uri uri) {
        if ("https".equalsIgnoreCase(uri.getScheme())
                && StudyServerConfig.isTrustedUrl(uri.toString())) {
            if (webView != null) webView.loadUrl(uri.toString());
        } else {
            openExternally(uri);
        }
    }

    // ---------------------------------------------------------------- window insets / system bars

    private void applyWindowInsets() {
        ViewCompat.setOnApplyWindowInsetsListener(root, (v, windowInsets) -> {
            Insets bars = windowInsets.getInsets(
                    WindowInsetsCompat.Type.systemBars() | WindowInsetsCompat.Type.displayCutout());
            Insets ime = windowInsets.getInsets(WindowInsetsCompat.Type.ime());
            float density = getResources().getDisplayMetrics().density;
            safeTopDp = Math.round(bars.top / density);
            safeBottomDp = Math.round(bars.bottom / density);
            insetTopPx = bars.top;
            insetBottomPx = bars.bottom;
            // Edge-to-edge on purpose: the web app consumes --safe-top/--safe-bottom for its app
            // bars; the keyboard still shrinks the WebView viewport so inputs stay visible.
            v.setPadding(bars.left, 0, bars.right, Math.max(0, ime.bottom));
            if (splashView != null) splashView.setSafeInsets(bars.top, bars.bottom);
            if (errorView != null) errorView.setSafeInsets(bars.top, bars.bottom);
            if (appInfoView != null) appInfoView.setSafeInsets(bars.top, bars.bottom);
            if (startupView != null) startupView.setSafeInsets(bars.top, bars.bottom);
            if (serverSetupView != null)
                serverSetupView.setSafeInsets(bars.top, bars.bottom);
            if (deepLinkPlaceholder != null)
                deepLinkPlaceholder.setSafeInsets(bars.top, bars.bottom);
            updateRemindersInfoButtonLayout();
            pushSafeAreaToPage();
            return windowInsets;
        });
        ViewCompat.requestApplyInsets(root);
    }

    /** Native error/pages read the palette; this only keeps any legacy CSS-variable consumer in sync. */
    private void updateSystemBarAppearance() {
        applySystemBarAppearance();
    }

    /**
     * Android WebView does not translate the window's system-bar insets into env(safe-area-inset-*)
     * for the page; push the two CSS variables the Quiet Focus layout consumes.
     */
    private void pushSafeAreaToPage() {
        if (webView == null) return;
        String js = "(function(){var s=document.documentElement&&document.documentElement.style;"
                + "if(!s)return;s.setProperty('--safe-top','" + safeTopDp + "px');"
                + "s.setProperty('--safe-bottom','" + safeBottomDp + "px');})();";
        webView.evaluateJavascript(js, null);
    }

    /**
     * One-time purge of the PWA service worker an earlier build may have registered, exactly as
     * before: unregister, delete caches, reload once. From then on the app always boots from the
     * network.
     */
    private void purgeLegacyServiceWorker() {
        if (webView == null) return;
        String js = "(function(){try{var K='studyos.shell.swPurged.v2';"
                + "if(localStorage.getItem(K)==='1')return;"
                + "localStorage.setItem(K,'1');"
                + "if(!navigator.serviceWorker){return;}"
                + "navigator.serviceWorker.getRegistrations().then(function(rs){"
                + "return Promise.all(rs.map(function(r){return r.unregister();}));})"
                + ".then(function(){return caches.keys();})"
                + ".then(function(ks){return Promise.all(ks.map(function(k){return caches.delete(k);}));})"
                + ".then(function(){location.reload();}).catch(function(){});"
                + "}catch(e){}})();";
        webView.evaluateJavascript(js, null);
    }

    // ---------------------------------------------------------------- version + update

    private static final class VersionFetchResult {
        final boolean ok;
        @Nullable final String version;

        VersionFetchResult(boolean ok, @Nullable String version) {
            this.ok = ok;
            this.version = version;
        }
    }

    private void updateAppInfoVersionInfo() {
        if (appInfoView == null) return;
        StudyAppInfoView.VersionInfo info = new StudyAppInfoView.VersionInfo();
        appInfoView.setServerOrigin(StudyServerConfig.currentOrigin());
        info.appVersion = packageVersionKnown
                ? getString(R.string.study_version_value, appVersionName, appVersionCode)
                : getString(R.string.study_value_unknown);
        info.webViewVersion = webViewVersionLabel;
        info.siteVersion = siteVersion;
        info.connection = siteConnection;
        info.lastCheckedAt = siteLastCheckedAt;
        info.checking = versionCheckRunning;
        info.nowMs = System.currentTimeMillis();
        appInfoView.setVersionInfo(info);
    }

    /** Real display modes for the App Info "刷新率" detail page (never a measured app fps). */
    private void refreshDisplayRates() {
        if (appInfoView == null) return;
        float currentHz = 0f;
        float[] rates = new float[0];
        try {
            Display display = Build.VERSION.SDK_INT >= Build.VERSION_CODES.R ? getDisplay() : null;
            if (display == null) display = getWindowManager().getDefaultDisplay();
            if (display != null) {
                Display.Mode mode = display.getMode();
                if (mode != null) currentHz = mode.getRefreshRate();
                if (!(currentHz > 0f)) currentHz = display.getRefreshRate();
                Display.Mode[] modes = display.getSupportedModes();
                if (modes != null) {
                    rates = new float[modes.length];
                    for (int i = 0; i < modes.length; i++) {
                        rates[i] = modes[i] == null ? 0f : modes[i].getRefreshRate();
                    }
                }
            }
        } catch (RuntimeException e) {
            Log.d(TAG, "display modes unavailable: " + e.getClass().getSimpleName());
        }
        appInfoView.setDisplayRates(rates, currentHz);
    }

    /**
     * Fetches the real site version over HTTPS (default certificate validation, short timeouts).
     * Records the outcome for App Info: a failed check clears the site version and marks the
     * connection as failed instead of keeping stale data. A changed server build still clears the
     * HTTP cache once and reloads, preserving the existing update discipline.
     */
    private void requestVersionCheck() {
        if (destroyed) return;
        if (versionCheckRunning) {
            versionCheckQueued = true;
            return;
        }
        versionCheckRunning = true;
        updateAppInfoVersionInfo();
        final String userAgent = webView != null
                ? webView.getSettings().getUserAgentString() : "StudyOS/" + appVersionLabel;
        new Thread(() -> {
            final VersionFetchResult result = fetchServerVersion(userAgent);
            ui.post(() -> onVersionFetchResult(result));
        }, "studyos-build-check").start();
    }

    private void onVersionFetchResult(VersionFetchResult result) {
        versionCheckRunning = false;
        if (destroyed) return;
        long now = System.currentTimeMillis();
        siteLastCheckedAt = now;
        if (result.ok && result.version != null && !result.version.isEmpty()) {
            siteVersion = result.version;
            siteConnection = StudyAppInfoView.CONNECTION_CONNECTED;
        } else {
            siteVersion = null;
            siteConnection = StudyAppInfoView.CONNECTION_FAILED;
        }
        boolean reloadForNewBuild = false;
        if (result.ok && result.version != null && !result.version.isEmpty()) {
            String seen = prefs.getString(KEY_SERVER_BUILD, null);
            if (seen == null) {
                prefs.edit().putString(KEY_SERVER_BUILD, result.version).apply();
            } else if (!seen.equals(result.version)) {
                Log.i(TAG, "server build changed " + seen + " -> " + result.version);
                prefs.edit().putString(KEY_SERVER_BUILD, result.version).apply();
                reloadForNewBuild = true;
            }
        }
        if (reloadForNewBuild && webView != null && !isFinishing()) {
            webView.clearCache(true);
            String url = webView.getUrl();
            webView.loadUrl(url != null ? url : StudyServerConfig.rootUrl());
        }
        updateAppInfoVersionInfo();
        boolean again = versionCheckQueued;
        versionCheckQueued = false;
        if (again) requestVersionCheck();
    }

    private static VersionFetchResult fetchServerVersion(String userAgent) {
        HttpURLConnection connection = null;
        try {
            connection = (HttpURLConnection) new URL(
                    StudyServerConfig.url("/api/system/version?nocache=")
                            + System.currentTimeMillis()).openConnection();
            connection.setConnectTimeout(VERSION_CONNECT_TIMEOUT_MS);
            connection.setReadTimeout(VERSION_READ_TIMEOUT_MS);
            connection.setUseCaches(false);
            connection.setRequestProperty("User-Agent", userAgent);
            connection.setRequestProperty("Accept", "application/json");
            int code = connection.getResponseCode();
            if (code != 200) return new VersionFetchResult(false, null);
            try (InputStream in = connection.getInputStream()) {
                ByteArrayOutputStream out = new ByteArrayOutputStream();
                byte[] buffer = new byte[4096];
                int read;
                int total = 0;
                while ((read = in.read(buffer)) != -1) {
                    total += read;
                    if (total > VERSION_BODY_LIMIT) break;
                    out.write(buffer, 0, read);
                }
                String body = out.toString("UTF-8");
                String version = null;
                try {
                    version = new JSONObject(body).optString("version", null);
                } catch (Exception ignored) {
                    // fall through to the tolerant regex for older responses
                }
                if (version == null) {
                    Matcher matcher = VERSION_JSON.matcher(body);
                    if (matcher.find()) version = matcher.group(1);
                }
                if (version != null) {
                    version = version.trim();
                    if (version.length() > 80) version = version.substring(0, 80);
                }
                if (version == null || version.isEmpty()) return new VersionFetchResult(false, null);
                return new VersionFetchResult(true, version);
            }
        } catch (Exception e) {
            Log.d(TAG, "version check failed: " + e.getClass().getSimpleName());
            return new VersionFetchResult(false, null);
        } finally {
            if (connection != null) connection.disconnect();
        }
    }

    /**
     * The cloud build version is rendered by the web client; the APK version is added next to it
     * on the Setup page, exactly as before.
     */
    private void injectAppVersionLabel() {
        if (webView == null) return;
        final String label = JSONObject.quote("APK " + appVersionLabel);
        final String script =
                "(function(){var V=" + label + ";var n=0;var t=setInterval(function(){" +
                        "var el=document.querySelector('.setup-version');" +
                        "if(el){if(!document.getElementById('studyos-app-version')){" +
                        "var d=document.createElement('div');d.id='studyos-app-version';" +
                        "d.style.cssText='text-align:center;font-size:0.75rem;'" +
                        "+'color:var(--muted-text);padding:0 0 0.6rem;';" +
                        "d.textContent=V;el.insertAdjacentElement('afterend',d);}" +
                        "clearInterval(t);}else if(++n>30){clearInterval(t);}},120);})();";
        webView.evaluateJavascript(script, null);
    }

    private void readPackageVersion() {
        try {
            PackageInfo info = getPackageManager().getPackageInfo(getPackageName(), 0);
            appVersionName = info.versionName == null ? "" : info.versionName;
            appVersionCode = Build.VERSION.SDK_INT >= Build.VERSION_CODES.P
                    ? info.getLongVersionCode() : info.versionCode;
            packageVersionKnown = !appVersionName.isEmpty();
            appVersionLabel = packageVersionKnown
                    ? appVersionName + " (" + appVersionCode + ")" : "StudyOS";
        } catch (Exception e) {
            appVersionName = "";
            appVersionCode = 0L;
            packageVersionKnown = false;
            appVersionLabel = "StudyOS";
        }
    }

    // ---------------------------------------------------------------- helpers

    private boolean isNetworkAvailable() {
        try {
            ConnectivityManager manager = getSystemService(ConnectivityManager.class);
            if (manager == null) return false;
            Network network = manager.getActiveNetwork();
            if (network == null) return false;
            NetworkCapabilities capabilities = manager.getNetworkCapabilities(network);
            return capabilities != null
                    && capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET);
        } catch (RuntimeException e) {
            return false;
        }
    }

    @Nullable
    private static JSONObject parseJsObject(@Nullable String value) {
        if (value == null || value.isEmpty() || "null".equals(value)) return null;
        try {
            Object parsed = new JSONTokener(value).nextValue();
            if (parsed instanceof JSONObject) return (JSONObject) parsed;
            if (parsed instanceof String) {
                Object inner = new JSONTokener((String) parsed).nextValue();
                if (inner instanceof JSONObject) return (JSONObject) inner;
            }
        } catch (Exception ignored) {
            // malformed probe result
        }
        return null;
    }

    private int dp(float value) {
        return StudyWidgets.dp(this, value);
    }
}
