// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Configuration;
using StudyLife.Server.Data;
using StudyLife.Shared;

namespace StudyLife.Server.Services;

/// <summary>
/// Deletes rows that have outlived their purpose (GDPR audit F-15): expired login sessions, used
/// or expired invites, spent recovery codes, never-approved additional passkeys, push
/// subscriptions of long-inactive accounts, the focus timers and push registrations of devices
/// whose session vanished, push-relay registrations whose ticket can no longer be renewed,
/// achievement markers that no category produces any
/// more, aged session/inactivity/motivation reminder markers and course-goal markers whose goal
/// can no longer fire them. Instance-wide (all users in one pass, hence IgnoreQueryFilters), idempotent, and driven by
/// <see cref="RetentionOptions"/>; BackgroundTaskService runs it once a day.
/// </summary>
public sealed class DataRetentionCleaner(RetentionOptions options)
{
    /// <summary>How many rows each rule removed - what the worker logs.</summary>
    public sealed record Result(
        int Sessions, int Invites, int RecoveryCodes, int Passkeys, int PushSubscriptions, int Reminders, int DeviceTimers)
    {
        public int Total => Sessions + Invites + RecoveryCodes + Passkeys + PushSubscriptions + Reminders + DeviceTimers;
    }

    public async Task<Result> RunAsync(StudyLifeDb db, DateTime utcNow, CancellationToken ct = default)
    {
        var sessions = await db.AuthSessions.IgnoreQueryFilters()
            .Where(s => s.ExpiresAt <= utcNow || s.HardExpiresAt <= utcNow)
            .ExecuteDeleteAsync(ct);

        var inviteCutoff = utcNow.AddDays(-options.InviteDays);
        var invites = await db.AuthInvites.IgnoreQueryFilters()
            .Where(i => (i.UsedAt != null && i.UsedAt < inviteCutoff)
                || (i.UsedAt == null && i.ExpiresAt < inviteCutoff))
            .ExecuteDeleteAsync(ct);

        var recoveryCutoff = utcNow.AddDays(-options.UsedRecoveryCodeDays);
        var recoveryCodes = await db.RecoveryCodes.IgnoreQueryFilters()
            .Where(c => c.UsedAt != null && c.UsedAt < recoveryCutoff)
            .ExecuteDeleteAsync(ct);

        var passkeyCutoff = utcNow.AddDays(-options.UnapprovedPasskeyDays);
        var passkeys = await db.PasskeyCredentials.IgnoreQueryFilters()
            .Where(p => p.ApprovedAt == null && p.CreatedAt < passkeyCutoff)
            .ExecuteDeleteAsync(ct);

        // Backstop for the session-bound push registrations (PushSubscriptionEntity.AuthSessionId):
        // logout and revocation delete theirs immediately, this catches the sessions that simply
        // expired - their device is signed out the same as any other - and any other route a
        // session row can vanish by. Rows without a binding (null) are never touched here.
        var orphanedBound = await db.PushSubscriptions.IgnoreQueryFilters()
            .Where(p => p.AuthSessionId != null
                && !db.AuthSessions.IgnoreQueryFilters().Any(s => s.Id == p.AuthSessionId))
            .ExecuteDeleteAsync(ct);

        // Same two backstops for the per-device Live Activity tokens (LiveActivityTokenEntity): a
        // token of a vanished session, and one nobody has re-registered for longer than an
        // activity can live (it ends within hours) - the latter also ends the session-less rows
        // migrated from the former per-user column, which have no session to expire with.
        var orphanedTokens = await db.LiveActivityTokens.IgnoreQueryFilters()
            .Where(t => t.AuthSessionId != null
                && !db.AuthSessions.IgnoreQueryFilters().Any(s => s.Id == t.AuthSessionId))
            .ExecuteDeleteAsync(ct);
        var tokenCutoff = utcNow.AddDays(-LiveActivityTokenMaxAgeDays);
        var staleTokens = await db.LiveActivityTokens.IgnoreQueryFilters()
            .Where(t => t.UpdatedAt < tokenCutoff)
            .ExecuteDeleteAsync(ct);

        // The push-relay registrations (RelayRegistrationEntity) get the orphan backstop too, and
        // one rule of their own: the relay renews a ticket for 60 days after it expired and never
        // after that, so a row whose ticket expired longer ago can only be replaced by a fresh
        // registration - the ticket and the content key in it have no use left.
        var orphanedRelay = await db.RelayRegistrations.IgnoreQueryFilters()
            .Where(r => !db.AuthSessions.IgnoreQueryFilters().Any(s => s.Id == r.AuthSessionId))
            .ExecuteDeleteAsync(ct);
        var relayCutoff = utcNow.AddDays(-options.ExpiredRelayTicketDays);
        var deadRelay = await db.RelayRegistrations.IgnoreQueryFilters()
            .Where(r => r.TicketExpiresAt < relayCutoff)
            .ExecuteDeleteAsync(ct);

        // The per-device focus timers (TimerStateEntity.AuthSessionId) get the same orphan
        // backstop: a device whose session expired is signed out, so its timer goes with it. The
        // session-less "unknown device" row (null) is never touched here - it is the timer of
        // the add-ons, and the first device to write takes it over (DeviceTimers).
        var orphanedTimers = await db.TimerState.IgnoreQueryFilters()
            .Where(t => t.AuthSessionId != null
                && !db.AuthSessions.IgnoreQueryFilters().Any(s => s.Id == t.AuthSessionId))
            .ExecuteDeleteAsync(ct);

        var pushCutoff = utcNow.AddDays(-options.InactivePushSubscriptionDays);
        var pushSubscriptions = await db.PushSubscriptions.IgnoreQueryFilters()
            .Where(p => (p.CreatedAt == null || p.CreatedAt < pushCutoff)
                && !db.AuthSessions.IgnoreQueryFilters()
                    .Any(s => s.AuthUserId == p.AuthUserId && s.LastUsedAt >= pushCutoff))
            .ExecuteDeleteAsync(ct);

        // "achievement:{category}:{tier}" markers deduplicate pushes permanently, so a marker of a
        // category the worker still pushes must stay (deleting it would re-fire the push). Only
        // markers of categories that no longer exist are stale.
        var reminders = await db.SentReminders.IgnoreQueryFilters()
            .Where(r => r.Key.StartsWith("achievement:")
                && !r.Key.StartsWith("achievement:" + AchievementCatalog.HoursKey + ":")
                && !r.Key.StartsWith("achievement:" + AchievementCatalog.StreakKey + ":")
                && !r.Key.StartsWith("achievement:" + AchievementCatalog.SessionsKey + ":")
                && !r.Key.StartsWith("achievement:" + AchievementCatalog.CoursesKey + ":")
                && r.Key != "achievement:" + AchievementCatalog.AllCoursesKey)
            .ExecuteDeleteAsync(ct);

        // Session, inactivity and motivation markers age out by time, for every user (the worker's
        // own reminder runs return early for accounts without a push subscription or an upcoming
        // session and used to be the only place that deleted them). SentAt is written in server
        // local time; a difference of hours against a cutoff of days does not matter.
        //
        // Per-week and per-month markers (weeklygoalnudge, coursealmostdone, weeklyreport,
        // monthlyreport) deduplicate for their whole period, not per day: the nudge conditions keep
        // holding after the marker's day, so a 2-day cutoff would send the same push again within
        // the same week. They age out after the period plus a margin instead.
        var markerCutoff = utcNow.AddDays(-options.ReminderMarkerDays);
        var weeklyCutoff = utcNow.AddDays(-WeeklyMarkerDays);
        var monthlyCutoff = utcNow.AddDays(-MonthlyMarkerDays);
        reminders += await db.SentReminders.IgnoreQueryFilters()
            .Where(r => !r.Key.StartsWith("achievement:")
                && !r.Key.StartsWith("coursegoal:")
                && (r.Key.StartsWith("weeklygoalnudge:") || r.Key.StartsWith("coursealmostdone:") || r.Key.StartsWith("weeklyreport:")
                    ? r.SentAt < weeklyCutoff
                    : r.Key.StartsWith("monthlyreport:")
                        ? r.SentAt < monthlyCutoff
                        : r.SentAt < markerCutoff))
            .ExecuteDeleteAsync(ct);

        reminders += await DeleteOrphanedCourseGoalMarkersAsync(db, ct);

        return new Result(sessions, invites, recoveryCodes, passkeys,
            pushSubscriptions + orphanedBound + orphanedTokens + staleTokens + orphanedRelay + deadRelay,
            reminders, orphanedTimers);
    }

