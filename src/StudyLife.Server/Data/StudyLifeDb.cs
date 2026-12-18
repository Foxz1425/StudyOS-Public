// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Data;

public class StudyLifeDb : DbContext
{
    // Multi-tenant foundation (phase 1): every user-related table carries an AuthUserId,
    // and the global query filters below make EVERY existing LINQ query automatically
    // user-specific - deliberately centralized here instead of per controller, so that
    // code that may not be touched (PlannerController) stays correctly filtered too.
    // EF re-parameterizes the field access _currentUser.AuthUserId on every query execution,
    // so the filter always reads the user of the current request/background scope.
    private readonly ICurrentUserAccessor _currentUser;

    // Non-generic DbContextOptions constructor instead of DbContextOptions<StudyLifeDb>: the
    // two provider subclasses below (StudyLifeDbSqlite/StudyLifeDbPostgres, see the
    // scalability branch) each need DbContextOptions<THEIR OWN class>, so EF
    // Core can maintain a separate migration history per provider - both simply pass their own
    // options through to this constructor (implicit conversion to the base class).
    public StudyLifeDb(DbContextOptions options, ICurrentUserAccessor currentUser)
        : base(options)
        => _currentUser = currentUser;

    public DbSet<AuthUserEntity> AuthUsers => Set<AuthUserEntity>();
    public DbSet<PasskeyCredentialEntity> PasskeyCredentials => Set<PasskeyCredentialEntity>();
    public DbSet<AuthSessionEntity> AuthSessions => Set<AuthSessionEntity>();
    public DbSet<RecoveryCodeEntity> RecoveryCodes => Set<RecoveryCodeEntity>();
    public DbSet<PasswordCredentialEntity> PasswordCredentials => Set<PasswordCredentialEntity>();
    public DbSet<AuthInviteEntity> AuthInvites => Set<AuthInviteEntity>();
    public DbSet<SystemSecretsEntity> SystemSecrets => Set<SystemSecretsEntity>();
    public DbSet<InstanceInfoEntity> InstanceInfo => Set<InstanceInfoEntity>();
    public DbSet<StudySessionEntity> Sessions => Set<StudySessionEntity>();
    public DbSet<UserSettingsEntity> Settings => Set<UserSettingsEntity>();
    public DbSet<PushSubscriptionEntity> PushSubscriptions => Set<PushSubscriptionEntity>();
    public DbSet<LiveActivityTokenEntity> LiveActivityTokens => Set<LiveActivityTokenEntity>();
    public DbSet<RelayRegistrationEntity> RelayRegistrations => Set<RelayRegistrationEntity>();
    public DbSet<SentReminderEntity> SentReminders => Set<SentReminderEntity>();
    public DbSet<TelemetryConsentLogEntity> TelemetryConsentLog => Set<TelemetryConsentLogEntity>();
    public DbSet<AiKeyOutboxEntity> AiKeyOutbox => Set<AiKeyOutboxEntity>();
    public DbSet<WebhookApiKeyEntity> WebhookApiKeys => Set<WebhookApiKeyEntity>();
    public DbSet<OAuthClientEntity> OAuthClients => Set<OAuthClientEntity>();
    public DbSet<ClientApiKeyEntity> ClientApiKeys => Set<ClientApiKeyEntity>();
    public DbSet<NoteEntity> Notes => Set<NoteEntity>();
    public DbSet<CourseGoalEntity> CourseGoals => Set<CourseGoalEntity>();
    public DbSet<TimerStateEntity> TimerState => Set<TimerStateEntity>();
    public DbSet<StudyProgramEntity> StudyPrograms => Set<StudyProgramEntity>();
    public DbSet<CourseGroupEntity> CourseGroups => Set<CourseGroupEntity>();
    public DbSet<CustomCourseEntity> CustomCourses => Set<CustomCourseEntity>();
    public DbSet<SessionTemplateEntity> SessionTemplates => Set<SessionTemplateEntity>();
    public DbSet<CourseResourceEntity> CourseResources => Set<CourseResourceEntity>();
    public DbSet<PlanProfileEntity> PlanProfiles => Set<PlanProfileEntity>();
    public DbSet<PlanPhaseEntity> PlanPhases => Set<PlanPhaseEntity>();
    public DbSet<PlanWeekEntity> PlanWeeks => Set<PlanWeekEntity>();
    public DbSet<PlanGoalEntity> PlanGoals => Set<PlanGoalEntity>();
    public DbSet<PlanSubjectEntity> PlanSubjects => Set<PlanSubjectEntity>();
    public DbSet<PlanCurriculumItemEntity> PlanCurriculumItems => Set<PlanCurriculumItemEntity>();
    public DbSet<PlanTimetableEntity> PlanTimetables => Set<PlanTimetableEntity>();
    public DbSet<PlanTimetableSlotEntity> PlanTimetableSlots => Set<PlanTimetableSlotEntity>();
    public DbSet<PlanImportEntity> PlanImports => Set<PlanImportEntity>();
    public DbSet<MasteryRecordEntity> MasteryRecords => Set<MasteryRecordEntity>();
    public DbSet<ExamResultEntity> ExamResults => Set<ExamResultEntity>();
    public DbSet<LessonProgressEntity> LessonProgress => Set<LessonProgressEntity>();
    public DbSet<AiEndpointEntity> AiEndpoints => Set<AiEndpointEntity>();
    public DbSet<AiChangeSetEntity> AiChangeSets => Set<AiChangeSetEntity>();
    // V5.0 launch layer: the first-week tasks and their cloud (Baidu Netdisk) resource index.
    public DbSet<PlanResourceRootEntity> PlanResourceRoots => Set<PlanResourceRootEntity>();
    public DbSet<PlanResourceAssetEntity> PlanResourceAssets => Set<PlanResourceAssetEntity>();
    public DbSet<PlanLaunchTaskEntity> PlanLaunchTasks => Set<PlanLaunchTaskEntity>();
    public DbSet<PlanTaskAssetEntity> PlanTaskAssets => Set<PlanTaskAssetEntity>();
    public DbSet<PlanDayStateEntity> PlanDayStates => Set<PlanDayStateEntity>();
    // V5.3 AI teaching core: seven-role conversations, raw transcript, structured summaries.
    public DbSet<AiCoachSessionEntity> AiCoachSessions => Set<AiCoachSessionEntity>();
    public DbSet<AiCoachMessageEntity> AiCoachMessages => Set<AiCoachMessageEntity>();
    public DbSet<AiTeachingSummaryEntity> AiTeachingSummaries => Set<AiTeachingSummaryEntity>();
    // V5.3.4: durable mode/last-check state for the automatic rolling schedule.
    public DbSet<PlanAutoScheduleStateEntity> PlanAutoScheduleStates => Set<PlanAutoScheduleStateEntity>();
    // D6 durable persistence for D5 feedback records and submission receipts.
    public DbSet<CoreOnlyFeedbackRecordEntity> CoreOnlyFeedbackRecords => Set<CoreOnlyFeedbackRecordEntity>();
    public DbSet<CoreOnlyFeedbackSubmissionEntity> CoreOnlyFeedbackSubmissions => Set<CoreOnlyFeedbackSubmissionEntity>();
    // D7 minimal-scope background reminder refresh authorizations (hashed device tokens).
    public DbSet<ReminderDeviceAuthorizationEntity> ReminderDeviceAuthorizations => Set<ReminderDeviceAuthorizationEntity>();

