// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Controllers;

/// <summary>
/// Metrics API (docs/api/metrics-contract-v1, owner decision: every metric computed in exactly
/// ONE place, served here - the Home Assistant integration reads numbers instead of
/// re-implementing the calculations, see ApiKeyScopes.Ha's Metrics.GetSummary/GetAchievements
/// entries; the client app keeps calling the same StudyLife.Shared functions in-process). Every
/// number here is computed via StudyLife.Shared/CourseCatalog.cs's existing functions - this
/// controller's own job is only: resolve the programme, load its catalog/quotas/settings/
/// sessions/goals/notes/programmes (the same DB reads Index.razor.cs's LoadDataAsync and
/// BackgroundTaskService.Reports already do), and assemble the DTOs. See
/// docs/api/metrics-fixtures.json / MetricsGoldenFixtureTests.cs / MetricsControllerTests.cs for
/// the cross-repo golden-fixture lock with studylife-hacs.
/// </summary>
[ApiController]
[Route("api/metrics")]
public class MetricsController : ControllerBase
{
    private readonly StudyLifeDb _db;
    private readonly IDistributedCache _cache;
    private readonly SessionHistoryCacheVersion _historyVersion;
    private readonly SettingsCacheVersion _settingsVersion;
    private readonly ICurrentUserAccessor _currentUser;
    private readonly IProgrammeScopeResolver _scope;

    /// <summary>Upper bound for a cached metrics response - the version-keyed cache key already
    /// changes on every session/settings/goal write, so this only covers inputs that bump no
    /// counter (study-programme edits, the wall clock moving past a day boundary).</summary>
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    public MetricsController(StudyLifeDb db, IDistributedCache cache, SessionHistoryCacheVersion historyVersion,
        SettingsCacheVersion settingsVersion, ICurrentUserAccessor currentUser, IProgrammeScopeResolver scope)
    {
        _db = db;
        _cache = cache;
        _historyVersion = historyVersion;
        _settingsVersion = settingsVersion;
        _currentUser = currentUser;
        _scope = scope;
    }

    /// <summary>
    /// Cached through CacheHelper like the sessions/settings GETs (2026-09 audit P2): both metrics
    /// endpoints are what the Home Assistant integration and the MCP server poll, and each call
    /// used to re-run the full aggregation over the user's sessions. The key carries the per-user
    /// session and settings versions (course-goal writes bump the settings version too, see
    /// CourseGoalsController), so a write is visible on the very next request; the ETag lets HA's
    /// aiohttp client get 304s. `now` is part of the key - an explicit value (tests, fixtures) is
    /// keyed exactly, the implicit wall clock per minute. Programme resolution runs BEFORE the
    /// cache so a 404 is never cached and the factory can rely on a resolved programme.
    /// </summary>
    [HttpGet("summary")]
    public async Task<ActionResult<MetricsSummaryDto>> GetSummary([FromQuery] int? program = null, [FromQuery] DateTime? now = null)
    {
        var activeProgramId = (await _db.Settings.AsNoTracking().Select(s => (int?)s.ActiveStudyProgramId).FirstOrDefaultAsync());
        if (await ResolveProgrammeAsync(program, activeProgramId) == null) return NotFound();

        // An explicit `now` (the contract's test/fixture override - no real client sends it, see
        // studylife-hacs' api.py) is computed directly and never cached: keyed by its 100 ns ticks
        // it let any caller mint an unbounded number of distinct 60 s cache entries (2026-09-11
        // audit, finding 7). The wall-clock path below stays keyed per minute.
        if (now is { } explicitNow) return await ComputeSummaryAsync(program, explicitNow);

        var userId = _currentUser.AuthUserId;
        var cacheKey = $"metrics:summary:{userId}:{program?.ToString() ?? "active"}:{DateTime.Now:yyyyMMddHHmm}"
            + $":{await _historyVersion.GetAsync(userId)}:{await _settingsVersion.GetAsync(userId)}";
        return await _cache.GetOrSetAsync(this, cacheKey, CacheTtl, async () => (await ComputeSummaryAsync(program, null)).Value!);
    }

