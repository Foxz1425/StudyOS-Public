// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore.Metadata;
using StudyLife.Server.Data;

namespace StudyLife.Server.Services.Account;

/// <summary>
/// Where each kind of user data appears in the personal data export (GET /api/backup/export,
/// GDPR Art. 15) - the export's counterpart to <see cref="UserDataCatalog"/>, which answers the
/// same question for deletion. Every entity UserDataCatalog counts as user data must be either
/// <see cref="Exported"/> (with the JSON path that carries it) or <see cref="NotExported"/> (with
/// the reason). PersonalDataExportTests fails for an entity in neither list, so a new table of
/// user data cannot ship without a decision about the export.
/// </summary>
public static class PersonalDataExportCatalog
{
    /// <summary>Entity → JSON path (camelCase, dot-separated) in the export document. The test
    /// checks that the path is filled for a fully populated account.</summary>
    public static readonly IReadOnlyDictionary<Type, string> Exported = new Dictionary<Type, string>
    {
        [typeof(StudySessionEntity)] = "sessions",
        [typeof(NoteEntity)] = "notes",
        [typeof(CourseGoalEntity)] = "courseGoals",
        [typeof(CourseResourceEntity)] = "courseResources",
        [typeof(UserSettingsEntity)] = "settings",
        [typeof(StudyProgramEntity)] = "studyPrograms",
        [typeof(CourseGroupEntity)] = "courseGroups",
        [typeof(CustomCourseEntity)] = "customCourses",
        [typeof(SessionTemplateEntity)] = "sessionTemplates",
        [typeof(AuthUserEntity)] = "account.displayName",
        [typeof(PasswordCredentialEntity)] = "account.password",
        [typeof(PasskeyCredentialEntity)] = "account.passkeys",
        [typeof(AuthSessionEntity)] = "account.signInSessions",
        [typeof(RecoveryCodeEntity)] = "account.recoveryCodes",
        [typeof(PushSubscriptionEntity)] = "account.pushDevices",
        // The app's registrations with the push relay: device name, created and last updated, ticket
        // expiry, key id and device reference, never the ticket or the content key. They share the
        // device list with the browsers.
        [typeof(RelayRegistrationEntity)] = "account.pushDevices",
        [typeof(WebhookApiKeyEntity)] = "account.webhookKeys",
        [typeof(ClientApiKeyEntity)] = "account.connectedApps",
        [typeof(OAuthClientEntity)] = "account.registeredApps",
        [typeof(AuthInviteEntity)] = "account.invitesCreated",
        [typeof(TimerStateEntity)] = "account.timerStates",
        [typeof(SentReminderEntity)] = "account.sentNotifications",
        [typeof(TelemetryConsentLogEntity)] = "account.telemetryConsent.history",
        // StudyOS Gaokao plan: the plan itself, its progress evidence and the AI change log are
        // all the user's own study data and are part of the export (and of the importable backup,
        // see BackupExportDto.StudyPlan). AiEndpointEntity is exported as account.aiProvider
        // WITHOUT the encrypted API key - see NotExported for what is left out.
        [typeof(PlanProfileEntity)] = "studyPlan.profiles",
        [typeof(PlanPhaseEntity)] = "studyPlan.phases",
        [typeof(PlanWeekEntity)] = "studyPlan.weeks",
        [typeof(PlanGoalEntity)] = "studyPlan.goals",
        [typeof(PlanSubjectEntity)] = "studyPlan.subjects",
        [typeof(PlanCurriculumItemEntity)] = "studyPlan.curriculumItems",
        [typeof(PlanTimetableEntity)] = "studyPlan.timetables",
        [typeof(PlanTimetableSlotEntity)] = "studyPlan.timetableSlots",
        [typeof(PlanImportEntity)] = "studyPlan.imports",
        [typeof(MasteryRecordEntity)] = "studyPlan.masteryRecords",
        [typeof(ExamResultEntity)] = "studyPlan.examResults",
        [typeof(LessonProgressEntity)] = "studyPlan.lessonProgress",
        [typeof(AiChangeSetEntity)] = "studyPlan.aiChangeSets",
        // V5.0 launch layer: the first-week tasks, the user's Netdisk resource index (links are
        // the user's own data) and the per-day execution mode.
        [typeof(PlanResourceRootEntity)] = "studyPlan.resourceRoots",
        [typeof(PlanResourceAssetEntity)] = "studyPlan.resourceAssets",
        [typeof(PlanLaunchTaskEntity)] = "studyPlan.launchTasks",
        [typeof(PlanTaskAssetEntity)] = "studyPlan.taskAssets",
        [typeof(PlanDayStateEntity)] = "studyPlan.dayStates",
        [typeof(AiEndpointEntity)] = "account.aiProvider",
        // V5.3 AI teaching core: conversations, raw transcript and summaries are the user's data
        // and round-trip through the JSON export/import (BackupDataService remaps their ids).
        [typeof(AiCoachSessionEntity)] = "aiTeaching.sessions",
        [typeof(AiCoachMessageEntity)] = "aiTeaching.messages",
        [typeof(AiTeachingSummaryEntity)] = "aiTeaching.summaries",
        [typeof(CoreOnlyFeedbackRecordEntity)] = "account.coreOnlyFeedback.records",
        [typeof(CoreOnlyFeedbackSubmissionEntity)] = "account.coreOnlyFeedback.submissions",
    };

    /// <summary>User data deliberately left out of the export, each with the reason.</summary>
    public static readonly IReadOnlyDictionary<Type, string> NotExported = new Dictionary<Type, string>
    {
        [typeof(LiveActivityTokenEntity)] =
            "Short-lived ActivityKit push credential of the focus timer on one device (it lives as long as the lock-screen " +
            "card, at most hours) - like the web-push keys of account.pushDevices, which are exported as a device list " +
            "without the credentials (account.liveActivityDevices counts the devices that hold one). The former per-user " +
            "token column was not part of the exported timer state either.",
        [typeof(AiKeyOutboxEntity)] =
            "Delivery queue to the add-ons: a pending row can hold a freshly generated AI key in plaintext, and the rest " +
            "is retry bookkeeping. Whether an AI key exists is exported as account.accessKeys.",
        [typeof(PlanAutoScheduleStateEntity)] =
            "V5.3.4 automatic-schedule runtime state (enabled flag, last check summary and a short-lived run lease). " +
            "It is operational metadata, not study content: the generated sessions/tasks, their change sets and all " +
            "learning records are exported under studyPlan, and the one-time mode can be re-enabled by the user.",
        [typeof(ReminderDeviceAuthorizationEntity)] =
            "D7 reminder background-refresh authorizations (device label/key, times, and a SHA-256 token verifier). " +
            "The verifier is a bearer-credential equivalent and is never exported; the device list and revocation are " +
            "available through /api/reminder-sync/devices, and deleting the account removes the rows.",
    };

    /// <summary>User-data entities with no export decision - must be empty (see the guard test).</summary>
    public static IReadOnlyList<Type> Unclassified(IModel model) =>
        UserDataTypes(model)
            .Where(t => !Exported.ContainsKey(t) && !NotExported.ContainsKey(t))
            .ToList();

    /// <summary>Everything <see cref="UserDataCatalog"/> treats as a user's data: the generic
    /// per-user tables plus the explicitly handled ones.</summary>
    public static IEnumerable<Type> UserDataTypes(IModel model) =>
        UserDataCatalog.PerUserTables(model).Select(t => t.ClrType)
            .Concat(UserDataCatalog.Explicit.Keys.Where(t => model.FindEntityType(t) is not null))
            .Distinct();
}
