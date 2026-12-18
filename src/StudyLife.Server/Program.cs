// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using OpenTelemetry.Resources;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpsPolicy;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Auth;
using StudyLife.Server.Configuration;
using StudyLife.Server.Data;
using StudyLife.Server.Diagnostics;
using StudyLife.Server.Discovery;
using StudyLife.Server.OpenApi;
using StudyLife.Server.Services;
using StudyLife.Server.Services.Outbound;
using StudyLife.Server.Services.Push;
using StudyLife.Server.Services.SampleData;

// Run-time assertions (docs/SECURITY-ASSURANCE.md 8.5): in a Debug build, failed Debug.Assert
// calls are reported on stderr instead of killing the process; compiled away in Release.
AssertionTraceListener.Install();

// Discovery:Mdns:Only=true (docs/MDNS.md): this process is the dedicated mDNS announcer - no
// database, migrations, Redis or web endpoints, only a minimal host. Must stay ahead of all the
// heavy setup below.
if (MdnsOnlyHost.IsRequested(args))
{
    await MdnsOnlyHost.Create(args).RunAsync();
    return;
}

var builder = WebApplication.CreateBuilder(args);

// Typed configuration: every section this app understands is bound once here instead of being
// re-read key by key at each call site (see StudyLifeOptionsRegistration for the full rationale).
// Consumers inject IOptions<T>/IOptionsMonitor<T>; the startup decisions below, which run before
// the container exists, use the matching Bind<T>() of the same options class.
builder.Services.AddStudyLifeOptions();
// No raw request path in log scopes (a share token travels in a path): see RequestScopeLogging.
builder.Logging.WithoutRequestPathScope();
var telemetryOptions = builder.Configuration.Bind<TelemetryOptions>(TelemetryOptions.SectionName);
var cacheOptions = builder.Configuration.Bind<CacheOptions>(CacheOptions.SectionName);
var databaseOptions = builder.Configuration.Bind<DatabaseOptions>(DatabaseOptions.SectionName);
var workerOptions = builder.Configuration.Bind<WorkerOptions>(WorkerOptions.SectionName);

// Telemetry (docs/ARCHITECTURE.md "Telemetry"): metrics are on only when Telemetry:MetricsPort
// (env Telemetry__MetricsPort) names a port. That port gets its own Kestrel listener (below)
// that answers NOTHING but GET /metrics, so the scrape surface never shares a socket with the
// public app ports; Kubernetes exposes it to the monitoring namespace only (k8s/12-network-
// policies.yaml). Off by default = the Pi/docker-compose and every test run behave exactly as
// before. OpenTelemetry rather than a Prometheus-specific library so the same instruments can
// later feed an OTLP collector or an own dashboard without touching a single call site.
var metricsPort = telemetryOptions.MetricsPort;
// Traces (phase 4): Telemetry:OtlpEndpoint (env Telemetry__OtlpEndpoint, e.g.
// http://otel-collector.monitoring.svc.cluster.local:4317) switches on OTLP trace export. Sampled
// at the source (Telemetry:TraceSampleRatio, default 10 %) with a parent-based sampler so one
// request is either fully traced across Kestrel -> Redis -> Postgres or not at all; the SSE
// stream and health/metrics endpoints are never traced (an SSE span would live for hours). Loki
// gets the same trace id through the console logger's activity scopes (appsettings.json
// Logging:Console:IncludeScopes), which is what Grafana's log-to-trace link keys on.
var otlpEndpoint = telemetryOptions.OtlpEndpoint;
var traceSampleRatio = telemetryOptions.TraceSampleRatio ?? TelemetryOptions.DefaultSampleRatio;
if (metricsPort is not null || !string.IsNullOrEmpty(otlpEndpoint))
{
    var serverVersion = System.Reflection.Assembly.GetEntryAssembly()
        ?.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion;
    var openTelemetry = builder.Services.AddOpenTelemetry()
        .ConfigureResource(resource => resource.AddService("studylife-server", serviceVersion: serverVersion));
    if (!string.IsNullOrEmpty(otlpEndpoint))
    {
        openTelemetry.WithTracing(tracing => tracing
            .AddAspNetCoreInstrumentation(options =>
            {
                options.Filter = context =>
                    context.Request.Path.StartsWithSegments("/api")
                    && !context.Request.Path.StartsWithSegments("/api/events")
                    && !context.Request.Path.StartsWithSegments("/api/telemetry");
                // A credential in the URL path (progress share link) never reaches the trace store.
                options.EnrichWithHttpRequest = StudyLife.Server.Diagnostics.TracePathRedaction.Enrich;
            })
            .AddHttpClientInstrumentation()
            // Web-push endpoints and APNs device tokens are part of outgoing URLs: never exported.
            .AddProcessor(new StudyLife.Server.Diagnostics.OutgoingUrlRedactionProcessor())
            .AddNpgsql()
            .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(traceSampleRatio)))
            .AddOtlpExporter(options => options.Endpoint = new Uri(otlpEndpoint)));
    }
    if (metricsPort is not null)
    {
        openTelemetry.WithMetrics(metrics => metrics
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddRuntimeInstrumentation()
            .AddMeter(
                StudyLifeMetrics.MeterName,
                ClientTelemetryMetrics.MeterName,
                "Npgsql",
                "Microsoft.EntityFrameworkCore",
                "Microsoft.AspNetCore.RateLimiting",
                "Microsoft.AspNetCore.Server.Kestrel")
            .AddPrometheusExporter());
    }
}

// ChangeBroadcastFilter: every successful /api write publishes a change event to the user's
// other clients (GET api/events), see the filter's doc comment.
// Plain AddControllers, not the hosted-Blazor template's AddControllersWithViews + AddRazorPages:
// this server has no views and no Razor Pages (the template's Error.cshtml never existed here),
// so those only registered dead services (2026-09-11 audit).
builder.Services.AddControllers(options => options.Filters.Add<ChangeBroadcastFilter>());
// RFC 7807 bodies for unhandled exceptions via app.UseExceptionHandler() below - API clients
// (the WASM client, the native app, the add-on repos) get application/problem+json with the
// status code instead of whatever the SPA fallback would have served for the re-executed path.
builder.Services.AddProblemDetails();

// Audit finding D2: formal API contract. Serves the live document at /openapi/v1.json
// (app.MapOpenApi() below) - controllers return typed ActionResult<T>, so DTO component schemas
// (StudySessionDto, NoteDto, ...) fall out with their real names for free. The security-scheme
// document transformer documents the two real header credentials (X-Session-Token/X-Api-Key) -
// see StudyLifeOpenApiSecuritySchemeTransformer. This is the RUNTIME endpoint only; the
// COMMITTED contract artifact consumers pin against (docs/api/openapi.json) is a separate
// build-time generation step - see StudyLife.Server.csproj's OpenApiDocumentsDirectory.
builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer<StudyLifeOpenApiSecuritySchemeTransformer>();
    // Audit finding D2 follow-up: the default generation leaves every DTO's "required" array
    // empty (it derives required-ness from C# `required`-keyword/constructor-parameter syntax,
    // which no DTO in StudyLife.Shared/Dtos.cs uses) - see
    // StudyLifeOpenApiRequiredPropertiesTransformer for the CLR-nullability-based fix and why.
    options.AddSchemaTransformer<StudyLifeOpenApiRequiredPropertiesTransformer>();
});

// Real AuthenticationHandler + authorization policies (audit finding A3) replacing the former
// hand-rolled inline middleware - see StudyLifeAuthorizationPolicies for the policy design and
// StudyLifeAuthenticationHandler for credential resolution (session token / API key / ICS
// calendar token, in that priority). Registered here so it's available for
// app.MapControllers().RequireAuthorization(...) etc. further below.
builder.Services.AddStudyLifeAuthentication();

// Kestrel itself only ever listens on plain HTTP:8080 (nginx/NPM terminate TLS in front of
// it, see the UseHttpsRedirection() comment below) - UseHttpsRedirection() can't infer an
// HTTPS port from that on its own and logs "Failed to determine the https port for redirect"
// on every request it would otherwise redirect. 443 is the public HTTPS port every deploy
// target's reverse proxy actually presents to clients (NPM externally, nginx-gateway/Tailscale
// Funnel for the scalability branch) - stating it explicitly keeps the redirect actually
// functional instead of just silencing the symptom.
builder.Services.Configure<HttpsRedirectionOptions>(options => options.HttpsPort = 443);
// HSTS was on framework defaults (30 days, this host only). A year plus subdomains is the usual
// production shape; the header is only emitted outside Development (UseHsts below) and only
// matters when the gateway forwards it, which it does (2026-09 audit M7).
builder.Services.AddHsts(options =>
{
    options.MaxAge = TimeSpan.FromDays(365);
    options.IncludeSubDomains = true;
});

// Encrypted hop ingress-nginx -> Kestrel (scalability branch, K8s): WebBackendTls__CertPath/
// KeyPath (see k8s/04-web.yaml) point to a secret issued by cert-manager from the
// cluster-internal CA and mounted in (k8s/07b-cert-manager-issuers.yaml). Only set in
// K8s operation - Pi/docker-compose.yml continues to run unchanged purely over HTTP:8080 (ASPNETCORE_URLS),
// there nginx terminates TLS directly in front of it. Explicit ConfigureKestrel Listen() calls
// OVERWRITE (not add to) the endpoints derived from ASPNETCORE_URLS - hence here
// the existing HTTP:8080 listener is explicitly listed too, otherwise 8080 would
// disappear without replacement when 8443 is set, and probes/Uptime Kuma (still plain HTTP) would break.
var webBackendTlsOptions = builder.Configuration.Bind<WebBackendTlsOptions>(WebBackendTlsOptions.SectionName);
var webBackendTls = webBackendTlsOptions.IsConfigured;
// The metrics listener (Telemetry:MetricsPort, see the top of this file) needs the same explicit
// endpoint list for the same reason: one Listen() call replaces ASPNETCORE_URLS entirely.
if (webBackendTls || metricsPort is not null)
{
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.ListenAnyIP(8080);
        if (webBackendTls)
        {
            options.ListenAnyIP(8443, listenOptions =>
            {
                listenOptions.UseHttps(X509Certificate2.CreateFromPemFile(webBackendTlsOptions.CertPath!, webBackendTlsOptions.KeyPath!));
            });
        }
        if (metricsPort is not null)
            options.ListenAnyIP(metricsPort.Value);
    });
}

