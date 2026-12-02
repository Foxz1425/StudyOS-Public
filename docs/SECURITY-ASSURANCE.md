# Security Assurance Case

This document argues why StudyAtrium's security requirements are met. It covers the threat model,
the trust boundaries, how the secure-design principles are applied, how common implementation
weaknesses are countered, and which risks are knowingly accepted. It pulls the security-relevant
parts of [`ARCHITECTURE.md`](ARCHITECTURE.md#security), [`SCALING.md`](SCALING.md) and the
Kubernetes manifests into one argument and links to them for detail.

Last full review: **2026-11-03** (maintainer, see [Review record](#review-record)).

## 1. Claim

> A StudyAtrium installation deployed as documented keeps each user's study data confidential and
> intact against other users, against unauthenticated network attackers, and against
> integrations acting outside the permissions the user granted them. It also fails safe
> (rejects) when a credential, certificate or input is invalid.

What it does **not** claim: protection against an attacker who already controls the host,
a cluster node, the database or a pod inside the namespace; protection of data on a user's own
unlocked device; availability under a determined denial-of-service attack beyond rate limiting.

## 2. Assets

| Asset | Where it lives | Why it matters |
|---|---|---|
| Study data (sessions, notes, course goals, settings, timer state) | PostgreSQL (k8s) / SQLite (single container) | The user's personal data |
| Credentials: passkey public keys, session tokens, per-slot API keys, calendar/share tokens, recovery codes, password hashes | Database, stored as SHA-256 hashes (except public keys; passwords as salted PBKDF2-HMAC-SHA512 hashes) | Account takeover |
| Server secrets: DataProtection key ring, VAPID key, AI proxy signing secret, add-on shared secrets, Redis/DB passwords | Kubernetes Secrets / SealedSecrets, mounted files; key ring encrypted at rest in Redis with a certificate | Forging tokens, impersonating the server |
| Push relay identity: the server's Ed25519 private key (on by default; none while `PushRelay__Enabled=false`) | Database, `SystemSecrets.PushRelayPrivateKey`, in plain text like the VAPID key; or the `PushRelay:PrivateKey` setting from a Kubernetes Secret | Signing pushes to this installation's devices in the server's name; losing it makes every device register again |
| Push relay registrations: per device, the relay's ticket and the AES-256 content key that encrypts its alerts (plus key id, device reference, device name, times) | Database, table `RelayRegistrations`, plain columns (not hashed or encrypted at rest; backups hold them too) | Anyone who reads the database or a backup can decrypt every past and future relay alert of that device until the key is replaced, and can push to the device until the ticket expires. Protection: database access control and backup encryption; the export lists the device but never the ticket or the key; sign-out, session end, expiry and account deletion remove the row. Residual risk: the key is stored readable; encrypting it at rest is not done |
| Backups | Downloaded by the owner; optional AES-256-GCM encryption | Contain the whole database |
| Release artifacts | `ghcr.io`, GitHub Releases | Supply-chain compromise of every installation |

## 3. Actors and threat sources

- **Anonymous internet user**: reaches the gateway, the open auth endpoints, the share link and
  the ICS feed.
- **Authenticated user**: has a valid session. Must not reach other users' data, or owner-only
  functions such as raw backup/restore.
- **Integration with an API key** (Home Assistant, MCP, capture extension, registered OAuth
  clients): must stay within its slot's scope.
- **Compromised add-on or sibling pod** inside the cluster: limited by NetworkPolicies and
  authenticated calls. It is partly out of scope (see the residual risks).
- **Supply-chain attacker**: tampered dependency, action or image.

## 4. Trust boundaries

```mermaid
flowchart LR
  subgraph Internet
    B[Browser / PWA / native shell]
    HA[Home Assistant & other API-key clients]
  end
  subgraph Edge
    GW[Gateway API / NGINX Gateway Fabric<br/>TLS, edge rate limit]
  end
  subgraph Cluster["namespace studylife-scale (default-deny NetworkPolicies)"]
    W[studylife-web pods]
    K[studylife-worker pods]
    R[(Redis cluster<br/>TLS 6380 + AUTH)]
    P[(PostgreSQL via PgBouncer)]
  end
  subgraph Addons["add-on namespaces"]
    AI[studylife-ai]
    WH[studylife-webhooks]
    DEV[studylife-developers]
  end
  EXT[Web Push services / push relay to APNs / user webhook targets]

  B -- "HTTPS, passkey session" --> GW
  HA -- "HTTPS, scoped API key" --> GW
  GW -- "HTTPS, backend cert verified against internal CA" --> W
  W -- "TLS, cert + host verified" --> R
  K -- "TLS, cert + host verified" --> R
  W --> P
  K --> P
  W -- "HTTPS, internal CA + host verified; shared secret / HMAC (8.3)" --> AI
  K -- "HTTPS, internal CA + host verified; shared secret (8.3)" --> AI
  W -- "HTTPS, internal CA + host verified; shared secret" --> WH
  W -- "HTTPS, internal CA + host verified; shared secret" --> DEV
  AI -- "HTTPS, internal CA" --> W
  K -- "HTTPS, outbound URL policy" --> EXT
```

| # | Boundary | Controls at the boundary |
|---|---|---|
| TB1 | Internet → gateway | TLS with HSTS. Edge rate limit. The only public entry point. |
| TB2 | Gateway → web pod | HTTPS. The gateway verifies the pod certificate against the internal CA (`k8s/07d-httproutes.yaml`). |
| TB3 | Request → application | `StudyLifeAuthenticationHandler`, with fallback policy `ApiAccess` on every endpoint. Per-slot scopes. Per-IP and global rate limits. Request size limits. Model validation. |
| TB4 | User A ↔ user B | EF Core global query filters on `AuthUserId`. Per-user cache keys. Owner-only checks for raw backup/restore. Account deletion removes exactly one user's rows (`UserDataCatalog`, guarded by tests) and only the owner may remove another account (`AccountDeletionService`). |
| TB5 | App → Redis / PostgreSQL | Redis over TLS with certificate and host-name validation (`RedisTlsConfiguration`), plus ACL user and password. PostgreSQL over the pooler, with credentials from Secrets. NetworkPolicies allow only web/worker. |
| TB6 | App ↔ add-ons | App → add-on calls over HTTPS, the add-on certificate validated against the internal CA with host-name check, `http://` refused (`AddonTls:RequireHttps`, see 8.3). Shared secrets and HMAC-signed short-lived proxy tokens. Add-on → app calls use scoped keys over HTTPS. NetworkPolicies restrict the pairs. A user's notes, sessions and goals cross this boundary toward an AI provider only after the user's explicit consent for the provider and models in use (`AiConsentService`, see ARCHITECTURE.md "AI consent"); a consent never covers a changed provider, and without a provider description consent is required. The gate also covers requests the add-on makes with the user's AI key (`AiConsentAuthorizationHandler`), so ingestion pauses without consent. Deleting an account queues the matching clean-up at each add-on (AI revoke, webhooks purge, developer revoke) in the retried outbox, in the same transaction as the local deletion. |
| TB7 | Worker → external URLs | `OutboundUrlPolicy` at registration (absolute https, no literal private address or internal name), and `UserSuppliedUrlHttp` at connect time: the host is resolved, every address must be public, and the socket goes only to the vetted address. Egress NetworkPolicy excludes private ranges. |
| TB8 | Source → release | Required checks, CodeQL, locked restore, SHA-pinned actions, Trivy gate. Keyless-signed images and zip with provenance. |

## 5. Threat model (STRIDE)

| Threat | Example | Countermeasure | Evidence |
|---|---|---|---|
| **S**poofing a user | Stolen password, phishing | Passkeys (WebAuthn, origin-bound) are the recommended method. New devices need approval from an existing device. The optional password (operator switch `PasswordSignIn:Enabled`) follows NIST 800-63B (length 12+, common-password check), is hashed with PBKDF2-HMAC-SHA512, and is protected by per-account exponential lockout, per-IP and instance-wide rate limits, uniform answers and timing for unknown names, and a fresh proof before it can be added or changed. Nobody, the owner included, can reset another account's password: a forgotten one is replaced after signing in with a passkey or recovery code. | `docs/ARCHITECTURE.md` Phase 2. `AuthController.*` tests |
| Spoofing the first owner | Racing the operator to the first registration | One-time setup secret printed to the server log, compared in constant time | `SetupSecretService`, audit section in ARCHITECTURE |
| Spoofing a server (Redis, K8s API) | Rogue TLS endpoint in the cluster | Certificate chain to the internal CA, plus host-name check | `PrivateCaCertificateValidator` + loopback handshake tests |
| **T**ampering with data of another user | IDOR on `/api/sessions/{id}` | Global query filters. Every query is scoped to the authenticated user. | Two-user regression tests (ARCHITECTURE, "Security review after Phase 3") |
| Tampering with releases | Malicious image | Sigstore keyless signatures, SBOM, SLSA provenance, Trivy gate | `SECURITY.md#verifying-releases`, `ci-cd.yml` |
| **R**epudiation | — | Single-tenant-per-account data. Structured request logs and traces (OTLP). There is no audit-log product requirement. | `docs/ARCHITECTURE.md#telemetry` |
| **I**nformation disclosure across users | Shared cache entries | Cache keys include the user id. ETag is a body hash. | Audit fix in ARCHITECTURE |
| Disclosure of credentials | DB dump leaks tokens | Tokens and keys are stored as SHA-256 of 32-byte CSPRNG values. Plaintext is shown once. | `AuthSessionService`, API key flow |
| Disclosure via enumeration | `login/begin` listing credential IDs | Empty `AllowedCredentials` (discoverable credentials) | Audit fix in ARCHITECTURE |
| **D**enial of service | Huge uploads, unbounded generators | `RequestSizeLimit` / `RejectOversizedBody`, bounds in services, per-IP and global rate limiters, per-user concurrency cap on CPU-heavy endpoints | ARCHITECTURE "Request bounds" |
| Destruction of an account by a stolen session or key | Deleting an account with a hijacked session token, or an integration key | Session-only endpoints (no API key slot), a fresh proof right before the deletion (passkey assertion for a single-use challenge bound to the session user, an own recovery code, or a session that signed in within two minutes), policy checked before the proof is spent, strict rate-limit partition for the delete routes, wrong proof is 403 not 401 | `AuthController.11.AccountDeletion.cs`, `AccountDeletionEndpointTests`, ARCHITECTURE "Account deletion" |
| Lasting access from a stolen session | A hijacked session token approving its own passkey, minting recovery codes and spending one as proof, signing the real user out everywhere, or downloading / replacing the raw database | Step-up: those actions need a session confirmed moments ago (`POST api/auth/account/reauth`, five-minute mark per session), approval only from a session other than the registering one, codes never count as proof in the session that generated them, strict rate-limit partition for the confirmation | `RequireStepUpAttribute`, `SessionStepUpService`, `StepUpEndpointTests`, ARCHITECTURE "Step-up for account and backup actions" |
| **E**levation of privilege | Narrow add-on key used for full API | `ApiKeyScopes` map, `ApiKeyScopeAuthorizationHandler` (403) with unconditional enforcement. Dynamic clients get `PubliclyGrantable` scopes only, with PKCE. | ARCHITECTURE "Per-slot endpoint scoping" |
| Elevation via open redirect in consent | Key theft through `redirect_uri` | Per-audience allowlist (`ConsentRedirectPolicy`) | ARCHITECTURE "Consent redirect allow-list" |
| SSRF via push/webhook URLs | Worker as a proxy into the cluster | `OutboundUrlPolicy`, `UserSuppliedUrlHttp` (connect-time vetting), studylife-webhooks `egress.py`, egress NetworkPolicies | ARCHITECTURE "Request bounds and outbound-URL policy" |

## 6. Secure design principles

How the classic Saltzer & Schroeder principles show up in the code:

- **Economy of mechanism.** There is one authentication handler with one credential resolution
  order, and one scope map (`Auth/ApiKeyScopes.cs`). Crypto comes from the platform
  (`System.Security.Cryptography`, Fido2NetLib), with no self-made primitives.
- **Fail-safe defaults.** `ApiAccess` is the fallback policy, so a new endpoint is authenticated
  unless it opts out. Registration defaults to `invite`. Telemetry is off by default. Demo mode
  needs an explicit second confirmation variable. TLS peers are rejected unless the certificate
  validates, and there is no switch to skip validation.
- **Complete mediation.** Every `/api` request goes through ASP.NET Core authentication and
  authorization, and per-user filtering happens in the data layer (query filters), not in each
  controller.
- **Open design.** The whole system is public (AGPL), including the threat model, and security
  does not depend on secrecy of the code.
- **Separation of privilege.** Owner-only actions need a real session and owner status, and an
  API key is never enough. A new device needs approval from an existing one.
- **Least privilege.** Each integration's key is scoped to the endpoints it really calls. Pods
  run as non-root with a read-only root filesystem, all capabilities dropped and seccomp
  `RuntimeDefault`, and the ServiceAccount token is mounted only where the Kubernetes API is
  needed (worker, read-only `scale` RBAC). NetworkPolicies are default-deny.
- **Least common mechanism.** Each secret space is separate (session tokens, API keys per slot,
  calendar tokens, share tokens), so one kind of token can never be used as another.
- **Psychological acceptability.** Passkeys first; a username and password only as an additional, operator-controlled option for devices without passkeys (and App Store review accounts). Pairing with Home Assistant is
  a single copy-and-paste. Consent pages show the redirect target's host.

## 7. Common implementation weaknesses (OWASP Top 10 2021)

| Category | Countermeasure |
|---|---|
| A01 Broken access control | Fallback policy, query filters, scope map, owner checks, two-user regression tests |
| A02 Cryptographic failures | Only published algorithms (AES-256-GCM, PBKDF2-SHA256 with 210 000 iterations, HMAC-SHA256, SHA-256, WebAuthn via Fido2NetLib). CSPRNG for every secret. TLS everywhere outside the cluster, and validated TLS to Redis, PostgreSQL, the K8s API and the three add-ons (8.3). What still runs without TLS inside the cluster is listed in 8.3. |
| A03 Injection | EF Core with parameterised queries only. Razor/Blazor output encoding. Strict CSP. No shell execution with user input. |
| A04 Insecure design | This document. Bounds on generators (exam planner, history ranges). Single-use assertions. |
| A05 Security misconfiguration | Security headers set by the app (CSP, HSTS, XFO, Permissions-Policy, nosniff). Hardened pod security contexts. `kubeconform` and `kustomize` checks in CI. |
| A06 Vulnerable components | Dependabot and Renovate, NuGet severity gate, dependency review on every PR, Trivy gate on the image, Socket |
| A07 Identification and authentication failures | Passkeys, optional NIST-style passwords with lockout and rate limits, sliding sessions capped at 180 days, revocation on device removal, password change and recovery, throttled recovery login |
| A08 Software and data integrity failures | Locked NuGet restore, SHA-pinned actions, signed releases with provenance, signed commits required on `main` |
| A09 Logging and monitoring failures | Structured logs, Prometheus metrics, OTLP traces, Grafana alerting (production) |
| A10 SSRF | `OutboundUrlPolicy` plus connect-time vetting (`UserSuppliedUrlHttp`, studylife-webhooks `egress.py`) for push and webhooks, and fixed in-cluster URLs for add-ons (config, not user input) |

Static analysis (CodeQL on every push and PR, .NET analyzers with warnings as errors) checks
for these classes of bugs continuously.

## 8. Specific arguments

### 8.1 Input validation

Every input from a potentially untrusted source is checked before use, and invalid input is
rejected rather than repaired:

1. **Transport and size.** Kestrel's default limits apply, plus `[RequestSizeLimit]` /
   `[RequestFormLimits]` / `[RejectOversizedBody]` on every upload endpoint (backup import,
   dictation, ICS import, telemetry). The 413 response comes before model binding.
2. **Shape and type.** All controllers are `[ApiController]`. The JSON binds to typed DTOs in
   `StudyLife.Shared/Dtos.cs`, and anything that does not parse into the declared types is a
   400. DTO fields carry DataAnnotations (`[MaxLength]`, `[Range]`, `[Required]`, about 100
   attributes), and an invalid model state is answered with 400 automatically.
3. **Semantics.** Controllers and services check what annotations cannot express: time ranges
   (`ExamPlanService`, history `days` 1–3650), exam-plan session length 5–480 minutes and total hours up to 1000, and the
   explicit checks in the controllers and in the services behind them, which answer with a 400
   through `ServiceResult`. These are allowlist checks: a value must be inside a known
   range or set. Anything else is rejected.
4. **URLs and redirects.** These are allowlisted by dedicated policies: `OutboundUrlPolicy`
   (push/webhook targets) and `ConsentRedirectPolicy` (per-audience redirect URIs, plus exact
   matches for registered clients).
5. **Credentials.** Credentials are compared by hash lookup or `CryptographicOperations.FixedTimeEquals`, never parsed
   beyond format checks.
6. **Files.** Restores are validated before they replace anything (`DatabaseRestoreService.Validate`
   on a working copy), and the ICS parser has a linear-time unfolding step with size limits.

The house rule for new code: a new endpoint or DTO field gets bounds in the DTO or an explicit
check in its controller or service, and a test for the rejection.

### 8.2 Cryptography and agility

The algorithms are listed under A02 above. Algorithm agility is limited but real: the backup
format has a version magic (`SLBKENC1`), so a new KDF or cipher means a new version tag that
old readers refuse. DataProtection (ASP.NET Core) carries its own algorithm descriptors. TLS
versions and cipher suites come from the OS and OpenSSL defaults, which means TLS 1.2 or later
with no downgrade configured anywhere. Credentials (keys, secrets, certificates) are never
compiled in: they come from configuration and files and can be rotated without a rebuild.

Where each algorithm is fixed and what replacing it would take:

| Use | Algorithm | How it can be replaced |
|---|---|---|
| Passkey sign-in (WebAuthn) | Negotiated per credential (COSE algorithm list of Fido2NetLib, e.g. ES256, RS256, EdDSA) | Already agile: the authenticator picks from the server's list, and the stored credential records its algorithm. |
| Password sign-in (optional) | ASP.NET Core Identity `PasswordHasher` format v3: PBKDF2-HMAC-SHA512, 210 000 iterations, 128-bit salt, constant-time comparison | Already agile: the iteration count and PRF are stored in every hash, and a sign-in with an outdated hash stores a fresh one (`SuccessRehashNeeded`). A different KDF is a new format marker the hasher dispatches on. |
| TLS (Kestrel, Redis, PostgreSQL, Kubernetes API, add-ons) | Negotiated by the OS TLS stack, TLS 1.2+ | Already agile: protocol versions and cipher suites follow the OS/OpenSSL configuration. |
| DataProtection (antiforgery, auth cookies, key ring at rest) | ASP.NET Core defaults (AES-256-CBC + HMAC-SHA256), key ring encrypted with an X.509 certificate | Already agile: every payload carries its key id, and the key descriptor records the algorithms, so a changed configuration applies to new keys while old payloads stay readable. |
| Encrypted backups | PBKDF2-SHA256 (210 000 iterations) + AES-256-GCM | Versioned format: the magic `SLBKENC1` names the version. A new KDF or cipher gets `SLBKENC2` and the reader dispatches on the magic. Old readers refuse unknown versions instead of misreading them. |
| AI proxy tokens | HMAC-SHA256 | Keys are agile: `kid:secret` lists, the first entry signs, and all entries verify, so keys roll without downtime. The algorithm is implied by the token format (the legacy 3-part and the current 4-part format are already told apart by their segment count), so a new MAC means a new format, accepted by studylife-ai next to the old one for the token lifetime (5 minutes). |
| Session tokens, API keys, recovery codes | Random 32 bytes, stored as SHA-256 | A different hash means new tokens. Sessions expire on their own, and API keys and recovery codes would have to be re-issued. That is acceptable because SHA-256 over 256-bit random values has no realistic attack. |
| Release signatures | Sigstore (ECDSA P-256, Fulcio/Rekor); older tags are SSH-signed (Ed25519), newer ones are created unsigned by the lktec-bot App | Defined by the tools: cosign and git follow their upstream defaults. |

### 8.3 In-cluster calls to the add-ons

Every call to the three add-ons carries a shared secret or a short-lived HMAC-signed token:
web → studylife-ai (public proxy paths and `/internal`), worker → studylife-ai (`/internal`
enrich-capture), web → studylife-webhooks and web → studylife-developers.

**Assessment.** Over plain HTTP, an attacker who can sniff pod-to-pod traffic (a compromised
node, or a compromised pod on a CNI without encryption) could read those secrets and replay them
within their lifetime. NetworkPolicies limit who can *connect*, but they do not provide
confidentiality. All of these hops therefore use TLS with certificate validation.

**StudyAtrium side.** The three proxy clients get their `HttpClient` from `AddonTlsConfiguration`
(`src/StudyLife.Server/Services/AddonTlsConfiguration.cs`), controlled by two settings:

| Setting (env) | Default (code) | Kubernetes (`k8s/04-web.yaml`, `k8s/05-worker.yaml`) | Effect |
|---|---|---|---|
| `AddonTls:CaCertificatePath` (`AddonTls__CaCertificatePath`) | unset | `/etc/studylife-dataprotection-tls/ca.crt` | PEM file with the CA that issues the add-on certificates (the `ca.crt` of `studylife-internal-ca-issuer`). `https://` add-on URLs are validated against this CA only, host name included, through the same `PrivateCaCertificateValidator` as Redis and the Kubernetes API. A missing or empty file stops the start. Without it, `https://` URLs are validated against the system trust store. |
| `AddonTls:RequireHttps` (`AddonTls__RequireHttps`) | `false` | `true` | Every configured add-on URL (`StudyLifeAi:BaseUrl`, `StudyLifeAi:InternalBaseUrl`, `StudyLifeWebhooks:BaseUrl`, `StudyLifeDevelopers:BaseUrl`, `AddonPurge:<Addon>:BaseUrl`) must be `https://`, otherwise the start fails, so a stale `http://` URL can never send the secrets in plain text. The only exemption is per purge add-on and explicit in the deployment: `AddonPurge:<Addon>:AllowPlainHttp` (see below). |

The add-on URLs are set next to these two settings in the Flux-reconciled Deployments, using the
TLS ports (`https://studylife-ai.studylife-ai.svc.cluster.local:8443` and `:8444`,
`https://studylife-webhooks.studylife-webhooks.svc.cluster.local:8443`,
`https://studylife-developers.studylife-developers.svc.cluster.local:8443`). Plain HTTP is only
possible when an operator explicitly configures `http://` URLs and leaves `RequireHttps` off
(the code default, for setups without the add-ons' certificates). There is no setting that turns
certificate validation off. Regression tests with real TLS handshakes are in
`PrivateCaCertificateValidatorTests` (trusted CA, wrong host name, other CA, no CA, startup
validation).

**Add-on side.** Each add-on serves HTTPS with a cert-manager `Certificate` from
`studylife-internal-ca-issuer` (cert-manager defaults: 90 days, renewed 30 days before expiry)
whose SANs are the Service names above. TLS 1.2 is the minimum. A half-configured certificate
pair, an unloadable certificate or a TLS port that cannot be bound stops the add-on's start
instead of falling back to plain HTTP, and renewed certificate files are loaded without a
restart.

| Add-on | TLS listener | Certificate | Tests |
|---|---|---|---|
| [studylife-ai](https://github.com/lukislp/studylife-ai) | `src/studylife_ai/tls.py`: second and third `uvicorn.Server` in the same process, public routes on `8443`, `/internal` on `8444` (`TLS_CERT_FILE`/`TLS_KEY_FILE`) | `k8s/07-tls-certificate.yaml` | `tests/test_tls.py` |
| [studylife-webhooks](https://github.com/lukislp/studylife-webhooks) | `src/studylife_webhooks/tls.py`: second `uvicorn.Server`, `8443` (`STUDYLIFE_WEBHOOKS_TLS_CERT_FILE`/`_KEY_FILE`) | `k8s/05-tls-certificate.yaml` | `tests/test_tls.py` |
| [studylife-developers](https://github.com/lukislp/studylife-developers) | `Services/ServerTls.cs`: Kestrel HTTPS endpoint on `8443`, TLS 1.2/1.3 (`ServerTls__CertPath`/`KeyPath`) | `k8s/07-tls-certificate.yaml` | `ServerTlsTests` |

**What stays plain HTTP inside the cluster, and why.**

- The add-ons' previous plain ports (`8000`/`8001`, `8000`, `8080`) keep running for the kubelet
  probes, Prometheus scraping and, for studylife-developers, the gateway → pod hop of its public
  HTTPRoute. StudyAtrium no longer uses them (`RequireHttps`). The NetworkPolicies still admit
  StudyAtrium on them for the switch-over and can drop those ports afterwards.
- The account-deletion purge call to studylife-mcp, studylife-alexa and studylife-telegram
  (`AddonPurge:<Addon>:BaseUrl`) goes over HTTPS on port `8443` like the other add-on hops: each
  add-on serves a cert-manager certificate from the internal CA, StudyAtrium validates it
  (CA + host name) and `RequireHttps` refuses `http://`. The deployments no longer set
  `AddonPurge__<Addon>__AllowPlainHttp`. That per-add-on exemption still exists for a self-hosted
  add-on that cannot serve TLS (default off, a warning at every start); it never turns the
  certificate validation off. The call carries a purge-only shared secret (it can delete that
  add-on's data of a user, nothing else) and SHA-256 hashes of already deleted keys.
  NetworkPolicies on both sides admit only the web and worker pods. Rollout order for the move
  from `http://...:8000`: add-ons first (Certificate, listener, add-on NetworkPolicies applied by
  hand), then StudyAtrium's NetworkPolicy (`k8s/12-network-policies.yaml`, by hand), then the
  `k8s/04-web.yaml` / `k8s/05-worker.yaml` merge that switches the URLs. Purges that fail in
  between stay in the outbox and are retried.
- The web and worker pods' own plain port `8080` and metrics port, for probes and Prometheus,
  next to the TLS backend port `8443` that the gateway uses (TB2).
- The OTLP export from web and worker to the in-cluster OpenTelemetry collector
  (`Telemetry__OtlpEndpoint`, port 4317). It carries traces and metrics, no credentials.
- The Redis cluster bus (see 9).

None of these carries the add-on secrets or user credentials from StudyAtrium.

**Rollout order.** The add-on repositories ship first: their Flux-managed manifests add the
Certificate, the TLS port and the TLS settings, and the release image starts the HTTPS listener
next to the plain port, so nothing changes for StudyAtrium yet. Then the updated NetworkPolicies
(applied by hand, additive: each add-on's policy file and `k8s/12-network-policies.yaml` here).
Only then the StudyAtrium change that switches the URLs to `https://` and turns on `RequireHttps`.
A cluster-wide alternative remains a CNI with transparent encryption (WireGuard) or a service
mesh with mTLS.

### 8.4 Supply chain

`main` only changes through pull requests that pass the required checks: build, four test
projects, lint, i18n, security gate, OpenAPI contract, EF migrations, k8s and compose checks, and
CodeQL. Commits must be signed. Dependencies are pinned (NuGet lock files, action SHAs, image
digests) and updated by bots through the same gate. Releases are produced only by CI and signed
keyless. Verification steps are in [SECURITY.md](../SECURITY.md#verifying-releases).

### 8.5 Dynamic analysis (OWASP ZAP)

[`.github/workflows/dast.yml`](../.github/workflows/dast.yml) runs a ZAP baseline scan and an
OpenAPI-driven active API scan every week, on demand and on changes to the workflow. It has two
legs that run the same scans:

- **release** scans the released container image, which is what users deploy.
- **assertions** scans an image built from the same commit with the same Dockerfile, but from a
  `Debug` publish. In that build the server's run-time assertions (`Debug.Assert`) are compiled
  in. They check invariants in the core server code: the authentication ticket names the same
  user that the EF query filters scope every query to; a session write only touches rows of the
  current user, with a non-empty window of at most 24 hours; a validated login session is not
  expired and matches the presented token hash; tokens and hashes have their expected length;
  the encrypted-backup header layout is consistent; the SSRF guard only accepts credential-free
  `https` push endpoints; rate-limit counters and `Retry-After` stay inside one window; the
  timer's client sequence only grows; service results carry the value or message their HTTP
  mapping relies on. [`AssertionTraceListener`](../src/StudyLife.Server/Diagnostics/AssertionTraceListener.cs)
  reports each failed assertion on stderr as a `STUDYLIFE-ASSERTION-FAILED` line and keeps the
  process running, so one scan finds every violation. The leg fails if the container log has
  such a line, if the container stopped during the scan, or if the startup line that proves an
  assertion-enabled build is missing.

`Release` builds compile the assertions away, so production behaviour and performance do not
change. The server test suite passes with assertions enabled as well (`dotnet test -c Debug`,
the default for local runs).

ZAP findings themselves do not fail the workflow; they are triaged here. The first scan
(2026-11-03, v3.23.44, ZAP 2.16.1) found no High alerts. Triage of the Medium and Low alerts:

| Alert (risk) | Outcome |
|---|---|
| CSP: `style-src unsafe-inline` (Medium) | **Narrowed.** `style-src` and `style-src-elem` are now `'self'` only, so `<style>` elements and inline stylesheets are blocked. Only inline style *attributes* remain allowed, through `style-src-attr 'unsafe-inline'`, because the Razor components bind runtime values into them (about 250 places: progress widths, course colours, chart bars) and Blazor applies attributes with `setAttribute()`, which CSP treats like markup. Nonces and hashes cannot cover attribute values that change at runtime. The static shell (`index.html`) no longer has any style attributes. See residual risks (9). |
| Insufficient Site Isolation Against Spectre (Low, both scans) | **Fixed.** Every response carries `Cross-Origin-Resource-Policy: same-origin`, `Cross-Origin-Opener-Policy: same-origin` and `Cross-Origin-Embedder-Policy: require-corp`. |
| Unexpected Content-Type (Low, API scan) | **Fixed for the machine-only namespaces:** unknown `/.well-known/*` and `/healthz*` paths now return 404 instead of the SPA shell (unknown `/api/*` paths already did). **Accepted for the rest:** `/` and other unknown paths return `index.html` as `text/html` on purpose, because they are client-side routes of the single-page app. ZAP's API scan expects JSON or XML from every URL under the API's base, which does not fit an app that serves its UI and API from one origin. |
| ZAP is Out of Date (Low, both scans) | **Fixed.** The scanner image was 2.16.1; the workflow now uses ZAP 2.17.0. This alert is about the scanner, not the application. |
| Informational alerts | Reviewed, no action: the "suspicious comments" are keyword matches ("select", "later", "from") in the Blazor runtime and in our own boot-script comments, with nothing sensitive in them; "Modern Web Application" is expected for a SPA; the cacheability notes match the intended `Cache-Control` headers (`no-cache` revalidation for the shell and static files, `no-store` for the API). |

## 9. Residual risks (accepted)

| Risk | Why accepted | Mitigation |
|---|---|---|
| Plain-HTTP ports kept in the cluster: add-on probe/metrics ports, the developer portal's gateway → pod hop, OTLP to the collector (8.3) | Probes, Prometheus and the gateway have no client certificate setup for these targets yet; none of these hops carries StudyAtrium's add-on secrets or user credentials | StudyAtrium → add-on calls are HTTPS-only (`AddonTls:RequireHttps`, CA + host-name validation). NetworkPolicies restrict each port to its caller. Follow-ups in [ROADMAP.md](../ROADMAP.md). |
| Account-deletion purge to a self-hosted add-on without TLS over plain HTTP (8.3) | An operator who does not give the add-on a certificate keeps `http://` (explicit `AddonPurge:<Addon>:AllowPlainHttp` under `RequireHttps`, otherwise a startup warning); someone sniffing that network could replay the purge-only secret and delete a user's add-on data (not read it) | Off in the supplied Kubernetes setup (HTTPS + CA validation). Where used: private network, NetworkPolicies/firewall, only key hashes travel. |
| Redis cluster bus (gossip) in plaintext | `tls-cluster yes` broke the pod-IP-based cluster during a rolling update ([SCALING.md](SCALING.md)) | Bus port reachable only between Redis pods (NetworkPolicy). No user payload on the bus beyond replication. |
| Redis password visible in the Redis process command line | Redis reads it as CLI flags from a Secret | Visible only to someone who can exec into the Redis pod, which is already past the boundary |
| `X-Forwarded-For` trust on a flat pod network | No CIDR can single out the gateway | Default trust is loopback + container gateway only (2026-11-16 M8), Kubernetes lists its pod CIDR explicitly; IP-independent global buckets for recovery login, account deletion, registration (setup code) and device-link codes; configurable `KnownNetworks` |
| Inline style attributes allowed (`style-src-attr 'unsafe-inline'`, 8.5) | Blazor binds dynamic values into `style=""` attributes; moving about 250 of them to classes or CSSOM interop is a large UI refactor | Scripts stay strict (`script-src 'self' 'wasm-unsafe-eval'`, no inline script). `<style>` elements are blocked, so injected markup cannot add selector-based CSS that reads attribute values. A style attribute can only restyle its own element, and `url()` loads are limited by `img-src`/`font-src` `'self'`. Razor output encoding prevents markup injection in the first place. |
| Usernames can be probed through the registration form (409 `username-taken`) | A user-chosen unique login name cannot be registered without saying that it is taken | Registration is gated (setup code, `Registration:Mode` default `invite`) and rate-limited; sign-in itself never tells unknown names from wrong passwords |
| A stranger who knows a username can delay that account's password sign-in by up to 15 minutes at a time (lockout) | Per-account lockout is what stops distributed guessing | Passkeys and recovery codes are not affected by the lockout; the per-IP limit slows the stranger down as well |
| Plaintext AI key in the AI-key outbox (`AiKeyOutbox.AiApiKeyPlaintext`) until studylife-ai confirms it (audit 2026-11-16 L5) | studylife-ai needs the key itself to call StudyAtrium on the user's behalf, and it is registered only at the moment it is generated; if studylife-ai is unreachable then, the outbox must keep the plaintext to retry delivery | The row is deleted on confirmed delivery (normally within the same request); `BackgroundTaskService.RunAiKeyOutboxAsync` retries with backoff; account deletion drops pending `register` rows; StudyAtrium itself keeps only the key's hash. Calendar and share tokens, by contrast, are stored only as hashes since L5. |
| Passkey relying party taken from the request's Host header when `Fido2:ServerDomain` is unset (audit 2026-11-16 L10) | Requiring the setting now would stop existing installations from starting after an update | Outside Development the server logs one warning at startup naming `Fido2__ServerDomain` and `Fido2__Origins__0`. The documented deployments (k8s ConfigMap, gateway) pin it. A future major version will refuse to start without it. User verification stays `Preferred` by decision. |
| Single maintainer (bus factor 1) | No second person available | [GOVERNANCE.md](../GOVERNANCE.md) continuity section, fully public build |

## 10. Review record

| Date | Scope | By | Outcome |
|---|---|---|---|
| 2026-08 / 2026-09 | Multi-user overhaul (phases 1–3), audit rounds A1–A6, S1–S12, O1–O6 | Maintainer (internal) | Findings and fixes documented in [ARCHITECTURE.md](ARCHITECTURE.md#security), each with regression tests |
| 2026-11-03 | This assurance case: requirements, trust boundaries, TLS validation of internal peers | Maintainer (internal) | TLS validation for Redis and the K8s API fixed. In-cluster plain-HTTP hops assessed and planned (8.3). Residual risks listed (9). |
| 2026-11-04 | TLS for the add-on hops | Maintainer (internal) | studylife-ai, studylife-webhooks and studylife-developers serve HTTPS from the internal CA; StudyAtrium calls them over `https://` with CA and host-name validation and `RequireHttps` (8.3). Remaining plain-HTTP ports listed (9). |
| 2026-11-20 | TLS for the account-deletion purge hop | Maintainer (internal) | studylife-mcp, studylife-alexa and studylife-telegram serve HTTPS from the internal CA; the purge call validates it (CA + host name) and the Kubernetes deployments drop `AllowPlainHttp` (8.3). |

No external security review has taken place so far. The next internal review is due when a
trust boundary changes, and at the latest after twelve months.
