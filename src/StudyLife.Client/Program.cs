// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.JSInterop;
using StudyLife.Client;
using StudyLife.Client.Components.Classroom;
using StudyLife.Client.Services;
using Toolbelt.Blazor.Extensions.DependencyInjection;
using Toolbelt.Blazor.I18nText;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

// i18n: UI text in 26 languages via Toolbelt.Blazor.I18nText - JSON tables live in i18ntext/,
// typed Text Table classes are source-generated from them at build time.
builder.Services.AddI18nText(options => options.PersistenceLevel = PersistanceLevel.SessionAndLocal);

// Browser client auth (exclusively since phase 3): the SessionHandler attaches the
// passkey session token (phase 2) as X-Session-Token to every request to the app's own server.
// The former ApiKeyHandler (a global, rotating X-Api-Key with its own bootstrap endpoint) has
// been completely removed - API keys now only exist per user for Home Assistant & co. and
// are never used by the browser.
builder.Services.AddScoped<SessionTokenStore>();
// The one clock of the UI (ClockExtensions): the browser's real time. The native app registers
// its own TimeProvider (in its store screenshot mode one pinned to the status bar's time).
builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
builder.Services.AddScoped(sp =>
{
    var baseAddress = new Uri(builder.HostEnvironment.BaseAddress);
    var handler = new SessionHandler(sp.GetRequiredService<SessionTokenStore>(), baseAddress, sp)
    {
        InnerHandler = new HttpClientHandler()
    };
    return new HttpClient(handler) { BaseAddress = baseAddress };
});
builder.Services.AddScoped<IServerLinks, HttpServerLinks>();
builder.Services.AddScoped<AppStateService>();
builder.Services.AddScoped<TimerService>();
builder.Services.AddScoped<LiveAnnouncer>();
builder.Services.AddScoped<NotificationService>();
// U6: the one scoped classroom clock/store shared by Today, the shell island and the timetable.
builder.Services.AddScoped<ClassroomClockStore>();
// U3: one feedback client for the D5/D7 unified read + submission protocol and per-lesson drafts.
builder.Services.AddScoped<FeedbackClient>();
// Telemetry phase 2 (docs/ARCHITECTURE.md "Telemetry"): AppStateService must already be
// resolvable when TelemetryService is constructed (it reads settings/consent from it) - both
// scoped, and TelemetryService depends on AppStateService one-directionally only, so DI resolves
// this without a cycle.
builder.Services.AddScoped<TelemetryService>();
builder.Services.AddScoped<IClientPlatform, BrowserClientPlatform>();
builder.Services.AddScoped<IConnectivitySignal, BrowserConnectivitySignal>();
builder.Services.AddScoped<LocalDateNames>();

// Marketplace catalog: reads studylife-marketplace's public listings/ directory directly from
// GitHub's REST API - a separate typed HttpClient (NOT the session-token one above), since this
// talks to api.github.com, not this app's own server, and needs no auth at all (public repo,
// public read-only data). GitHub requires a User-Agent on every request.
builder.Services.AddHttpClient<MarketplaceClient>(client =>
{
    client.BaseAddress = new Uri("https://api.github.com/");
    client.DefaultRequestHeaders.UserAgent.ParseAdd("StudyLife-Marketplace-Client");
});

// Native app bridge (MAUI Blazor Hybrid): always the no-op variants in the browser - the
// auth pages resp. NotificationService check IsAvailable and behave here exactly as
// before. The native app (separate studylife-app repo) registers its
// real implementations instead.
builder.Services.AddScoped<INativeAppAuth, NoNativeAppAuth>();
builder.Services.AddScoped<INativePush, NoNativePush>();
builder.Services.AddScoped<INativeIcsIntake, NoNativeIcsIntake>();
builder.Services.AddScoped<INativeHealthData, NoNativeHealthData>();
builder.Services.AddScoped<INativeTelemetry, NoNativeTelemetry>();
// Every file the user downloads (backup, export, recovery codes): a blob download here, the
// system save/share sheet in the native app, which registers its own implementation.
builder.Services.AddScoped<IFileDownloadService, BrowserFileDownloadService>();

var host = builder.Build();

// Load the session token once from localStorage BEFORE the first render ("is a token present?" -
// app start deliberately checks nothing more than that, no visible login screen for existing users).
// In Blazor WASM, JS interop is already available at this point (everything runs in-process).
await host.Services.GetRequiredService<SessionTokenStore>().InitializeAsync();

// Language of this start (one rule, UiLanguage.Resolve): the stored choice, else the best match of
// the browser's languages, else English. A first start therefore follows the browser instead of
// being forced to one language; whatever is decided is persisted like a manual choice. Runs BEFORE
// RunAsync so no text in another language flashes briefly. Users who already have a session but
// never stored a choice keep German, which is what they have been seeing (see UiLanguage.Resolve).
var js = host.Services.GetRequiredService<IJSRuntime>();
var i18nText = host.Services.GetRequiredService<I18nText>();
try
{
    var hasPriorUse = !string.IsNullOrEmpty(host.Services.GetRequiredService<SessionTokenStore>().Token);
    // An auth page the native app opened in the system browser (?app=1&applang=xx) speaks the app's language.
    var appLanguage = AppReturnContext.FromUri(new Uri(host.Services.GetRequiredService<NavigationManager>().Uri)).Language;
    var currentLanguage = await UiLanguageStartup.ApplyAsync(js, i18nText.SetCurrentLanguageAsync, hasPriorUse, appLanguage);

    // Keep <html lang> in sync with the actually active language - index.html only carries a
    // neutral default, and Chromium browsers render native form controls (especially the
    // calendar time picker, <input type="datetime-local">, 24h vs AM/PM) from this attribute
    // instead of from navigator.language.
    // Localized weekday/month names, awaited BEFORE the first render: no component has rendered
    // yet at this point, so every date is formatted in the right language from the very first
    // frame and nothing has to be re-rendered afterwards (see LocalDateNames).
    await host.Services.GetRequiredService<LocalDateNames>().EnsureLoadedAsync(currentLanguage);
    await js.InvokeVoidAsync("setDocumentLanguage", currentLanguage);
}
catch { /* localStorage not available (e.g. private mode) - app keeps running with browser auto-detection */ }

await host.RunAsync();