    // SQLite stores DateTime as plain ISO-8601 text and ignores DateTimeKind entirely -
    // Npgsql, on the other hand, is strict (throws on write/read if Kind doesn't match the
    // column). Every DateTime property in this app is meant as "floating"/without timezone
    // reference anyway (see ARCHITECTURE.md on timezone handling) - this global converter
    // normalizes Kind to Unspecified on EVERY DateTime, uniformly across providers,
    // without having to touch the existing (known, accepted) Now/UtcNow mix in the caller
    // code.
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<DateTime>().HaveConversion<UnspecifiedKindConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<NullableUnspecifiedKindConverter>();
    }

    private sealed class UnspecifiedKindConverter : ValueConverter<DateTime, DateTime>
    {
        public UnspecifiedKindConverter() : base(
            v => DateTime.SpecifyKind(v, DateTimeKind.Unspecified),
            v => DateTime.SpecifyKind(v, DateTimeKind.Unspecified))
        {
        }
    }

    private sealed class NullableUnspecifiedKindConverter : ValueConverter<DateTime?, DateTime?>
    {
        public NullableUnspecifiedKindConverter() : base(
            v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Unspecified) : v,
            v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Unspecified) : v)
        {
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Unique constraints that used to be global are now unique per user -
        // otherwise, in phase 2, a second user couldn't e.g. create a goal for the same
        // CourseId (or their "weeklyreport:<week>" SentReminder insert would collide).
        modelBuilder.Entity<CourseGoalEntity>().HasIndex(g => new { g.AuthUserId, g.CourseId }).IsUnique();
        // Hot-path indexes (2026-09 audit P1). Every read of these tables goes through the
        // AuthUserId global query filter below, and the session queries additionally range on
        // StartTime - without a leading AuthUserId column that is a sequential scan over ALL
        // tenants' rows on every dashboard load, every 30s poll and every worker tick. The
        // former single-column StartTime index is replaced by the composite (a leading
        // AuthUserId equality plus StartTime range/order is exactly what the planner wants).
        modelBuilder.Entity<StudySessionEntity>().HasIndex(s => new { s.AuthUserId, s.StartTime });
        modelBuilder.Entity<NoteEntity>().HasIndex(n => new { n.AuthUserId, n.UpdatedAt });
        modelBuilder.Entity<NoteEntity>().HasIndex(n => new { n.AuthUserId, n.CourseId });
        modelBuilder.Entity<StudyProgramEntity>().HasIndex(p => p.AuthUserId);
        modelBuilder.Entity<SessionTemplateEntity>().HasIndex(t => t.AuthUserId);
        modelBuilder.Entity<CustomCourseEntity>().HasIndex(c => c.AuthUserId);
        modelBuilder.Entity<SentReminderEntity>().HasIndex(r => new { r.AuthUserId, r.Key }).IsUnique();
        modelBuilder.Entity<TelemetryConsentLogEntity>().HasIndex(l => new { l.AuthUserId, l.AnsweredAt });
        // Security/multi-user fix: PushSubscriptionEntity.Endpoint was originally GLOBALLY unique
        // ("one push endpoint belongs to exactly one browser profile") - that only held as long as a
        // browser profile also had only one user. Once two people log in with their own accounts
        // in the same browser and both enable push, the push API returns the same
        // subscription/the same endpoint for both (it belongs to the origin, not
        // to the logged-in user) - the second INSERT attempt then violated the global
        // uniqueness (SQLite error 19). Now unique per user like CourseGoals/SentReminders:
        // both accounts get their own subscription row for the same
        // physical endpoint, each only gets ITS OWN reminders on a push event.
        modelBuilder.Entity<PushSubscriptionEntity>().HasIndex(s => new { s.AuthUserId, s.Endpoint }).IsUnique();
        modelBuilder.Entity<PushSubscriptionEntity>().HasIndex(s => s.AuthSessionId);
        // One Live Activity token per device (sign-in session) and user. A NULL session (a token
        // from before the per-device storage, or from a credential that is not a session) never
        // collides in the unique index - LiveActivityTokenService keeps that one row per user itself.
        modelBuilder.Entity<LiveActivityTokenEntity>().HasIndex(t => new { t.AuthUserId, t.AuthSessionId }).IsUnique();
        modelBuilder.Entity<LiveActivityTokenEntity>().HasIndex(t => t.AuthSessionId);
        // One push-relay registration per device (sign-in session) and user; the session index
        // serves the session-ending deletes. No index on the ticket, the content key or the
        // relay's device reference: they are credentials or a changing hint, never a key.
        modelBuilder.Entity<RelayRegistrationEntity>(e =>
        {
            e.HasIndex(r => new { r.AuthUserId, r.AuthSessionId }).IsUnique();
            e.HasIndex(r => r.AuthSessionId);
            e.Property(r => r.Ticket).HasMaxLength(RelayRegistrationLimits.MaxTicketLength);
            e.Property(r => r.ContentKey).HasMaxLength(RelayRegistrationLimits.ContentKeyBytes);
            e.Property(r => r.ContentKeyId).HasMaxLength(RelayRegistrationLimits.MaxContentKeyIdLength);
            e.Property(r => r.DeviceRef).HasMaxLength(RelayRegistrationLimits.DeviceRefLength);
            e.Property(r => r.DeviceName).HasMaxLength(RelayRegistrationLimits.MaxDeviceNameLength);
        });
        modelBuilder.Entity<CourseGroupEntity>().HasIndex(g => g.StudyProgramId);
        modelBuilder.Entity<CustomCourseEntity>().HasIndex(c => c.StudyProgramId);
        modelBuilder.Entity<CourseResourceEntity>().HasIndex(r => r.CourseId);

        // "One row per user" enforced at the DB level (bug fix): UserSettingsEntity was previously
        // singleton-per-user by convention only - multiple independent get-or-create call sites
        // (SettingsService.SaveAsync, BackupController.TouchLastBackupDownloadAt) could race on a
        // user's very first write and each insert their own row, after which FirstOrDefaultAsync
        // picked one of the duplicates nondeterministically forever. The migration adding these
        // indexes (AddPerUserUniqueRows/-Postgres) deduplicates any already-existing poisoned rows
        // first; EntityUpsertHelper.GetOrCreateAsync now relies on this index as the actual race
        // lock (same claim-first pattern as SentReminders).
        modelBuilder.Entity<UserSettingsEntity>().HasIndex(s => s.AuthUserId).IsUnique();
        // One focus timer per device (sign-in session) and user - same key as the Live Activity
        // tokens above. The unique index is the race lock for a device's first write
        // (DeviceTimers.GetOrCreateForCallerAsync). A NULL session never collides in it, so the
        // single session-less "unknown device" row per user has its own filtered unique index;
        // the filter is plain SQL both providers understand.
        modelBuilder.Entity<TimerStateEntity>().HasIndex(s => new { s.AuthUserId, s.AuthSessionId }).IsUnique();
        modelBuilder.Entity<TimerStateEntity>().HasIndex(s => s.AuthUserId, "IX_TimerState_AuthUserId_Sessionless")
            .IsUnique()
            .HasFilter("\"AuthSessionId\" IS NULL");
        modelBuilder.Entity<TimerStateEntity>().HasIndex(s => s.AuthSessionId);

        // Optimistic concurrency for the ONE table that the API and the worker both write while
        // the worker is holding its read across an outbound APNs call - see
        // TimerStateEntity.RowVersion for the full reasoning and for why this is a plain int
        // instead of a provider-specific rowversion. BumpConcurrencyTokens below supplies the
        // new value; EF puts the ORIGINAL one into every UPDATE's WHERE clause, so a write that
        // raced another one affects 0 rows and surfaces as DbUpdateConcurrencyException instead
        // of silently overwriting it.
        modelBuilder.Entity<TimerStateEntity>().Property(s => s.RowVersion).IsConcurrencyToken();

        // Passkey auth (phase 2): CredentialId identifies a passkey uniquely worldwide
        // (generated by the authenticator), TokenHash identifies a session - both are primary lookup
        // paths of the login/gate middleware and are therefore uniquely indexed.
        modelBuilder.Entity<PasskeyCredentialEntity>().HasIndex(c => c.CredentialId).IsUnique();
        // Password sign-in (docs/ARCHITECTURE.md "Password sign-in"): at most one password per
        // account, and the case-insensitive login name is unique across the instance - the unique
        // index is the final word on a concurrent "two people pick the same name" race, the service's
        // pre-check only produces the friendlier error.
        modelBuilder.Entity<PasswordCredentialEntity>().HasIndex(c => c.AuthUserId).IsUnique();
        modelBuilder.Entity<PasswordCredentialEntity>().HasIndex(c => c.NormalizedUsername).IsUnique();
        modelBuilder.Entity<AuthSessionEntity>().HasIndex(s => s.TokenHash).IsUnique();
        // Per-user API key (phase 3): the gate resolves the user via the hash of the submitted
        // X-Api-Key - same primary lookup path as AuthSessions.TokenHash, hence
        // also uniquely indexed (multiple NULLs are allowed in SQLite unique indexes).
        modelBuilder.Entity<AuthUserEntity>().HasIndex(u => u.ApiKeyHash).IsUnique();
        // Per-user API key for studylife-ai: separate slot from ApiKeyHash (see
        // AuthUserEntity.AiApiKeyHash), same uniqueness reasoning.
        modelBuilder.Entity<AuthUserEntity>().HasIndex(u => u.AiApiKeyHash).IsUnique();
        // Per-user API key for studylife-mcp: separate slot from ApiKeyHash/AiApiKeyHash (see
        // AuthUserEntity.McpApiKeyHash), same uniqueness reasoning.
        modelBuilder.Entity<AuthUserEntity>().HasIndex(u => u.McpApiKeyHash).IsUnique();
        // Per-user API key for the studylife-capture browser extension: separate slot from the
        // three above (see AuthUserEntity.CaptureApiKeyHash), same uniqueness reasoning.
        modelBuilder.Entity<AuthUserEntity>().HasIndex(u => u.CaptureApiKeyHash).IsUnique();
        // Per-user API key for the studylife-focusguard browser extension: separate slot from the
        // four above (see AuthUserEntity.FocusGuardApiKeyHash), same uniqueness reasoning.
        modelBuilder.Entity<AuthUserEntity>().HasIndex(u => u.FocusGuardApiKeyHash).IsUnique();
        // Per-user API key for the studylife-focustunes browser extension: separate slot from the
        // five above (see AuthUserEntity.FocusTunesApiKeyHash), same uniqueness reasoning.
        modelBuilder.Entity<AuthUserEntity>().HasIndex(u => u.FocusTunesApiKeyHash).IsUnique();
        // Per-user API key for the studylife-tray desktop app: separate slot from the six above
        // (see AuthUserEntity.TrayApiKeyHash), same uniqueness reasoning.
        modelBuilder.Entity<AuthUserEntity>().HasIndex(u => u.TrayApiKeyHash).IsUnique();
        // Per-user API key for the studylife-developers portal: separate slot from the seven
        // above (see AuthUserEntity.DeveloperApiKeyHash), same uniqueness reasoning.
        modelBuilder.Entity<AuthUserEntity>().HasIndex(u => u.DeveloperApiKeyHash).IsUnique();
        // AI key outbox (audit A7): drained table-wide by BackgroundTaskService across all
        // users in one query (see RunAiKeyOutboxAsync), not per-user - the index supports the
        // per-user CreatedAt ordering that drain does in memory.
        modelBuilder.Entity<AiKeyOutboxEntity>().HasIndex(o => o.AuthUserId);

        // Calendar feed (security fix): resolves the user analogous to the API key, instead of
        // (as before, global CalendarTokenProvider) giving every caller the same,
        // user-independent token - see AuthUserEntity.CalendarTokenHash. Looked up by hash only
        // (audit 2026-11-16 L5), like ApiKeyHash.
        modelBuilder.Entity<AuthUserEntity>().HasIndex(u => u.CalendarTokenHash).IsUnique();
        modelBuilder.Entity<UserSettingsEntity>().HasIndex(s => s.ProgressShareTokenHash);
        // Plaintext columns of the releases before L5, kept under their old names only so the
        // one-time startup upgrade (PlaintextLinkTokenUpgrade) can hash what they still hold;
        // always null afterwards. A later release drops them.
        modelBuilder.Entity<AuthUserEntity>().Property(u => u.LegacyCalendarToken).HasColumnName("CalendarToken");
        modelBuilder.Entity<UserSettingsEntity>().Property(s => s.LegacyProgressShareToken).HasColumnName("ProgressShareToken");

        // Global query filters: one line per user-related table. 0 (= no user
        // resolved) never matches, because real AuthUserIds start at 1 and the migration
        // AddMultiTenantAuthUserFoundation backfills all existing rows.
        modelBuilder.Entity<StudySessionEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<UserSettingsEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<PushSubscriptionEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<LiveActivityTokenEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<RelayRegistrationEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<SentReminderEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<TelemetryConsentLogEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<NoteEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<CourseGoalEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<TimerStateEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<StudyProgramEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<CourseGroupEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<CustomCourseEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<SessionTemplateEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<CourseResourceEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        // StudyOS long-term study plan (Gaokao 2027) and its AI change log: every table is
        // user-owned like the rows above.
        modelBuilder.Entity<PlanProfileEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<PlanPhaseEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<PlanWeekEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<PlanGoalEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<PlanSubjectEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<PlanCurriculumItemEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<PlanTimetableEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<PlanTimetableSlotEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<PlanImportEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<MasteryRecordEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<ExamResultEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<LessonProgressEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<AiEndpointEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<AiChangeSetEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        // V5.0 launch layer - user-owned like the plan tables above.
        modelBuilder.Entity<PlanResourceRootEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<PlanResourceAssetEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<PlanLaunchTaskEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<PlanTaskAssetEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<PlanDayStateEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        // V5.3 AI teaching core - user-owned conversations and summaries.
        modelBuilder.Entity<AiCoachSessionEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<AiCoachMessageEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<AiTeachingSummaryEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<PlanAutoScheduleStateEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<CoreOnlyFeedbackRecordEntity>(e =>
        {
            e.Property(r => r.LessonId).HasMaxLength(160);
            e.Property(r => r.PlanVersion).HasMaxLength(200);
            e.Property(r => r.SubjectId).HasMaxLength(120);
            e.Property(r => r.Teacher).HasMaxLength(120);
            e.Property(r => r.Topic).HasMaxLength(400);
            e.Property(r => r.SelfFeedback).HasMaxLength(32);
            e.Property(r => r.SelfNote).HasMaxLength(500);
            e.Property(r => r.Blocker).HasMaxLength(500);
            e.Property(r => r.LastSubmissionId).HasMaxLength(100);
            e.Property(r => r.LastSubmissionFingerprint).HasMaxLength(128);
            e.HasIndex(r => new { r.AuthUserId, r.LessonId }).IsUnique();
            e.Property(r => r.Revision).IsConcurrencyToken();
        });
        modelBuilder.Entity<CoreOnlyFeedbackSubmissionEntity>(e =>
        {
            e.Property(r => r.SubmissionId).HasMaxLength(100);
            e.Property(r => r.LessonId).HasMaxLength(160);
            e.Property(r => r.Fingerprint).HasMaxLength(128);
            e.HasIndex(r => new { r.AuthUserId, r.SubmissionId }).IsUnique();
        });
        modelBuilder.Entity<CoreOnlyFeedbackRecordEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<CoreOnlyFeedbackSubmissionEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);
        modelBuilder.Entity<ReminderDeviceAuthorizationEntity>(e =>
        {
            e.Property(x => x.DeviceKey).HasMaxLength(100);
            e.Property(x => x.TokenHash).HasMaxLength(128);
            e.Property(x => x.Scope).HasMaxLength(40);
            e.Property(x => x.Label).HasMaxLength(120);
            e.Property(x => x.Platform).HasMaxLength(32);
            e.Property(x => x.RevokedReason).HasMaxLength(80);
            e.HasIndex(x => new { x.AuthUserId, x.DeviceKey }).IsUnique();
            e.HasIndex(x => x.TokenHash).IsUnique();
        });
        modelBuilder.Entity<ReminderDeviceAuthorizationEntity>().HasQueryFilter(e => e.AuthUserId == _currentUser.AuthUserId);

        // One active plan per user (same shape as the per-user unique rows above): importing a
        // new version keeps the old profile row as history but only one may be active.
        modelBuilder.Entity<PlanProfileEntity>().HasIndex(p => new { p.AuthUserId, p.Status });
        modelBuilder.Entity<PlanProfileEntity>().HasIndex(p => new { p.AuthUserId, p.SeedHash });
        modelBuilder.Entity<PlanPhaseEntity>().HasIndex(p => new { p.AuthUserId, p.PlanProfileId, p.Order });
        modelBuilder.Entity<PlanWeekEntity>().HasIndex(w => new { w.AuthUserId, w.PlanProfileId, w.Order });
        modelBuilder.Entity<PlanGoalEntity>().HasIndex(g => new { g.AuthUserId, g.PlanWeekId, g.CourseId }).IsUnique();
        modelBuilder.Entity<PlanSubjectEntity>().HasIndex(s => new { s.AuthUserId, s.PlanProfileId, s.CourseId }).IsUnique();
        modelBuilder.Entity<PlanCurriculumItemEntity>().HasIndex(c => new { c.AuthUserId, c.PlanProfileId, c.ExternalId });
        modelBuilder.Entity<PlanTimetableEntity>().HasIndex(t => new { t.AuthUserId, t.PlanProfileId });
        modelBuilder.Entity<PlanTimetableSlotEntity>().HasIndex(s => new { s.AuthUserId, s.PlanTimetableId, s.Order });
        // Same duplicate-import protection as a unique request id: a second import of the exact
        // same seed version for the same user cannot create a second row (and therefore cannot
        // duplicate tasks), even if two requests race.
        modelBuilder.Entity<PlanImportEntity>().HasIndex(i => new { i.AuthUserId, i.SeedHash }).IsUnique();
        modelBuilder.Entity<MasteryRecordEntity>().HasIndex(m => new { m.AuthUserId, m.CourseId, m.Topic }).IsUnique();
        modelBuilder.Entity<ExamResultEntity>().HasIndex(e => new { e.AuthUserId, e.ExamDate });
        modelBuilder.Entity<LessonProgressEntity>().HasIndex(l => new { l.AuthUserId, l.CourseId, l.CurriculumItemId });
        modelBuilder.Entity<AiEndpointEntity>().HasIndex(e => e.AuthUserId).IsUnique();
        modelBuilder.Entity<AiChangeSetEntity>().HasIndex(c => new { c.AuthUserId, c.Status, c.CreatedAt });
        modelBuilder.Entity<PlanAutoScheduleStateEntity>().HasIndex(s => s.AuthUserId).IsUnique();
        // V5.0 launch layer: stable seed keys are the idempotency anchors, exactly like
        // PlanImport.SeedHash above - two concurrent imports cannot duplicate a task or asset.
        modelBuilder.Entity<PlanResourceRootEntity>().HasIndex(r => new { r.AuthUserId, r.Key }).IsUnique();
        modelBuilder.Entity<PlanResourceAssetEntity>().HasIndex(a => new { a.AuthUserId, a.Key }).IsUnique();
        modelBuilder.Entity<PlanLaunchTaskEntity>().HasIndex(t => new { t.AuthUserId, t.TaskKey }).IsUnique();
        modelBuilder.Entity<PlanLaunchTaskEntity>().HasIndex(t => new { t.AuthUserId, t.SessionId });
        modelBuilder.Entity<PlanTaskAssetEntity>().HasIndex(l => new { l.AuthUserId, l.TaskKey, l.AssetKey, l.Role }).IsUnique();
        modelBuilder.Entity<PlanDayStateEntity>().HasIndex(d => new { d.AuthUserId, d.Date }).IsUnique();
        // V5.3 AI teaching core: one transcript, one summary per session+task; the session list
        // reads by user+role+recency, and a client retry id cannot duplicate a message.
        modelBuilder.Entity<AiCoachSessionEntity>().HasIndex(s => new { s.AuthUserId, s.RoleId, s.LastMessageAt });
        modelBuilder.Entity<AiCoachSessionEntity>().HasIndex(s => new { s.AuthUserId, s.ArchivedAt });
        modelBuilder.Entity<AiCoachMessageEntity>().HasIndex(m => new { m.AuthUserId, m.AiCoachSessionId, m.Sequence }).IsUnique();
        modelBuilder.Entity<AiCoachMessageEntity>().HasIndex(m => new { m.AuthUserId, m.AiCoachSessionId, m.ClientMessageId }).IsUnique();
        modelBuilder.Entity<AiTeachingSummaryEntity>().HasIndex(s => new { s.AuthUserId, s.IdempotencyKey }).IsUnique();
        modelBuilder.Entity<AiTeachingSummaryEntity>().HasIndex(s => new { s.AuthUserId, s.SubjectId, s.CreatedAt });

        // PasskeyCredentialEntity, AuthSessionEntity, and RecoveryCodeEntity deliberately get
        // NO query filter: login/session validation necessarily run BEFORE a user
        // is resolved (the middleware searches the session table-wide via TokenHash,
        // login/begin collects the CredentialIds of ALL users, recovery/login searches the
        // code hash table-wide) - a filter would make exactly these paths return nothing.
        // User-specific accesses (device list, recovery/generate) filter explicitly in the
        // controller.
        modelBuilder.Entity<RecoveryCodeEntity>().HasIndex(e => e.CodeHash).IsUnique();
        // Registration invites (audit A10): TryConsumeInviteAsync's atomic
        // "UPDATE ... WHERE TokenHash = @hash AND UsedAt IS NULL" (see RegistrationGateService)
        // relies on this being unique - two concurrent register/complete calls racing on the same
        // token can then never both succeed. No query filter (same reasoning as
        // RecoveryCodeEntity/AuthSessionEntity above) - invite validation/consumption resolves
        // the row directly by TokenHash, before any AuthUserId is known.
        modelBuilder.Entity<AuthInviteEntity>().HasIndex(i => i.TokenHash).IsUnique();
        // SystemSecretsEntity likewise without a filter (and without AuthUserId) - it is not a
        // user-data table but instance-wide configuration (VAPID keys, setup code,
        // see SystemSecretsService), exactly one row for the entire installation.
        // InstanceInfoEntity is the same kind of table: instance-wide, no filter, string primary key.
        modelBuilder.Entity<InstanceInfoEntity>(e =>
        {
            e.HasKey(i => i.Key);
            e.Property(i => i.Key).HasMaxLength(64);
            e.Property(i => i.Value).HasMaxLength(256);
        });

        // WebhookApiKeyEntity: unlike every other API-key slot (one key per user, a column on
        // AuthUserEntity), Webhooks supports multiple NAMED keys per user - see
        // SettingsController's webhooks-api-keys trio. Same "no query filter" reasoning as
        // RecoveryCodeEntity/AuthInviteEntity above: StudyLifeAuthenticationHandler resolves a
        // presented key by KeyHash table-wide, before any AuthUserId is known - a filter would
        // make that lookup always return nothing. The list/create/delete actions filter
        // explicitly by AuthUserId in the controller instead. AuthUserId index (not unique, no
        // FK - same loose pattern as AiKeyOutboxEntity) supports that per-user listing.
        modelBuilder.Entity<WebhookApiKeyEntity>().HasIndex(k => k.KeyHash).IsUnique();
        modelBuilder.Entity<WebhookApiKeyEntity>().HasIndex(k => k.AuthUserId);

        // OAuthClientEntity: same no-query-filter reasoning - StudyLifeAuthenticationHandler and
        // the generic connect flow both resolve a client by ClientId before any AuthUserId is
        // known (a fresh, unauthenticated visitor's browser hitting /connect for the first time).
        // OwnerAuthUserId-scoped access (DeveloperController's own CRUD) filters explicitly, same
        // pattern as WebhookApiKeyEntity/AiKeyOutboxEntity.
        modelBuilder.Entity<OAuthClientEntity>().HasIndex(c => c.ClientId).IsUnique();
        modelBuilder.Entity<OAuthClientEntity>().HasIndex(c => c.OwnerAuthUserId);

        // ClientApiKeyEntity: same reasoning again - resolved by KeyHash table-wide during
        // authentication, before any AuthUserId is known.
        modelBuilder.Entity<ClientApiKeyEntity>().HasIndex(k => k.KeyHash).IsUnique();
        modelBuilder.Entity<ClientApiKeyEntity>().HasIndex(k => k.AuthUserId);

        // Postgres-specific: Npgsql maps DateTime by default to "timestamp with time
        // zone" (STRICTLY requires Kind=Utc) - but the UnspecifiedKindConverter above deliberately
        // normalizes to Kind=Unspecified (all DateTime properties of this app are "floating"
        // local time without a zone reference, see ARCHITECTURE.md), which crashes at runtime with
        // "Cannot write DateTime with Kind=Unspecified to PostgreSQL type 'timestamp with time
        // zone'" (encountered live in the docker-compose.scale.yml test setup on the first
        // registration). Fix: explicitly force every DateTime/DateTime? column in Postgres mode
        // to "timestamp without time zone", so the Npgsql type and converter semantics
        // match up. SQLite doesn't know this distinction (plain ISO-8601 text) -
        // hence only in the Postgres branch, to avoid touching the already-migrated SQLite
        // history.
        if (Database.IsNpgsql())
        {
            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                foreach (var property in entityType.GetProperties())
                {
                    if (property.ClrType == typeof(DateTime) || property.ClrType == typeof(DateTime?))
                        property.SetColumnType("timestamp without time zone");
                }
            }
        }
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StampAuthUserIdOnAddedEntries();
        BumpConcurrencyTokens();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        StampAuthUserIdOnAddedEntries();
        BumpConcurrencyTokens();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// Advances the optimistic-concurrency token of every row that is about to be UPDATEd.
    /// Centralized here for the same reason as StampAuthUserIdOnAddedEntries below: a token
    /// that a single write site forgets to bump is worse than no token at all (the WHERE clause
    /// would still match and the conflict would go undetected), and the write sites are spread
    /// across a controller and a background job. Only Modified entries are touched, so this can
    /// never turn a no-op SaveChanges into a real UPDATE; inserts start at 0 (the column
    /// default), which is also what the migration backfills onto existing rows.
    /// </summary>
    private void BumpConcurrencyTokens()
    {
        foreach (var entry in ChangeTracker.Entries<TimerStateEntity>())
        {
            if (entry.State != EntityState.Modified) continue;
            entry.Entity.RowVersion++;
        }
    }

    /// <summary>
    /// Automatically sets AuthUserId on every newly inserted row that doesn't yet carry a
    /// user. Centralized in the DbContext instead of at every individual .Add call site, because
    /// at least one insert site (PlannerController) may not be touched - without this safety net,
    /// rows created there would end up with AuthUserId 0 and would be invisible through the query
    /// filters.
    /// </summary>
    private void StampAuthUserIdOnAddedEntries()
    {
        int? userId = null;
        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.State != EntityState.Added) continue;
            var property = entry.Metadata.FindProperty(nameof(StudySessionEntity.AuthUserId));
            if (property == null || property.ClrType != typeof(int)) continue;
            if (entry.Property(property.Name).CurrentValue is int current && current != 0) continue;
            userId ??= _currentUser.AuthUserId;
            if (userId == 0) continue; // no user in context - leave the value untouched
            entry.Property(property.Name).CurrentValue = userId;
        }
    }
}

