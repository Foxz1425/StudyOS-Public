// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao;
using StudyLife.Server.Services.Account;
using StudyLife.Shared;

namespace StudyLife.Server.Services;

/// <summary>
/// The two /api/backup operations that touch the database through EF rather than the SQLite
/// file: the human-readable JSON export, and its counterpart - the full-replace JSON import -
/// plus the LastBackupDownloadAt stamp both raw download endpoints owe.
/// <see cref="BackupController"/> keeps everything that is genuinely transport or
/// authorization: the 501 Postgres gate, the owner check, the uploaded/downloaded file
/// plumbing, and the serialization of the export DTO with the framework's own
/// JsonSerializerOptions. Deliberately named apart from <see cref="DatabaseBackupService"/>,
/// which is the raw-file half (online backup API, integrity_check, staging).
/// </summary>
public interface IBackupDataService
{
    /// <summary>
    /// Updates UserSettingsEntity.LastBackupDownloadAt - shared by both raw download paths, so
    /// each is equally hooked up to the dashboard reminder feature (Index.razor).
    /// </summary>
    Task TouchLastBackupDownloadAsync();

    /// <summary>Builds the personal data export of the current user (the importable "v2"
    /// content plus the account and about blocks); the caller serializes and sends it.</summary>
    Task<PersonalDataExportDto> BuildExportAsync();

    /// <summary>
    /// Imports a JSON export as a FULL REPLACE of the calling user's own data - see
    /// <see cref="BackupDataService.ImportJsonAsync"/> for the id-remapping rules and the
    /// tolerance for unresolvable references. <paramref name="authUserId"/> is the session's
    /// user (the endpoint is [Authorize(SessionOnly)]), needed only for the settings-cache bump.
    /// </summary>
    Task<ServiceResult<BackupImportResponseDto>> ImportJsonAsync(BackupExportDto import, int authUserId);
}