// Scalability branch: Cache:Provider switches between the process-local in-memory cache
// (default, unchanged behavior for the Pi/docker-compose.yml) and Redis (multi-pod operation,
// see docker-compose.scale.yml/k8s/) - analogous to the Database:Provider switch below.
// AddDistributedMemoryCache() implements IDistributedCache (the same interface that
// CacheHelper.GetOrSetAsync + SettingsController/SessionsController/CoursesController as well as the
// WebAuthn challenge cache in AuthController use) purely process-locally, so for
// the single-instance case it's bit-for-bit the same behavior as the former AddMemoryCache()/
// IMemoryCache, just behind the interface that Redis also serves. Multiple pods would still see
// independent caches with this default - only Redis makes the cache, the version counters, AND the
// challenge cache truly consistent across pods (the latter is the reason why
// login/registration without Redis doesn't work reliably with multiple pods, see AuthController.cs).
var isRedisCache = cacheOptions.IsRedis;
if (isRedisCache)
{
    var redisConnectionString = cacheOptions.ConnectionString
        ?? throw new InvalidOperationException(
            "Cache:ConnectionString (bzw. ENV Cache__ConnectionString) muss gesetzt sein, wenn Cache:Provider=Redis.");
    var redisOptions = StackExchange.Redis.ConfigurationOptions.Parse(redisConnectionString);
    // Redis AUTH: the password can ride along inside the connection string ("...,password=x")
    // OR arrive separately as Cache:Password (env Cache__Password). The separate key exists so
    // Kubernetes can source it from the SAME `redis-auth` Secret the Redis StatefulSet reads
    // (k8s/03-redis.yaml, 04-web.yaml, 05-worker.yaml) - the 2026-08-27 AUTH rollout had to be
    // reverted precisely because the app-side connection string never received the password
    // while Redis already required it (NOAUTH crash-loop). One secret, two consumers, no drift.
    var redisPassword = cacheOptions.Password;
    if (!string.IsNullOrEmpty(redisPassword))
        redisOptions.Password = redisPassword;
    // Cache:User (env Cache__User) selects a dedicated Redis ACL user instead of "default". This
    // is what makes enabling AUTH a zero-downtime change: the ACL user can exist (and be used by
    // the app) while the default user is still open, and the default user is locked with
    // requirepass only afterwards - see docs/SCALING.md "Redis AUTH". Without it, an app that
    // sends AUTH to a Redis with no password configured fails to connect at all.
    var redisUser = cacheOptions.User;
    if (!string.IsNullOrEmpty(redisUser))
        redisOptions.User = redisUser;
    // TLS to Redis validates the server certificate: chain to the configured CA (the cluster's
    // internal cert-manager CA in k8s) or to the system trust store, plus the host name. See
    // RedisTlsConfiguration for the rules and docs/SCALING.md "Client TLS" for the k8s wiring.
    RedisTlsConfiguration.Apply(redisOptions, cacheOptions);
    builder.Services.AddStackExchangeRedisCache(opt => opt.ConfigurationOptions = redisOptions);

    // Separate IConnectionMultiplexer singleton registration ONLY in the Redis branch: AddStackExchangeRedisCache
    // keeps its own internal connection, but RedisVersionCounter (SessionHistoryCacheVersion/
    // SettingsCacheVersion below) needs its own for StringIncrementAsync (INCR).
    builder.Services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(
        _ => StackExchange.Redis.ConnectionMultiplexer.Connect(redisOptions));

    // Two functionally separate counters need two separate Redis keys - hence constructed here via
    // a factory with a fixed key instead of registering IVersionCounter itself as a DI singleton
    // (that wouldn't allow two different instances for sessions/settings).
    // Change signal over Redis pub/sub (see IChangeSignal): feeds the SSE stream (EventsController)
    // on every pod and lets each pod keep a local copy of the version counters that is dropped
    // the moment the owning user writes anywhere in the cluster (SignalInvalidatedVersionCounter)
    // - the counter read that used to be one Redis round trip per cached GET now stays in memory
    // between writes.
    builder.Services.AddSingleton<IChangeSignal>(sp => new RedisChangeSignal(
        sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>()));
    // Session revocations reach every pod's AuthSessionCache at once (see ISessionRevocationSignal).
    builder.Services.AddSingleton<ISessionRevocationSignal>(sp => new RedisSessionRevocationSignal(
        sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>()));
    builder.Services.AddSingleton(sp => new SessionHistoryCacheVersion(
        new SignalInvalidatedVersionCounter(
            new RedisVersionCounter(sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>(), "version:sessionhistory"),
            sp.GetRequiredService<IChangeSignal>(), ChangeKinds.Sessions),
        sp.GetRequiredService<IChangeSignal>()));
    builder.Services.AddSingleton(sp => new SettingsCacheVersion(
        new SignalInvalidatedVersionCounter(
            new RedisVersionCounter(sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>(), "version:settings"),
            sp.GetRequiredService<IChangeSignal>(), ChangeKinds.Settings),
        sp.GetRequiredService<IChangeSignal>()));
    // Per-user change sequence for the v=2 change stream (ChangeBroadcastFilter increments it on
    // every write; every pod reads it from Redis, so no local copy to invalidate).
    builder.Services.AddSingleton(sp => new ChangeSequence(
        new RedisVersionCounter(sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>(), "version:changes")));

    // DataProtection key ring persisted to Redis, ONLY in the Redis branch - same reasoning as
    // every other "needs a shared coordination point across replicas" feature above. Without this,
    // ASP.NET Core silently falls back to a local, ephemeral, unencrypted key ring per pod
    // (Microsoft.AspNetCore.DataProtection's documented default when nothing is configured) - a
    // request round-robined to a different pod than the one that issued a given auth cookie/
    // antiforgery token then fails to validate it. Found live via recurring FileSystemXmlRepository/
    // XmlKeyManager warnings in the aggregated cluster logs (studylife-mcp Loki dashboard) - NOT
    // caught before because this only manifests with 2+ replicas actually receiving traffic.
    // Separate dedicated connection (like the IConnectionMultiplexer singleton above), not the DI
    // singleton itself - that's only resolvable after builder.Build().
    //
    // The key material itself is additionally encrypted at rest (ProtectKeysWithCertificate) using
    // a dedicated cert-manager certificate (k8s/04-web.yaml, same internal CA as
    // studylife-web-backend-tls but a separate cert - this one is mounted into both web AND
    // worker, since both run this same DataProtection setup, unlike the web-only TLS cert).
    // Without this, ASP.NET Core stores the raw key material as unencrypted XML in Redis - found
    // live via the matching XmlKeyManager "No XML encryptor configured" warning that appeared the
    // moment the Redis persistence above went in. Required (not optional-with-fallback) in this
    // branch: silently falling back to unencrypted-in-Redis would be a worse and less visible
    // outcome than failing fast at startup, same reasoning as the Cache:ConnectionString check.
    var dataProtectionOptions = builder.Configuration.Bind<DataProtectionKeyRingOptions>(DataProtectionKeyRingOptions.SectionName);
    var dataProtectionCertPath = dataProtectionOptions.CertPath
        ?? throw new InvalidOperationException(
            "DataProtection:CertPath (bzw. ENV DataProtection__CertPath) muss gesetzt sein, wenn Cache:Provider=Redis.");
    var dataProtectionKeyPath = dataProtectionOptions.KeyPath
        ?? throw new InvalidOperationException(
            "DataProtection:KeyPath (bzw. ENV DataProtection__KeyPath) muss gesetzt sein, wenn Cache:Provider=Redis.");
    builder.Services.AddDataProtection()
        .SetApplicationName("StudyLife")
        .PersistKeysToStackExchangeRedis(StackExchange.Redis.ConnectionMultiplexer.Connect(redisOptions), "dataprotection:keys")
        .ProtectKeysWithCertificate(
            X509Certificate2.CreateFromPemFile(dataProtectionCertPath, dataProtectionKeyPath));
}
else
{
    builder.Services.AddDistributedMemoryCache();
    // Single process: the in-memory counters need no L1 cache, the change signal is a local
    // fan-out - still wired so the SSE stream (EventsController) works on the single-instance
    // and demo hosts exactly like in multi-pod mode.
    builder.Services.AddSingleton<IChangeSignal>(new InMemoryChangeSignal());
    builder.Services.AddSingleton<ISessionRevocationSignal>(new InMemorySessionRevocationSignal());
    builder.Services.AddSingleton(sp => new SessionHistoryCacheVersion(new InMemoryVersionCounter(), sp.GetRequiredService<IChangeSignal>()));
    builder.Services.AddSingleton(sp => new SettingsCacheVersion(new InMemoryVersionCounter(), sp.GetRequiredService<IChangeSignal>()));
    builder.Services.AddSingleton(new ChangeSequence(new InMemoryVersionCounter()));
}

builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
    options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
});