/// <summary>
/// Provider subclass ONLY for the Postgres path of the scalability variant (Database:Provider
/// configuration, see Program.cs) - a pure marker type without its own code. EF Core needs a
/// separate migration history per provider (SQLite and Postgres SQL are not interchangeable),
/// and migration assignment runs via the concrete DbContext type (every migration carries
/// `[DbContext(typeof(X))]`), not via a runtime property. For SQLite there is DELIBERATELY NO
/// own subclass: all 38 existing migrations are tagged to the base class
/// <see cref="StudyLifeDb"/> (created long before this branch) - a
/// "StudyLifeDbSqlite" subclass would have made these migrations invisible to EF Core (empty
/// migration history, not a single table would be created). The SQLite path therefore continues to
/// register <see cref="StudyLifeDb"/> itself directly (see Program.cs) - exactly as before this
/// branch. Controllers/services inject exclusively the base class
/// <see cref="StudyLifeDb"/> either way and don't notice which provider is active.
/// </summary>
public sealed class StudyLifeDbPostgres : StudyLifeDb
{
    public StudyLifeDbPostgres(DbContextOptions<StudyLifeDbPostgres> options, ICurrentUserAccessor currentUser)
        : base(options, currentUser)
    {
    }
}

/// <summary>
/// An account/user of the app (phase 1 of the multi-user rework). In phase 1 exactly
/// one row exists (created by the migration AddMultiTenantAuthUserFoundation, gets all
/// existing data assigned to it); actual registration of new users only comes with the
/// passkey login in phase 2. All user-related tables reference this Id via
/// their AuthUserId field - deliberately without an FK constraint, the same loose pattern as CourseId.
/// </summary>
public class AuthUserEntity
{
    public int Id { get; set; }
    public string DisplayName { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    /// <summary>
    /// SHA-256 hash (lowercase hex, same format as AuthSessionEntity.TokenHash) of the per-user
    /// API key for Home Assistant and similar non-interactive integrations (phase 3).
    /// Deliberately LONG-LIVED (explicit user decision): no automatic rotation, no
    /// expiration date - HA has no live session that could notice a rotation; a
    /// silently rotating key would quietly disable the integration after 30-40 days.
    /// The plaintext leaves the server exactly once (response of ha-api-key/generate).
    /// Null = no key generated, or revoked.
    /// </summary>
    public string? ApiKeyHash { get; set; }
    /// <summary>Timestamp of the (last) generation - only for the "key active since ..." display
    /// in the setup UI, has no expiration semantics whatsoever.</summary>
    public DateTime? ApiKeyCreatedAt { get; set; }
    /// <summary>
    /// SHA-256 hash of the per-user API key for the studylife-ai integration - same shape and
    /// same reasoning as <see cref="ApiKeyHash"/> (long-lived, no rotation), but a SEPARATE
    /// credential/slot: generating or revoking this one must not affect Home Assistant's key
    /// and vice versa (independent blast radius if one integration's key ever leaks).
    /// Null = no key generated, or revoked.
    /// </summary>
    public string? AiApiKeyHash { get; set; }
    /// <summary>Timestamp of the (last) generation of <see cref="AiApiKeyHash"/> - display-only, same as ApiKeyCreatedAt.</summary>
    public DateTime? AiApiKeyCreatedAt { get; set; }
    /// <summary>
    /// SHA-256 hash of the per-user API key for the studylife-mcp integration (an MCP server
    /// exposing StudyAtrium data to Claude Desktop and other MCP clients) - same shape and same
    /// reasoning as <see cref="ApiKeyHash"/> (long-lived, no rotation), but a SEPARATE
    /// credential/slot: generating or revoking this one must not affect Home Assistant's or
    /// studylife-ai's key and vice versa (independent blast radius if one integration's key
    /// ever leaks). Null = no key generated, or revoked.
    /// </summary>
    public string? McpApiKeyHash { get; set; }
    /// <summary>Timestamp of the (last) generation of <see cref="McpApiKeyHash"/> - display-only, same as ApiKeyCreatedAt.</summary>
    public DateTime? McpApiKeyCreatedAt { get; set; }
    /// <summary>
    /// SHA-256 hash of the per-user API key for the studylife-capture browser extension - same
    /// shape and same reasoning as <see cref="ApiKeyHash"/> (long-lived, no rotation), but a
    /// SEPARATE credential/slot: generating or revoking this one must not affect Home
    /// Assistant's, studylife-ai's, or studylife-mcp's key and vice versa (independent blast
    /// radius if one integration's key ever leaks - a browser extension key in particular is
    /// stored in extension settings on a device that isn't this server, a materially different
    /// exposure than the others). Null = no key generated, or revoked.
    /// </summary>
    public string? CaptureApiKeyHash { get; set; }
    /// <summary>Timestamp of the (last) generation of <see cref="CaptureApiKeyHash"/> - display-only, same as ApiKeyCreatedAt.</summary>
    public DateTime? CaptureApiKeyCreatedAt { get; set; }
    /// <summary>
    /// SHA-256 hash of the per-user API key for the studylife-focusguard browser extension - same
    /// shape and same reasoning as <see cref="CaptureApiKeyHash"/> (long-lived, no rotation, key
    /// lives on a device that isn't this server), but a SEPARATE credential/slot: generating or
    /// revoking this one must not affect any of the other four and vice versa. By far the
    /// narrowest scope of any slot (see ApiKeyScopes.FocusGuard) - the extension only ever polls
    /// GET /api/timerstate to decide whether to block, it never reads or writes anything else.
    /// Null = no key generated, or revoked.
    /// </summary>
    public string? FocusGuardApiKeyHash { get; set; }
    /// <summary>Timestamp of the (last) generation of <see cref="FocusGuardApiKeyHash"/> - display-only, same as ApiKeyCreatedAt.</summary>
    public DateTime? FocusGuardApiKeyCreatedAt { get; set; }
    /// <summary>
    /// SHA-256 hash of the per-user API key for the studylife-focustunes browser extension - same
    /// shape and reasoning as <see cref="FocusGuardApiKeyHash"/>, a SEPARATE credential/slot from
    /// the other five, and the same narrow scope (see ApiKeyScopes.FocusTunes): only
    /// GET /api/timerstate + Whoami. Switches a configured Spotify playlist when a focus session
    /// starts/ends - all of the actual playback control happens against Spotify's own API using
    /// the user's own separately-obtained Spotify OAuth token, never through this server. Null =
    /// no key generated, or revoked.
    /// </summary>
    public string? FocusTunesApiKeyHash { get; set; }
    /// <summary>Timestamp of the (last) generation of <see cref="FocusTunesApiKeyHash"/> - display-only, same as ApiKeyCreatedAt.</summary>
    public DateTime? FocusTunesApiKeyCreatedAt { get; set; }
    /// <summary>
    /// SHA-256 hash of the per-user API key for the studylife-tray desktop app - same shape and
    /// reasoning as <see cref="FocusGuardApiKeyHash"/>, a SEPARATE credential/slot from the other
    /// six, and the same narrow scope (see ApiKeyScopes.Tray): only GET /api/timerstate + Whoami.
    /// A native app, not a browser extension, so its browser-consent connect flow uses an RFC
    /// 8252 loopback redirect_uri instead of chrome.identity - see AuthController.
    /// IsAllowedRedirectUri. Null = no key generated, or revoked.
    /// </summary>
    public string? TrayApiKeyHash { get; set; }
    /// <summary>Timestamp of the (last) generation of <see cref="TrayApiKeyHash"/> - display-only, same as ApiKeyCreatedAt.</summary>
    public DateTime? TrayApiKeyCreatedAt { get; set; }
    /// <summary>
    /// SHA-256 hash of the per-user API key for the studylife-developers portal - same shape and
    /// toggle-not-reveal reasoning as <see cref="AiApiKeyHash"/> (see ApiKeyScopes.Developer):
    /// nothing external ever needs the raw key, the server hands it to studylife-developers
    /// itself at generation time (DeveloperProxyClient.RegisterKeyAsync) and only ever stores
    /// the hash locally. Scoped exclusively to DeveloperController (managing one's own
    /// OAuthClientEntity registrations) - deliberately NOT part of ApiKeyScopes.PubliclyGrantable,
    /// since that catalog is for installed third-party add-ons' DATA access, an entirely separate
    /// concern from managing developer registrations.
    /// </summary>
    public string? DeveloperApiKeyHash { get; set; }
    /// <summary>Timestamp of the (last) generation of <see cref="DeveloperApiKeyHash"/> - display-only, same as ApiKeyCreatedAt.</summary>
    public DateTime? DeveloperApiKeyCreatedAt { get; set; }
    /// <summary>
    /// SHA-256 (AuthSessionService.HashToken) of the permanent, per-user token for the
    /// subscribable ICS calendar feed (GET /api/sessions/ics?calendarToken=...). Stored only as a
    /// hash, like ApiKeyHash (audit 2026-11-16 L5): the plaintext exists once, in the response of
    /// POST /api/system/regenerate-calendar-token, and the setup page tells the user to copy it
    /// then. Null = the user never created a calendar link. Replaces the former single, global
    /// CalendarTokenProvider token, which accidentally showed every caller the same calendar
    /// (that of the first-registered user).
    /// </summary>
    public string? CalendarTokenHash { get; set; }
    public DateTime? CalendarTokenCreatedAt { get; set; }
    /// <summary>Plaintext calendar token of the releases before L5 (column "CalendarToken").
    /// Read only by PlaintextLinkTokenUpgrade at startup, which moves it into
    /// <see cref="CalendarTokenHash"/> and clears it - nothing else may read or write it.</summary>
    public string? LegacyCalendarToken { get; set; }
    /// <summary>
    /// Explicit owner flag (audit finding A15/A2 fix) - the only user who may use the raw
    /// backup/restore/restart endpoints (BackupController) and sees the corresponding setup UI
    /// (AuthController.GetAccountInfo). Previously derived implicitly as "the AuthUser with the
    /// lowest Id" in two separate places - a restore of a foreign backup, demo seeding, or a
    /// future user-deletion feature could silently move it. See
    /// Services/OwnershipService.cs for assignment (registration, demo seeding) and the
    /// self-healing fallback if no row has this set (e.g. a restored pre-flag backup).
    /// Default false; the migration AddAuthUserIsOwner backfills the existing lowest-Id user.
    /// </summary>
    public bool IsOwner { get; set; }
}

/// <summary>
/// A registered WebAuthn passkey (phase 2 of the multi-user rework). A user can have multiple
/// passkeys (e.g. phone + laptop); CredentialId/PublicKey come verified from the
/// Fido2NetLib attestation, SignCount serves as replay protection on login (a counter that
/// jumps backward indicates a cloned authenticator and is rejected with 401).
/// </summary>
public class PasskeyCredentialEntity
{
    public int Id { get; set; }
    /// <summary>FK to AuthUserEntity - deliberately without an FK constraint, the same loose pattern as everywhere else.</summary>
    public int AuthUserId { get; set; }
    /// <summary>Credential ID generated by the authenticator, unique worldwide (unique index).</summary>
    public byte[] CredentialId { get; set; } = [];
    /// <summary>COSE-encoded public key that Fido2NetLib verifies login signatures against.</summary>
    public byte[] PublicKey { get; set; } = [];
    public uint SignCount { get; set; }
    /// <summary>Freely editable display name ("Alex's iPhone"); null = UI shows a fallback.</summary>
    public string? DeviceLabel { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    /// <summary>Null = waiting for approval by an already logged-in device (additional passkey
    /// path, register/begin-additional) and cannot be used to log in in this state
    /// (see AuthController.LoginComplete) - a stolen/reused
    /// session token alone is thus not enough to permanently plant one's own access means.
    /// For the open initial registration (claiming a legacy user or a new
    /// user) set immediately to CreatedAt, because there is no "other" device there that could approve it.</summary>
    public DateTime? ApprovedAt { get; set; }
    /// <summary>The session that ran the registration ceremony of an additional passkey
    /// (register/begin-additional) - that session may not approve it (2026-11-16 audit M1), so a
    /// stolen token cannot add and approve its own passkey in one go. Null for the first passkey of
    /// an account and for a passkey registered through a link code (the new device has no session;
    /// approving from the device that showed the code is the intended flow).</summary>
    public int? CreatedBySessionId { get; set; }
}

/// <summary>
/// A login session (phase 2): issued by POST /api/auth/login/complete or
/// /register/complete, validated by the gate in Program.cs via the X-Session-Token header.
/// TokenHash is the SHA-256 of the plaintext token - the plaintext leaves the server exactly
/// once (login response) and is never stored. ExpiresAt slides on every valid
/// request to "now + 90 days", HardExpiresAt (IssuedAt + 180 days) caps that hard: so even
/// daily use forces a fresh passkey login after 180 days at the latest.
/// </summary>
public class AuthSessionEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public string TokenHash { get; set; } = "";
    public DateTime IssuedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime HardExpiresAt { get; set; }
    public DateTime LastUsedAt { get; set; }
}

/// <summary>
/// A one-time emergency login code (POST api/auth/recovery/*): only the SHA-256 hash is stored in
/// the DB (unique index - the login lookup identifies the user directly via the hash,
/// hence deliberately WITHOUT a query filter like the other auth tables). UsedAt != null =
/// consumed; recovery/generate deletes the user's entire previous set.
/// </summary>
public class RecoveryCodeEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public string CodeHash { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? UsedAt { get; set; }
    /// <summary>The session that generated the code. That session cannot spend it as a fresh proof
    /// (2026-11-16 audit M1): codes it just received prove only that it holds the session.</summary>
    public int? CreatedBySessionId { get; set; }
}

/// <summary>
/// Username + password sign-in for one account (docs/ARCHITECTURE.md "Password sign-in"). Its own
/// table instead of columns on AuthUserEntity: like a passkey it is one sign-in METHOD of an
/// account, an account without one has no row at all (every account that existed before the
/// feature), and removing the password is deleting the row. Only the PBKDF2 hash produced by
/// ASP.NET Core Identity's PasswordHasher (format v3) is stored, never the password.
/// Deliberately no query filter, like the other credential tables: sign-in looks the name up
/// before any user is resolved.
/// </summary>
public class PasswordCredentialEntity
{
    public int Id { get; set; }
    /// <summary>The account this password signs in to (unique: one password per account).</summary>
    public int AuthUserId { get; set; }
    /// <summary>The login name as the user chose it (trimmed, NFC) - shown back in Settings.</summary>
    public string Username { get; set; } = "";
    /// <summary>Case-insensitive lookup key (UsernamePolicy.Key), unique across the instance.</summary>
    public string NormalizedUsername { get; set; } = "";
    /// <summary>Identity PasswordHasher v3 output (PBKDF2-HMAC-SHA512, salt and iteration count embedded).</summary>
    public string PasswordHash { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    /// <summary>Consecutive wrong passwords since the last successful sign-in (lockout input).</summary>
    public int FailedAttemptCount { get; set; }
    /// <summary>Temporary lockout end (PasswordLockoutPolicy); null = not locked.</summary>
    public DateTime? LockedUntil { get; set; }
}

/// <summary>
/// Single-use registration invite (audit finding A10 - registration gate). Only ever created by
/// the instance owner (POST /api/auth/invites, see AuthController), and only meaningful when
/// Registration:Mode=invite (RegistrationGateService) - a leftover row from before a mode switch
/// is simply never looked up in "open"/"closed" mode. Like every other credential in this schema
/// (AuthSessionEntity.TokenHash, AuthUserEntity.ApiKeyHash, RecoveryCodeEntity.CodeHash), only the
/// SHA-256 hash is stored - the plaintext token leaves the server exactly once, in the create
/// response, and travels to the invitee as a "/register?invite=&lt;token&gt;" link.
/// UsedAt/UsedByUserId are set together, atomically, by RegistrationGateService.TryConsumeInviteAsync
/// (a single "UPDATE ... WHERE UsedAt IS NULL" against the unique TokenHash index) at
/// register/complete, not at register/begin - so an abandoned/failed registration attempt never
/// burns the invite, and two concurrent register/complete calls racing on the same token can
/// never both succeed.
/// </summary>
public class AuthInviteEntity
{
    public int Id { get; set; }
    public string TokenHash { get; set; } = "";
    /// <summary>The owner who generated this invite (no FK, same loose pattern as everywhere else).</summary>
    public int CreatedByUserId { get; set; }
    public DateTime CreatedAt { get; set; }
    /// <summary>Defaults to CreatedAt + 7 days (RegistrationGateService.InviteLifetime).</summary>
    public DateTime ExpiresAt { get; set; }
    /// <summary>Null = not yet used. Set exactly once, together with UsedByUserId.</summary>
    public DateTime? UsedAt { get; set; }
    /// <summary>The newly created AuthUser that consumed this invite - null until UsedAt is set.</summary>
    public int? UsedByUserId { get; set; }
}

/// <summary>
/// Instance-wide configuration, exactly one row (fixed Id 1, see SystemSecretsService) - no
/// AuthUserId, no query filters. Replaces the former file-based vapid-keys.json/
/// setup-secret.txt (scalability branch): multiple pods without a guaranteed shared volume
/// would otherwise each have generated their own, diverging values.
/// </summary>
public class SystemSecretsEntity
{
    public int Id { get; set; }
    public string? VapidPublicKey { get; set; }
    public string? VapidPrivateKey { get; set; }
    public string? VapidSubject { get; set; }
    public string? SetupSecretCode { get; set; }