    private async Task<ActionResult<MetricsSummaryDto>> ComputeSummaryAsync(int? program, DateTime? now)
    {
        var asOf = now ?? DateTime.Now;
        var settingsEntity = await _db.Settings.AsNoTracking().FirstOrDefaultAsync();
        var settings = SettingsService.ToDto(settingsEntity ?? new UserSettingsEntity());

        var resolved = await ResolveProgrammeAsync(program, settingsEntity?.ActiveStudyProgramId);
        if (resolved == null) return NotFound();
        var (programDto, catalog, groupQuotas) = resolved.Value;

        var activeCourseIds = catalog.Select(c => c.Id).ToHashSet();
        // The programme filter runs in SQL: sessions of other programmes (same user) never leave
        // the database, instead of every row being materialized and mapped only to be dropped.
        var scoped = (await _db.Sessions.AsNoTracking()
                .Where(s => activeCourseIds.Contains(s.CourseId))
                .ToListAsync())
            .Select(SessionService.ToDto).ToList();
        var studiedHistory = scoped.Where(s => StudyMetrics.IsStudied(s, asOf)).ToList();

        var goals = await _db.CourseGoals.AsNoTracking()
            .Select(g => CourseGoalService.ToDto(g)).ToListAsync();
        goals = goals.Where(g => activeCourseIds.Contains(g.CourseId)).ToList();

        var today = asOf.Date;
        var weekStart = StudyMetrics.WeekStartOf(today);
        var weekEnd = weekStart.AddDays(7);
        // Quota and Hours.Week/Month are the same STUDIED figure; planned hours are reported
        // separately (TargetStatus is the single definition, docs/ARCHITECTURE.md "Number semantics").
        var weekStatus = StudyMetrics.CalcTargetStatus(
            scoped, weekStart, weekEnd, asOf, settings.WeeklyGoalMinHours, settings.WeeklyGoalMaxHours);
        var weekStudiedHours = weekStatus.StudiedHours;

        var monthStart = new DateTime(today.Year, today.Month, 1);
        var monthStatus = StudyMetrics.CalcTargetStatus(
            scoped, monthStart, DateTime.MaxValue, asOf, settings.MonthlyGoalMinHours, settings.MonthlyGoalMaxHours);
        var monthStudiedHours = monthStatus.StudiedHours;

        var totalHours = studiedHistory.Sum(s => (s.EndTime - s.StartTime).TotalHours);
        var totalSessions = studiedHistory.Count;
        var streak = StudyMetrics.CalcStreak(studiedHistory.Select(s => s.StartTime), today);
        var longestStreak = StudyMetrics.CalcLongestStreak(studiedHistory.Select(s => s.StartTime));


        var ectsTotal = CourseCatalog.CalcTotalEcts(catalog, groupQuotas);
        var ectsEarned = CourseCatalog.CalcEctsEarned(catalog, settings.CompletedCourseIds, groupQuotas);

        var averageGrade = StudyMetrics.CalcWeightedAverageGrade(goals
            .Where(g => g.Grade.HasValue)
            .Select(g => new StudyMetrics.GradedCourse(g.Grade!.Value, catalog.FirstOrDefault(c => c.Id == g.CourseId)?.Ects ?? 5)));

        var forecast = StudyMetrics.CalcForecast(
            ectsTotal, ectsEarned, catalog, settings.WeeklyGoalMinHours, settings.WeeklyGoalMaxHours, scoped, asOf);

        var monthComparison = StudyMetrics.CalcMonthComparison(studiedHistory, today);
        var neglected = StudyMetrics.CalcNeglectedCourse(
            catalog, settings.SelectedCourseIds, settings.CompletedCourseIds, studiedHistory, today);
        var weeklyReport = StudyMetrics.CalcLastCompletedWeekReport(studiedHistory, asOf);
        var courseHours = StudyMetrics.CalcCourseHours(
            catalog, settings.SelectedCourseIds, settings.CompletedCourseIds, scoped, asOf);
        var topics = StudyMetrics.CalcTopicsProgress(catalog, settings.SelectedCourseIds, goals);
        var upcomingGoals = StudyMetrics.CalcUpcomingCourseGoals(goals, today);

        return new MetricsSummaryDto
        {
            AsOf = asOf,
            Program = programDto,
            Streak = new MetricsStreakDto { Current = streak, Longest = longestStreak },
            Hours = new MetricsHoursDto { Week = weekStudiedHours, Month = monthStudiedHours, Total = totalHours, TotalSessions = totalSessions },
            WeekQuota = ToQuotaDto(weekStatus),
            MonthQuota = ToQuotaDto(monthStatus),
            Ects = new MetricsEctsDto { Earned = ectsEarned, Total = ectsTotal },
            AverageGrade = averageGrade,
            Forecast = new MetricsForecastDto
            {
                Available = forecast.Available,
                AlreadyDone = forecast.AlreadyDone,
                Date = forecast.ForecastDate,
                RecentWeeklyHours = forecast.RecentWeeklyHours,
            },
            MonthComparison = new MetricsMonthComparisonDto
            {
                CurrentMonthHours = monthComparison.CurrentMonthHours,
                PreviousMonthHours = monthComparison.PreviousMonthHours,
                DeltaVsPreviousMonth = monthComparison.DeltaVsPreviousMonth,
                HasYearData = monthComparison.HasYearData,
                SameMonthLastYearHours = monthComparison.SameMonthLastYearHours,
                DeltaVsLastYear = monthComparison.DeltaVsLastYear,
            },
            NeglectedCourse = neglected == null ? null : new MetricsNeglectedCourseDto
            {
                CourseId = neglected.Value.Course.Id,
                CourseName = neglected.Value.Course.Name,
                LastStudied = neglected.Value.LastStudied,
                DaysSince = neglected.Value.LastStudied.HasValue ? (today - neglected.Value.LastStudied.Value.Date).Days : null,
            },
            WeeklyReport = new MetricsWeeklyReportDto
            {
                WeekId = weeklyReport.WeekId,
                Hours = weeklyReport.Hours,
                DeltaVsPreviousWeek = weeklyReport.DeltaVsPreviousWeek,
                TopCourseName = weeklyReport.TopCourseName,
                SessionCount = weeklyReport.SessionCount,
            },
            CourseHours = courseHours
                .OrderByDescending(r => r.Hours)
                .Select(r => new MetricsCourseHoursDto
                {
                    CourseId = r.Course.Id,
                    CourseName = r.Course.Name,
                    CourseColor = r.Course.Color,
                    Hours = r.Hours,
                    SessionCount = r.SessionCount,
                })
                .ToList(),
            Topics = new MetricsTopicsDto { Completed = topics.Completed, Total = topics.Total },
            UpcomingCourseGoals = upcomingGoals
                .Select(g => new MetricsUpcomingGoalDto { CourseId = g.CourseId, CourseName = g.CourseName, TargetDate = g.TargetDate, DaysLeft = g.DaysLeft })
                .ToList(),
        };
    }