// Abuse/DoS protection, NOT usage throttling: 1-2 real users plus Home Assistant
// (polling every ~30s) and the Blazor client together never even come close to
// 300 requests/minute - so a legitimate client never sees a 429. Fixed window instead of
// sliding: with such generous limits, the 2x burst at the window boundary doesn't matter, and in return
// it's the cheapest limiter (one counter per partition). Partitioned per client IP;
// that's accurate here because UseForwardedHeaders below runs BEFORE UseRateLimiter, and
// RemoteIpAddress is therefore already the real IP reported by nginx via X-Forwarded-For.
// Static assets (_framework/*, index.html, ...) are deliberately left unlimited - Blazor
// loads dozens of files in parallel on startup, that must never be throttled.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = (context, _) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            context.HttpContext.Response.Headers.RetryAfter =
                ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
        return ValueTask.CompletedTask;
    };
    // Two chained limiters: the per-client-IP partitions below, PLUS an IP-independent global
    // bucket for the recovery-code login only. The per-IP bucket is only as trustworthy as the
    // X-Forwarded-For trust decision (ForwardedHeadersConfig) - on a flat pod network any
    // first-party pod the NetworkPolicy lets reach this service could mint fresh client IPs
    // per request and brute-force the 12-character recovery code unthrottled (2026-09 audit
    // S6). The global bucket caps the TOTAL recovery attempts per window regardless of how many
    // "clients" they claim to come from; recovery logins are rare enough (a lost device) that
    // 30 per 15 minutes across the whole instance never hits a legitimate user.
    var perClientLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        // Audit finding O6: this also covers /healthz/ready + /healthz/live (HealthController) -
        // deliberately unlimited like every other non-/api path, not just incidentally. Probe
        // traffic reaches the pod directly (kube-probe never goes through the ingress hop that
        // populates X-Forwarded-For), so its "client IP" is the probing node's address - many
        // pods on the same node would otherwise share one rate-limit partition and could throttle
        // each other's probes. Living outside /api sidesteps that question entirely instead of
        // needing a dedicated exemption.
        if (!context.Request.Path.StartsWithSegments("/api"))
            return RateLimitPartition.GetNoLimiter("no-limit");

        var clientIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        // Emergency login with a one-time code: noticeably stricter than the generic API limit -
        // the endpoint is unauthenticated and a 12-character code is the only secret,
        // so brute-force throttling is the actual line of defense here.
        if (context.Request.Path.StartsWithSegments("/api/auth/recovery/login"))
            return FixedWindow(context, $"recovery|{clientIp}", permitLimit: 5, TimeSpan.FromMinutes(15));

        // Password sign-in: a guessable secret behind an unauthenticated endpoint, like the
        // recovery code. 10 attempts per 15 minutes per IP here; the per-ACCOUNT exponential
        // lockout (PasswordLockoutPolicy) covers an attacker spreading over many IPs, and the
        // instance-wide bucket below caps password spraying across many accounts.
        if (context.Request.Path.StartsWithSegments("/api/auth/password/login"))
            return FixedWindow(context, $"password-login|{clientIp}", permitLimit: 10, TimeSpan.FromMinutes(15));

        // Everything else that hashes a password or accepts one as proof: registration, adding/
        // changing/removing it. Each request runs the deliberately slow KDF, so
        // these get their own small bucket instead of the generic 300/min.
        if (IsPasswordManagement(context.Request))
            return FixedWindow(context, $"password-manage|{clientIp}", permitLimit: 20, TimeSpan.FromMinutes(15));

        // Account deletion and the "confirm it's you" step (POST account/reauth) accept a one-time
        // recovery code as their proof, so they get their own strict partition like the recovery
        // login (a stolen session must not be able to brute-force the 12-character code at the
        // generic 300/min).
        if (IsProofSpending(context.Request))
            return FixedWindow(context, $"account-deletion|{clientIp}", permitLimit: 10, TimeSpan.FromMinutes(15));

        return FixedWindow(context, $"api|{clientIp}", permitLimit: 300, TimeSpan.FromSeconds(60));
    });

    // The framework's FixedWindowRateLimiter counts per PROCESS. Behind the HPA (up to four web
    // pods, k8s/04c-web-hpa.yaml) that quietly multiplied every limit by the replica count and
    // made the effective limit depend on which pod the load balancer picked (2026-09 audit,
    // rate-limiter section). In Redis mode the counter therefore lives in Redis, shared by all
    // replicas (RedisFixedWindowRateLimiter, INCR + PEXPIRE); the single-instance/demo host
    // keeps the in-memory limiter - one process, one bucket, nothing to share.
    RateLimitPartition<string> FixedWindow(HttpContext context, string key, int permitLimit, TimeSpan window) =>
        isRedisCache
            ? RateLimitPartition.Get(key, _ => new RedisFixedWindowRateLimiter(
                context.RequestServices.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>(), key, permitLimit, window))
            : RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitLimit,
                Window = window,
                QueueLimit = 0
            });
    var globalRecoveryLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        context.Request.Path.StartsWithSegments("/api/auth/recovery/login")
            ? FixedWindow(context, "recovery|global", permitLimit: 30, TimeSpan.FromMinutes(15))
            // Generous on purpose (a household signing in after an outage must not hit it), but it
            // bounds what forged client IPs can try across all accounts together.
            : context.Request.Path.StartsWithSegments("/api/auth/password/login")
            ? FixedWindow(context, "password-login|global", permitLimit: 300, TimeSpan.FromMinutes(15))
            : IsProofSpending(context.Request)
                ? FixedWindow(context, "account-deletion|global", permitLimit: 30, TimeSpan.FromMinutes(15))
            // Setup-code and link-code guessing (2026-11-16 audit M8): both codes are short, and the
            // per-IP buckets are only as good as the forwarded-header trust. Generous for real use
            // (a household registering after a reset), tight against guessing across forged IPs.
            : IsRegistration(context.Request)
                ? FixedWindow(context, "registration|global", permitLimit: 60, TimeSpan.FromMinutes(15))
            : IsDeviceLink(context.Request)
                ? FixedWindow(context, "device-link|global", permitLimit: 60, TimeSpan.FromMinutes(15))
                : RateLimitPartition.GetNoLimiter("no-limit"));
    options.GlobalLimiter = PartitionedRateLimiter.CreateChained(perClientLimiter, globalRecoveryLimiter);

    // register/begin and password/register check the setup code while the installation is
    // unclaimed, and the invite afterwards; begin-linked checks a device-link code.
    static bool IsRegistration(HttpRequest request) =>
        HttpMethods.IsPost(request.Method)
        && (request.Path.Equals("/api/auth/register/begin", StringComparison.OrdinalIgnoreCase)
            || request.Path.Equals("/api/auth/password/register", StringComparison.OrdinalIgnoreCase));

    static bool IsDeviceLink(HttpRequest request) =>
        HttpMethods.IsPost(request.Method) && request.Path.Equals("/api/auth/register/begin-linked", StringComparison.OrdinalIgnoreCase);

    static bool IsProofSpending(HttpRequest request) =>
        (HttpMethods.IsDelete(request.Method)
         && (request.Path.StartsWithSegments("/api/auth/account") || request.Path.StartsWithSegments("/api/auth/users")))
        || (HttpMethods.IsPost(request.Method) && request.Path.Equals("/api/auth/account/reauth", StringComparison.OrdinalIgnoreCase));

    static bool IsPasswordManagement(HttpRequest request) =>
        !HttpMethods.IsGet(request.Method)
        && request.Path.StartsWithSegments("/api/auth/password");

    // CPU-heavy endpoints (Whisper transcription, Piper synthesis, the AI proxy, the JSON export,
    // the exam planner) shared the flat 300/min bucket with everything else - 300 concurrent
    // syntheses per minute from one client would flatten the Pi (2026-09 audit S10/M3). A
    // per-user concurrency limiter caps how many of them run AT ONCE per pod: two in flight, two
    // waiting, the rest 429. Keyed by the authenticated user (falls back to the client IP for the
    // anonymous edge cases), deliberately per process: the work it protects is this pod's CPU.
    options.AddPolicy(RateLimitPolicies.Expensive, context =>
    {
        var key = context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetConcurrencyLimiter($"expensive|{key}", _ => new ConcurrencyLimiterOptions
        {
            PermitLimit = 2,
            QueueLimit = 2,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        });
    });

    // Telemetry phase 2 (docs/ARCHITECTURE.md "Telemetry"): 30 batches/minute per user. The
    // client's own cadence (flush every 20s or at 25 events) never comes close - this only bites
    // a buggy/misbehaving client, protecting the meter and the ClientError log pipeline from
    // being spammed. Per-user like Expensive above (not per-IP like the generic api bucket),
    // since a shared IP (NAT, mobile carrier) sharing one household's api bucket is fine, but
    // shouldn't also mean sharing one telemetry bucket across unrelated accounts.
    options.AddPolicy(RateLimitPolicies.Telemetry, context =>
    {
        var key = context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return FixedWindow(context, $"telemetry|{key}", permitLimit: 30, TimeSpan.FromMinutes(1));
    });
});

var dbPath = Path.Combine(builder.Environment.ContentRootPath, "app_data", "studylife.db");
Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

// Scalability branch: Database:Provider switches between the single SQLite file (default,
// unchanged behavior for the Pi/docker-compose.yml) and Postgres (for multi-pod operation,
// see docker-compose.scale.yml/k8s/). Postgres needs its OWN migration history
// (SQLite and Postgres SQL are not interchangeable) - for that, the subclass StudyLifeDbPostgres
// (see StudyLifeDb.cs). The SQLite branch deliberately continues to register the base class
// StudyLifeDb directly (unchanged from before this branch) - all 38 existing migrations
// are tagged to it; a separate StudyLifeDbSqlite subclass would make them invisible to EF Core.
// Controllers/services inject only the base class StudyLifeDb either way and don't notice
// which provider is active.
var isPostgres = databaseOptions.IsPostgres;

if (!isPostgres)
{
    // Apply a staged restore (POST /api/backup/restore) - MUST happen here, before
    // AddDbContextPool and well before Migrate(): at this point no one has yet opened a
    // connection to the live DB, so the file swap is safe (no WAL/page cache mismatch).
    // Migrate() below then runs normally against the restored DB and
    // automatically brings a backup with an older schema up to the current state. Never throws -
    // any failure leaves the existing DB running untouched. Only relevant in SQLite mode -
    // the raw backup/restore feature is deliberately SQLite-only (see BackupController).
    var restoreOutcome = DatabaseRestoreService.ApplyPendingRestore(dbPath);
    if (restoreOutcome.Status != RestoreApplyStatus.NoPending)
        Console.WriteLine($"[restore] Staged database restore: {restoreOutcome.Status}"
                          + (restoreOutcome.Detail is null ? "" : $" - {restoreOutcome.Detail}"));
}

// AddDbContext instead of the former AddDbContextPool: context pooling requires a constructor
// that takes ONLY DbContextOptions - but since the multi-tenant rework, StudyLifeDb needs the
// scoped ICurrentUserAccessor for the global query filters. With 1-2 users on a Raspberry Pi,
// giving up pooling is measurably irrelevant (context construction costs microseconds).
if (isPostgres)
{
    var postgresConnectionString = databaseOptions.ConnectionString
        ?? throw new InvalidOperationException(
            "Database:ConnectionString (bzw. ENV Database__ConnectionString) muss gesetzt sein, wenn Database:Provider=Postgres.");
    // Database:TlsCaCertificatePath (env Database__TlsCaCertificatePath) turns on server
    // certificate verification (SSL Mode=VerifyFull against that CA) without touching the
    // connection string in the Secret. See PostgresTlsConfiguration and docs/SCALING.md
    // "Client TLS (App to Postgres)".
    postgresConnectionString = PostgresTlsConfiguration.Apply(postgresConnectionString, databaseOptions);
    builder.Services.AddDbContext<StudyLifeDb, StudyLifeDbPostgres>(opt => opt.UseNpgsql(postgresConnectionString));
    builder.Services.AddScoped<INoteSearchStrategy, PostgresTsvectorSearchStrategy>();
}
else
{
    builder.Services.AddDbContext<StudyLifeDb>(opt => opt.UseSqlite($"Data Source={dbPath}"));
    builder.Services.AddScoped<INoteSearchStrategy, SqliteFts5SearchStrategy>();
}
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUserAccessor, CurrentUserAccessor>();
// CourseId validation (audit finding M2) - scoped like StudyLifeDb itself since it queries
// custom courses directly; see CourseResolver's doc comment for what it resolves against.
builder.Services.AddScoped<ICourseResolver, CourseResolver>();
// Programme scoping shared by every server-side aggregate (metrics for HA/MCP, dashboard summary).
builder.Services.AddScoped<IProgrammeScopeResolver, ProgrammeScopeResolver>();
// Shared session-history slicing + notes token behind Dashboard/Stats/Wrapped/ReportController's
// summary endpoints - scoped like StudyLifeDb itself since it queries it directly.
builder.Services.AddScoped<SummaryInputLoader>();
// Shared owner check (audit A15/A2 fix) - see OwnershipService for the AuthUserEntity.IsOwner
// rationale; scoped like StudyLifeDb itself since it queries it directly.
builder.Services.AddScoped<IOwnershipService, OwnershipService>();
// Per-aggregate domain services (docs/ARCHITECTURE.md "Server layering"): the load/mutate/
// persist/side-effect half of the write endpoints, so the controllers only validate the route,
// authorize and map a ServiceResult onto a status code. All scoped like StudyLifeDb itself,
// which every one of them queries directly.
builder.Services.AddScoped<ISessionService, SessionService>();
builder.Services.AddScoped<ISessionTemplateService, SessionTemplateService>();
builder.Services.AddScoped<INoteService, NoteService>();
builder.Services.AddScoped<ICourseGoalService, CourseGoalService>();
builder.Services.AddScoped<ICourseResourceService, CourseResourceService>();
builder.Services.AddScoped<IStudyProgramService, StudyProgramService>();
builder.Services.AddScoped<IExamPlanService, ExamPlanService>();
// StudyOS Gaokao 2027 plan: seed import + long-term plan data (Data/PlanEntities.cs).
builder.Services.AddScoped<StudyLife.Server.Gaokao.IStudyPlanService, StudyLife.Server.Gaokao.StudyPlanService>();
// StudyOS V5.0 launch layer: the 31 concrete first-week tasks plus the cloud (Baidu Netdisk)
// resource index - Data/LaunchEntities.cs, Gaokao/StudyLaunchService.cs, StudyResourceService.cs.
builder.Services.AddScoped<StudyLife.Server.Gaokao.IStudyLaunchService, StudyLife.Server.Gaokao.StudyLaunchService>();
// D6 integrates D5 with a real SQLite/PostgreSQL-backed store; the in-memory test double is
// never registered in the production container.
builder.Services.AddScoped<StudyLife.Server.Gaokao.CoreOnly.Feedback.IFeedbackStore,
    StudyLife.Server.Gaokao.CoreOnly.Feedback.CoreOnlyFeedbackStore>();