    /// <summary>The private key of this server's push relay identity: the raw 32-byte Ed25519
    /// seed (relay.v1 section 2). Null until the push relay integration is switched on for the
    /// first time; then written exactly once (first writer wins, see
    /// SystemSecretsService.EnsurePushRelayPrivateKeyAsync). Plain column, like the VAPID key.
    /// The public key and the <c>server_id</c> are derived from it and stored nowhere.</summary>
    public byte[]? PushRelayPrivateKey { get; set; }
}

/// <summary>
/// Tiny instance-wide key/value store, no AuthUserId and no query filter (like SystemSecretsEntity).
/// Today it holds exactly one row, <see cref="InstanceIdKey"/>: the random id of this installation
/// (= this database), generated once by InstanceIdProvider and never changed - what Home Assistant
/// uses to recognise "the same StudyAtrium" regardless of which URL it was configured with. The
/// primary key doubles as the race lock: several pods starting at once all try to insert the row,
/// exactly one wins and the others re-read the winner's value.
/// </summary>
public class InstanceInfoEntity
{
    public const string InstanceIdKey = "instance-id";

    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

public class StudySessionEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int CourseId { get; set; }
    public string CourseName { get; set; } = "";
    public string CourseColor { get; set; } = "#6C5CE7";
    public DateTime StartTime { get; set; }
    public DateTime EndTime { get; set; }
    public string? Topic { get; set; }
    public string? Notes { get; set; }
    public bool IsCompleted { get; set; }
    public int TimerModeId { get; set; }
    public string? RecurrenceGroupId { get; set; }
}

public class UserSettingsEntity
{
    public int Id { get; set; }
    /// <summary>No longer a singleton row since phase 1 of the multi-user rework, but one row PER user.</summary>
    public int AuthUserId { get; set; }
    /// <summary>
    /// Optimistic-concurrency counter (audit S4/S5): starts at 0 for a freshly created row and
    /// increments by exactly 1 on every successful SettingsService.SaveAsync PUT. GET always
    /// returns the current value (UserSettingsDto.Version); a PUT that supplies it back gets
    /// rejected with 409 Conflict unless it still matches the row's current value - this is
    /// what closes the "two devices doing full read-modify-write PUTs silently revert each
    /// other's toggles" race (last-writer-wins across ~35 fields, worsened by the settings
    /// GET cache's up-to-15s TTL, see SettingsController.Get). Deliberately a plain,
    /// app-incremented int column - not an EF IsConcurrencyToken()/rowversion - specifically so
    /// the precondition can stay OPTIONAL: a PUT that omits Version entirely (older clients,
    /// Home Assistant, ad-hoc scripts against the API) must keep today's plain
    /// last-writer-wins behavior untouched, see SettingsService.SaveAsync. Not bumped by
    /// BackupDataService.TouchLastBackupDownloadAsync or SettingsController's progress-share
    /// endpoints - those already write only their own narrow field(s) outside the normal PUT
    /// (same "set directly, not via the normal settings PUT" rationale as
    /// LastBackupDownloadAt/ProgressShareEnabled below), so they don't participate in the
    /// full-row race this field targets.
    /// </summary>
    public int Version { get; set; }
    public string SelectedCourseIds { get; set; } = "1,2,3,4"; // comma-separated
    public string CompletedCourseIds { get; set; } = ""; // comma-separated
    public string Theme { get; set; } = "dark";
    /// <summary>
    /// Curated accent color (preset key, not raw hex values) - separate from the dark/light theme,
    /// but stored server-side the same way and synced cross-device via AppStateService
    /// (see applyAccent in index.html + the --accent/--accent2 presets in base.css).
    /// </summary>
    public string AccentColor { get; set; } = "coral";
    public bool AutoSwitchFocus { get; set; } = true;
    public int AutoSwitchMinutesBefore { get; set; } = 2;
    public string MotivationalStyle { get; set; } = MotivationalStyles.Default;
    public string SessionReminderMinutes { get; set; } = "60,30,10,5,3,2,1";
    public string CourseGoalReminderDays { get; set; } = "14,7,3,1,0";
    public int InactivityThresholdDays { get; set; } = 5;
    public int StudyWindowStartHour { get; set; } = 8;
    public int StudyWindowEndHour { get; set; } = 21;
    public string StudyDays { get; set; } = "0,1,2,3,4,5,6";
    public DateTime? TargetGraduationDate { get; set; }
    /// <summary>
    /// Custom timer modes as a JSON array (IDs starting at 100, built-ins are 1-5).
    /// JSON instead of the usual comma lists, because mode names may contain commas.
    /// </summary>
    public string CustomTimerModes { get; set; } = "";
    /// <summary>
    /// Weekly study-hours goal (min/max range), replaces the previously hardcoded
    /// 25-30h/week range. The reference value for forecast/pace ratio is still the mean of
    /// both values, see BuildForecast in Index.razor/Stats.razor.
    /// </summary>
    public int WeeklyGoalMinHours { get; set; } = 25;
    public int WeeklyGoalMaxHours { get; set; } = 30;
    /// <summary>
    /// Monthly study-hours goal (min/max range), configurable independently of the weekly goal -
    /// replaces the monthly target previously derived automatically from the weekly goal
    /// (weeks-in-month × weekly goal) on the dashboard.
    /// </summary>
    public int MonthlyGoalMinHours { get; set; } = 100;
    public int MonthlyGoalMaxHours { get; set; } = 130;
    /// <summary>Personal StudyOS capacity override; null means inherit the embedded V5 plan.
    /// Written only through PUT /api/settings/plan-capacity (not the generic settings PUT).</summary>
    public string? PlanStartTime { get; set; }
    public string? PlanEndTime { get; set; }
    public int? PlanNormalDayMinutes { get; set; }
    public int? PlanWeeklyMinutes { get; set; }
    /// <summary>
    /// Granular push toggles per reminder category, independent of the general notification opt-in
    /// (browser permission). All default true, so existing users keep getting all pushes
    /// until they actively opt out of individual categories.
    /// </summary>
    public bool SessionRemindersEnabled { get; set; } = true;
    public bool CourseGoalRemindersEnabled { get; set; } = true;
    public bool InactivityRemindersEnabled { get; set; } = true;
    public bool AchievementNotificationsEnabled { get; set; } = true;
    public bool WeeklyReportEnabled { get; set; } = true;
    /// <summary>
    /// Daily motivation push (RunDailyMotivationAsync). Unlike the other toggles,
    /// defaults to false: a NEW, daily-firing category shouldn't push existing users unasked -
    /// the "default true" argument above only applies to already-known push kinds.
    /// </summary>
    public bool DailyMotivationEnabled { get; set; }
    /// <summary>
    /// Reminder per individual course (RunPerCourseInactivityCheckAsync): fires when an actively
    /// enrolled course (SelectedCourseIds) hasn't had a session in a long time, but the user
    /// keeps studying overall - unlike the global inactivity reminder above, which only
    /// fires on COMPLETE silence. Default false (opt-in, new category).
    /// </summary>
    public bool PerCourseInactivityRemindersEnabled { get; set; }
    /// <summary>
    /// Timestamp of the last successful manual backup download (GET /api/backup/database,
    /// SetupBackupCard.razor) - set directly in BackupController, not via the normal
    /// settings PUT. Null = never downloaded. Separate from the weekly automatic
    /// server dump (BackgroundTaskService/DatabaseBackupService), which doesn't protect the same
    /// device against complete device loss and is therefore queried separately on the dashboard.
    /// </summary>
    public DateTime? LastBackupDownloadAt { get; set; }
    /// <summary>
    /// Id of the active custom study program (StudyProgramEntity). Null = the built-in
    /// study program (CourseCatalog.AppliedAICourses) is active - default for
    /// existing users, so they see no behavior change.
    /// </summary>
    public int? ActiveStudyProgramId { get; set; }
    /// <summary>
    /// Hides the built-in study program (CourseCatalog.AppliedAICourses - the developer's own
    /// real degree, hardcoded as a shared fallback so nobody starts with zero selectable
    /// programs) from this user's switcher for good. Set exclusively via
    /// SettingsService.DismissBuiltInProgramAsync, NOT via SettingsService.SaveAsync - same
    /// dedicated-write-path rationale as ProgressShareEnabled below. That endpoint only allows
    /// setting this once the user already has at least one real (custom) StudyProgramEntity,
    /// and StudyProgramService.DeleteAsync refuses to remove a user's last remaining custom
    /// program once this flag is true - together they guarantee ActiveStudyProgramId is never
    /// left with nothing to fall back to. Default false, so existing users see no change.
    /// </summary>
    public bool BuiltInProgramDismissed { get; set; }
    /// <summary>
    /// Read-only progress link active? Set exclusively via SettingsService.EnableProgressShareAsync/
    /// DisableProgressShareAsync/RegenerateProgressShareTokenAsync, NOT via SettingsService.SaveAsync - same
    /// rationale as LastBackupDownloadAt (dedicated write path instead of PUT).
    /// </summary>
    public bool ProgressShareEnabled { get; set; }
    /// <summary>SHA-256 (AuthSessionService.HashToken) of the permanent token for
    /// GET /api/progress/shared/{token} - stored only as a hash (audit 2026-11-16 L5); the
    /// plaintext link is returned once, by enable/regenerate. Null = disabled or never
    /// activated - DisableProgressShare deletes it as well, so a leaked link doesn't become
    /// valid again through disable+re-enable (see SettingsController).</summary>
    public string? ProgressShareTokenHash { get; set; }
    /// <summary>Plaintext share token of the releases before L5 (column "ProgressShareToken").
    /// Read only by PlaintextLinkTokenUpgrade at startup, which moves it into
    /// <see cref="ProgressShareTokenHash"/> and clears it - nothing else may read or write it.</summary>
    public string? LegacyProgressShareToken { get; set; }
    /// <summary>
    /// Warns if the current study streak can still break today (RunStreakRiskCheckAsync).
    /// Default false (opt-in, new potentially intrusive nudge category).
    /// </summary>
    public bool StreakRiskRemindersEnabled { get; set; }
    /// <summary>
    /// Gentle mid-week nudge when the weekly goal is significantly lagging
    /// (RunWeeklyGoalNudgeCheckAsync). Default false (opt-in, new category).
    /// </summary>
    public bool WeeklyGoalNudgeEnabled { get; set; }
    /// <summary>
    /// "Almost done" nudge for courses with ≥85% topic progress and no recent session
    /// (RunCourseAlmostDoneCheckAsync). Default false (opt-in, new category).
    /// </summary>
    public bool CourseAlmostDoneRemindersEnabled { get; set; }
    /// <summary>
    /// Reminds shortly before the user's historically most productive time of day
    /// (RunBestStudyTimeCheckAsync). Default false (opt-in, new category).
    /// </summary>
    public bool BestStudyTimeRemindersEnabled { get; set; }
    /// <summary>
    /// Gentle, short comeback nudge after EXACTLY 1 day of pause (RunComebackNudgeCheckAsync) -
    /// deliberately separate from InactivityRemindersEnabled (only fires from InactivityThresholdDays,
    /// default 5) and phrased noticeably more gently. Default false (opt-in, new category).
    /// </summary>
    public bool ComebackNudgeEnabled { get; set; }
    /// <summary>
    /// Instant feedback on a new personal record (longest single session so far), triggered
    /// directly in the request handler of SessionService.CreateAsync/UpdateAsync instead of via the
    /// BackgroundTaskService polling cycle. Default false (opt-in, new category).
    /// </summary>
    public bool NewRecordNotificationsEnabled { get; set; }
    /// <summary>
    /// Monthly recap push (RunMonthlyReportAsync), analogous to WeeklyReportEnabled. Default true,
    /// because it extends the same already-established "does the user already want this" category
    /// instead of introducing a completely new, potentially intrusive kind of push (unlike the
    /// other opt-in toggles in this batch).
    /// </summary>
    public bool MonthlyReportEnabled { get; set; } = true;
    /// <summary>
    /// Client telemetry opt-in (docs/ARCHITECTURE.md "Telemetry", phase 2). Null = undecided
    /// (the consent modal hasn't been answered yet, or an existing user predates this field);
    /// TelemetryController only accepts and records a batch when this is exactly true - both
    /// null and explicit false drop it with 204. Deliberately nullable bool rather than a plain
    /// bool defaulting to false, so the modal can tell "never asked" apart from "asked and
    /// declined" and never show itself again after either answer.
    /// </summary>
    public bool? TelemetryConsent { get; set; }
    /// <summary>
    /// When <see cref="TelemetryConsent"/> last changed (UTC) - the proof of the answer the
    /// GDPR asks for (Art. 7(1)), for a grant as much as for a decline or a withdrawal. Null
    /// together with TelemetryConsent (never asked) and for answers given before this column
    /// existed. Written only through <c>TelemetryConsentRecord.Apply</c> (by <c>TelemetryConsentService</c>).
    /// </summary>
    public DateTime? TelemetryConsentAt { get; set; }
    /// <summary>
    /// Version of the consent text the answer was given to
    /// (<c>TelemetryConsentRecord.CurrentVersion</c> at that moment). Null exactly when
    /// <see cref="TelemetryConsentAt"/> is null.
    /// </summary>
    public int? TelemetryConsentVersion { get; set; }
    /// <summary>
    /// When the user explicitly agreed to let this installation send their notes, courses,
    /// sessions and goals to an AI provider (AiConsentService.GrantAsync). Null = no consent
    /// recorded: a new user who has not been asked, a user who declined or withdrew, or an
    /// existing AI user from before consent existed (asked at the next app start). Never written
    /// through the settings PUT - only AiConsentService changes it, so a client cannot claim a
    /// consent the user never gave.
    /// </summary>
    public DateTime? AiConsentGrantedAt { get; set; }
    /// <summary>
    /// SHA-256 (hex) of the provider description the consent was given for
    /// (AiConsentService.Fingerprint: every role's provider label, model and locality). A
    /// consent only covers that exact description - when the operator switches provider or
    /// model, the stored value no longer matches and the user is asked again.
    /// </summary>
    public string? AiConsentProviderFingerprint { get; set; }