public class BackupDataService(
    StudyLifeDb db,
    SettingsCacheVersion settingsCacheVersion,
    ICurrentUserAccessor currentUser,
    IAccountExportBuilder accountExport,
    IExportAboutBuilder aboutExport) : IBackupDataService
{
    public async Task TouchLastBackupDownloadAsync()
    {
        var settingsEntity = await db.Settings.GetOrCreateAsync(db);
        settingsEntity.LastBackupDownloadAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        await settingsCacheVersion.BumpAsync(settingsEntity.AuthUserId);
    }

    /// <summary>
    /// The personal data export ("export my data", GDPR Art. 15 and 20). Its importable part is
    /// the "v2" format (audit finding M4): every table of study content, serialized with the same
    /// camelCase options as the rest of the API, through the same ToDto projections as the
    /// respective aggregate services (NoteService/CourseGoalService/SessionService/SettingsService/
    /// CourseResourceService/SessionTemplateService) plus three export-only DTOs for the tables
    /// without an id-carrying API DTO (StudyProgramExportDto/CourseGroupExportDto/
    /// CustomCourseExportDto), so the format does not drift from the API beyond what round-tripping
    /// requires. On top of that (2026-11-17 GDPR audit F-9) come the "account" block - sign-in
    /// methods, sessions, devices, consents, keys, apps, invites, timer state; they ARE the user's
    /// personal data even though they are not study content - and the "about" block with the
    /// Art. 15(1) information. Both are read-only: the import binds to BackupExportDto, which
    /// ignores them, so re-importing can never plant a passkey, session or consent.
    /// PersonalDataExportCatalog records, per table, where it appears in this document or why it
    /// does not; secrets (hashes, tokens, push endpoints and keys) never do.
    /// </summary>
    public async Task<PersonalDataExportDto> BuildExportAsync()
    {
        var sessions = await db.Sessions.AsNoTracking()
            .Select(s => SessionService.ToDto(s)).ToListAsync();
        var notes = await db.Notes.AsNoTracking()
            .OrderByDescending(n => n.UpdatedAt)
            .Select(n => NoteService.ToDto(n)).ToListAsync();
        var courseGoals = await db.CourseGoals.AsNoTracking()
            .Select(g => CourseGoalService.ToDto(g)).ToListAsync();
        var courseResources = await db.CourseResources.AsNoTracking()
            .OrderBy(r => r.CreatedAt)
            .Select(r => CourseResourceService.ToDto(r)).ToListAsync();
        var settingsEntity = await db.Settings.AsNoTracking().FirstOrDefaultAsync();
        var settings = SettingsService.ToDto(settingsEntity ?? new UserSettingsEntity());
        var studyPrograms = await db.StudyPrograms.AsNoTracking()
            .OrderBy(p => p.CreatedAt)
            .Select(p => new StudyProgramExportDto
            {
                Id = p.Id,
                Name = p.Name,
                CreatedAt = p.CreatedAt,
                IsCompleted = p.IsCompleted,
            }).ToListAsync();
        var courseGroups = await db.CourseGroups.AsNoTracking()
            .Select(g => new CourseGroupExportDto
            {
                Id = g.Id,
                StudyProgramId = g.StudyProgramId,
                Name = g.Name,
                EctsQuota = g.EctsQuota,
            }).ToListAsync();
        var customCourses = await db.CustomCourses.AsNoTracking()
            .OrderBy(c => c.Semester).ThenBy(c => c.Id)
            .Select(c => new CustomCourseExportDto
            {
                Id = c.Id,
                StudyProgramId = c.StudyProgramId,
                Semester = c.Semester,
                Name = c.Name,
                Code = c.Code,
                Color = c.Color,
                Icon = c.Icon,
                Ects = c.Ects,
                CourseGroupId = c.CourseGroupId,
                Topics = c.Topics,
            }).ToListAsync();
        var sessionTemplates = await db.SessionTemplates.AsNoTracking()
            .OrderBy(t => t.Name)
            .Select(t => SessionTemplateService.ToDto(t)).ToListAsync();

        var studyPlan = await BuildStudyPlanExportAsync(currentUser.AuthUserId);

        var account = await accountExport.BuildAsync(currentUser.AuthUserId);
        // StudyOS AI coach configuration: everything except the encrypted API key (and its masked
        // hint) - see AccountExportDto.AiProvider. The key is a credential and must never be in a
        // downloadable export file.
        var aiEndpoint = await db.AiEndpoints.AsNoTracking().FirstOrDefaultAsync();
        if (aiEndpoint is not null)
        {
            account.AiProvider = new AiProviderExportDto
            {
                BaseUrl = aiEndpoint.BaseUrl,
                Model = aiEndpoint.Model,
                HasApiKey = !string.IsNullOrEmpty(aiEndpoint.ProtectedApiKey),
                Enabled = aiEndpoint.Enabled,
                TimeoutSeconds = aiEndpoint.TimeoutSeconds,
                ConsentGivenAt = aiEndpoint.ConsentGivenAt,
                LastTestAt = aiEndpoint.LastTestAt,
                LastTestStatus = aiEndpoint.LastTestStatus,
                LastTestMessage = aiEndpoint.LastTestMessage,
                TotalPromptTokens = aiEndpoint.TotalPromptTokens,
                TotalCompletionTokens = aiEndpoint.TotalCompletionTokens,
                CreatedAt = aiEndpoint.CreatedAt,
                UpdatedAt = aiEndpoint.UpdatedAt,
            };
        }
        account.CoreOnlyFeedback = new CoreOnlyFeedbackExportDto
        {
            Records = await db.CoreOnlyFeedbackRecords.AsNoTracking()
                .OrderBy(r => r.LessonStartsAtUtc).ThenBy(r => r.LessonId)
                .Select(r => new CoreOnlyFeedbackRecordExportDto
                {
                    LessonId = r.LessonId,
                    PlanVersion = r.PlanVersion,
                    LessonStartsAtUtc = r.LessonStartsAtUtc,
                    LessonEndsAtUtc = r.LessonEndsAtUtc,
                    SubjectId = r.SubjectId,
                    Teacher = r.Teacher,
                    Topic = r.Topic,
                    RegistrationKind = r.RegistrationKind,
                    ActualMinutes = r.ActualMinutes,
                    Completed = r.Completed,
                    CompletedAtUtc = r.CompletedAtUtc,
                    CorrectCount = r.CorrectCount,
                    TotalCount = r.TotalCount,
                    RawScore = r.RawScore,
                    SelfFeedback = r.SelfFeedback,
                    SelfNote = r.SelfNote,
                    Blocker = r.Blocker,
                    VideoResumeSeconds = r.VideoResumeSeconds,
                    Revision = r.Revision,
                    ConfirmedAtUtc = r.ConfirmedAtUtc,
                    UpdatedAtUtc = r.UpdatedAtUtc,
                    LastSubmissionId = r.LastSubmissionId,
                }).ToListAsync(),
            Submissions = await db.CoreOnlyFeedbackSubmissions.AsNoTracking()
                .OrderBy(r => r.RecordedAtUtc).ThenBy(r => r.SubmissionId)
                .Select(r => new CoreOnlyFeedbackSubmissionExportDto
                {
                    SubmissionId = r.SubmissionId,
                    LessonId = r.LessonId,
                    RecordRevision = r.RecordRevision,
                    RecordedAtUtc = r.RecordedAtUtc,
                }).ToListAsync(),
        };

        return new PersonalDataExportDto
        {
            FormatVersion = 2,
            ExportedAt = DateTime.UtcNow,
            AppVersion = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion ?? "dev",
            Sessions = sessions,
            Notes = notes,
            CourseGoals = courseGoals,
            CourseResources = courseResources,
            Settings = settings,
            StudyPrograms = studyPrograms,
            CourseGroups = courseGroups,
            CustomCourses = customCourses,
            SessionTemplates = sessionTemplates,
            StudyPlan = studyPlan,
            AiTeaching = await BuildAiTeachingExportAsync(),
            Account = account,
            About = await aboutExport.BuildAsync(account),
        };
    }

    /// <summary>
    /// The StudyOS Gaokao plan block of the export. Reads every plan table through the normal
    /// (user-filtered) DbSets and projects into <see cref="StudyPlanExportDto"/>, ids included so
    /// the JSON import can rebuild the references. There is no secret in any of these tables.
    /// </summary>
    private async Task<StudyPlanExportDto> BuildStudyPlanExportAsync(int userId)
    {
        var profiles = await db.PlanProfiles.AsNoTracking()
            .OrderBy(p => p.Id)
            .Select(p => new PlanProfileExportDto
            {
                Id = p.Id,
                StudyProgramId = p.StudyProgramId,
                Name = p.Name,
                Timezone = p.Timezone,
                PlannedStart = p.PlannedStart,
                ExamFirstDay = p.ExamFirstDay,
                ExamDateStatus = p.ExamDateStatus,
                TargetScore = p.TargetScore,
                TargetKind = p.TargetKind,
                ReferenceTotalScore = p.ReferenceTotalScore,
                HistoricalRecoveryLow = p.HistoricalRecoveryLow,
                HistoricalRecoveryHigh = p.HistoricalRecoveryHigh,
                StandardWeeklyMinutes = p.StandardWeeklyMinutes,
                LowLoadWeeklyMinutes = p.LowLoadWeeklyMinutes,
                SundayRest = p.SundayRest,
                AvailabilityConfirmed = p.AvailabilityConfirmed,
                AvailabilityNote = p.AvailabilityNote,
                MonthlyCheckpointsJson = p.MonthlyCheckpointsJson,
                RulesJson = p.RulesJson,
                MasteryScaleJson = p.MasteryScaleJson,
                PendingVerificationJson = p.PendingVerificationJson,
                SourceVersion = p.SourceVersion,
                SeedHash = p.SeedHash,
                SeedSchemaVersion = p.SeedSchemaVersion,
                Status = p.Status,
                CreatedAt = p.CreatedAt,
                UpdatedAt = p.UpdatedAt,
            }).ToListAsync();
        var phases = await db.PlanPhases.AsNoTracking()
            .OrderBy(p => p.Id)
            .Select(p => new PlanPhaseExportDto
            {
                Id = p.Id,
                PlanProfileId = p.PlanProfileId,
                Order = p.Order,
                Name = p.Name,
                StartDate = p.StartDate,
                EndDate = p.EndDate,
                Goal = p.Goal,
                Status = p.Status,
            }).ToListAsync();
        var weeks = await db.PlanWeeks.AsNoTracking()
            .OrderBy(w => w.Id)
            .Select(w => new PlanWeekExportDto
            {
                Id = w.Id,
                PlanProfileId = w.PlanProfileId,
                Code = w.Code,
                SourceLabel = w.SourceLabel,
                StartDate = w.StartDate,
                EndDate = w.EndDate,
                Order = w.Order,
                IsBuffer = w.IsBuffer,
            }).ToListAsync();
        var goals = await db.PlanGoals.AsNoTracking()
            .OrderBy(g => g.Id)
            .Select(g => new PlanGoalExportDto
            {
                Id = g.Id,
                PlanWeekId = g.PlanWeekId,
                CourseId = g.CourseId,
                CourseName = g.CourseName,
                TopicScope = g.TopicScope,
                Status = g.Status,
                Mastery = g.Mastery,
                VerifiedLessonIds = g.VerifiedLessonIds,
                Task = g.Task,
                Acceptance = g.Acceptance,
            }).ToListAsync();
        var subjects = await db.PlanSubjects.AsNoTracking()
            .OrderBy(s => s.Id)
            .Select(s => new PlanSubjectExportDto
            {
                Id = s.Id,
                PlanProfileId = s.PlanProfileId,
                CourseId = s.CourseId,
                Name = s.Name,
                TeacherMain = s.TeacherMain,
                TeacherSupplementary = s.TeacherSupplementary,
                Strategy = s.Strategy,
                TeacherStatus = s.TeacherStatus,
                CatalogStatus = s.CatalogStatus,
                WeeklyStandardMinutes = s.WeeklyStandardMinutes,
                WeeklyLowLoadMinutes = s.WeeklyLowLoadMinutes,
                ReferenceScore = s.ReferenceScore,
                TargetJanuary = s.TargetJanuary,
                TargetFebruary = s.TargetFebruary,
                TargetApril = s.TargetApril,
                TargetGaokao = s.TargetGaokao,
                FirstRound = s.FirstRound,
                SecondRound = s.SecondRound,
                Assessment = s.Assessment,
            }).ToListAsync();
        var curriculum = await db.PlanCurriculumItems.AsNoTracking()
            .OrderBy(c => c.Id)
            .Select(c => new PlanCurriculumItemExportDto
            {
                Id = c.Id,
                PlanProfileId = c.PlanProfileId,
                CourseId = c.CourseId,
                ExternalId = c.ExternalId,
                FolderNumber = c.FolderNumber,
                Name = c.Name,
                Usage = c.Usage,
                TargetWeek = c.TargetWeek,
                Status = c.Status,
                VerifiedTotalDurationMinutes = c.VerifiedTotalDurationMinutes,
            }).ToListAsync();
        var timetables = await db.PlanTimetables.AsNoTracking()
            .OrderBy(t => t.Id)
            .Select(t => new PlanTimetableExportDto
            {
                Id = t.Id,
                PlanProfileId = t.PlanProfileId,
                Name = t.Name,
                IsoWeekdays = t.IsoWeekdays,
                StandardMinutes = t.StandardMinutes,
                Note = t.Note,
            }).ToListAsync();
        var slots = await db.PlanTimetableSlots.AsNoTracking()
            .OrderBy(s => s.Id)
            .Select(s => new PlanTimetableSlotExportDto
            {
                Id = s.Id,
                PlanTimetableId = s.PlanTimetableId,
                Order = s.Order,
                Period = s.Period,
                StartTime = s.StartTime,
                EndTime = s.EndTime,
                Minutes = s.Minutes,
                Label = s.Label,
                CourseId = s.CourseId,
                TaskType = s.TaskType,
                Optional = s.Optional,
                CountsTowardStandardLoad = s.CountsTowardStandardLoad,
            }).ToListAsync();
        var imports = await db.PlanImports.AsNoTracking()
            .OrderBy(i => i.Id)
            .Select(i => new PlanImportExportDto
            {
                Id = i.Id,
                PlanProfileId = i.PlanProfileId,
                SeedSchema = i.SeedSchema,
                SeedSchemaVersion = i.SeedSchemaVersion,
                SeedHash = i.SeedHash,
                SourceVersion = i.SourceVersion,
                Status = i.Status,
                SummaryJson = i.SummaryJson,
                ErrorJson = i.ErrorJson,
                CreatedAt = i.CreatedAt,
                AppliedAt = i.AppliedAt,
            }).ToListAsync();
        var mastery = await db.MasteryRecords.AsNoTracking()
            .OrderBy(m => m.Id)
            .Select(m => new MasteryRecordExportDto
            {
                Id = m.Id,
                CourseId = m.CourseId,
                CourseName = m.CourseName,
                Topic = m.Topic,
                Level = m.Level,
                Evidence = m.Evidence,
                CorrectCount = m.CorrectCount,
                TotalCount = m.TotalCount,
                AssessedAt = m.AssessedAt,
                Source = m.Source,
                CreatedAt = m.CreatedAt,
                UpdatedAt = m.UpdatedAt,
            }).ToListAsync();
        var exams = await db.ExamResults.AsNoTracking()
            .OrderBy(e => e.Id)
            .Select(e => new ExamResultExportDto
            {
                Id = e.Id,
                CourseId = e.CourseId,
                CourseName = e.CourseName,
                Name = e.Name,
                ExamDate = e.ExamDate,
                RawScore = e.RawScore,
                ScaledScore = e.ScaledScore,
                Rank = e.Rank,
                PaperDifficulty = e.PaperDifficulty,
                Note = e.Note,
                Source = e.Source,
                CreatedAt = e.CreatedAt,
            }).ToListAsync();
        var lessonProgress = await db.LessonProgress.AsNoTracking()
            .OrderBy(l => l.Id)
            .Select(l => new LessonProgressExportDto
            {
                Id = l.Id,
                CourseId = l.CourseId,
                CurriculumItemId = l.CurriculumItemId,
                ResourceTitle = l.ResourceTitle,
                PositionSeconds = l.PositionSeconds,
                TotalSeconds = l.TotalSeconds,
                IsCompleted = l.IsCompleted,
                CreatedAt = l.CreatedAt,
                UpdatedAt = l.UpdatedAt,
            }).ToListAsync();
        var changeSets = await db.AiChangeSets.AsNoTracking()
            .OrderBy(c => c.Id)
            .Select(c => new AiChangeSetExportDto
            {
                Id = c.Id,
                Kind = c.Kind,
                Status = c.Status,
                Title = c.Title,
                RequestText = c.RequestText,
                Model = c.Model,
                PayloadJson = c.PayloadJson,
                ValidationJson = c.ValidationJson,
                PromptTokens = c.PromptTokens,
                CompletionTokens = c.CompletionTokens,
                CreatedAt = c.CreatedAt,
                AppliedAt = c.AppliedAt,
                RolledBackAt = c.RolledBackAt,
            }).ToListAsync();

        var resourceRoots = await db.PlanResourceRoots.AsNoTracking().OrderBy(r => r.Id)
            .Select(r => new PlanResourceRootExportDto
            {
                Id = r.Id,
                Key = r.Key,
                SubjectId = r.SubjectId,
                DisplayName = r.DisplayName,
                CloudBreadcrumbJson = r.CloudBreadcrumbJson,
                BreadcrumbStatus = r.BreadcrumbStatus,
                FolderUrl = r.FolderUrl,
                BindingState = r.BindingState,
                Note = r.Note,
                UpdatedAt = r.UpdatedAt,
            }).ToListAsync();
        var resourceAssets = await db.PlanResourceAssets.AsNoTracking().OrderBy(a => a.Id)
            .Select(a => new PlanResourceAssetExportDto
            {
                Id = a.Id,
                Key = a.Key,
                RootKey = a.RootKey,
                SubjectId = a.SubjectId,
                DisplayName = a.DisplayName,
                MediaKind = a.MediaKind,
                EvidenceState = a.EvidenceState,
                BindingState = a.BindingState,
                FileUrl = a.FileUrl,
                FolderUrl = a.FolderUrl,
                LocalPath = a.LocalPath,
                FileName = a.FileName,
                ContentType = a.ContentType,
                SizeBytes = a.SizeBytes,
                VerifiedAt = a.VerifiedAt,
                MatchKeywordsJson = a.MatchKeywordsJson,
                FolderHintJson = a.FolderHintJson,
                Note = a.Note,
                UpdatedAt = a.UpdatedAt,
            }).ToListAsync();
        var launchTasks = await db.PlanLaunchTasks.AsNoTracking().OrderBy(t => t.Id)
            .Select(t => new PlanLaunchTaskExportDto
            {
                Id = t.Id,
                TaskKey = t.TaskKey,
                SessionId = t.SessionId,
                SubjectId = t.SubjectId,
                CourseId = t.CourseId,
                TaskType = t.TaskType,
                Instructions = t.Instructions,
                CompletionEvidence = t.CompletionEvidence,
                StarterMinutes = t.StarterMinutes,
                EntryState = t.EntryState,
                AttemptState = t.AttemptState,
                AnswerUnlockedAt = t.AnswerUnlockedAt,
                ActualMinutes = t.ActualMinutes,
                CorrectCount = t.CorrectCount,
                TotalCount = t.TotalCount,
                RawScore = t.RawScore,
                Blocker = t.Blocker,
                VideoResumeSeconds = t.VideoResumeSeconds,
                RunStartedAt = t.RunStartedAt,
                AccumulatedSeconds = t.AccumulatedSeconds,
                CompletedAt = t.CompletedAt,
                UpdatedAt = t.UpdatedAt,
            }).ToListAsync();
        var taskAssets = await db.PlanTaskAssets.AsNoTracking().OrderBy(l => l.Id)
            .Select(l => new PlanTaskAssetExportDto
            {
                Id = l.Id,
                TaskKey = l.TaskKey,
                SessionId = l.SessionId,
                AssetKey = l.AssetKey,
                Role = l.Role,
                SortOrder = l.SortOrder,
                UnlockRule = l.UnlockRule,
            }).ToListAsync();
        var dayStates = await db.PlanDayStates.AsNoTracking().OrderBy(d => d.Date)
            .Select(d => new PlanDayStateExportDto
            {
                Id = d.Id,
                Date = d.Date,
                Mode = d.Mode,
                ShiftMinutes = d.ShiftMinutes,
                Note = d.Note,
                UpdatedAt = d.UpdatedAt,
            }).ToListAsync();

        return new StudyPlanExportDto
        {
            Profiles = profiles,
            Phases = phases,
            Weeks = weeks,
            Goals = goals,
            Subjects = subjects,
            CurriculumItems = curriculum,
            Timetables = timetables,
            TimetableSlots = slots,
            Imports = imports,
            MasteryRecords = mastery,
            ExamResults = exams,
            LessonProgress = lessonProgress,
            AiChangeSets = changeSets,
            ResourceRoots = resourceRoots,
            ResourceAssets = resourceAssets,
            LaunchTasks = launchTasks,
            TaskAssets = taskAssets,
            DayStates = dayStates,
        };
    }


    /// <summary>
    /// How many rows the import stages before flushing them (see InsertInBatchesAsync). The
    /// four id-mapped tables used to do one SaveChangesAsync - i.e. one round trip and, on
    /// SQLite, one WAL commit - PER ROW, which for a multi-year account is tens of thousands of
    /// them. Batching is possible because a single SaveChangesAsync populates the generated Id
    /// of EVERY entity it inserts, not just of one (the notes pass below already relied on
    /// that). 500 is a compromise, not a tuned number: large enough that the per-round-trip
    /// cost stops dominating, small enough that neither the change tracker nor the provider's
    /// parameter batching has to hold a whole 64 MB import's worth of rows at once.
    /// </summary>
    /// <summary>
    /// V5.3 AI teaching data for the export: sessions, the raw transcript and structured
    /// summaries. Ids are included because the import rebuilds every message/summary reference.
    /// No API key or system prompt exists in these tables.
    /// </summary>
    private async Task<AiTeachingExportDto> BuildAiTeachingExportAsync()
    {
        var sessions = await db.AiCoachSessions.AsNoTracking().OrderBy(s => s.Id)
            .Select(s => new AiCoachSessionExportDto
            {
                Id = s.Id,
                RoleId = s.RoleId,
                Title = s.Title,
                TaskKey = s.TaskKey,
                CalendarSessionId = s.CalendarSessionId,
                Topic = s.Topic,
                CreatedAt = s.CreatedAt,
                UpdatedAt = s.UpdatedAt,
                LastMessageAt = s.LastMessageAt,
                MessageCount = s.MessageCount,
                ArchivedAt = s.ArchivedAt,
            }).ToListAsync();
        var messages = await db.AiCoachMessages.AsNoTracking()
            .OrderBy(m => m.AiCoachSessionId).ThenBy(m => m.Sequence)
            .Select(m => new AiCoachMessageExportDto
            {
                Id = m.Id,
                AiCoachSessionId = m.AiCoachSessionId,
                Sequence = m.Sequence,
                Author = m.Author,
                Content = m.Content,
                CreatedAt = m.CreatedAt,
                PromptTokens = m.PromptTokens,
                CompletionTokens = m.CompletionTokens,
                ClientMessageId = m.ClientMessageId,
                Status = m.Status,
                ContextJson = m.ContextJson,
                ProposalJson = m.ProposalJson,
                MasteryJson = m.MasteryJson,
            }).ToListAsync();
        var summaries = await db.AiTeachingSummaries.AsNoTracking().OrderBy(s => s.Id)
            .Select(s => new AiTeachingSummaryExportDto
            {
                Id = s.Id,
                AiCoachSessionId = s.AiCoachSessionId,
                RoleId = s.RoleId,
                SubjectId = s.SubjectId,
                TaskKey = s.TaskKey,
                Topic = s.Topic,
                StudentQuestionsJson = s.StudentQuestionsJson,
                StudentFeedback = s.StudentFeedback,
                StudentNote = s.StudentNote,
                AiWeakPointsJson = s.AiWeakPointsJson,
                AiRecommendationsJson = s.AiRecommendationsJson,
                EvidenceJson = s.EvidenceJson,
                Source = s.Source,
                Model = s.Model,
                LastSummarizedMessageId = s.LastSummarizedMessageId,
                AiGenerationAttemptedAt = s.AiGenerationAttemptedAt,
                CreatedAt = s.CreatedAt,
                UpdatedAt = s.UpdatedAt,
            }).ToListAsync();
        return new AiTeachingExportDto { Sessions = sessions, Messages = messages, Summaries = summaries };
    }

    private const int ImportBatchSize = 500;

    /// <summary>
    /// Inserts <paramref name="rows"/> in <see cref="ImportBatchSize"/>-sized batches, calling
    /// <paramref name="onInserted"/> for each row right after the batch containing it has been
    /// saved - at which point the entity carries its new database id, which is what the
    /// import's id maps are built from. Each saved batch is then detached: nothing later in the
    /// import touches these entities again (only their ids, already copied out), so leaving
    /// them tracked would just make every subsequent SaveChangesAsync of the same import walk
    /// over more and more unchanged rows. Everything still runs inside ImportJsonAsync's single
    /// transaction, so a failure anywhere rolls back every batch that came before it.
    /// </summary>
    private async Task InsertInBatchesAsync<TRow>(
        IReadOnlyList<TRow> rows, Func<TRow, object> selectEntity, Action<TRow>? onInserted = null)
    {
        for (var start = 0; start < rows.Count; start += ImportBatchSize)
        {
            var end = Math.Min(start + ImportBatchSize, rows.Count);
            for (var i = start; i < end; i++) db.Add(selectEntity(rows[i]));
            await db.SaveChangesAsync();
            for (var i = start; i < end; i++)
            {
                onInserted?.Invoke(rows[i]);
                db.Entry(selectEntity(rows[i])).State = EntityState.Detached;
            }
        }
    }

    public async Task<ServiceResult<BackupImportResponseDto>> ImportJsonAsync(BackupExportDto import, int authUserId)
    {
        // 0 = no formatVersion property in the file at all (legacy v1 - handled below by simply
        // leaving the newer collections at their empty-list default). Anything else that isn't
        // the current version is a file this server version doesn't understand.
        if (import.FormatVersion is not (0 or 2))
            return ServiceResult<BackupImportResponseDto>.Invalid($"Unsupported export formatVersion {import.FormatVersion}.");

        var imported = new Dictionary<string, int>();
        var dropped = new Dictionary<string, int>();
        void Drop(string key) => dropped[key] = dropped.GetValueOrDefault(key) + 1;

        const int offset = StudyProgramCatalog.CustomCourseIdOffset;

        await using var transaction = await db.Database.BeginTransactionAsync();

        // ── Full replace: delete every row this user owns in every exported table ───────────
        // (the global query filters in StudyLifeDb.OnModelCreating already scope every one of
        // these DbSets to the caller, so this can never touch another user's data - no
        // IgnoreQueryFilters() anywhere here, unlike DemoSeeder's table-wide wipe). Settings is
        // a singleton-per-user row (unique index on AuthUserId): deleted and freshly re-inserted
        // below like everything else, instead of the usual GetOrCreateAsync upsert.
        // V5.3 AI conversations belong to the user's exported tables. Old files have no
        // AiTeaching block: keep the existing conversations and sanitize dangling anchors after
        // the sessions/plan were rebuilt (ImportAiTeachingAsync is then not called).
        if (import.AiTeaching is not null)
        {
            await db.AiCoachMessages.ExecuteDeleteAsync();
            await db.AiTeachingSummaries.ExecuteDeleteAsync();
            await db.AiCoachSessions.ExecuteDeleteAsync();
        }
        await db.Sessions.ExecuteDeleteAsync();
        // V5.0 launch rows point at sessions by id only (no FK), so they go first to keep the
        // "delete in dependency order" intent readable.
        await db.PlanTaskAssets.ExecuteDeleteAsync();
        await db.PlanLaunchTasks.ExecuteDeleteAsync();
        await db.PlanResourceAssets.ExecuteDeleteAsync();
        await db.PlanResourceRoots.ExecuteDeleteAsync();
        await db.PlanDayStates.ExecuteDeleteAsync();
        await db.Notes.ExecuteDeleteAsync();
        await db.CourseGoals.ExecuteDeleteAsync();
        await db.CourseResources.ExecuteDeleteAsync();
        await db.SessionTemplates.ExecuteDeleteAsync();
        await db.CustomCourses.ExecuteDeleteAsync();
        await db.CourseGroups.ExecuteDeleteAsync();
        await db.StudyPrograms.ExecuteDeleteAsync();
        // The consent state is the user's own answer on this server, never something a file can
        // set (the export does not even carry it) - and it must not vanish with the row either
        // (audit 2026-11-20 S9: telemetry fell back to "never asked" while its log still ended
        // with the old answer, the AI consent disappeared without revoking the key). The five
        // columns are read before the row goes and written back onto the new one.
        var consent = await db.Settings.AsNoTracking()
            .Select(s => new
            {
                s.TelemetryConsent,
                s.TelemetryConsentAt,
                s.TelemetryConsentVersion,
                s.AiConsentGrantedAt,
                s.AiConsentProviderFingerprint,
            })
            .FirstOrDefaultAsync();
        await db.Settings.ExecuteDeleteAsync();

        // ── Study programs ───────────────────────────────────────────────────────────────────
        var programIdMap = new Dictionary<int, int>();
        var programRows = import.StudyPrograms
            .Select(dto => (dto.Id, Entity: new StudyProgramEntity
            {
                Name = dto.Name,
                CreatedAt = dto.CreatedAt,
                IsCompleted = dto.IsCompleted,
            }))
            .ToList();
        await InsertInBatchesAsync(programRows, r => r.Entity, r => programIdMap[r.Id] = r.Entity.Id);
        imported["studyPrograms"] = programIdMap.Count;

        // ── Elective groups ──────────────────────────────────────────────────────────────────
        var groupIdMap = new Dictionary<int, int>();
        var groupRows = new List<(int OldId, CourseGroupEntity Entity)>();
        foreach (var dto in import.CourseGroups)
        {
            if (!programIdMap.TryGetValue(dto.StudyProgramId, out var newProgramId)) { Drop("courseGroups"); continue; }
            groupRows.Add((dto.Id, new CourseGroupEntity { StudyProgramId = newProgramId, Name = dto.Name, EctsQuota = dto.EctsQuota }));
        }
        await InsertInBatchesAsync(groupRows, r => r.Entity, r => groupIdMap[r.OldId] = r.Entity.Id);
        imported["courseGroups"] = groupIdMap.Count;

        // ── Custom courses ───────────────────────────────────────────────────────────────────
        // courseIdMap works in the EXTERNALLY SHIFTED id space (offset + raw id), matching every
        // consumer below (Sessions/CourseGoals/CourseResources/SessionTemplates' CourseId,
        // Settings' id lists) - built-in catalog ids (< offset) never appear here and pass
        // through unchanged wherever referenced, exactly like every other part of the app that
        // resolves a CourseId (no catalog membership check anywhere else either).
        var courseIdMap = new Dictionary<int, int>();
        var customCourseRows = new List<(int OldId, CustomCourseEntity Entity)>();
        foreach (var dto in import.CustomCourses)
        {
            if (!programIdMap.TryGetValue(dto.StudyProgramId, out var newProgramId)) { Drop("customCourses"); continue; }
            int? newGroupId = null;
            if (dto.CourseGroupId.HasValue)
            {
                if (groupIdMap.TryGetValue(dto.CourseGroupId.Value, out var mappedGroupId)) newGroupId = mappedGroupId;
                else Drop("customCourseGroupRefs"); // course still imported, just without its elective group
            }
            var entity = new CustomCourseEntity
            {
                StudyProgramId = newProgramId,
                Semester = dto.Semester,
                Name = dto.Name,
                Code = dto.Code,
                Color = dto.Color,
                Icon = dto.Icon,
                Ects = dto.Ects,
                CourseGroupId = newGroupId,
                Topics = dto.Topics,
            };
            customCourseRows.Add((dto.Id, entity));
        }
        await InsertInBatchesAsync(customCourseRows, r => r.Entity,
            r => courseIdMap[offset + r.OldId] = offset + r.Entity.Id);
        imported["customCourses"] = courseIdMap.Count;

        // Remaps a single externally-shifted-or-built-in CourseId. Built-in ids (< offset) pass
        // through unchanged and unvalidated. A custom id (>= offset) not found in courseIdMap is
        // dangling (dropped above, or simply never existed in the file) -> null.
        int? RemapCourseId(int oldCourseId) =>
            oldCourseId < offset ? oldCourseId : courseIdMap.TryGetValue(oldCourseId, out var v) ? v : null;

        // ── Session templates ────────────────────────────────────────────────────────────────
        var templateRows = new List<SessionTemplateEntity>();
        foreach (var dto in import.SessionTemplates)
        {
            var newCourseId = RemapCourseId(dto.CourseId);
            if (newCourseId is null) { Drop("sessionTemplates"); continue; }
            templateRows.Add(new SessionTemplateEntity
            {
                Name = dto.Name,
                CourseId = newCourseId.Value,
                CourseName = dto.CourseName,
                CourseColor = dto.CourseColor,
                DurationMinutes = dto.DurationMinutes,
                Topic = dto.Topic,
                DefaultWeekday = dto.DefaultWeekday,
                DefaultStartTime = dto.DefaultStartTime,
                CreatedAt = dto.CreatedAt,
            });
        }
        await InsertInBatchesAsync(templateRows, e => e);
        imported["sessionTemplates"] = templateRows.Count;

        // ── Sessions ─────────────────────────────────────────────────────────────────────────
        // sessionIdMap (old StudySessionDto.Id -> new StudySessionEntity.Id) is needed below for
        // Note.SessionId - sessions must exist before notes can reference them.
        var sessionIdMap = new Dictionary<int, int>();
        var sessionRows = new List<(int OldId, StudySessionEntity Entity)>();
        foreach (var dto in import.Sessions)
        {
            var newCourseId = RemapCourseId(dto.CourseId);
            if (newCourseId is null) { Drop("sessions"); continue; }
            var entity = new StudySessionEntity
            {
                CourseId = newCourseId.Value,
                CourseName = dto.CourseName,
                CourseColor = dto.CourseColor,
                StartTime = dto.StartTime,
                EndTime = dto.EndTime,
                Topic = dto.Topic,
                Notes = dto.Notes,
                IsCompleted = dto.IsCompleted,
                TimerModeId = dto.TimerModeId,
                RecurrenceGroupId = dto.RecurrenceGroupId,
            };
            sessionRows.Add((dto.Id, entity));
        }
        await InsertInBatchesAsync(sessionRows, r => r.Entity, r => sessionIdMap[r.OldId] = r.Entity.Id);
        imported["sessions"] = sessionIdMap.Count;

        // ── Notes ────────────────────────────────────────────────────────────────────────────
        // Two passes: RelatedNoteIds references OTHER notes in the same file, whose new ids are
        // only known once EVERY note has been inserted at least once. Deliberately the one pass
        // that does NOT go through InsertInBatchesAsync: the second pass below UPDATEs these
        // same rows, so they have to stay tracked until then - and they were already inserted
        // in one batched SaveChangesAsync before this change, never row by row.
        var noteIdMap = new Dictionary<int, int>();
        var noteEntities = new List<(NoteDto Dto, NoteEntity Entity)>();
        foreach (var dto in import.Notes)
        {
            int? newCourseId = null;
            if (dto.CourseId.HasValue)
            {
                newCourseId = RemapCourseId(dto.CourseId.Value);
                if (newCourseId is null) Drop("noteCourseRefs"); // note kept, just unlinked from the course
            }
            int? newSessionId = null;
            if (dto.SessionId.HasValue)
            {
                if (sessionIdMap.TryGetValue(dto.SessionId.Value, out var mappedSessionId)) newSessionId = mappedSessionId;
                else Drop("noteSessionRefs"); // note kept, just unlinked from the session
            }
            var entity = new NoteEntity
            {
                Title = dto.Title,
                Content = dto.Content,
                CreatedAt = dto.CreatedAt,
                UpdatedAt = dto.UpdatedAt,
                CourseId = newCourseId,
                SessionId = newSessionId,
                IsMarkdown = dto.IsMarkdown,
                // A backup is foreign input: a non-web SourceUrl is dropped, the note kept.
                SourceUrl = WebLinkPolicy.WebLinkOrNull(dto.SourceUrl),
                Tags = dto.Tags,
                Summary = dto.Summary,
                // RelatedNoteIds filled in the second pass below, once every note has an id.
            };
            db.Notes.Add(entity);
            noteEntities.Add((dto, entity));
        }
        await db.SaveChangesAsync();
        foreach (var (dto, entity) in noteEntities) noteIdMap[dto.Id] = entity.Id;

        foreach (var (dto, entity) in noteEntities)
        {
            var remapped = new List<int>();
            foreach (var oldRelatedId in dto.RelatedNoteIds)
            {
                if (noteIdMap.TryGetValue(oldRelatedId, out var newRelatedId)) remapped.Add(newRelatedId);
                else Drop("noteRelatedIds");
            }
            entity.RelatedNoteIds = remapped.Count > 0 ? string.Join(",", remapped) : null;
        }
        await db.SaveChangesAsync();
        imported["notes"] = noteEntities.Count;

        // ── Course goals ─────────────────────────────────────────────────────────────────────
        var goalRows = new List<CourseGoalEntity>();
        foreach (var dto in import.CourseGoals)
        {
            var newCourseId = RemapCourseId(dto.CourseId);
            if (newCourseId is null) { Drop("courseGoals"); continue; }
            goalRows.Add(new CourseGoalEntity
            {
                CourseId = newCourseId.Value,
                CourseName = dto.CourseName,
                TargetDate = dto.TargetDate,
                CompletionNote = dto.CompletionNote,
                CompletedAt = dto.CompletedAt,
                Grade = dto.Grade,
                CompletedTopics = dto.CompletedTopics,
                Tag = dto.Tag,
            });
        }
        await InsertInBatchesAsync(goalRows, e => e);
        imported["courseGoals"] = goalRows.Count;

        // ── Course resources ─────────────────────────────────────────────────────────────────
        var resourceRows = new List<CourseResourceEntity>();
        foreach (var dto in import.CourseResources)
        {
            var newCourseId = RemapCourseId(dto.CourseId);
            if (newCourseId is null) { Drop("courseResources"); continue; }
            resourceRows.Add(new CourseResourceEntity
            {
                CourseId = newCourseId.Value,
                Title = dto.Title,
                Url = dto.Url,
                CreatedAt = dto.CreatedAt,
            });
        }
        await InsertInBatchesAsync(resourceRows, e => e);
        imported["courseResources"] = resourceRows.Count;

        // ── Settings (singleton row) ─────────────────────────────────────────────────────────
        var selectedCourseIds = new List<int>();
        foreach (var oldId in import.Settings.SelectedCourseIds)
        {
            if (RemapCourseId(oldId) is int v) selectedCourseIds.Add(v);
            else Drop("settingsSelectedCourseIds");
        }
        var completedCourseIds = new List<int>();
        foreach (var oldId in import.Settings.CompletedCourseIds)
        {
            if (RemapCourseId(oldId) is int v) completedCourseIds.Add(v);
            else Drop("settingsCompletedCourseIds");
        }
        int? newActiveStudyProgramId = null;
        if (import.Settings.ActiveStudyProgramId.HasValue)
        {
            if (programIdMap.TryGetValue(import.Settings.ActiveStudyProgramId.Value, out var mappedProgramId))
                newActiveStudyProgramId = mappedProgramId;
            else
                // Falls back to the built-in program (null), same as when an active program is
                // deleted elsewhere (StudyProgramService.DeleteAsync).
                Drop("settingsActiveStudyProgramRef");
        }
        db.Settings.Add(new UserSettingsEntity
        {
            SelectedCourseIds = string.Join(",", selectedCourseIds),
            CompletedCourseIds = string.Join(",", completedCourseIds),
            Theme = import.Settings.Theme,
            AccentColor = import.Settings.AccentColor,
            AutoSwitchFocus = import.Settings.AutoSwitchFocus,
            AutoSwitchMinutesBefore = import.Settings.AutoSwitchMinutesBefore,
            MotivationalStyle = MotivationalStyles.Canonical(import.Settings.MotivationalStyle),
            SessionReminderMinutes = import.Settings.SessionReminderMinutes,
            CourseGoalReminderDays = import.Settings.CourseGoalReminderDays,
            InactivityThresholdDays = import.Settings.InactivityThresholdDays,
            StudyWindowStartHour = import.Settings.StudyWindowStartHour,
            StudyWindowEndHour = import.Settings.StudyWindowEndHour,
            StudyDays = import.Settings.StudyDays,
            TargetGraduationDate = import.Settings.TargetGraduationDate,
            CustomTimerModes = import.Settings.CustomTimerModes,
            WeeklyGoalMinHours = import.Settings.WeeklyGoalMinHours,
            WeeklyGoalMaxHours = import.Settings.WeeklyGoalMaxHours,
            MonthlyGoalMinHours = import.Settings.MonthlyGoalMinHours,
            MonthlyGoalMaxHours = import.Settings.MonthlyGoalMaxHours,
            PlanStartTime = import.Settings.PlanStartTime,
            PlanEndTime = import.Settings.PlanEndTime,
            PlanNormalDayMinutes = import.Settings.PlanNormalDayMinutes,
            PlanWeeklyMinutes = import.Settings.PlanWeeklyMinutes,
            SessionRemindersEnabled = import.Settings.SessionRemindersEnabled,
            CourseGoalRemindersEnabled = import.Settings.CourseGoalRemindersEnabled,
            InactivityRemindersEnabled = import.Settings.InactivityRemindersEnabled,
            AchievementNotificationsEnabled = import.Settings.AchievementNotificationsEnabled,
            WeeklyReportEnabled = import.Settings.WeeklyReportEnabled,
            DailyMotivationEnabled = import.Settings.DailyMotivationEnabled,
            PerCourseInactivityRemindersEnabled = import.Settings.PerCourseInactivityRemindersEnabled,
            StreakRiskRemindersEnabled = import.Settings.StreakRiskRemindersEnabled,
            WeeklyGoalNudgeEnabled = import.Settings.WeeklyGoalNudgeEnabled,
            CourseAlmostDoneRemindersEnabled = import.Settings.CourseAlmostDoneRemindersEnabled,
            BestStudyTimeRemindersEnabled = import.Settings.BestStudyTimeRemindersEnabled,
            ComebackNudgeEnabled = import.Settings.ComebackNudgeEnabled,
            NewRecordNotificationsEnabled = import.Settings.NewRecordNotificationsEnabled,
            MonthlyReportEnabled = import.Settings.MonthlyReportEnabled,
            // LastBackupDownloadAt/ProgressShareEnabled/ProgressShareToken deliberately NOT
            // carried over - same "not part of the normal settings write path" rationale as
            // SettingsService.SaveAsync (see UserSettingsEntity): a fresh import shouldn't
            // silently re-activate a public progress-share link or backdate the reminder.
            ActiveStudyProgramId = newActiveStudyProgramId,
            TelemetryConsent = consent?.TelemetryConsent,
            TelemetryConsentAt = consent?.TelemetryConsentAt,
            TelemetryConsentVersion = consent?.TelemetryConsentVersion,
            AiConsentGrantedAt = consent?.AiConsentGrantedAt,
            AiConsentProviderFingerprint = consent?.AiConsentProviderFingerprint,
            // Round-trips like any other setting, but only a code the server knows: a hand-edited
            // or newer-version file must not park an unsupported value in the column that
            // decides the language of every push text (the client reports its own on next start).
            Language = SupportedLanguages.IsSupported(import.Settings.Language) ? import.Settings.Language : null,
        });
        await db.SaveChangesAsync();
        imported["settings"] = 1;

        // ── StudyOS Gaokao plan content ────────────────────────────────────────────────────────
        // Files written by current versions carry the StudyPlan block and are restored as a full
        // replace (same semantics as the study content above). Older files have no such block:
        // they leave the existing plan in place, but its course ids still point at the custom
        // courses that were just re-created with new ids - so re-point them.
        if (import.StudyPlan is null)
        {
            await RemapPlanCourseIdsAsync(courseIdMap);
        }
        else
        {
            foreach (var (key, count) in await ImportStudyPlanAsync(import.StudyPlan, programIdMap, courseIdMap, sessionIdMap))
                imported[key] = count;
        }

        // V5.3 AI teaching block. With a block: rebuild sessions/messages/summaries and remap
        // every session/message/calendar/task reference. Without one (legacy file): keep the
        // existing conversations, but clear anchors that no longer resolve after the replace.
        if (import.AiTeaching is not null)
        {
            foreach (var (key, count) in await ImportAiTeachingAsync(import.AiTeaching, sessionIdMap))
                imported[key] = count;
        }
        else
        {
            await SanitizeDanglingAiReferencesAsync();
        }

        await settingsCacheVersion.BumpAsync(authUserId);
        await transaction.CommitAsync();

        return ServiceResult<BackupImportResponseDto>.Success(
            new BackupImportResponseDto { Imported = imported, Dropped = dropped });
    }

    /// <summary>
    /// Rebuilds the V5.3 AI teaching block. The import keeps the exported ids only long enough to
    /// remap references: session ids map old→new, message ids map old→new, calendar anchors map
    /// through the imported sessions, and a task key survives only when the imported plan still
    /// contains it. MessageSequence is renumbered per session so a hand-edited file cannot violate
    /// the unique index; a stale 'processing' row is restored as failed.
    /// </summary>
    private async Task<Dictionary<string, int>> ImportAiTeachingAsync(
        AiTeachingExportDto ai, IReadOnlyDictionary<int, int> sessionIdMap)
    {
        var imported = new Dictionary<string, int>();
        var validTaskKeys = await db.PlanLaunchTasks.Select(t => t.TaskKey).ToHashSetAsync(StringComparer.Ordinal);

        var sessionMap = new Dictionary<int, int>();
        var sessionRows = new List<(int OldId, AiCoachSessionEntity Entity)>();
        foreach (var dto in ai.Sessions)
        {
            if (AiCoachRoleCatalog.Find(dto.RoleId) is null) continue;
            var calendarId = dto.CalendarSessionId is int oldCalendar
                             && sessionIdMap.TryGetValue(oldCalendar, out var newCalendar)
                ? newCalendar : (int?)null;
            var taskKey = !string.IsNullOrWhiteSpace(dto.TaskKey) && validTaskKeys.Contains(dto.TaskKey)
                ? dto.TaskKey : null;
            sessionRows.Add((dto.Id, new AiCoachSessionEntity
            {
                RoleId = dto.RoleId,
                Title = dto.Title,
                TaskKey = taskKey,
                CalendarSessionId = calendarId,
                Topic = dto.Topic,
                CreatedAt = dto.CreatedAt,
                UpdatedAt = dto.UpdatedAt,
                LastMessageAt = dto.LastMessageAt,
                MessageCount = 0,
                ArchivedAt = dto.ArchivedAt,
            }));
        }
        await InsertInBatchesAsync(sessionRows, r => r.Entity, r => sessionMap[r.OldId] = r.Entity.Id);
        imported["aiCoachSessions"] = sessionMap.Count;

        var messageMap = new Dictionary<int, int>();
        var messageRows = new List<(int OldId, AiCoachMessageEntity Entity)>();
        var sequenceBySession = new Dictionary<int, int>();
        foreach (var dto in ai.Messages)
        {
            if (!sessionMap.TryGetValue(dto.AiCoachSessionId, out var newSessionId)) continue;
            var sequence = sequenceBySession.GetValueOrDefault(newSessionId) + 1;
            sequenceBySession[newSessionId] = sequence;
            var status = dto.Author == "assistant"
                ? "completed"
                : dto.Status == "completed" ? "completed" : "failed";
            messageRows.Add((dto.Id, new AiCoachMessageEntity
            {
                AiCoachSessionId = newSessionId,
                Sequence = sequence,
                Author = dto.Author == "assistant" ? "assistant" : "user",
                Content = dto.Content,
                CreatedAt = dto.CreatedAt,
                PromptTokens = dto.PromptTokens,
                CompletionTokens = dto.CompletionTokens,
                ClientMessageId = dto.ClientMessageId,
                Status = status,
                ProcessingStartedAt = null,
                ContextJson = dto.ContextJson,
                ProposalJson = dto.ProposalJson,
                MasteryJson = dto.MasteryJson,
            }));
        }
        await InsertInBatchesAsync(messageRows, r => r.Entity, r => messageMap[r.OldId] = r.Entity.Id);
        imported["aiCoachMessages"] = messageMap.Count;

        var summaryRows = new List<AiTeachingSummaryEntity>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dto in ai.Summaries)
        {
            if (!sessionMap.TryGetValue(dto.AiCoachSessionId, out var newSessionId)) continue;
            var taskKey = !string.IsNullOrWhiteSpace(dto.TaskKey) && validTaskKeys.Contains(dto.TaskKey)
                ? dto.TaskKey : null;
            var idempotencyKey = $"{newSessionId}:{taskKey ?? ""}";
            if (!seenKeys.Add(idempotencyKey)) continue;
            summaryRows.Add(new AiTeachingSummaryEntity
            {
                AiCoachSessionId = newSessionId,
                IdempotencyKey = idempotencyKey,
                RoleId = dto.RoleId,
                SubjectId = dto.SubjectId,
                TaskKey = taskKey,
                Topic = dto.Topic,
                StudentQuestionsJson = dto.StudentQuestionsJson,
                StudentFeedback = dto.StudentFeedback,
                StudentNote = dto.StudentNote,
                AiWeakPointsJson = dto.AiWeakPointsJson,
                AiRecommendationsJson = dto.AiRecommendationsJson,
                EvidenceJson = dto.EvidenceJson,
                Source = dto.Source is "ai" or "fallback" ? dto.Source : "fallback",
                Model = dto.Model,
                LastSummarizedMessageId = dto.LastSummarizedMessageId is int oldMessage
                                          && messageMap.TryGetValue(oldMessage, out var newMessage)
                    ? newMessage : (int?)null,
                AiGenerationAttemptedAt = dto.AiGenerationAttemptedAt,
                CreatedAt = dto.CreatedAt,
                UpdatedAt = dto.UpdatedAt,
            });
        }
        await InsertInBatchesAsync(summaryRows, e => e);
        imported["aiTeachingSummaries"] = summaryRows.Count;

        // Recompute the derived counters from the restored transcript.
        var newSessionIds = sessionMap.Values.ToList();
        if (newSessionIds.Count > 0)
        {
            var counts = await db.AiCoachMessages
                .Where(m => newSessionIds.Contains(m.AiCoachSessionId))
                .GroupBy(m => m.AiCoachSessionId)
                .Select(g => new { SessionId = g.Key, Count = g.Count(), Last = g.Max(m => m.CreatedAt) })
                .ToListAsync();
            var countsBySession = counts.ToDictionary(c => c.SessionId);
            var sessions = await db.AiCoachSessions.Where(s => newSessionIds.Contains(s.Id)).ToListAsync();
            foreach (var session in sessions)
            {
                var stats = countsBySession.GetValueOrDefault(session.Id);
                session.MessageCount = stats?.Count ?? 0;
                if (stats is not null && (session.LastMessageAt is null || stats.Last > session.LastMessageAt))
                    session.LastMessageAt = stats.Last;
            }
            await db.SaveChangesAsync();
        }
        return imported;
    }

    /// <summary>
    /// Legacy backup without an AiTeaching block: the sessions/plan were replaced, so clear only
    /// the anchors that no longer resolve. Conversations and summaries themselves are preserved
    /// (they are the user's data and simply absent from old files). Stale processing claims are
    /// downgraded so a restored row can never block a new turn.
    /// </summary>
    private async Task SanitizeDanglingAiReferencesAsync()
    {
        var validSessionIds = await db.Sessions.Select(s => s.Id).ToHashSetAsync();
        var validTaskKeys = await db.PlanLaunchTasks.Select(t => t.TaskKey).ToHashSetAsync(StringComparer.Ordinal);
        var changed = false;
        var sessions = await db.AiCoachSessions.ToListAsync();
        foreach (var session in sessions)
        {
            if (session.CalendarSessionId is int calendarId && !validSessionIds.Contains(calendarId))
            {
                session.CalendarSessionId = null;
                changed = true;
            }
            if (session.TaskKey is not null && !validTaskKeys.Contains(session.TaskKey))
            {
                session.TaskKey = null;
                changed = true;
            }
        }
        var summaries = await db.AiTeachingSummaries.ToListAsync();
        foreach (var summary in summaries)
        {
            if (summary.TaskKey is not null && !validTaskKeys.Contains(summary.TaskKey))
            {
                summary.TaskKey = null;
                changed = true;
            }
            if (summary.Source == "processing")
            {
                summary.Source = "fallback";
                changed = true;
            }
        }
        var processingMessages = await db.AiCoachMessages
            .Where(m => m.Status == "processing").ToListAsync();
        foreach (var message in processingMessages)
        {
            message.Status = "failed";
            message.ProcessingStartedAt = null;
            changed = true;
        }
        if (changed) await db.SaveChangesAsync();
    }

    /// <summary>
    /// Legacy export without the StudyPlan block: keep the existing plan, but re-point its course
    /// references at the custom courses the import just re-created (their ids shift on every
    /// import because they are auto-incremented). Tables without a course reference are untouched.
    /// </summary>
    private async Task RemapPlanCourseIdsAsync(IReadOnlyDictionary<int, int> courseIdMap)
    {
        if (courseIdMap.Count == 0) return;
        foreach (var (oldId, newId) in courseIdMap)
        {
            await db.PlanSubjects.Where(s => s.CourseId == oldId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.CourseId, newId));
            await db.PlanGoals.Where(g => g.CourseId == oldId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.CourseId, newId));
            await db.PlanCurriculumItems.Where(c => c.CourseId == oldId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.CourseId, newId));
            await db.PlanTimetableSlots.Where(s => s.CourseId == oldId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.CourseId, (int?)newId));
            await db.MasteryRecords.Where(m => m.CourseId == oldId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.CourseId, newId));
            await db.ExamResults.Where(e => e.CourseId == oldId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.CourseId, (int?)newId));
            await db.LessonProgress.Where(l => l.CourseId == oldId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.CourseId, newId));
        }
    }

    /// <summary>
    /// Full-replace restore of the plan block: deletes the caller's plan rows and re-inserts them
    /// with the file's own ids remapped (profile → phases/weeks/subjects/curriculum/timetables,
    /// week → goals, timetable → slots, curriculum item → lesson progress, course ids remapped by
    /// the caller, change set ids re-pointed in the sessions' RecurrenceGroupId). Runs inside the
    /// import's single transaction - a failure anywhere rolls back the whole restore.
    /// </summary>
    private async Task<Dictionary<string, int>> ImportStudyPlanAsync(
        StudyPlanExportDto plan,
        IReadOnlyDictionary<int, int> programIdMap,
        IReadOnlyDictionary<int, int> courseIdMap,
        IReadOnlyDictionary<int, int> sessionIdMap)
    {
        const int offset = StudyProgramCatalog.CustomCourseIdOffset;
        int? RemapCourse(int oldCourseId) =>
            oldCourseId < offset ? oldCourseId
            : courseIdMap.TryGetValue(oldCourseId, out var mapped) ? mapped : null;

        // Delete rows in dependency order (the model declares no FKs, but keeping the order makes
        // the intent obvious and stays correct if relationships are added later).
        await db.PlanTimetableSlots.ExecuteDeleteAsync();
        await db.PlanTimetables.ExecuteDeleteAsync();
        await db.PlanGoals.ExecuteDeleteAsync();
        await db.PlanWeeks.ExecuteDeleteAsync();
        await db.PlanPhases.ExecuteDeleteAsync();
        await db.PlanCurriculumItems.ExecuteDeleteAsync();
        await db.PlanSubjects.ExecuteDeleteAsync();
        await db.PlanImports.ExecuteDeleteAsync();
        await db.PlanProfiles.ExecuteDeleteAsync();
        await db.MasteryRecords.ExecuteDeleteAsync();
        await db.ExamResults.ExecuteDeleteAsync();
        await db.LessonProgress.ExecuteDeleteAsync();
        await db.AiChangeSets.ExecuteDeleteAsync();
        // V5.0 launch layer: resources + tasks + day modes are part of the plan block.
        await db.PlanTaskAssets.ExecuteDeleteAsync();
        await db.PlanLaunchTasks.ExecuteDeleteAsync();
        await db.PlanResourceAssets.ExecuteDeleteAsync();
        await db.PlanResourceRoots.ExecuteDeleteAsync();
        await db.PlanDayStates.ExecuteDeleteAsync();

        var imported = new Dictionary<string, int>();

        // ── Profiles ─────────────────────────────────────────────────────────────────────────
        var profileIdMap = new Dictionary<int, int>();
        var profileRows = new List<(int OldId, PlanProfileEntity Entity)>();
        foreach (var dto in plan.Profiles)
        {
            if (!programIdMap.TryGetValue(dto.StudyProgramId, out var newProgramId)) continue;
            profileRows.Add((dto.Id, new PlanProfileEntity
            {
                StudyProgramId = newProgramId,
                Name = dto.Name,
                Timezone = dto.Timezone,
                PlannedStart = dto.PlannedStart,
                ExamFirstDay = dto.ExamFirstDay,
                ExamDateStatus = dto.ExamDateStatus,
                TargetScore = dto.TargetScore,
                TargetKind = dto.TargetKind,
                ReferenceTotalScore = dto.ReferenceTotalScore,
                HistoricalRecoveryLow = dto.HistoricalRecoveryLow,
                HistoricalRecoveryHigh = dto.HistoricalRecoveryHigh,
                StandardWeeklyMinutes = dto.StandardWeeklyMinutes,
                LowLoadWeeklyMinutes = dto.LowLoadWeeklyMinutes,
                SundayRest = dto.SundayRest,
                AvailabilityConfirmed = dto.AvailabilityConfirmed,
                AvailabilityNote = dto.AvailabilityNote,
                MonthlyCheckpointsJson = dto.MonthlyCheckpointsJson,
                RulesJson = dto.RulesJson,
                MasteryScaleJson = dto.MasteryScaleJson,
                PendingVerificationJson = dto.PendingVerificationJson,
                SourceVersion = dto.SourceVersion,
                SeedHash = dto.SeedHash,
                SeedSchemaVersion = dto.SeedSchemaVersion,
                Status = dto.Status,
                CreatedAt = dto.CreatedAt,
                UpdatedAt = dto.UpdatedAt,
            }));
        }
        await InsertInBatchesAsync(profileRows, r => r.Entity, r => profileIdMap[r.OldId] = r.Entity.Id);
        imported["studyPlanProfiles"] = profileIdMap.Count;

        // ── Phases ──────────────────────────────────────────────────────────────────────────
        var phaseRows = new List<PlanPhaseEntity>();
        foreach (var dto in plan.Phases)
        {
            if (!profileIdMap.TryGetValue(dto.PlanProfileId, out var newProfileId)) continue;
            phaseRows.Add(new PlanPhaseEntity
            {
                PlanProfileId = newProfileId,
                Order = dto.Order,
                Name = dto.Name,
                StartDate = dto.StartDate,
                EndDate = dto.EndDate,
                Goal = dto.Goal,
                Status = dto.Status,
            });
        }
        await InsertInBatchesAsync(phaseRows, e => e);
        imported["studyPlanPhases"] = phaseRows.Count;

        // ── Weeks ───────────────────────────────────────────────────────────────────────────
        var weekIdMap = new Dictionary<int, int>();
        var weekRows = new List<(int OldId, PlanWeekEntity Entity)>();
        foreach (var dto in plan.Weeks)
        {
            if (!profileIdMap.TryGetValue(dto.PlanProfileId, out var newProfileId)) continue;
            weekRows.Add((dto.Id, new PlanWeekEntity
            {
                PlanProfileId = newProfileId,
                Code = dto.Code,
                SourceLabel = dto.SourceLabel,
                StartDate = dto.StartDate,
                EndDate = dto.EndDate,
                Order = dto.Order,
                IsBuffer = dto.IsBuffer,
            }));
        }
        await InsertInBatchesAsync(weekRows, r => r.Entity, r => weekIdMap[r.OldId] = r.Entity.Id);
        imported["studyPlanWeeks"] = weekIdMap.Count;

        // ── Goals ───────────────────────────────────────────────────────────────────────────
        var goalRows = new List<PlanGoalEntity>();
        foreach (var dto in plan.Goals)
        {
            if (!weekIdMap.TryGetValue(dto.PlanWeekId, out var newWeekId)) continue;
            var newCourseId = RemapCourse(dto.CourseId);
            if (newCourseId is null) continue;
            goalRows.Add(new PlanGoalEntity
            {
                PlanWeekId = newWeekId,
                CourseId = newCourseId.Value,
                CourseName = dto.CourseName,
                TopicScope = dto.TopicScope,
                Status = dto.Status,
                Mastery = dto.Mastery,
                VerifiedLessonIds = dto.VerifiedLessonIds,
                Task = dto.Task,
                Acceptance = dto.Acceptance,
            });
        }
        await InsertInBatchesAsync(goalRows, e => e);
        imported["studyPlanGoals"] = goalRows.Count;

        // ── Subjects ────────────────────────────────────────────────────────────────────────
        var subjectRows = new List<PlanSubjectEntity>();
        foreach (var dto in plan.Subjects)
        {
            if (!profileIdMap.TryGetValue(dto.PlanProfileId, out var newProfileId)) continue;
            var newCourseId = RemapCourse(dto.CourseId);
            if (newCourseId is null) continue;
            subjectRows.Add(new PlanSubjectEntity
            {
                PlanProfileId = newProfileId,
                CourseId = newCourseId.Value,
                Name = dto.Name,
                TeacherMain = dto.TeacherMain,
                TeacherSupplementary = dto.TeacherSupplementary,
                Strategy = dto.Strategy,
                TeacherStatus = dto.TeacherStatus,
                CatalogStatus = dto.CatalogStatus,
                WeeklyStandardMinutes = dto.WeeklyStandardMinutes,
                WeeklyLowLoadMinutes = dto.WeeklyLowLoadMinutes,
                ReferenceScore = dto.ReferenceScore,
                TargetJanuary = dto.TargetJanuary,
                TargetFebruary = dto.TargetFebruary,
                TargetApril = dto.TargetApril,
                TargetGaokao = dto.TargetGaokao,
                FirstRound = dto.FirstRound,
                SecondRound = dto.SecondRound,
                Assessment = dto.Assessment,
            });
        }
        await InsertInBatchesAsync(subjectRows, e => e);
        imported["studyPlanSubjects"] = subjectRows.Count;

        // ── Curriculum items ────────────────────────────────────────────────────────────────
        var curriculumIdMap = new Dictionary<int, int>();
        var curriculumRows = new List<(int OldId, PlanCurriculumItemEntity Entity)>();
        foreach (var dto in plan.CurriculumItems)
        {
            if (!profileIdMap.TryGetValue(dto.PlanProfileId, out var newProfileId)) continue;
            var newCourseId = RemapCourse(dto.CourseId);
            if (newCourseId is null) continue;
            curriculumRows.Add((dto.Id, new PlanCurriculumItemEntity
            {
                PlanProfileId = newProfileId,
                CourseId = newCourseId.Value,
                ExternalId = dto.ExternalId,
                FolderNumber = dto.FolderNumber,
                Name = dto.Name,
                Usage = dto.Usage,
                TargetWeek = dto.TargetWeek,
                Status = dto.Status,
                VerifiedTotalDurationMinutes = dto.VerifiedTotalDurationMinutes,
            }));
        }
        await InsertInBatchesAsync(curriculumRows, r => r.Entity, r => curriculumIdMap[r.OldId] = r.Entity.Id);
        imported["studyPlanCurriculumItems"] = curriculumIdMap.Count;

        // ── Timetables and slots ─────────────────────────────────────────────────────────────
        var timetableIdMap = new Dictionary<int, int>();
        var timetableRows = new List<(int OldId, PlanTimetableEntity Entity)>();
        foreach (var dto in plan.Timetables)
        {
            if (!profileIdMap.TryGetValue(dto.PlanProfileId, out var newProfileId)) continue;
            timetableRows.Add((dto.Id, new PlanTimetableEntity
            {
                PlanProfileId = newProfileId,
                Name = dto.Name,
                IsoWeekdays = dto.IsoWeekdays,
                StandardMinutes = dto.StandardMinutes,
                Note = dto.Note,
            }));
        }
        await InsertInBatchesAsync(timetableRows, r => r.Entity, r => timetableIdMap[r.OldId] = r.Entity.Id);
        imported["studyPlanTimetables"] = timetableIdMap.Count;

        var slotRows = new List<PlanTimetableSlotEntity>();
        foreach (var dto in plan.TimetableSlots)
        {
            if (!timetableIdMap.TryGetValue(dto.PlanTimetableId, out var newTimetableId)) continue;
            int? newCourseId = null;
            if (dto.CourseId is int slotCourseId) newCourseId = RemapCourse(slotCourseId);
            slotRows.Add(new PlanTimetableSlotEntity
            {
                PlanTimetableId = newTimetableId,
                Order = dto.Order,
                Period = dto.Period,
                StartTime = dto.StartTime,
                EndTime = dto.EndTime,
                Minutes = dto.Minutes,
                Label = dto.Label,
                CourseId = newCourseId,
                TaskType = dto.TaskType,
                Optional = dto.Optional,
                CountsTowardStandardLoad = dto.CountsTowardStandardLoad,
            });
        }
        await InsertInBatchesAsync(slotRows, e => e);
        imported["studyPlanTimetableSlots"] = slotRows.Count;

        // ── Import audit rows ───────────────────────────────────────────────────────────────
        var importRows = new List<PlanImportEntity>();
        foreach (var dto in plan.Imports)
        {
            int? newProfileId = null;
            if (dto.PlanProfileId is int oldProfileId && profileIdMap.TryGetValue(oldProfileId, out var mapped))
                newProfileId = mapped;
            importRows.Add(new PlanImportEntity
            {
                PlanProfileId = newProfileId,
                SeedSchema = dto.SeedSchema,
                SeedSchemaVersion = dto.SeedSchemaVersion,
                SeedHash = dto.SeedHash,
                SourceVersion = dto.SourceVersion,
                Status = dto.Status,
                SummaryJson = dto.SummaryJson,
                ErrorJson = dto.ErrorJson,
                CreatedAt = dto.CreatedAt,
                AppliedAt = dto.AppliedAt,
            });
        }
        await InsertInBatchesAsync(importRows, e => e);
        imported["studyPlanImports"] = importRows.Count;

        // ── Mastery records ─────────────────────────────────────────────────────────────────
        var masteryRows = new List<MasteryRecordEntity>();
        foreach (var dto in plan.MasteryRecords)
        {
            var newCourseId = RemapCourse(dto.CourseId);
            if (newCourseId is null) continue;
            masteryRows.Add(new MasteryRecordEntity
            {
                CourseId = newCourseId.Value,
                CourseName = dto.CourseName,
                Topic = dto.Topic,
                Level = dto.Level,
                Evidence = dto.Evidence,
                CorrectCount = dto.CorrectCount,
                TotalCount = dto.TotalCount,
                AssessedAt = dto.AssessedAt,
                Source = dto.Source,
                CreatedAt = dto.CreatedAt,
                UpdatedAt = dto.UpdatedAt,
            });
        }
        await InsertInBatchesAsync(masteryRows, e => e);
        imported["studyPlanMasteryRecords"] = masteryRows.Count;

        // ── Exam results ────────────────────────────────────────────────────────────────────
        var examRows = new List<ExamResultEntity>();
        foreach (var dto in plan.ExamResults)
        {
            int? newCourseId = null;
            if (dto.CourseId is int examCourseId) newCourseId = RemapCourse(examCourseId);
            examRows.Add(new ExamResultEntity
            {
                CourseId = newCourseId,
                CourseName = dto.CourseName,
                Name = dto.Name,
                ExamDate = dto.ExamDate,
                RawScore = dto.RawScore,
                ScaledScore = dto.ScaledScore,
                Rank = dto.Rank,
                PaperDifficulty = dto.PaperDifficulty,
                Note = dto.Note,
                Source = dto.Source,
                CreatedAt = dto.CreatedAt,
            });
        }
        await InsertInBatchesAsync(examRows, e => e);
        imported["studyPlanExamResults"] = examRows.Count;

        // ── Lesson progress ─────────────────────────────────────────────────────────────────
        var lessonRows = new List<LessonProgressEntity>();
        foreach (var dto in plan.LessonProgress)
        {
            var newCourseId = RemapCourse(dto.CourseId);
            if (newCourseId is null) continue;
            int? newCurriculumItemId = null;
            if (dto.CurriculumItemId is int oldItemId && curriculumIdMap.TryGetValue(oldItemId, out var mappedItemId))
                newCurriculumItemId = mappedItemId;
            lessonRows.Add(new LessonProgressEntity
            {
                CourseId = newCourseId.Value,
                CurriculumItemId = newCurriculumItemId,
                ResourceTitle = dto.ResourceTitle,
                PositionSeconds = dto.PositionSeconds,
                TotalSeconds = dto.TotalSeconds,
                IsCompleted = dto.IsCompleted,
                CreatedAt = dto.CreatedAt,
                UpdatedAt = dto.UpdatedAt,
            });
        }
        await InsertInBatchesAsync(lessonRows, e => e);
        imported["studyPlanLessonProgress"] = lessonRows.Count;

        // ── AI change log ───────────────────────────────────────────────────────────────────
        var changeSetIdMap = new Dictionary<int, int>();
        var changeSetRows = new List<(int OldId, AiChangeSetEntity Entity)>();
        foreach (var dto in plan.AiChangeSets)
        {
            changeSetRows.Add((dto.Id, new AiChangeSetEntity
            {
                Kind = dto.Kind,
                Status = dto.Status,
                Title = dto.Title,
                RequestText = dto.RequestText,
                Model = dto.Model,
                PayloadJson = dto.PayloadJson,
                ValidationJson = dto.ValidationJson,
                PromptTokens = dto.PromptTokens,
                CompletionTokens = dto.CompletionTokens,
                CreatedAt = dto.CreatedAt,
                AppliedAt = dto.AppliedAt,
                RolledBackAt = dto.RolledBackAt,
            }));
        }
        await InsertInBatchesAsync(changeSetRows, r => r.Entity, r => changeSetIdMap[r.OldId] = r.Entity.Id);
        imported["studyPlanAiChangeSets"] = changeSetIdMap.Count;

        // Applied AI change sets are linked to their sessions only through the string
        // RecurrenceGroupId "ai-{changeSetId}" - after the remap the old id would dangle, so
        // re-point those sessions at the restored change set (fresh sessions were imported above).
        foreach (var (oldId, newId) in changeSetIdMap)
        {
            var oldGroup = $"ai-{oldId}";
            var newGroup = $"ai-{newId}";
            await db.Sessions.Where(s => s.RecurrenceGroupId == oldGroup)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RecurrenceGroupId, newGroup));
        }

        // ── V5.0 launch layer ───────────────────────────────────────────────────────────────
        // Keys are stable (they are the task/asset identity the seed and the client use), so the
        // restore keeps them verbatim and only re-creates the surrogate ids. Session links are
        // remapped through the session id map; a dangling link drops the reference, not the row -
        // losing "this record belongs to that calendar task" is bad, losing the real record is worse.
        var rootRows = plan.ResourceRoots.Select(dto => new PlanResourceRootEntity
        {
            Key = dto.Key,
            SubjectId = dto.SubjectId,
            DisplayName = dto.DisplayName,
            CloudBreadcrumbJson = dto.CloudBreadcrumbJson,
            BreadcrumbStatus = dto.BreadcrumbStatus,
            FolderUrl = dto.FolderUrl,
            BindingState = dto.BindingState,
            Note = dto.Note,
            UpdatedAt = dto.UpdatedAt,
        }).ToList();
        await InsertInBatchesAsync(rootRows, e => e);
        imported["studyPlanResourceRoots"] = rootRows.Count;

        var assetRows = plan.ResourceAssets.Select(dto => new PlanResourceAssetEntity
        {
            Key = dto.Key,
            RootKey = dto.RootKey,
            SubjectId = dto.SubjectId,
            DisplayName = dto.DisplayName,
            MediaKind = dto.MediaKind,
            EvidenceState = dto.EvidenceState,
            BindingState = dto.BindingState,
            FileUrl = dto.FileUrl,
            FolderUrl = dto.FolderUrl,
            LocalPath = dto.LocalPath,
            FileName = dto.FileName,
            ContentType = dto.ContentType,
            SizeBytes = dto.SizeBytes,
            VerifiedAt = dto.VerifiedAt,
            MatchKeywordsJson = dto.MatchKeywordsJson,
            FolderHintJson = dto.FolderHintJson,
            Note = dto.Note,
            UpdatedAt = dto.UpdatedAt,
        }).ToList();
        await InsertInBatchesAsync(assetRows, e => e);
        imported["studyPlanResourceAssets"] = assetRows.Count;

        int? RemapSession(int? oldSessionId) =>
            oldSessionId is { } oldId && sessionIdMap.TryGetValue(oldId, out var mapped) ? mapped : null;

        var launchTaskRows = plan.LaunchTasks.Select(dto => new PlanLaunchTaskEntity
        {
            TaskKey = dto.TaskKey,
            SessionId = RemapSession(dto.SessionId),
            SubjectId = dto.SubjectId,
            CourseId = RemapCourse(dto.CourseId) ?? dto.CourseId,
            TaskType = dto.TaskType,
            Instructions = dto.Instructions,
            CompletionEvidence = dto.CompletionEvidence,
            StarterMinutes = dto.StarterMinutes,
            EntryState = dto.EntryState,
            AttemptState = dto.AttemptState,
            AnswerUnlockedAt = dto.AnswerUnlockedAt,
            ActualMinutes = dto.ActualMinutes,
            CorrectCount = dto.CorrectCount,
            TotalCount = dto.TotalCount,
            RawScore = dto.RawScore,
            Blocker = dto.Blocker,
            VideoResumeSeconds = dto.VideoResumeSeconds,
            RunStartedAt = dto.RunStartedAt,
            AccumulatedSeconds = dto.AccumulatedSeconds,
            CompletedAt = dto.CompletedAt,
            UpdatedAt = dto.UpdatedAt,
        }).ToList();
        await InsertInBatchesAsync(launchTaskRows, e => e);
        imported["studyPlanLaunchTasks"] = launchTaskRows.Count;

        var taskAssetRows = plan.TaskAssets.Select(dto => new PlanTaskAssetEntity
        {
            TaskKey = dto.TaskKey,
            SessionId = RemapSession(dto.SessionId),
            AssetKey = dto.AssetKey,
            Role = dto.Role,
            SortOrder = dto.SortOrder,
            UnlockRule = dto.UnlockRule,
        }).ToList();
        await InsertInBatchesAsync(taskAssetRows, e => e);
        imported["studyPlanTaskAssets"] = taskAssetRows.Count;

        var dayStateRows = plan.DayStates.Select(dto => new PlanDayStateEntity
        {
            Date = dto.Date,
            Mode = dto.Mode,
            ShiftMinutes = dto.ShiftMinutes,
            Note = dto.Note,
            UpdatedAt = dto.UpdatedAt,
        }).ToList();
        await InsertInBatchesAsync(dayStateRows, e => e);
        imported["studyPlanDayStates"] = dayStateRows.Count;

        return imported;
    }
}