builder.Services.AddScoped<StudyLife.Server.Gaokao.CoreOnly.Feedback.FeedbackService>();
builder.Services.AddScoped<StudyLife.Server.Gaokao.CoreOnly.Feedback.UnifiedFeedbackService>();
builder.Services.AddScoped<StudyLife.Server.Gaokao.CoreOnly.Feedback.UnifiedFeedbackHistoryService>();
builder.Services.AddScoped<StudyLife.Server.Gaokao.CoreOnly.Feedback.SingleNoteProbe>();
builder.Services.AddScoped<StudyLife.Server.Gaokao.CoreOnly.ReminderDevices.ReminderDeviceService>();
builder.Services.AddScoped<StudyLife.Server.Gaokao.IStudyResourceService, StudyLife.Server.Gaokao.StudyResourceService>();
// StudyOS AI 学习教练: OpenAI-compatible endpoint per user, AES-GCM key store, deterministic
// schedule validation before any write. The named HttpClient is only used for provider calls.
builder.Services.AddHttpClient(StudyLife.Server.Gaokao.AiProviderClient.HttpClientName);
builder.Services.AddScoped<StudyLife.Server.Gaokao.SecretBox>();
builder.Services.AddScoped<StudyLife.Server.Gaokao.AiProviderClient>();
builder.Services.AddScoped<StudyLife.Server.Gaokao.AiScheduleValidator>();
builder.Services.AddScoped<StudyLife.Server.Gaokao.IAiCoachService, StudyLife.Server.Gaokao.AiCoachService>();
builder.Services.AddScoped<StudyLife.Server.Gaokao.IAiCoachService, StudyLife.Server.Gaokao.AiCoachService>();
// V5.3 AI teaching core: seven roles, per-role conversations and budgeted context. Its own
// options section keeps the token budget configurable without touching the provider settings
// the consent card shows.
builder.Services.Configure<StudyLife.Server.Gaokao.AiContextOptions>(
    builder.Configuration.GetSection(StudyLife.Server.Gaokao.AiContextOptions.SectionName));
builder.Services.AddScoped<StudyLife.Server.Gaokao.AiTeachingContextBuilder>();
builder.Services.AddScoped<StudyLife.Server.Gaokao.IAiTeachingService, StudyLife.Server.Gaokao.AiTeachingService>();
builder.Services.AddScoped<StudyLife.Server.Gaokao.IPlanAutoScheduleService, StudyLife.Server.Gaokao.PlanAutoScheduleService>();
builder.Services.AddScoped<ITimerStateService, TimerStateService>();
builder.Services.AddScoped<ILiveActivityTokenService, LiveActivityTokenService>();
builder.Services.AddScoped<ISettingsService, SettingsService>();
builder.Services.AddScoped<ITelemetryConsentService, TelemetryConsentService>();
builder.Services.AddScoped<IApiKeyService, ApiKeyService>();
// The consent rule for sending user data to studylife-ai (see AiConsentService). Registered
// through a factory because ApiKeyService depends on it and it needs ApiKeyService back only to
// revoke the key on withdrawal - the factory delegate defers that lookup, so there is no cycle.
builder.Services.AddScoped<IAiConsentService>(sp => new AiConsentService(
    sp.GetRequiredService<StudyLifeDb>(),
    sp.GetRequiredService<AiProxyClient>(),
    DemoModeGuard.IsEnabled(sp.GetRequiredService<IConfiguration>()),
    () => sp.GetRequiredService<IApiKeyService>(),
    sp.GetRequiredService<StudyLife.Server.Services.Erasure.IErasureJournal>()));
builder.Services.AddScoped<IPushService, PushService>();
builder.Services.AddScoped<IRelayRegistrationService, RelayRegistrationService>();
builder.Services.AddScoped<IBackupDataService, BackupDataService>();
// The account and about blocks of the personal data export (GDPR Art. 15), see BackupDataService.
builder.Services.AddScoped<StudyLife.Server.Services.Account.IAccountExportBuilder, StudyLife.Server.Services.Account.AccountExportBuilder>();
builder.Services.AddScoped<StudyLife.Server.Services.Account.IExportAboutBuilder, StudyLife.Server.Services.Account.ExportAboutBuilder>();
builder.Services.AddScoped<ICalendarTokenService, CalendarTokenService>();
builder.Services.AddScoped<IDeveloperClientService, DeveloperClientService>();
builder.Services.AddScoped<IOAuthClientReviewService, OAuthClientReviewService>();
// OAuth clients that ship with the server (the Alexa skill's), switched by their options (Alexa__Enabled).
builder.Services.AddSingleton<IBuiltInOAuthClientRegistry, BuiltInOAuthClientRegistry>();
builder.Services.AddSingleton<IServerTimeZone, LocalServerTimeZone>();
builder.Services.AddHostedService<ServerTimeZoneStartupCheck>();
// The connect flow's two collaborators: where a client comes from (built in or registered) and how its
// key is issued (supersede or add).
builder.Services.AddScoped<IOAuthClientCatalog, OAuthClientCatalog>();
builder.Services.AddScoped<IClientKeyIssuer, ClientKeyIssuer>();
builder.Services.AddScoped<IAuthInviteService, AuthInviteService>();
builder.Services.AddScoped<IAuthRecoveryService, AuthRecoveryService>();
builder.Services.AddScoped<IAuthAccountService, AuthAccountService>();
// "Confirm it's you" mark for the guarded account and backup actions (RequireStepUpAttribute).
builder.Services.AddScoped<StudyLife.Server.Services.Account.ISessionStepUpService, StudyLife.Server.Services.Account.SessionStepUpService>();
// Sign-in methods (docs/ARCHITECTURE.md "Password sign-in"): one ISignInMethod per method, summed by
// the catalog for the "never remove the last way in" rule; the password use cases behind
// IPasswordCredentialService and the hashing port behind IPasswordHashing (stateless, singleton).
builder.Services.AddScoped<StudyLife.Server.Services.SignIn.ISignInMethod, StudyLife.Server.Services.SignIn.PasskeySignInMethod>();
builder.Services.AddScoped<StudyLife.Server.Services.SignIn.ISignInMethod, StudyLife.Server.Services.SignIn.PasswordSignInMethod>();
builder.Services.AddScoped<StudyLife.Server.Services.SignIn.ISignInMethodCatalog, StudyLife.Server.Services.SignIn.SignInMethodCatalog>();
builder.Services.AddSingleton<StudyLife.Server.Services.SignIn.IPasswordHashing, StudyLife.Server.Services.SignIn.IdentityPasswordHashing>();
builder.Services.AddScoped<StudyLife.Server.Services.SignIn.IPasswordCredentialService, StudyLife.Server.Services.SignIn.PasswordCredentialService>();
// The one account-deletion use case (self-service and the owner's "remove user"), see its doc.
builder.Services.AddScoped<StudyLife.Server.Services.Account.IAccountDeletionService, StudyLife.Server.Services.Account.AccountDeletionService>();
// Per-audience redirect_uri allow-list for the consent connect flow (2026-09 audit S1) - see
// ConsentRedirectPolicy for the built-in shapes and the Consent:AllowedRedirectUris config.
builder.Services.AddSingleton<ConsentRedirectPolicy>();
// Telemetry phase 2 (docs/ARCHITECTURE.md "Telemetry"): normalizes a client-reported API route
// against the server's own route table - singleton because the route table itself never changes
// after startup and building the known-route set is the whole point of caching it once.
builder.Services.AddSingleton<TelemetryRouteCatalog>();
// Per-pod 30s cache of valid session-token lookups (2026-09 audit P6) - see AuthSessionCache.
builder.Services.AddSingleton<AuthSessionCache>();
// Registration gate (audit finding A10) - Registration:Mode (env Registration__Mode); see
// RegistrationGateService for the open/invite/closed semantics and the bootstrap bypass.
builder.Services.AddScoped<IRegistrationGateService, RegistrationGateService>();
// The way to a native device: alerts and Live Activity pushes through the push relay - on by
// default, switched off with PushRelay:Enabled=false (see RelayDevicePush). Web push/VAPID is
// unaffected. PushDispatcher (alerts) and LiveActivityDispatcher (the worker's Live Activity
// pushes) decide what is sent and what becomes of the stored rows;
// UserAlertFanOut is what callers hand "this alert for this user" to.
// RelayPause: the relay's rate_limited/retry_after pause, one per process (never shared between
// pods), consulted and extended by RelayDevicePush only.
builder.Services.AddSingleton<RelayPause>();
builder.Services.AddSingleton<IRelayDevicePush, RelayDevicePush>();
builder.Services.AddSingleton<PushDispatcher>();
builder.Services.AddSingleton<LiveActivityDispatcher>();
builder.Services.AddScoped<UserAlertFanOut>();
// studylife-ai integration - permanently inactive without StudyLifeAi:* configuration
// (see the AiProxyClient comment).
// All three add-on clients get their HttpClient from AddonTlsTrust: a plain HttpClient by
// default (unchanged behaviour), or one that validates https:// add-ons against
// AddonTls:CaCertificatePath (docs/SECURITY-ASSURANCE.md 8.3).
builder.Services.AddSingleton<AddonTlsTrust>();
builder.Services.AddSingleton(sp => new AiProxyClient(
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<StudyLifeAiOptions>>(),
    sp.GetRequiredService<ILogger<AiProxyClient>>(),
    sp.GetRequiredService<AddonTlsTrust>().CreateHttpClient()));