    /// <summary>
    /// The language the user's client shows (one of <see cref="StudyLife.Shared.SupportedLanguages.Codes"/>),
    /// as the client last reported it - the one place the server learns it, and the language
    /// of everything the server sends without a client in the loop (push, Live Activity, see
    /// <c>ServerText</c>). Null = not reported yet (an existing user whose client has not started
    /// since this column exists): the server then keeps sending
    /// <see cref="StudyLife.Shared.SupportedLanguages.LegacyDefault"/>, as it always did. Written
    /// only through SettingsService.SetLanguageAsync (and the backup import), never by the
    /// generic settings PUT - a stale full-row PUT must not undo a language the user just picked
    /// on another device.
    /// </summary>
    public string? Language { get; set; }
}

public class PushSubscriptionEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public string Endpoint { get; set; } = "";
    public string P256dh { get; set; } = "";
    public string Auth { get; set; } = "";
    // Null for legacy records from before this column (migration AddPushSubscriptionDeviceInfo) -
    // the UI then deliberately shows no "X days ago" instead of displaying a made-up date.
    public DateTime? CreatedAt { get; set; }
    // User-Agent header from the last subscribe call, only for the device display in the FAB
    // (rough browser/OS detection via substring check, see PushDeviceManager.razor).
    public string? UserAgent { get; set; }