    /// <summary>Same caching shape as GetSummary (see there).</summary>
    [HttpGet("achievements")]
    public async Task<ActionResult<MetricsAchievementsDto>> GetAchievements([FromQuery] int? program = null)
    {
        var activeProgramId = (await _db.Settings.AsNoTracking().Select(s => (int?)s.ActiveStudyProgramId).FirstOrDefaultAsync());
        if (await ResolveProgrammeAsync(program, activeProgramId) == null) return NotFound();

        var userId = _currentUser.AuthUserId;
        var cacheKey = $"metrics:achievements:{userId}:{program?.ToString() ?? "active"}:{DateTime.Now:yyyyMMdd}"
            + $":{await _historyVersion.GetAsync(userId)}:{await _settingsVersion.GetAsync(userId)}";
        return await _cache.GetOrSetAsync(this, cacheKey, CacheTtl, async () => (await ComputeAchievementsAsync(program)).Value!);
    }

    private async Task<ActionResult<MetricsAchievementsDto>> ComputeAchievementsAsync(int? program)
    {
        var settingsEntity = await _db.Settings.AsNoTracking().FirstOrDefaultAsync();
        var settings = SettingsService.ToDto(settingsEntity ?? new UserSettingsEntity());

        var resolved = await ResolveProgrammeAsync(program, settingsEntity?.ActiveStudyProgramId);
        if (resolved == null) return NotFound();
        var (_, catalog, groupQuotas) = resolved.Value;

        var activeCourseIds = catalog.Select(c => c.Id).ToHashSet();
        var now = DateTime.Now;
        var studiedHistory = (await _db.Sessions.AsNoTracking()
                .Where(s => activeCourseIds.Contains(s.CourseId))
                .ToListAsync())
            .Select(SessionService.ToDto)
            .Where(s => StudyMetrics.IsStudied(s, now))
            .ToList();

        var notesCount = await _db.Notes.AsNoTracking().CountAsync();
        var programsCompleted = await _db.StudyPrograms.AsNoTracking().CountAsync(p => p.IsCompleted);

        var ectsTotal = CourseCatalog.CalcTotalEcts(catalog, groupQuotas);
        var ectsEarned = CourseCatalog.CalcEctsEarned(catalog, settings.CompletedCourseIds, groupQuotas);

        var inputs = AchievementCatalog.BuildInputs(
            studiedHistory, settings.CompletedCourseIds, activeCourseIds,
            settings.WeeklyGoalMinHours, ectsTotal, ectsEarned, notesCount, programsCompleted);

        var tiers = new List<MetricsAchievementTierDto>();
        AddTiers(tiers, AchievementCatalog.HoursKey, AchievementCatalog.HoursTiers, inputs.TotalHours);
        AddTiers(tiers, AchievementCatalog.StreakKey, AchievementCatalog.StreakTiers, inputs.LongestStreak);
        AddTiers(tiers, AchievementCatalog.SessionsKey, AchievementCatalog.SessionsTiers, inputs.TotalSessions);
        AddTiers(tiers, AchievementCatalog.CoursesKey, AchievementCatalog.CoursesTiers, inputs.CoursesCompleted);
        tiers.Add(new MetricsAchievementTierDto { Category = AchievementCatalog.AllCoursesKey, Threshold = 1, Unlocked = inputs.AllCoursesDone, Current = inputs.AllCoursesDone ? 1 : 0 });
        AddTiers(tiers, AchievementCatalog.EarlyBirdKey, AchievementCatalog.EarlyBirdTiers, inputs.EarlyBirdCount);
        AddTiers(tiers, AchievementCatalog.NightOwlKey, AchievementCatalog.NightOwlTiers, inputs.NightOwlCount);
        AddTiers(tiers, AchievementCatalog.WeekendKey, AchievementCatalog.WeekendTiers, inputs.WeekendCount);
        AddTiers(tiers, AchievementCatalog.MarathonKey, AchievementCatalog.MarathonTiers, inputs.LongestSessionHours);
        AddTiers(tiers, AchievementCatalog.PerfectWeekKey, AchievementCatalog.PerfectWeekTiers, inputs.PerfectWeeks);
        AddTiers(tiers, AchievementCatalog.NotesKey, AchievementCatalog.NotesTiers, inputs.NotesCount);
        AddTiers(tiers, AchievementCatalog.CourseDiversityKey, AchievementCatalog.CourseDiversityTiers, inputs.MaxCourseDiversity);
        AddTiers(tiers, AchievementCatalog.ProgramsKey, AchievementCatalog.ProgramsTiers, inputs.ProgramsCompleted);

        return new MetricsAchievementsDto
        {
            Unlocked = tiers.Count(t => t.Unlocked),
            Total = tiers.Count,
            Tiers = tiers,
        };
    }

