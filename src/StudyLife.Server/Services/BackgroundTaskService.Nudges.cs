// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Texts;
using StudyLife.Shared;

namespace StudyLife.Server.Services;

/// <summary>
/// Four new, deliberately more assertive nudge categories (batch 1) - all default false/opt-in
/// like DailyMotivation/PerCourseInactivity (see BackgroundTaskService.Reminders.cs/.Motivation.cs),
/// since unlike the "classic" reminders above, they don't react to a concrete appointment
/// but proactively to behavior patterns (streak, weekly-goal pace, course progress, time of day).
/// </summary>
public partial class BackgroundTaskService
{
    private static List<int> ParseCourseIdList(string? commaSeparated) =>
        (commaSeparated ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s, out var v) ? v : (int?)null)
            .Where(v => v.HasValue)
            .Select(v => v!.Value)
            .Distinct()
            .ToList();

    /// <summary>
    /// Warns late in the day if the current study streak would still break today. Uses
    /// StudyMetrics.CalcStreak (logic shared with Index.razor/Stats.razor/RunAchievementCheckAsync):
    /// without an entry for today, the calculation automatically anchors on yesterday - the result
    /// therefore already IS exactly the streak that breaks if nothing happens today.
    /// </summary>
    internal async Task RunStreakRiskCheckAsync(StudyLifeDb db, Func<Task<List<PushSubscriptionEntity>>> getSubscriptions)
    {
        var settings = await db.Settings.FirstOrDefaultAsync();
        if (settings is not { StreakRiskRemindersEnabled: true }) return;

        var now = LocalNow;
        // "Late in the day" relative to the configured study-window end instead of a fixed value:
        // one hour before StudyWindowEndHour, clamped to 6-10 PM - with the default (9 PM)
        // this yields exactly the "from 8 PM" mentioned in the feature spec.
        var thresholdHour = Math.Clamp(settings.StudyWindowEndHour - 1, 18, 22);
        if (now.Hour < thresholdHour) return;

        var today = now.Date;
        var studied = await db.Sessions
            .Where(s => s.IsCompleted || s.EndTime <= now)
            .Select(s => s.StartTime)
            .ToListAsync();

        // Already studied today -> streak not at risk, nothing to do.
        if (studied.Any(t => t.Date == today)) return;

        var streak = StudyMetrics.CalcStreak(studied, today);
        if (streak < 2) return;

        var key = $"streakrisk:{today:yyyyMMdd}";
        if (await db.SentReminders.AnyAsync(r => r.Key == key)) return;

        var subscriptions = await getSubscriptions();
        if (!await HasPushRecipientsAsync(subscriptions)) return;

        if (!await TryClaimReminderAsync(db, key, now)) return;

        var t = ServerText.For(settings.Language);
        var title = t.T("streakRisk.title");
        var body = t.T("streakRisk.body", streak);
        var payload = System.Text.Json.JsonSerializer.Serialize(new { title, body });

        _logger.LogInformation("Sende Streak-Risiko-Push '{Key}'", key);

        var client = GetPushClient();
        bool dbChanged = false;

        var results = await SendAlertAsync(client, subscriptions, payload, "Streak risk push failed for subscription {SubscriptionId}");
        foreach (var result in results)
        {
            if (!result.Expired) continue;
            db.PushSubscriptions.Remove(result.Subscription);
            dbChanged = true;
        }

        if (dbChanged)
            await db.SaveChangesAsync();
    }

    /// <summary>
    /// Gentle mid-week nudge. WHEN it may fire is unchanged: opt-in toggle, from Thursday onward,
    /// hourly-gated, at most once per ISO week. WHETHER the user is behind is no longer a local
    /// heuristic: it is the dashboard's rule, <see cref="TargetStatus.IsBehind"/> of the current
    /// week of the active study programme from <see cref="StudyMetrics.CalcTargetStatus"/> (see <see cref="EvaluateWeeklyGoalNudge"/>),
    /// so push and dashboard can never contradict each other.
    /// </summary>
    internal async Task RunWeeklyGoalNudgeCheckAsync(StudyLifeDb db, Func<Task<List<PushSubscriptionEntity>>> getSubscriptions)
    {
        var settings = await db.Settings.FirstOrDefaultAsync();
        if (settings is not { WeeklyGoalNudgeEnabled: true }) return;

        var now = LocalNow;
        var weekId = $"{System.Globalization.ISOWeek.GetYear(now)}-W{System.Globalization.ISOWeek.GetWeekOfYear(now):D2}";
        var key = $"weeklygoalnudge:{weekId}";
        if (await db.SentReminders.AnyAsync(r => r.Key == key)) return;

        // Same scope as the dashboard metrics: only sessions of the ACTIVE study programme count,
        // resolved by the shared ProgrammeScopeResolver (the one MetricsController uses).
        var scope = await new ProgrammeScopeResolver(db).ResolveAsync(null, settings.ActiveStudyProgramId);
        if (scope == null) return;
        var programmeCourseIds = scope.CourseIds;

        // The same week window as MetricsController (Monday up to the next Monday).
        var weekStart = StudyMetrics.WeekStartOf(now.Date);
        var weekEnd = weekStart.AddDays(7);
        var entities = await db.Sessions
            .Where(s => s.StartTime >= weekStart && s.StartTime < weekEnd && programmeCourseIds.Contains(s.CourseId))
            .ToListAsync();
        var status = EvaluateWeeklyGoalNudge(
            entities.Select(SessionService.ToDto), now, settings.WeeklyGoalMinHours, settings.WeeklyGoalMaxHours);
        if (status is not { } weekStatus) return;
        var studiedHours = weekStatus.StudiedHours;
        var subscriptions = await getSubscriptions();
        if (!await HasPushRecipientsAsync(subscriptions)) return;

        if (!await TryClaimReminderAsync(db, key, now)) return;

        var t = ServerText.For(settings.Language);
        var title = t.T("weeklyGoal.title");
        var body = t.T("weeklyGoal.body", studiedHours, settings.WeeklyGoalMinHours);
        var payload = System.Text.Json.JsonSerializer.Serialize(new { title, body });

        _logger.LogInformation("Sende Wochenziel-Nudge '{Key}'", key);

        var client = GetPushClient();
        bool dbChanged = false;

        var results = await SendAlertAsync(client, subscriptions, payload, "Weekly goal nudge push failed for subscription {SubscriptionId}");
        foreach (var result in results)
        {
            if (!result.Expired) continue;
            db.PushSubscriptions.Remove(result.Subscription);
            dbChanged = true;
        }

        if (dbChanged)
            await db.SaveChangesAsync();
    }

    /// <summary>
    /// The mid-week nudge decision, pure so it can be tested without a clock or a database. Returns
    /// the week's <see cref="TargetStatus"/> when a nudge is due, otherwise null. Due means: it is
    /// Thursday or later (the nudge stays a MID-WEEK nudge even though the dashboard warning can
    /// show from Tuesday) and <see cref="TargetStatus.IsBehind"/>, the one pace rule shared with
    /// the dashboard, holds. No goal (max 0) never nudges. There is no second threshold here.
    /// </summary>
    internal static TargetStatus? EvaluateWeeklyGoalNudge(
        IEnumerable<StudySessionDto> sessions, DateTime now, int weeklyMinHours, int weeklyMaxHours)
    {
        // ISO weekday (Monday=1..Sunday=7): "Thursday or later" means isoDayOfWeek >= 4.
        var isoDayOfWeek = ((int)now.DayOfWeek + 6) % 7 + 1;
        if (isoDayOfWeek < 4) return null;

        var weekStart = StudyMetrics.WeekStartOf(now.Date);
        var status = StudyMetrics.CalcTargetStatus(
            sessions, weekStart, weekStart.AddDays(7), now, weeklyMinHours, weeklyMaxHours);
        return status.IsBehind ? status : null;
    }
    /// <summary>
    /// "Almost done" nudge per active course (selected, not completed): &gt;=85% but &lt;100%
    /// topic progress (CourseGoalEntity.CompletedTopics vs. CourseDto.Topics, the same formula
    /// as ProgressController.ComputeTopicProgressPercent, deliberately kept separate here rather
    /// than shared - there it's a private read projection for the share link, here it's a
    /// push decision with an additional inactivity criterion) AND no session in this course
    /// for >=7 days. Program-aware like RunAchievementCheckAsync (built-in catalog vs.
    /// custom study program).
    /// </summary>
    internal async Task RunCourseAlmostDoneCheckAsync(StudyLifeDb db, Func<Task<List<PushSubscriptionEntity>>> getSubscriptions)
    {
        var settings = await db.Settings.FirstOrDefaultAsync();
        if (settings is not { CourseAlmostDoneRemindersEnabled: true }) return;

        var selectedIds = ParseCourseIdList(settings.SelectedCourseIds);
        var completedIds = ParseCourseIdList(settings.CompletedCourseIds);
        var activeIds = new HashSet<int>(selectedIds);
        activeIds.ExceptWith(completedIds);
        if (activeIds.Count == 0) return;

        List<CourseDto> catalog = settings.ActiveStudyProgramId is int programId
            ? await StudyProgramCatalog.LoadCoursesAsync(db, programId)
            : CourseCatalog.AppliedAICourses;

        var activeCourses = catalog.Where(c => activeIds.Contains(c.Id) && c.Topics.Count > 0).ToList();
        if (activeCourses.Count == 0) return;

        var subscriptions = await getSubscriptions();
        if (!await HasPushRecipientsAsync(subscriptions)) return;

        var now = LocalNow;
        var today = now.Date;
        var weekId = $"{System.Globalization.ISOWeek.GetYear(now)}-W{System.Globalization.ISOWeek.GetWeekOfYear(now):D2}";

        var goalsByCourseId = await db.CourseGoals
            .Where(g => activeIds.Contains(g.CourseId))
            .ToDictionaryAsync(g => g.CourseId);

        var client = GetPushClient();
        bool dbChanged = false;
        var t = ServerText.For(settings.Language);

        foreach (var course in activeCourses)
        {
            var completedTopics = goalsByCourseId.TryGetValue(course.Id, out var goal) && !string.IsNullOrWhiteSpace(goal.CompletedTopics)
                ? goal.CompletedTopics.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet()
                : new HashSet<string>();
            var doneCount = course.Topics.Count(t => completedTopics.Contains(t));
            var percent = doneCount * 100.0 / course.Topics.Count;
            if (percent < 85 || percent >= 100) continue;

            var lastSession = await db.Sessions
                .Where(s => s.CourseId == course.Id && s.StartTime <= now)
                .OrderByDescending(s => s.StartTime)
                .FirstOrDefaultAsync();
            // Never had a session: also counts as "nothing done in a long time".
            var daysSince = lastSession == null ? int.MaxValue : (today - lastSession.StartTime.Date).Days;
            if (daysSince < 7) continue;

            var key = $"coursealmostdone:{course.Id}:{weekId}";
            if (await db.SentReminders.AnyAsync(r => r.Key == key)) continue;
            if (!await TryClaimReminderAsync(db, key, now)) continue;

            var title = t.T("almostDone.title");
            var body = t.T("almostDone.body", course.Name, (int)Math.Round(percent));
            var payload = System.Text.Json.JsonSerializer.Serialize(new { title, body });

            _logger.LogInformation("Sende Fast-geschafft-Push '{Key}'", key);

            var results = await SendAlertAsync(client, subscriptions, payload, "Almost-done push failed for subscription {SubscriptionId}");
            foreach (var result in results)
            {
                if (!result.Expired) continue;
                db.PushSubscriptions.Remove(result.Subscription);
                dbChanged = true;
            }
        }

        if (dbChanged)
            await db.SaveChangesAsync();
    }

    /// <summary>
    /// Reminds shortly before the historically most productive time of day (2h bucket with the
    /// highest summed session duration over the last 30 days), provided there's enough history
    /// overall (>=10 completed sessions) and nothing has been studied yet today. Runs (like the
    /// other checks here) only hourly - an exact "15 minutes before" therefore can't be guaranteed
    /// to be hit, so the time window is handled loosely (15 min before to 30 min after);
    /// the daily dedup key still prevents firing twice.
    /// </summary>
    internal async Task RunBestStudyTimeCheckAsync(StudyLifeDb db, Func<Task<List<PushSubscriptionEntity>>> getSubscriptions)
    {
        var settings = await db.Settings.FirstOrDefaultAsync();
        if (settings is not { BestStudyTimeRemindersEnabled: true }) return;

        var now = LocalNow;
        var today = now.Date;

        var totalStudiedCount = await db.Sessions.CountAsync(s => s.IsCompleted || s.EndTime <= now);
        if (totalStudiedCount < 10) return;

        var studiedToday = await db.Sessions.AnyAsync(s => s.StartTime.Date == today && (s.IsCompleted || s.EndTime <= now));
        if (studiedToday) return;

        var key = $"beststudytime:{today:yyyyMMdd}";
        if (await db.SentReminders.AnyAsync(r => r.Key == key)) return;

        var recentCutoff = today.AddDays(-30);
        var recent = await db.Sessions
            .Where(s => s.StartTime >= recentCutoff && s.StartTime <= now && (s.IsCompleted || s.EndTime <= now))
            .Select(s => new { s.StartTime, s.EndTime })
            .ToListAsync();
        if (recent.Count == 0) return;

        // 2-hour buckets (0-1, 2-3, ..., 22-23), "density" = summed session duration per bucket -
        // a single long session counts for more than several short fragments here.
        var bestBucket = recent
            .GroupBy(s => s.StartTime.Hour / 2)
            .Select(g => new { Bucket = g.Key, Hours = g.Sum(s => (s.EndTime - s.StartTime).TotalHours) })
            .OrderByDescending(x => x.Hours)
            .First();
        var bucketStartHour = bestBucket.Bucket * 2;

        var minutesUntilBucket = bucketStartHour * 60 - (now.Hour * 60 + now.Minute);
        var isNearBucketStart = minutesUntilBucket is <= 15 and >= -30;
        if (!isNearBucketStart) return;

        var subscriptions = await getSubscriptions();
        if (!await HasPushRecipientsAsync(subscriptions)) return;

        if (!await TryClaimReminderAsync(db, key, now)) return;

        var t = ServerText.For(settings.Language);
        var title = t.T("bestTime.title");
        // % 24: the last bucket (22-23) ends at midnight, which a TimeOnly writes as 00:00.
        var body = t.T("bestTime.body", new TimeOnly(bucketStartHour, 0), new TimeOnly((bucketStartHour + 2) % 24, 0));
        var payload = System.Text.Json.JsonSerializer.Serialize(new { title, body });

        _logger.LogInformation("Sende Beste-Lernzeit-Push '{Key}'", key);

        var client = GetPushClient();
        bool dbChanged = false;

        var results = await SendAlertAsync(client, subscriptions, payload, "Best study time push failed for subscription {SubscriptionId}");
        foreach (var result in results)
        {
            if (!result.Expired) continue;
            db.PushSubscriptions.Remove(result.Subscription);
            dbChanged = true;
        }

        if (dbChanged)
            await db.SaveChangesAsync();
    }
}