    /// <summary>An ActivityKit activity ends after 8 hours (plus up to 4 on the lock screen), so a
    /// token that was not registered again for two days belongs to no activity any more.</summary>
    private const int LiveActivityTokenMaxAgeDays = 2;

    /// <summary>
    /// "coursegoal:{courseId}:reminder{n}d" markers deduplicate the goal reminders for as long as the
    /// goal can still fire them (they compare "days until the target date &lt;= n", so deleting a
    /// marker of an open goal would send the reminder again every day). Once the goal is deleted,
    /// completed or has no target date any more nothing can fire, and the marker only remains as a
    /// trace of the account's study planning. Keys that do not parse are left alone.
    /// </summary>
    private static async Task<int> DeleteOrphanedCourseGoalMarkersAsync(StudyLifeDb db, CancellationToken ct)
    {
        var markers = await db.SentReminders.IgnoreQueryFilters()
            .Where(r => r.Key.StartsWith(CourseGoalMarkerPrefix))
            .Select(r => new { r.Id, r.AuthUserId, r.Key })
            .ToListAsync(ct);
        if (markers.Count == 0) return 0;

        var open = (await db.CourseGoals.IgnoreQueryFilters()
                .Where(g => g.TargetDate != null && g.CompletedAt == null)
                .Select(g => new { g.AuthUserId, g.CourseId })
                .ToListAsync(ct))
            .Select(g => (g.AuthUserId, g.CourseId))
            .ToHashSet();

        var orphaned = markers
            .Where(m => TryParseCourseId(m.Key, out var courseId) && !open.Contains((m.AuthUserId, courseId)))
            .Select(m => m.Id)
            .ToList();

        var deleted = 0;
        foreach (var batch in orphaned.Chunk(500))
            deleted += await db.SentReminders.IgnoreQueryFilters().Where(r => batch.Contains(r.Id)).ExecuteDeleteAsync(ct);
        return deleted;
    }

    /// <summary>ISO week plus a day of margin for the week-keyed markers.</summary>
    private const int WeeklyMarkerDays = 8;

    /// <summary>Longest month plus a day of margin for the month-keyed markers.</summary>
    private const int MonthlyMarkerDays = 32;

    private const string CourseGoalMarkerPrefix = "coursegoal:";

    private static bool TryParseCourseId(string key, out int courseId)
    {
        var parts = key.Split(':');
        courseId = 0;
        return parts.Length >= 2 && int.TryParse(parts[1], out courseId);
    }
}