// studylife-webhooks integration - permanently inactive without StudyLifeWebhooks:*
// configuration (see the WebhooksProxyClient comment).
builder.Services.AddSingleton(sp => new WebhooksProxyClient(
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<StudyLifeWebhooksOptions>>(),
    sp.GetRequiredService<ILogger<WebhooksProxyClient>>(),
    sp.GetRequiredService<AddonTlsTrust>().CreateHttpClient(WebhooksProxyClient.RequestTimeout)));
// Same pattern (see the WebhooksProxyClient comment) - for the studylife-developers portal.
builder.Services.AddSingleton(sp => new DeveloperProxyClient(
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<StudyLifeDevelopersOptions>>(),
    sp.GetRequiredService<ILogger<DeveloperProxyClient>>(),
    sp.GetRequiredService<AddonTlsTrust>().CreateHttpClient()));
// Account-deletion purge of studylife-mcp/-alexa/-telegram (AddonPurge:*) - same pattern, one
// client per add-on; an unconfigured add-on has nothing to purge.
builder.Services.AddSingleton(sp => AddonPurgeClients.Create(
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<AddonPurgeOptions>>(),
    sp.GetRequiredService<ILogger<AddonPurgeClient>>(),
    () => sp.GetRequiredService<AddonTlsTrust>().CreateHttpClient(AddonPurgeClient.RequestTimeout),
    // The pinned public origin lets add-ons that store the user id match a link by user id + instance.
    () => sp.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Fido2Options>>().CurrentValue
        .Origins?.FirstOrDefault(o => !string.IsNullOrWhiteSpace(o))?.Trim()));
// Raw DB backup/restore + the former file-based VAPID/setup-secret storage are bound to a
// local single SQLite file (online backup API, PRAGMA integrity_check, file swap) -
// deliberately NOT registered in Postgres mode (multiple pods, no guaranteed shared volume);
// BackupController reports 501 there for the raw endpoints (JSON export remains available
// provider-independently). VAPID keys/setup secret are now DB-backed anyway (SystemSecretsEntity, see below),
// no longer file-based - works identically regardless of provider.
if (!isPostgres)
{
    builder.Services.AddSingleton(new DatabaseBackupService(dbPath, builder.Environment.ContentRootPath));
    builder.Services.AddSingleton(new DatabaseRestoreService(dbPath));
}
// Erasure journal (docs/ARCHITECTURE.md "Erasure journal"): deleted accounts and consent
// withdrawals, kept in a file OUTSIDE the database so a restored backup cannot undo them.
// Default next to the SQLite file; Postgres has no such file, so it needs ErasureJournal:Path on
// a volume that is not rolled back with the database - without it the journal stays off.
var erasureJournalPath = builder.Configuration.Bind<ErasureJournalOptions>(ErasureJournalOptions.SectionName).Path
    ?? (isPostgres ? null : Path.Combine(Path.GetDirectoryName(dbPath)!, "erasure-journal.jsonl"));
if (erasureJournalPath is null)
    builder.Services.AddSingleton<StudyLife.Server.Services.Erasure.IErasureJournal, StudyLife.Server.Services.Erasure.NullErasureJournal>();
else
    builder.Services.AddSingleton<StudyLife.Server.Services.Erasure.IErasureJournal>(sp =>
        new StudyLife.Server.Services.Erasure.FileErasureJournal(
            erasureJournalPath, sp.GetRequiredService<ILogger<StudyLife.Server.Services.Erasure.FileErasureJournal>>()));
builder.Services.AddScoped(sp => new StudyLife.Server.Services.Erasure.ErasureReconciler(
    sp.GetRequiredService<StudyLife.Server.Services.Erasure.IErasureJournal>(),
    sp.GetRequiredService<StudyLifeDb>(),
    sp.GetRequiredService<StudyLife.Server.Services.Account.IAccountDeletionService>(),
    sp.GetRequiredService<IAiConsentService>(),
    sp.GetRequiredService<SettingsCacheVersion>(),
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<RetentionOptions>>().Value,
    sp.GetRequiredService<ILogger<StudyLife.Server.Services.Erasure.ErasureReconciler>>()));
builder.Services.AddScoped<SystemSecretsService>();
builder.Services.AddSingleton<IInstanceIdProvider, InstanceIdProvider>();
builder.Services.AddSingleton<VapidKeysHolder>();
// The server's identity towards the push relay - none while PushRelay:Enabled is false (see
// PushRelayIdentityProvider). The capabilities endpoints only see the key-free read side.
builder.Services.AddSingleton<PushRelayIdentityProvider>();
builder.Services.AddSingleton<IPushRelayServerInfo>(sp => sp.GetRequiredService<PushRelayIdentityProvider>());
// HttpClient for URLs that come from users (Web Push endpoints): resolve, vet, connect to the
// vetted public address only, no redirects (audit M4, see UserSuppliedUrlHttp).
builder.Services.AddUserSuppliedUrlHttpClient();
// The one Web Push transport (shared HttpClient, short timeouts) for the worker and SessionService.
builder.Services.AddSingleton<WebPushDelivery>();
// Speech:Enabled gates TTS (PiperVoiceRegistry/EspeakPhonemizer) and STT (WhisperTranscriber)
// registration entirely - default true, unchanged behavior for the single-container Pi,
// docker-compose, and the k8s WEB Deployment. Only the k8s WORKER Deployment
// (k8s/05-worker.yaml) sets this to "false" (audit finding O6): it runs the same image as web
// but never serves user traffic (no Service in front of it, see that file's comment), so it has
// no legitimate way to reach TtsController/DictationController in the first place. Both
// PiperVoiceRegistry and WhisperTranscriber already load their actual model bytes LAZILY on
// first use, not in their constructors (see their class comments) - registering them here only
// ever allocates a lightweight wrapper holding a path string, no ONNX/ggml bytes read into
// memory yet. Gating the registration off is therefore defense-in-depth against any
// future/accidental call path on the worker (confirmed today: no BackgroundTaskService*.cs file
// references Tts/Stt/Piper/Whisper - only the two controllers do) rather than a fix for a
// measured eager-startup memory cost.
var speechEnabled = builder.Configuration.Bind<SpeechOptions>(SpeechOptions.SectionName).Enabled;
if (speechEnabled)
{
    var ttsOptions = builder.Configuration.Bind<TtsOptions>(TtsOptions.SectionName);
    // "Read note aloud": voices are ONNX files baked into the image (see Dockerfile), not
    // checked into this repo - loading one is real work (ONNX Runtime session init), so the
    // registry caches loaded voices process-wide instead of per-request. Which languages are
    // actually shipped is a Dockerfile concern, not a code concern - TryGet just returns null
    // for anything not present on disk, which the controller turns into a 404.
    builder.Services.AddSingleton(new StudyLife.Tts.PiperVoiceRegistry(
        ttsOptions.VoicesDirectory ?? Path.Combine(builder.Environment.ContentRootPath, "tts-voices")));
    builder.Services.AddSingleton<StudyLife.Tts.EspeakPhonemizer>();
    // Synthesized audio lives in its own bounded per-pod cache, NOT in IDistributedCache - see
    // TtsAudioCache for why sharing the LRU pool with login challenges was a problem.
    builder.Services.AddSingleton(new TtsAudioCache(
        ttsOptions.CacheSizeMb * 1024L * 1024L));
    // Voice dictation: one multilingual Whisper model (see Dockerfile), unlike PiperVoiceRegistry's
    // per-language voices - covers all of StudyAtrium's languages, so no per-language registry is
    // needed here. Loaded lazily on first use, same as PiperVoiceRegistry (see WhisperTranscriber's
    // class comment) - registering the wrapper here does not read the model into memory.
    builder.Services.AddSingleton(new StudyLife.Stt.WhisperTranscriber(
        builder.Configuration.Bind<SttOptions>(SttOptions.SectionName).ModelPath
        ?? Path.Combine(builder.Environment.ContentRootPath, "stt-model", "ggml-base.bin")));
}
// Worker:Enabled disables BackgroundTaskService (30s tick loop: push reminders, reports, maintenance)
// when this process is a stateless web pod in scaled operation (docker-
// compose.scale.yml/k8s/) - there the worker runs as its OWN deployment. Default true =
// today's behavior (Pi/docker-compose.yml, everything in one process), unchanged.
var workerEnabled = workerOptions.Enabled;
var workerReplicaCount = workerOptions.ReplicaCount;
// Multiple worker processes cannot coordinate without Redis which one handles which user partition
// (IWorkerShardClaim below) - fail fast instead of silently producing wrong/duplicate
// results, analogous to the Cache:ConnectionString/Database:ConnectionString mandatory checks above.
if (workerReplicaCount > 1 && !isRedisCache)
    throw new InvalidOperationException(
        "Worker:ReplicaCount > 1 setzt Cache:Provider=Redis voraus (verteilte Shard-Koordination).");
// Worker:ReplicaCountSource=Kubernetes switches from a static Worker:ReplicaCount frozen at
// pod start to a LIVE query of the current Kubernetes deployment replica
// count - a prerequisite for safe HPA autoscaling of the worker (see
// IWorkerReplicaCountProvider.cs). Also needs Redis coordination, for the same reason as
// Worker:ReplicaCount > 1 above (the replica count CAN rise above 1 via HPA, even if it
// currently isn't). Default "Static" = today's behavior, unchanged.
var useKubernetesReplicaCount = workerOptions.UsesKubernetesReplicaCount;
if (useKubernetesReplicaCount && !isRedisCache)
    throw new InvalidOperationException(
        "Worker:ReplicaCountSource=Kubernetes setzt Cache:Provider=Redis voraus (verteilte Shard-Koordination).");