    // Delivery channel: "webpush" (VAPID, browser/PWA) - the only one in use. "apns" is the retired
    // direct Apple way (a native device token, Endpoint "apns:<token>"): the server no longer
    // sends it, the migration RemoveApnsPushSubscriptions deleted every such row and nothing
    // writes one any more; the column and the constant stay (a schema change for no gain) and a
    // stray row is recognised and deleted by the sender. A native device is a
    // RelayRegistrationEntity.
    public string Channel { get; set; } = ChannelWebPush;
    public string? ApnsToken { get; set; }

    // The sign-in session (AuthSessionEntity.Id) that registered / last re-registered this
    // device. Ending that session - logout, "sign out everywhere else", recovery login, expiry -
    // deletes the row, so a signed-out device stops receiving pushes without relying on the
    // app's own best-effort unsubscribe call. Deliberately no foreign key: the delete is done
    // explicitly (PushService.DeleteBoundToSessionsAsync, DataRetentionCleaner backstop). Null
    // for rows from before this column and for registrations not made by a session; those stay
    // until unsubscribed, account deletion, or the inactivity retention.
    public int? AuthSessionId { get; set; }

    public const string ChannelWebPush = "webpush";
    public const string ChannelApns = "apns";
}

/// <summary>
/// ActivityKit push token of the focus-timer Live Activity running on ONE device (native iOS
/// app, paid profile) - hex. A token
/// belongs to a single activity on a single device, so it is keyed like the push registrations
/// are: by the sign-in session of that device (<see cref="AuthSessionId"/>). Every device of a
/// user with a running activity gets its own row and its own updates; ending a session
/// (logout, "sign out everywhere else", expiry) removes exactly that device's row, and the
/// worker removes a row whose token is reported as invalid. The activity is pushed through the relay
/// registration of the same session (a token without a session can never be served and is
/// removed by the worker). Replaces the former single token
/// column on the per-user timer row, which one device overwrote or cleared for all the others.
/// The worker pushes a token only with the timer of the same session
/// (<see cref="TimerStateEntity.AuthSessionId"/>). Not part of TimerStateDto: the app registers
/// it through its own endpoint.
/// </summary>
public class LiveActivityTokenEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }

    /// <summary>The sign-in session (AuthSessionEntity.Id) of the device that registered the
    /// token. Null = not tied to a session: a row migrated from the per-user column, which no
    /// longer knows its device, or a registration by a credential that is not a session. Such a
    /// row is replaced as soon as a session registers the same token, and otherwise the worker
    /// deletes it at its next push (no relay registration can be joined to it) or the retention
    /// cleanup does. Deliberately no foreign key, like
    /// <see cref="PushSubscriptionEntity.AuthSessionId"/>.</summary>
    public int? AuthSessionId { get; set; }

    public string Token { get; set; } = "";

    /// <summary>Last (re-)registration - the activity lives at most a few hours, so a row this
    /// old is dead whatever APNs would say (DataRetentionCleaner).</summary>
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// What ONE device handed this server so that it can later push to that device through the push
/// relay (contract <c>relay.v1</c> of the push-relay project): the relay's ticket for the device
/// and the content key the device generated for end-to-end encrypted alerts. One row per user and
/// sign-in session (<see cref="AuthSessionId"/>), the same device key as
/// <see cref="LiveActivityTokenEntity"/> and <see cref="TimerStateEntity"/>, so a sender joins
/// a device's ticket to its Live Activity token by that id. Deliberately not related to
/// <see cref="PushSubscriptionEntity"/> (browsers). Written only by <c>RelayRegistrationService</c>.
/// <para><see cref="Ticket"/> and <see cref="ContentKey"/> are credentials, stored in plain columns
/// like <see cref="PushSubscriptionEntity.P256dh"/>/<see cref="PushSubscriptionEntity.Auth"/>:
/// they are never logged, never returned by an endpoint and not part of the personal data
/// export, and no index or key is built on them.</para>
/// </summary>
public class RelayRegistrationEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }

    /// <summary>The sign-in session (AuthSessionEntity.Id) of the device. Required: only a
    /// session can register (the endpoints are session-only). Deliberately no foreign key, like
    /// <see cref="PushSubscriptionEntity.AuthSessionId"/>: ending the session deletes the row
    /// explicitly (SessionBoundDeviceData, DataRetentionCleaner backstop).</summary>
    public int AuthSessionId { get; set; }

    /// <summary>The relay's ticket (<c>t1.&lt;kid&gt;.&lt;b64&gt;</c>, at most 2048 characters).
    /// Opaque to this server: it is encrypted for the relay and is never parsed here. Replaced at
    /// every renewal.</summary>
    public string Ticket { get; set; } = "";

    /// <summary>When the ticket expires (UTC), as the relay told the device. A ticket can be
    /// renewed for 60 days after this; then the row is dead (DataRetentionCleaner).</summary>
    public DateTime TicketExpiresAt { get; set; }

    /// <summary>The device's AES-256-GCM content key, exactly 32 bytes.</summary>
    public byte[] ContentKey { get; set; } = [];

    /// <summary>The key id the device gave <see cref="ContentKey"/> (1 to 32 characters of
    /// A-Z a-z 0-9 _ -); sent in the clear with every encrypted alert.</summary>
    public string ContentKeyId { get; set; } = "";

    /// <summary>The relay's <c>device_ref</c> for this server and device, if the device handed
    /// it over. A hint only: it can change at any renewal, so it is refreshed with every ticket
    /// and nothing is keyed or indexed by it.</summary>
    public string? DeviceRef { get; set; }

    /// <summary>Display name of the device as the app reported it (e.g. "Alex's iPhone").</summary>
    public string? DeviceName { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>Last hand-over (registration, renewal or a new content key).</summary>
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// Persistently stores reminders already sent, so that after a server restart
/// no duplicates or missing reminders occur.
/// </summary>
public class SentReminderEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    /// <summary>e.g. "42:reminder5" - SessionId:reminderAt</summary>
    public string Key { get; set; } = "";
    public DateTime SentAt { get; set; }
}