    private static void AddTiers(List<MetricsAchievementTierDto> tiers, string category, int[] thresholds, double current)
    {
        foreach (var tier in AchievementCatalog.BuildTiers(thresholds, current))
            tiers.Add(new MetricsAchievementTierDto { Category = category, Threshold = tier.Threshold, Unlocked = tier.Unlocked, Current = tier.Current });
    }

    private static MetricsQuotaDto ToQuotaDto(TargetStatus status)
    {
        var quota = StudyMetrics.CalcQuota(status);
        return new MetricsQuotaDto
        {
            Hours = status.StudiedHours,
            PlannedHours = status.PlannedHours,
            TargetMin = (int)status.MinHours,
            TargetMax = (int)status.MaxHours,
            Percent = quota.Percent,
            MinPercent = quota.MinPercent,
            Warning = !status.OnTarget,
            MissingHours = status.RemainingToMinHours,
        };
    }

    /// <summary>
    /// Programme resolution: same 0/absent convention as GET /api/courses (CoursesController.GetAll) -
    /// 0 = built-in catalog explicitly, absent = the caller's active programme resolved from
    /// settings, a positive id = that specific programme. UNLIKE GetAll, a non-existent positive
    /// id is NOT silently defaulted to the built-in catalog here (contract: "a non-existent id →
    /// 404") - metrics for a programme that doesn't exist would be actively misleading rather
    /// than a harmless cache-buster fallback. Catalog + quota loading reuses
    /// StudyProgramCatalog.LoadCoursesAsync/LoadGroupQuotasAsync, the same helpers
    /// BackgroundTaskService.Reports and StudyProgramsController already use.
    /// </summary>
    /// <summary>Programme scoping lives in <see cref="IProgrammeScopeResolver"/> (shared with the
    /// dashboard summary endpoint); this adapter only reshapes it into the DTO this controller
    /// exposes to Home Assistant.</summary>
    private async Task<(MetricsProgramDto Program, List<CourseDto> Catalog, IReadOnlyDictionary<string, int> GroupQuotas)?> ResolveProgrammeAsync(
        int? programParam, int? activeStudyProgramId)
    {
        var scope = await _scope.ResolveAsync(programParam, activeStudyProgramId);
        if (scope == null) return null;
        return (new MetricsProgramDto { Id = scope.ProgramId, Name = scope.Name, IsBuiltIn = scope.IsBuiltIn }, scope.Catalog, scope.GroupQuotas);
    }
}