if (useKubernetesReplicaCount)
{
    var workerDeploymentName = workerOptions.DeploymentName;
    builder.Services.AddSingleton<IWorkerReplicaCountProvider>(sp => new KubernetesWorkerReplicaCountProvider(
        workerDeploymentName, workerReplicaCount, sp.GetRequiredService<ILogger<KubernetesWorkerReplicaCountProvider>>()));
}
else
{
    builder.Services.AddSingleton<IWorkerReplicaCountProvider>(new StaticWorkerReplicaCountProvider(workerReplicaCount));
}
// IWorkerShardClaim determines PER TICK which user partition this process is allowed to handle -
// a dynamic claim via Redis instead of derivation from pod name/hostname, so the same
// partitioning works identically on Kubernetes, AWS ECS, or multiple VPS instances (see
// IWorkerShardClaim.cs). Only registered in the Redis branch, otherwise StaticWorkerShardClaim
// (default constructor fallback in BackgroundTaskService, no Redis needed with 1 replica).
if (isRedisCache)
{
    builder.Services.AddSingleton<IWorkerShardClaim>(sp => new RedisWorkerShardClaim(
        sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>(),
        sp.GetRequiredService<IWorkerReplicaCountProvider>()));
}
if (workerEnabled)
builder.Services.AddHostedService<BackgroundTaskService>();
builder.Services.AddHostedService<StudyLife.Server.Gaokao.PlanAutoScheduleHostedService>();
// Opt-in mDNS / DNS-SD announcement (docs/MDNS.md). Nothing is registered unless enabled.
if (builder.Configuration.Bind<MdnsOptions>(MdnsOptions.SectionName).Enabled)
    builder.Services.AddMdnsAnnouncement();

var app = builder.Build();

// Skip every startup side effect below (migration, VAPID key generation, demo reseed, setup-
// secret issuance) when EF Core's design-time tooling builds this same WebApplication just to
// resolve the DbContext model - `dotnet ef migrations has-pending-model-changes` (the CI job
// guarding audit finding O2b, see .github/workflows/ci-cd.yml) does exactly that for BOTH
// StudyLifeDb and StudyLifeDbPostgres. EF Core's HostFactoryResolver only intercepts at
// Run()/RunAsync() - every top-level statement between Build() and Run() (this whole block)
// would otherwise execute for real, including a live Database.Migrate() against the Postgres
// leg's deliberately fake/unreachable Database:ConnectionString. EF.IsDesignTime is set by the
// tooling before it invokes this file, purely for this purpose.
if (!EF.IsDesignTime)
{
    // Audit finding O2: migration OWNERSHIP. Every pod used to call Migrate() unconditionally on
    // startup - harmless with a single replica, but wrong once the worker runs as its own
    // Deployment (k8s/05-worker.yaml) alongside web (k8s/04-web.yaml): concurrent Migrate() calls
    // race each other on every rolling restart, and a worker should never own schema changes in
    // the first place. Database:Migrate (default true) is the switch - only the k8s worker
    // Deployment sets it to "false"; every other flow (single-container default,
    // docker-compose.scale.yml, the dev-cluster kind setup, and the k8s WEB Deployment itself)
    // keeps calling Migrate() exactly as before, unchanged. A non-migrating process instead waits
    // below until the migrating one has caught the schema up (WaitForPendingMigrationsAsync).
    var shouldMigrate = databaseOptions.Migrate;

    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<StudyLifeDb>();
    if (shouldMigrate)
    {
        db.Database.Migrate();
        // Audit 2026-11-16 L5: hash calendar/share tokens still stored in plaintext (idempotent).
        await PlaintextLinkTokenUpgrade.RunAsync(db);
    }
    else
    {
        await WaitForPendingMigrationsAsync(db);
    }
    if (!isPostgres)
    {
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        // 5s: comfortably outlasts the 30s BackgroundTaskService writes without stalling requests noticeably
        db.Database.ExecuteSqlRaw("PRAGMA busy_timeout=5000;");
    }

    // VAPID keys + setup secret are now DB-backed (SystemSecretsService) instead of file-based -
    // therefore must be resolved here (after Migrate(), with a working DB connection) instead of already
    // before Build(). VapidKeysHolder.Keys is populated here EXACTLY ONCE, before app.Run()
    // runs below - see the comment on VapidKeysHolder for the ordering guarantee.
    var systemSecrets = scope.ServiceProvider.GetRequiredService<SystemSecretsService>();
    scope.ServiceProvider.GetRequiredService<VapidKeysHolder>().Keys =
        await systemSecrets.EnsureVapidKeysAsync();
    // Same ordering guarantee for the push relay identity; a no-op while the integration is off.
    await app.Services.GetRequiredService<PushRelayIdentityProvider>().InitializeAsync(systemSecrets);

    // After a restore of an older database backup: delete the accounts it brought back and
    // withdraw the consents it reverted, from the erasure journal outside the database. A no-op
    // on every start where the database did not go back in time. Only the migrating process runs
    // it (like Migrate()), and never on a demo instance, which wipes its data anyway.
    if (shouldMigrate && !DemoModeGuard.IsEnabled(builder.Configuration))
        await scope.ServiceProvider.GetRequiredService<StudyLife.Server.Services.Erasure.ErasureReconciler>()
            .RunAsync(DateTime.UtcNow);

    // Public demo instances: wipe and re-create the demo dataset on EVERY start - the data is
    // generated relative to "today", so restarting the container is also what keeps the demo
    // looking current (see DemoSeeder). Deliberately after Migrate() and the VAPID resolution
    // above (SystemSecrets stay untouched), and never reachable without DEMO_MODE=true PLUS the
    // DEMO_MODE_CONFIRM_DATA_LOSS guard (see DemoModeGuard) - this is a full-table wipe.
    if (DemoModeGuard.IsEnabled(builder.Configuration))
    {
        // Demo:Language and Demo:Clock (DemoOptions): both optional, both refuse invalid values.
        var demo = builder.Configuration.Bind<DemoOptions>(DemoOptions.SectionName);
        await DemoSeeder.ReseedAsync(db,
            DemoSeeder.SeedTime(DateTime.Now, demo.Clock),
            SampleDataContent.ParseLanguage(demo.Language, "Demo:Language"));
        Console.WriteLine("[demo] DEMO_MODE active: database wiped and reseeded with demo data");
    }
    // Operator option SampleData:SeedUsername (never on a demo instance, which has its own data):
    // fill that one existing account with the sample dataset once - skipped while the account
    // does not exist yet or already holds data, so the option can stay set across restarts.
    else if (builder.Configuration.Bind<SampleDataOptions>(SampleDataOptions.SectionName) is { SeedUsername: { } seedUsername } sampleData
             && !string.IsNullOrWhiteSpace(seedUsername))
    {
        var outcome = await SampleAccountSeeder.SeedAsync(db, seedUsername, DateTime.Now,
            SampleDataContent.ParseLanguage(sampleData.Language));
        Console.WriteLine($"[sample-data] SampleData:SeedUsername set: {outcome}");
    }

    // Setup secret for the very first registration (AuthController.RegisterBegin and the password
    // registration) - as long as the installation is unclaimed (no passkey and no password yet,
    // InstanceBootstrap), re-issue it on every start, so an operator who misses it on the first
    // boot finds it again in the logs on the next restart. Once registered,
    // the code is never needed again - clean it up instead of leaving it around indefinitely.
    if (await StudyLife.Server.Services.SignIn.InstanceBootstrap.IsClaimedAsync(db))
    {
        await systemSecrets.ClearSetupSecretAsync();
    }
    else
    {
        var code = await systemSecrets.EnsureSetupSecretAsync();
        SystemSecretsService.WriteSetupBanner(Console.Out, code);
    }
}

// nginx runs as its own reverse proxy on the same host and terminates TLS - Kestrel itself
// only gets plain HTTP (ASPNETCORE_URLS=http://+:8080) and, without this middleware, would treat every
// request as HTTP, regardless of whether the browser actually talks to nginx over HTTPS.
// WHICH upstreams may set X-Forwarded-For/-Proto is the whole security question here (a
// trusted sender can forge a fresh client IP per request and thereby defeat the IP-partitioned
// rate limiter above) - see ForwardedHeadersConfig for the default loopback + gateway trust, the
// ForwardedHeaders:KnownNetworks/KnownProxies/ForwardLimit configuration that narrows it per
// deployment, and the documented flat-pod-network limitation on Kubernetes.
app.UseForwardedHeaders(ForwardedHeadersConfig.Build(
    builder.Configuration.Bind<TrustedProxyOptions>(TrustedProxyOptions.SectionName),
    DefaultGateways.Discover()));
// Says once, in the log, which upstream sent X-Forwarded-* without being trusted - the one line an
// operator needs after the 2026-11-16 default change (ForwardedHeadersConfig).
app.UseMiddleware<UntrustedForwardedHeadersWarning>();

// Metrics scrape surface (see Telemetry:MetricsPort at the top): GET /metrics is answered only
// on the dedicated listener, and that listener answers nothing else - a request for the app or
// the API that somehow reaches the metrics port gets a bare 404 before routing, static files
// or authentication ever see it. On the public ports /metrics is just an unknown path and
// falls through to the SPA shell like any other.
if (metricsPort is not null)
{
    app.UseOpenTelemetryPrometheusScrapingEndpoint(context =>
        context.Connection.LocalPort == metricsPort.Value && context.Request.Path == "/metrics");
    app.Use(async (context, next) =>
    {
        if (context.Connection.LocalPort == metricsPort.Value)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        await next();
    });
}

// Scalability branch: shows WHICH instance answered a response - only for
// observing load balancing (browser DevTools/curl -v, response header), no
// functional meaning. HOSTNAME is the pod name in Kubernetes or the container id in
// Docker Compose (both set that automatically as the container's hostname) - Environment.
// MachineName reads exactly that on Linux. Harmless enough not to bother disabling it,
// it only reveals an internal hostname, not a secret.
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Served-By"] = Environment.MachineName;
    await next();
});

app.UseResponseCompression();

if (app.Environment.IsDevelopment())
{
    app.UseWebAssemblyDebugging();
}
else
{
    // Parameterless: with AddProblemDetails registered above, unhandled exceptions become a 500
    // application/problem+json response. The former UseExceptionHandler("/Error") re-executed
    // the request against a Razor page that never existed in this project, so it fell through
    // to MapFallbackToFile and API callers received the SPA's index.html with a 500 status
    // (2026-09-11 audit).
    app.UseExceptionHandler();
    app.UseHsts();
}

// Skip HTTPS redirection for Kubernetes' own liveness/readiness probes (kubelet's HTTP
// probe client sends this exact User-Agent, e.g. "kube-probe/1.36" - well-established,
// documented Kubernetes behavior, not something this app controls). Found live (2026-08-14):
// kubelet's httpGet probe (k8s/04-web.yaml/05-worker.yaml, path "/", port 8080) is genuine
// plain HTTP with no X-Forwarded-Proto header - after the HttpsPort=443 fix above, it started
// looking exactly like the direct-bypass traffic this middleware is meant to catch, got
// redirected to https://.../  :443 (nothing listens there), and every pod failed readiness
// forever. Kubernetes-internal health checks were never the threat this middleware defends
// against - only requests that could plausibly be an external client reaching Kestrel
// directly are.
app.UseWhen(
    context => !(context.Request.Headers.UserAgent.ToString().StartsWith("kube-probe", StringComparison.Ordinal)),
    branch => branch.UseHttpsRedirection());