/// <summary>
/// Append-only log of a user's telemetry answers (GDPR Art. 7(1) proof): one row per answer,
/// with the time and the version of the consent text it answered
/// (<c>TelemetryConsentRecord.CurrentVersion</c>). Written only by
/// <c>TelemetryConsentService</c>, never updated or deleted except with the account.
/// <see cref="UserSettingsEntity.TelemetryConsent"/> keeps the current answer for the hot path.
/// </summary>
public class TelemetryConsentLogEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    /// <summary>true = agreed, false = declined or withdrawn.</summary>
    public bool Answer { get; set; }
    public DateTime AnsweredAt { get; set; }
    public int TextVersion { get; set; }
}

/// <summary>
/// Outbox for the studylife-ai key registration (audit A7): SettingsController's ai-api-key
/// generate/revoke enqueue a row here BEFORE attempting immediate delivery via AiProxyClient -
/// if studylife-ai is unreachable at that moment, the plaintext (register) or the intent
/// (revoke) would otherwise be lost forever and the two databases would silently disagree.
/// BackgroundTaskService.RunAiKeyOutboxAsync drains it with backoff; a row is deleted only once
/// AiProxyClient confirms delivery. Deliberately NO query filter (like AuthSessionEntity/
/// RecoveryCodeEntity/SystemSecretsEntity) - the drain runs table-wide across all users in one
/// tick, not scoped to a single request's current user.
/// </summary>
public class AiKeyOutboxEntity
{
    public const string ActionRegister = "register";
    public const string ActionRevoke = "revoke";
    // Account deletion (AccountDeletionService) reuses this table as the retry queue for the other
    // two add-ons, so a studylife-webhooks/-developers outage never leaves a deleted account's data
    // behind. The table name is historical; Action decides which add-on a row is for (see
    // BackgroundTaskService.RunAiKeyOutboxAsync). No schema change: these are just new values.
    public const string ActionPurgeWebhooks = "purge-webhooks";
    public const string ActionRevokeDeveloper = "revoke-developer";
    // The account-deletion purge of the add-ons with per-user data (AddonPurgeClient,
    // Services/Account/AddonPurgeTarget.cs). These rows carry KeyHashes.
    public const string ActionPurgeMcp = "purge-mcp";
    public const string ActionPurgeAlexa = "purge-alexa";
    public const string ActionPurgeTelegram = "purge-telegram";

    public int Id { get; set; }
    /// <summary>No FK - same loose pattern as everywhere else in this file.</summary>
    public int AuthUserId { get; set; }
    /// <summary>ActionRegister or ActionRevoke - which SettingsController endpoint enqueued this row.</summary>
    public string Action { get; set; } = "";
    /// <summary>
    /// Plaintext of the newly generated AI key, ONLY for Action="register" (null for "revoke").
    /// Transient by design: studylife-ai can't retrieve the key later (only its hash lives in
    /// AuthUserEntity.AiApiKeyHash), so the plaintext must be carried somewhere until delivery
    /// confirms - the row (and thus the plaintext) is deleted immediately on success. The
    /// trade-off: an undelivered row keeps the plaintext at rest in this table for as long as
    /// studylife-ai stays unreachable, instead of only existing in-memory for one request.
    /// </summary>
    public string? AiApiKeyPlaintext { get; set; }
    /// <summary>
    /// Only for the add-on purge actions (purge-mcp/-alexa/-telegram), null otherwise: the
    /// lowercase hex SHA-256 hashes of the API keys the server had issued to that add-on for the
    /// user, comma-separated (hex has no commas), at most 50 per row. Captured in the deletion
    /// transaction BEFORE the key rows are deleted, because the add-on finds its data by these
    /// hashes and the server cannot reconstruct them afterwards. Hashes only, never a key; the row
    /// and with it the hashes are deleted once the add-on confirms (see AddonOutbox).
    /// </summary>
    public string? KeyHashes { get; set; }
    public DateTime CreatedAt { get; set; }
    public int Attempts { get; set; }
    public DateTime? LastAttemptAt { get; set; }
    /// <summary>When the drain last logged a warning about this row still failing - limits that
    /// warning to one per day per row (AddonOutbox.ShouldWarn), across restarts and pods.</summary>
    public DateTime? FailureWarnedAt { get; set; }
}