// Security headers on EVERY response (including static assets), hence here before the
// short-circuiting static-file middlewares. On the CSP - as strict as possible without a bigger
// refactor, two remaining deliberate relaxations (audit A11a, 2026-08-26: script-src's
// 'unsafe-inline' was removed - index.html's inline JS interop block (calendar swipe, WakeLock,
// push, TTS speakText, ...) now lives in wwwroot/js/interop.js + wwwroot/js/boot-loading.js,
// loaded via <script src>, so no inline script executes anymore and the directive could be
// dropped without a nonce/hash scheme):
// - script-src 'wasm-unsafe-eval': without this the browser won't compile the Blazor .wasm modules.
//   NOT 'unsafe-eval' - the WASM-specific token is narrower (only allows compiling WebAssembly,
//   not arbitrary eval()/Function()) and is what .NET's WASM runtime actually needs.
// - style-src-attr 'unsafe-inline' (2026-11 DAST triage, docs/SECURITY-ASSURANCE.md §9): the one
//   remaining style relaxation, and only for style="" ATTRIBUTES. The Razor components bind
//   dynamic values into style attributes (progress widths, course colours, chart bars - about 250
//   of them), and Blazor's renderer applies every attribute with setAttribute(), which CSP treats
//   like markup; nonces and hashes cannot cover attribute values that change at runtime.
//   <style> elements and inline stylesheets stay blocked: style-src and style-src-elem are 'self'
//   only, so injected markup cannot bring its own stylesheet (the CSS-injection vector that can
//   read attribute values through selectors). The app has no <style> elements; every stylesheet
//   is a file under wwwroot/css or the scoped-CSS bundle. Styles set through the CSSOM
//   (element.style.x = ..., as interop.js and the Blazor runtime do) are not restricted by CSP.
//   Browsers without CSP Level 3 style-src-attr support (Firefox < 108, Safari < 15.4) fall back
//   to style-src and drop the inline attributes - degraded layout, no security loss - and are
//   older than what .NET 10 WebAssembly supports anyway.
// Referrer-Policy same-origin: a pure same-origin SPA, the only cross-origin requests (the public
// GitHub marketplace catalog, see below) don't need a referrer. Fonts are self-hosted. frame-ancestors 'none' + X-Frame-Options DENY: no embedding use case.
// media-src 'self' data:: the "read note aloud" feature (TtsController) hands the client a WAV
// as a base64 data: URI for a plain <audio src="..."> - without this, default-src's implicit
// media-src fallback blocks playback entirely (found live via a real browser, not just a code
// read-through - Chrome's console error names the exact fallback rule being hit).
// Dev exception: ws:/wss: in connect-src, so dotnet watch's browser-refresh WebSocket isn't blocked.
// api.github.com + raw.githubusercontent.com: MarketplaceClient fetches the public
// studylife-marketplace catalog directly from the browser (no server involvement, see
// StudyLifeMarketplacePlan) - api.github.com lists listings/, raw.githubusercontent.com serves
// each listing's actual JSON content (GitHub's own contents-API "download_url" always points
// there, confirmed live). Found via a real browser test, not just a code read-through - Chrome's
// console names the exact blocked host.
// Fonts are self-hosted since the 2026-09 audit (wwwroot/fonts, @font-face in base.css) - the
// former Google Fonts @import cost two extra origins (DNS+TLS each) serialized before the first
// paint, so fonts.googleapis.com/fonts.gstatic.com are gone from style-src, font-src and
// connect-src alike; 'self' covers the woff2 files and the service worker fetching them.
var csp = "default-src 'self'; "
    + "script-src 'self' 'wasm-unsafe-eval'; "
    + "style-src 'self'; "
    + "style-src-elem 'self'; "
    + "style-src-attr 'unsafe-inline'; "
    + "font-src 'self'; "
    + "img-src 'self' data:; "
    + "media-src 'self' data:; "
    + "connect-src 'self' https://api.github.com https://raw.githubusercontent.com"
    + (app.Environment.IsDevelopment() ? " ws: wss:; " : "; ")
    + "base-uri 'self'; form-action 'self'; frame-ancestors 'none'; object-src 'none'";
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["Referrer-Policy"] = "same-origin";
    headers["X-Frame-Options"] = "DENY";
    // microphone=(self): voice dictation (DictationController) records in the page itself;
    // everything else this app never asks for is denied outright, including for embedded frames.
    headers["Permissions-Policy"] = "camera=(), microphone=(self), geolocation=(), payment=(), usb=(), interest-cohort=()";
    headers["Content-Security-Policy"] = csp;
    // Cross-origin isolation (Spectre-class side channels, 2026-11 DAST triage): no other origin
    // may embed our responses (CORP), our documents get their own browsing-context group (COOP)
    // and load nothing cross-origin that has not opted in (COEP). Safe here because the app is a
    // same-origin SPA: img-src/media-src are 'self' + data:, the only cross-origin requests are
    // CORS fetches to the GitHub API (allowed under require-corp), there are no iframes, popups
    // or window.opener use, and every external link uses rel="noopener". CORP only applies to
    // no-cors loads (<img>, <script>, ...), so fetch() clients such as browser extensions and the
    // native app's HttpClient are unaffected.
    headers["Cross-Origin-Resource-Policy"] = "same-origin";
    headers["Cross-Origin-Opener-Policy"] = "same-origin";
    headers["Cross-Origin-Embedder-Policy"] = "require-corp";
    await next();
});

// Bug found live: no middleware set Cache-Control on a REAL (successful) /api/* controller
// response - only the unmatched-path 404 fallback further below got "no-store", a narrower fix
// left over from the api/system/capabilities incident (a heuristically-cached stale response
// on the native app's underlying NSURLCache/HttpClient stack, which survives reinstalls and
// isn't subject to a browser's usual cache-busting reloads). Without an explicit directive here,
// the exact same class of bug can hit ANY /api GET (confirmed live: sessions/history looked
// stale in the native app while curl against the same endpoint returned fresh data) - blanket
// no-store on every /api/* response closes this for good instead of patching one endpoint at a
// time.
// MUST override via OnStarting, not a plain post-next() assignment: CacheHelper.SetHeaders
// (SessionsController/SettingsController/CoursesController) sets its own Cache-Control ("private,
// no-cache" or "private, max-age=...") from deeper in the pipeline. A first attempt set the header
// BEFORE next() and got silently overwritten (confirmed live: verifying against api/system/version -
// which sets its own explicit no-store and was never actually at risk - looked like success while
// api/sessions/history was untouched). A second attempt moved the assignment to AFTER next(), but
// for a small buffered JSON body the controller action already flushes the response (headers
// included) while still inside next() - so by the time control returns here, HasStarted is already
// true and the assignment silently no-ops, again leaving CacheHelper's header in place (confirmed
// live via a direct authenticated request: still "private, no-cache"). OnStarting is the actual
// correct primitive for this - it fires right before headers are sent regardless of when exactly
// that happens, so it reliably runs after any Cache-Control the controller already set.
// ...but ONLY where the controller set no Cache-Control of its own. The first version of this
// middleware overwrote unconditionally, which silently killed the whole ETag/304 mechanism in
// CacheHelper (SessionsController/SettingsController/CoursesController): "no-store" forbids the
// browser from keeping the response at all, so it never has an ETag to send back as
// If-None-Match, and every 30s poll and every dashboard navigation re-downloaded the full body
// (2026-09 audit L1). CacheHelper's "private, no-cache" already forces revalidation on every
// use - which is exactly what protects the native app's NSURLCache from serving stale data, the
// original reason for this middleware. Heuristic caching (the actual bug) only ever applies to
// responses WITHOUT an explicit directive, and those still get no-store here.
app.Use((context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
        context.Response.OnStarting(() =>
        {
            if (Microsoft.Extensions.Primitives.StringValues.IsNullOrEmpty(context.Response.Headers.CacheControl))
                context.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
    return next();
});

// Every real _framework/ payload (assemblies, native runtime, icu data) gets a content hash baked
// into its filename by the build, e.g. "StudyLife.Client.9piulg5y7p.wasm" - a content change always
// produces a new URL, so these are safe to cache for a year. The loader/manifest files that live in
// the same folder but keep a stable name across deploys (blazor.webassembly.js, dotnet.js, the boot
// json) must NOT match this, since their content can change without the URL changing.
// UseBlazorFrameworkFiles() below serves _framework/* through its own internal StaticFileOptions,
// which unconditionally appends "Cache-Control: no-cache" and short-circuits the request whenever the
// file exists - configuring StaticFileOptions on app.UseStaticFiles() further down would never even
// see these requests. Registering our OnStarting callback here, before that middleware runs, lets ours
// fire last (OnStarting runs LIFO) and overwrite the header instead of being appended to it.
var fingerprintedAssetName = new Regex(
    @"[.-](?=[A-Za-z0-9]*[A-Za-z])(?=[A-Za-z0-9]*[0-9])[A-Za-z0-9]{6,}\.[A-Za-z0-9]+$",
    RegexOptions.Compiled);
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/_framework", out var remainder)
        && fingerprintedAssetName.IsMatch(remainder.Value ?? ""))
    {
        context.Response.OnStarting(() =>
        {
            // Guard against the SPA fallback (MapFallbackToFile) ever serving index.html for a stale/
            // unmatched hashed path - never cache anything but the actual binary payload aggressively.
            if (context.Response.StatusCode == StatusCodes.Status200OK
                && !string.Equals(context.Response.ContentType?.Split(';')[0], "text/html", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            }
            return Task.CompletedTask;
        });
    }
    await next();
});

app.UseBlazorFrameworkFiles();
// Everything else under wwwroot keeps a stable URL across deploys (index.html, service-worker.js
// and the per-build asset list it imports, js/*.js, the collocated *.razor.js modules, css, the
// i18n tables). Without an explicit policy a browser applies heuristic freshness - a tenth of the
// time since Last-Modified - and happily kept a days-old index.html/service-worker-assets.js for
// hours after a deploy: the service worker saw no change, "reload for update" came back under the
// old worker and only Ctrl+F5 helped. no-cache keeps the entries but forces an ETag revalidation
// (a cheap 304) on every use; the few fingerprinted files outside _framework stay immutable.
var revalidateStaticFiles = new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var headers = ctx.Context.Response.Headers;
        if (!string.IsNullOrEmpty(headers.CacheControl)) return;
        headers.CacheControl = fingerprintedAssetName.IsMatch(ctx.Context.Request.Path.Value ?? "")
            ? "public, max-age=31536000, immutable"
            : "no-cache";
    },
};
app.UseStaticFiles(revalidateStaticFiles);
app.UseRouting();

// Authentication runs BEFORE the rate limiter (2026-09-11 audit): the Expensive and Telemetry
// policies at AddRateLimiter above partition on the NameIdentifier claim, and the claim only
// exists once StudyLifeAuthenticationHandler has run - with UseAuthentication further down
// (where it sat next to UseAuthorization) every "per-user" partition silently degraded to the
// client-IP fallback, so unrelated accounts behind one NAT shared a bucket. UseAuthentication
// never short-circuits a request (a bad credential just leaves the principal empty; rejecting
// is UseAuthorization's job, still further down), so the limiter keeps throttling brute-force
// attempts against the API key itself - the only difference is that the hash lookup for a bad
// key now happens before the per-IP bucket is checked rather than after.
app.UseAuthentication();

// After the static-file middlewares (assets shouldn't have to go through the limiter at all),
// before the API gate below. Partition/limit rationale is at AddRateLimiter above.
app.UseRateLimiter();

// Public demo instances (DEMO_MODE=true, confirmed - see DemoModeGuard): reject every mutating
// /api request with 403 before it reaches any controller - one middleware covers all of them,
// no per-endpoint auditing. The single exception is POST /api/auth/demo-login (the demo
// auto-sign-in, AuthController.DemoLogin); notably this also blocks passkey registration/login
// POSTs, so nobody can create themselves an account on a public demo. The client's offline write
// queue already treats a server rejection as "done, drop it" (only network errors are retried),
// so blocked writes act as local-only edits that a reload resets - no queue buildup. The
// middleware is only registered at all when the flag is set: a normal deployment runs a
// byte-identical pipeline.
if (DemoModeGuard.IsEnabled(app.Configuration))
{
    app.Use(async (context, next) =>
    {
        // /api/backup is blocked ENTIRELY (any method): its GET endpoints hand out the raw
        // SQLite database (/api/backup/database) and a full JSON export - and the demo user,
        // being the first AuthUser, would pass BackupController's owner check. A raw DB
        // download would include SystemSecrets (VAPID private key) and session token hashes,
        // so this must not rely on the non-GET rule below.
        if (context.Request.Path.StartsWithSegments("/api/backup"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "backups are disabled on the demo instance" });
            return;
        }
        // Dictation is off on the demo, for any method: the privacy policy (section 6) and the
        // processing record promise that no visitor audio is processed there. It used to be
        // exempt from the write-block as a "pure transform", but that still ran a visitor's
        // recording through the speech model. The dedicated message lets the client tell this
        // apart from the generic read-only 403 (the client also hides the button on a demo).
        if (context.Request.Path.StartsWithSegments("/api/dictate"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "dictation is disabled on the demo instance" });
            return;
        }
        if (context.Request.Path.StartsWithSegments("/api")
            && !HttpMethods.IsGet(context.Request.Method)
            && !HttpMethods.IsHead(context.Request.Method)
            && !HttpMethods.IsOptions(context.Request.Method)
            && !(context.Request.Path.StartsWithSegments("/api/auth/demo-login", out var demoRemainder)
                 && string.IsNullOrEmpty(demoRemainder.Value))
            // Telemetry phase 2: POST /api/telemetry must answer its own contract (204, nothing
            // recorded - TelemetryController checks DemoModeGuard itself) rather than the generic
            // 403 write-block, so a demo visitor's beacon never surfaces a confusing error.
            && !(context.Request.Path.StartsWithSegments("/api/telemetry", out var telemetryRemainder)
                 && string.IsNullOrEmpty(telemetryRemainder.Value)))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "read-only demo instance - changes aren't saved" });
            return;
        }
        await next();
    });
}

// Real ASP.NET Core authentication/authorization (audit finding A3) replacing the former two
// hand-rolled inline middleware lambdas ("API gate" + "current user resolution", ~140 lines
// combined). Credential resolution (session token / API key / ICS calendar token, in that
// priority) now lives in StudyLifeAuthenticationHandler; which endpoints need which credential
// is expressed per-action via [Authorize(Policy = ...)]/[AllowAnonymous] instead of the
// path-string checks that used to live here - see StudyLifeAuthorizationPolicies for the full
// policy design (ApiAccess/SessionOnly/PublicUnlessInvalidSession) and the exemption mapping.
// UseAuthentication itself sits right after UseRouting (see there for why it has to precede the
// rate limiter); UseAuthorization MUST stay here - AFTER the demo write-block above / BEFORE the
// endpoints mapped below, exactly where the former gate sat.
app.UseAuthorization();

// Apple App Site Association: enables the native in-app passkey dialog (AppleSigningInfo
// doesn't check this JSON server-side itself - iOS fetches it on first app launch independently
// of the code path, as soon as the app carries the associated-domains entitlement). Deliberately NOT
// under /api (Apple fetches it without any header/token) and placed outside the API gate -
// a completely normal static path. Without Apple:TeamId config (free signing, no paid team), 404
// instead of a useless/potentially wrong response - behavior only changes with config.
// .AllowAnonymous(): AuthorizationOptions.FallbackPolicy (ApiAccess) below applies to every
// endpoint that states no requirement of its own, so this - having none - would otherwise
// suddenly need a credential too.
var appleTeamId = builder.Configuration.Bind<AppleOptions>(AppleOptions.SectionName).TeamId;
app.MapGet("/.well-known/apple-app-site-association", (HttpResponse response) =>
{
    if (string.IsNullOrEmpty(appleTeamId)) return Results.NotFound();
    response.Headers.CacheControl = "no-store";
    return Results.Json(new
    {
        webcredentials = new { apps = new[] { $"{appleTeamId}.app.studylife.mobile" } },
    });
}).AllowAnonymous();

// Audit finding D2: the generated OpenAPI document is not sensitive (public repo, no secrets in
// route/schema metadata) and needs to be fetchable by tooling/consumer CI without a credential -
// same reasoning and same .AllowAnonymous() pattern as the Apple site-association endpoint right
// above: AuthorizationOptions.FallbackPolicy (ApiAccess) applies to every endpoint with no
// authorization metadata of its own, so without this the endpoint would 401.
app.MapOpenApi().AllowAnonymous();

// The default "needs a credential unless [AllowAnonymous]/a more specific policy" requirement
// for every controller action comes from AuthorizationOptions.FallbackPolicy (ApiAccess),
// configured in StudyLifeAuthorizationPolicies - not from an endpoint convention chained here,
// see that file's comment for why. This also picks up HealthController's GET /healthz/ready and
// /healthz/live (audit finding O6) - both routed outside /api and [AllowAnonymous] there, no
// mapping needed here beyond the automatic controller discovery this call already does.
app.MapControllers();
// Unknown /api paths must NEVER fall through to the SPA fallback below: that would otherwise
// deliver 200+index.html without cache headers for endpoints that don't (yet) exist on this
// server version - and HTTP caches (especially the native app's NSURLCache, which survives
// reinstalls) were allowed to heuristically cache this HTML and keep serving it to the client
// even after a server update (actually happened with api/system/capabilities on 1.21). 404 is the
// honest answer; the more specific fallback pattern wins over MapFallbackToFile. This endpoint
// also carries no explicit policy, so it too falls under FallbackPolicy (ApiAccess) - an
// unmatched /api/* path without a valid credential must still 401 (matching the former gate,
// which ran before routing even decided a path was unmatched), not leak a 404 that would let an
// unauthenticated caller distinguish "wrong path" from "not logged in".
app.MapFallback("api/{**rest}", (HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    return Results.NotFound();
});
// Unknown /.well-known/* paths are machine lookups (RFC 8615: security.txt, change-password,
// assetlinks.json, ...) and must get an honest 404, not the SPA's index.html with a 200 - a
// client probing for a well-known resource would otherwise read the HTML shell as "present"
// (DAST triage 2026-11, ZAP "Unexpected Content-Type"). The real well-known endpoints above
// (apple-app-site-association) are more specific and still win. The same holds for /healthz:
// it is the probe namespace (HealthController's /healthz/live and /healthz/ready win), never a
// client route, so a typo in a probe path must fail loudly instead of "passing" on the HTML
// shell. Anonymous like the SPA shell: there is nothing to protect in a 404, and a 401 would
// equally claim the path exists.
foreach (var machineOnlyPrefix in new[] { ".well-known", "healthz" })
{
    app.MapFallback(machineOnlyPrefix + "/{**rest}", (HttpResponse response) =>
    {
        response.Headers.CacheControl = "no-store";
        return Results.NotFound();
    }).AllowAnonymous();
}
// .AllowAnonymous(): the SPA shell itself (index.html) must stay reachable by anyone, including
// a browser with no session yet - it's what LOADS the login screen in the first place. Without
// this it would fall under FallbackPolicy (ApiAccess) like every other bare endpoint above.
app.MapFallbackToFile("index.html", revalidateStaticFiles).AllowAnonymous();

app.Run();

// Audit finding O2: a non-migrating process (the k8s worker, Database:Migrate=false) never calls
// Migrate() itself - it instead polls GetPendingMigrationsAsync() until the migrating process
// (web) has caught the schema up. Polling instead of blocking on EF Core's own migration lock:
// the worker stays a pure spectator, so a stuck/failed web migration shows up here as a clear,
// actionable timeout on the worker's own logs/exit code instead of an opaque hang shared with
// whatever internal lock EF Core happens to use for the provider in play.
static async Task WaitForPendingMigrationsAsync(StudyLifeDb db)
{
    var deadline = DateTime.UtcNow.AddMinutes(5);
    var attempt = 0;
    while (true)
    {
        attempt++;
        var pending = new List<string>(await db.Database.GetPendingMigrationsAsync());
        if (pending.Count == 0)
        {
            Console.WriteLine("[migrate] No pending migrations - schema already up to date, proceeding.");
            return;
        }
        if (DateTime.UtcNow >= deadline)
        {
            throw new InvalidOperationException(
                "[migrate] Timed out after 5 minutes waiting for pending migrations to be applied by "
                + $"the web role (still pending: {string.Join(", ", pending)}). This process "
                + "(Database:Migrate=false, see k8s/05-worker.yaml) never applies schema changes itself - "
                + "either the web Deployment (k8s/04-web.yaml) hasn't started/migrated yet, or its "
                + "migration is stuck/failed. Check 'kubectl -n studylife-scale logs deploy/studylife-web' "
                + "before restarting this pod.");
        }
        Console.WriteLine(
            $"[migrate] Waiting for {pending.Count} pending migration(s) to be applied by the web role "
            + $"(attempt {attempt}): {string.Join(", ", pending)}");
        await Task.Delay(TimeSpan.FromSeconds(5));
    }
}

// Top-level statements only create an "internal" Program class - this empty partial declaration
// makes it public, so StudyLife.Server.Tests can reference it as the WebApplicationFactory<Program>
// entry point. Purely a visibility change, no runtime behavior affected.
public partial class Program { }