/// <summary>
/// One named, long-lived API key for managing studylife-webhooks registrations - unlike every
/// other slot (a single column on AuthUserEntity), a user can hold many of these at once, one
/// per external program/add-on they want to let register webhook subscriptions (see
/// SettingsController's webhooks-api-keys trio and SetupWebhooksCard). All share the same scope
/// (ApiKeyScopes.Webhooks) - Name is purely a display label the user picks for their own
/// bookkeeping, not itself security-relevant.
/// </summary>
public class WebhookApiKeyEntity
{
    public int Id { get; set; }
    /// <summary>No FK - same loose pattern as everywhere else in this file.</summary>
    public int AuthUserId { get; set; }
    public string Name { get; set; } = "";
    /// <summary>SHA-256 hash, same as every other *ApiKeyHash - the plaintext is only ever
    /// shown once, at creation.</summary>
    public string KeyHash { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// A dynamically registered application in the generic OAuth-style client registry (the
/// "Automation &amp; Extensibility Platform" / add-on marketplace foundation) - generalizes
/// AuthController.5.Consent.cs's per-audience consent flow (mcp/capture/focusguard/focustunes/
/// tray, all still hardcoded and untouched) so registering a NEW application is a database row,
/// not a code change. Registered via DeveloperController by any logged-in user (the "developer"),
/// resolved by ClientId during the generic connect flow (see AuthController.10.OAuthClients.cs)
/// before any end user's AuthUserId is known.
/// </summary>
public class OAuthClientEntity
{
    public int Id { get; set; }
    /// <summary>Public, developer-chosen slug (unique) - what the client presents as
    /// clientId=... on the connect redirect, and what a published marketplace manifest's own
    /// "id" field must match.</summary>
    public string ClientId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Comma-separated, EXACT-match list (not prefix) - stricter than
    /// AuthController's blanket https-or-loopback IsAllowedRedirectUri check the 5 hardcoded
    /// audiences use, since here the set of trusted values is itself data the developer
    /// controls.</summary>
    public string AllowedRedirectUris { get; set; } = "";
    /// <summary>Comma-separated "Controller.Action" pairs (see ApiKeyScopes.Endpoint) - every
    /// entry MUST be a member of ApiKeyScopes.PubliclyGrantable, enforced by DeveloperController
    /// on every write. This is the CURRENT requested set; an already-issued ClientApiKeyEntity's
    /// own GrantedScopes is a separate snapshot and does NOT change when this does - see that
    /// entity's own doc comment for why.</summary>
    public string RequestedScopes { get; set; } = "";
    /// <summary>No FK - same loose pattern as everywhere else in this file. Who registered this
    /// client via DeveloperController; only they may edit/delete it.</summary>
    public int OwnerAuthUserId { get; set; }
    public DateTime CreatedAt { get; set; }
    /// <summary>Instance-wide review state (2026-11-16 audit M5): a registration is visible to
    /// every user's consent screen, so one made by anyone but the instance owner stays Pending
    /// until the owner approves it, and drops back to Pending whenever its registrant changes
    /// what the consent screen shows. Only Approved clients can be connected. Rows that existed
    /// before this column were grandfathered as Approved by the AddOAuthClientApproval migration,
    /// and this initializer mirrors that column default. It never decides a real registration:
    /// DeveloperClientService, the only place that creates or edits clients, always sets the
    /// state through OAuthClientApprovalPolicy.
    /// </summary>
    public OAuthClientApproval Approval { get; set; } = OAuthClientApproval.Approved;
}

/// <summary>Review state of an <see cref="OAuthClientEntity"/>; stored as its integer value.</summary>
public enum OAuthClientApproval
{
    Pending = 0,
    Approved = 1,
    Rejected = 2,
}

/// <summary>
/// One issued, per-installation API key for a dynamically registered OAuthClientEntity - the
/// generic-client counterpart to WebhookApiKeyEntity, issued by the generic connect flow instead
/// of manually generated from the Setup page.
/// </summary>
public class ClientApiKeyEntity
{
    public int Id { get; set; }
    /// <summary>No FK - same loose pattern as everywhere else in this file. Who installed/
    /// authorized this client (the end user granting access), NOT the developer who registered
    /// it (see OAuthClientEntity.OwnerAuthUserId).</summary>
    public int AuthUserId { get; set; }
    public string ClientId { get; set; } = "";
    /// <summary>SNAPSHOT of OAuthClientEntity.RequestedScopes at the moment this key was issued -
    /// deliberately NOT re-read live from OAuthClientEntity at authorization time. If the
    /// developer later adds scopes to their registration, this already-issued key keeps its
    /// original, narrower grant until the user explicitly re-runs the connect flow and consents
    /// again - otherwise a developer could pitch a minimal-scope app, collect installs, then
    /// silently escalate access for everyone already connected. See
    /// ApiKeyScopeAuthorizationHandler, which enforces against THIS field, never
    /// OAuthClientEntity.RequestedScopes.</summary>
    public string GrantedScopes { get; set; } = "";
    public string KeyHash { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public class NoteEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public int? CourseId { get; set; }
    public int? SessionId { get; set; }
    /// <summary>When true, Content is Markdown source (rendered client-side via Markdig) instead
    /// of plain text. Defaults to false so every pre-existing note keeps rendering exactly as
    /// before.</summary>
    public bool IsMarkdown { get; set; }
    /// <summary>Origin URL for notes created from external capture (e.g. the studylife-capture
    /// browser extension) - null for every note created directly in StudyAtrium itself. Purely
    /// informational (a "where did this come from" link), not used for any lookup/uniqueness.</summary>
    public string? SourceUrl { get; set; }
    /// <summary>Set once BackgroundTaskService.CaptureEnrichment has run studylife-ai's
    /// POST /internal/enrich-capture for this note - either because it succeeded, or because
    /// EnrichmentAttempts reached BackgroundTaskService.CaptureEnrichment.MaxEnrichmentAttempts
    /// (see that field's comment for why bounded retry, not indefinite or single-shot). Null
    /// for every note that was never a capture (SourceUrl null) or hasn't finished retrying yet -
    /// the query filter for "still needs enrichment" is SourceUrl != null &amp;&amp;
    /// EnrichedAt == null (EnrichmentAttempts is checked separately, in code, since SQLite/
    /// Postgres would need the constant duplicated into the query otherwise).</summary>
    public DateTime? EnrichedAt { get; set; }
    /// <summary>How many times BackgroundTaskService.CaptureEnrichment has attempted this note
    /// (successful or not) - caps retries after a transient failure (e.g. studylife-ai
    /// unreachable during a deployment rollout) instead of giving up after one attempt forever,
    /// while still avoiding an indefinite retry storm against a genuinely broken integration.</summary>
    public int EnrichmentAttempts { get; set; }
    /// <summary>When EnrichmentAttempts was last incremented - enforces a minimum backoff
    /// between retries (see BackgroundTaskService.CaptureEnrichment.MinRetryBackoff) so a
    /// transient outage gets a realistic amount of time to recover before the next attempt,
    /// instead of burning through MaxEnrichmentAttempts within seconds at the normal tick
    /// cadence.</summary>
    public DateTime? LastEnrichmentAttemptAt { get; set; }
    /// <summary>Comma-separated short keywords from studylife-ai's tag suggestion (capture
    /// enrichment only, see EnrichedAt) - null until enrichment runs, or if it produced none.
    /// Plain comma-separated string, same convention as CourseGoalDto's own Tag field elsewhere
    /// in this schema - not worth a separate table for a handful of short strings.</summary>
    public string? Tags { get; set; }
    /// <summary>One-sentence AI-generated summary from capture enrichment (see EnrichedAt) -
    /// null until enrichment runs, or if it produced none.</summary>
    public string? Summary { get; set; }
    /// <summary>Comma-separated ids of existing notes studylife-ai found similar to this capture
    /// (see EnrichedAt) - null until enrichment runs, or if it found none. Same comma-separated
    /// convention as Tags/UserSettingsEntity.SelectedCourseIds; a note whose id appears here may
    /// since have been deleted - the UI resolves ids against the client's already-loaded notes
    /// list and simply skips any that no longer exist, rather than this needing to be kept in
    /// sync with deletions.</summary>
    public string? RelatedNoteIds { get; set; }
}

/// <summary>
/// Study goal per course: desired completion date + optional note on completion.
/// CourseId is unique - one goal per course, upserted via PUT.
/// </summary>
public class CourseGoalEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int CourseId { get; set; }
    public string CourseName { get; set; } = "";
    public DateTime? TargetDate { get; set; }
    public string? CompletionNote { get; set; }
    public DateTime? CompletedAt { get; set; }
    /// <summary>Final grade, German grading system (1.0 = best, 5.0 = failed).</summary>
    public decimal? Grade { get; set; }
    /// <summary>Comma-separated list of checked-off topic names from CourseCatalog.Topics.</summary>
    public string CompletedTopics { get; set; } = "";
    public string? Tag { get; set; }
}

/// <summary>
/// The last focus timer state ONE device reported - one row per device (sign-in session) of a
/// user, keyed like <see cref="LiveActivityTokenEntity"/> by <see cref="AuthSessionId"/>, so the
/// device's timer and the token of its Live Activity share one device key. Each device runs its
/// own timer; the timers are not synchronized between devices. The client only pushes here on
/// state changes, not every second - see TimerStateDto in StudyLife.Shared. Which row a caller
/// reads and writes (its own device's, or the representative one for a credential that is not a
/// session) is decided in one place, <see cref="StudyLife.Server.Services.DeviceTimers"/>.
/// </summary>
public class TimerStateEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }

    /// <summary>The sign-in session (AuthSessionEntity.Id) of the device whose timer this is.
    /// Null = the "unknown device" timer: the per-user row from before the per-device timers
    /// (migration PerDeviceTimerState), or one created by a credential that is not a session (an
    /// add-on's API key) while the user had no timer at all. At most one such row per user
    /// (filtered unique index); the first device that writes its own timer takes it over (see
    /// DeviceTimers.GetOrCreateForCallerAsync). Deliberately no foreign key, like
    /// <see cref="LiveActivityTokenEntity.AuthSessionId"/>: ending the session deletes the row
    /// through the session-ending path (SessionBoundDeviceData).</summary>
    public int? AuthSessionId { get; set; }

    /// <summary>The study session (StudySessionEntity.Id) the timer runs for - not the device; see
    /// <see cref="AuthSessionId"/> for that.</summary>
    public int? SessionId { get; set; }
    public bool IsRunning { get; set; }
    public bool IsBreak { get; set; }
    public int CurrentRound { get; set; }
    public int TimerModeId { get; set; }
    public DateTime? PhaseEndsAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    /// <summary>Last accepted TimerStateDto.ClientSequence (audit S6), so a stale/out-of-order PUT
    /// (see TimerStateService.SaveAsync) can be detected across separate requests, not just within
    /// one process's memory. Null = no sequence-carrying PUT has ever landed yet (fresh row, or
    /// every PUT so far came from a non-sequence-aware pusher like Home Assistant) - the very
    /// next sequence-carrying PUT is then always accepted (nothing to compare against).</summary>
    public long? LastClientSequence { get; set; }

    /// <summary>
    /// Real optimistic-concurrency token (EF IsConcurrencyToken, see OnModelCreating) - unlike
    /// UserSettingsEntity.Version above, which is deliberately only an app-level precondition.
    /// The difference is who the racing writers are: this row is written by the API AND by the
    /// worker, and the worker (RunLiveActivityPushAsync) holds its read across an outbound APNs
    /// HTTP call that can take seconds. In that window the client can stop/pause the timer,
    /// and the worker's follow-up write would silently resurrect the phase it computed from
    /// the now-stale row. The token guards each device's row on its own: a write to the iPad's
    /// timer never conflicts with the worker advancing the iPhone's. Since worker and web run as separate processes/pods (k8s/05-worker.yaml), no
    /// in-process synchronization can close that window - only a WHERE clause on the row's own
    /// version can, which is exactly what the token adds to every UPDATE.
    ///
    /// Deliberately a plain int rather than a provider-specific rowversion: the repo maintains
    /// migrations for BOTH SQLite and Postgres from ONE model (see StudyLifeDbPostgres), and
    /// `xmin`/`IsRowVersion()` only exists on one of them. StudyLifeDb.BumpConcurrencyTokens
    /// increments it centrally on every modified row, so no write site can forget to.
    /// </summary>
    public int RowVersion { get; set; }
}

/// <summary>
/// Custom study program (POST /api/studyprograms). The built-in
/// study program (CourseCatalog.AppliedAICourses) deliberately has NO DB row - it is
/// represented via UserSettings.ActiveStudyProgramId == null; only
/// user-created programs live here.
/// </summary>
public class StudyProgramEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public string Name { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    /// <summary>
    /// Purely MANUAL completion flag (PUT /api/studyprograms/{id}/completed) - is NEVER
    /// set automatically, not even at 100% ECTS. Completed study programs remain
    /// selectable in the switcher (looking back at their frozen history), they are just
    /// marked there with a checkmark.
    /// </summary>
    public bool IsCompleted { get; set; }
}

/// <summary>
/// Elective group of a custom study program - same semantics as
/// CourseCatalog.GroupEctsQuotas: at most EctsQuota ECTS are credited per group,
/// regardless of how many courses in the group are completed.
/// </summary>
public class CourseGroupEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int StudyProgramId { get; set; }
    public string Name { get; set; } = "";
    public int EctsQuota { get; set; }
}

/// <summary>
/// Course of a custom study program (deliberately not named "Course", to
/// avoid confusion with the static CourseDto catalog). Delivered via
/// GET /api/courses as a CourseDto when the study program is active -
/// the client course grids consume both sources identically. The DTO Id is
/// shifted by StudyProgramCatalog.CustomCourseIdOffset in the process, so it never
/// collides with the built-in catalog's Ids (1-62) - Selected/CompletedCourseIds
/// thus stay unique per study program.
/// </summary>
public class CustomCourseEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int StudyProgramId { get; set; }
    public int Semester { get; set; } = 1;
    public string Name { get; set; } = "";
    public string Code { get; set; } = "";
    public string Color { get; set; } = "#6C5CE7";
    public string Icon { get; set; } = "📚";
    public int Ects { get; set; } = 5;
    /// <summary>FK to CourseGroupEntity. Null = mandatory module without an elective group.</summary>
    public int? CourseGroupId { get; set; }
    /// <summary>Comma-separated topic list (same convention as CourseGoalEntity.CompletedTopics).</summary>
    public string Topics { get; set; } = "";
}

/// <summary>
/// Reusable template for quickly created sessions (POST /api/sessiontemplates), e.g.
/// "Analysis lecture, 90 min, Mondays 10:00". DefaultWeekday/DefaultStartTime are
/// automatically taken from the StartTime of the originating session when the template is
/// created (see Calendar.SessionTemplates.razor.cs) - a pure UI display/suggestion aid, NOT
/// enforced when applied (the day stays whatever the user clicked in the calendar).
/// </summary>
public class SessionTemplateEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public string Name { get; set; } = "";
    public int CourseId { get; set; }
    public string CourseName { get; set; } = "";
    public string CourseColor { get; set; } = "#6C5CE7";
    public int DurationMinutes { get; set; } = 60;
    public string? Topic { get; set; }
    /// <summary>0=Sunday..6=Saturday (System.DayOfWeek values), same convention as UserSettingsEntity.StudyDays.</summary>
    public int? DefaultWeekday { get; set; }
    public TimeSpan? DefaultStartTime { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// Small link/resource collection per course (lecture slides URL, course website, book link, ...),
/// manageable via the setup page. CourseId deliberately does NOT reference a specific
/// course table via FK, but the same shared integer ID space as StudySessionEntity.CourseId
/// and CourseGoalEntity.CourseId - that covers both the built-in catalog (CourseCatalog, Ids
/// 1-62) and custom courses (CustomCourseEntity, Ids starting at StudyProgramCatalog.
/// CustomCourseIdOffset) uniformly, without needing two separate resource tables.
/// </summary>
public class CourseResourceEntity
{
    public int Id { get; set; }
    public int AuthUserId { get; set; }
    public int CourseId { get; set; }
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}
