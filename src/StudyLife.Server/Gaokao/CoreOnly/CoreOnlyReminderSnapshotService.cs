// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Shared;
using StudyLife.Shared.CoreOnly;

namespace StudyLife.Server.Gaokao.CoreOnly;

/// <summary>Immutable timetable inputs loaded for one account and request instant.</summary>
public sealed record CoreOnlyTimetableData(
    TimetableSnapshot Snapshot,
    IReadOnlyList<StudySessionEntity> Sessions,
    IReadOnlyDictionary<int, PlanLaunchTaskEntity> LatestTaskBySession,
    IReadOnlyList<PlanSubjectEntity> Subjects);

/// <summary>
/// Read-only adapter over the existing Sessions/PlanLaunchTasks/PlanSubjects tables. It never
/// creates, moves or completes a session and is the single source used by both the D2 clock
/// status endpoint and the D4 reminder snapshot.
/// </summary>
public sealed class CoreOnlyTimetableLoader(StudyLifeDb db)
{
    public async Task<CoreOnlyTimetableData> LoadAsync(
        int authUserId, DateTimeOffset now, CancellationToken ct = default)
    {
        var horizonEnd = now.AddDays(ReminderSyncContract.HorizonDays);
        var localNow = TimeZoneInfo.ConvertTime(now, ReminderSnapshotBuilder.ShanghaiTimeZone).DateTime;
        var localDayStart = localNow.Date;
        var localEnd = TimeZoneInfo.ConvertTime(horizonEnd, ReminderSnapshotBuilder.ShanghaiTimeZone).DateTime;

        var sessions = await db.Sessions.AsNoTracking()
            .Where(s => s.AuthUserId == authUserId && s.EndTime > localDayStart && s.StartTime < localEnd)
            .OrderBy(s => s.StartTime).ThenBy(s => s.Id)
            .ToListAsync(ct);

        var sessionIds = sessions.Select(s => s.Id).ToList();
        var taskRows = sessionIds.Count == 0
            ? []
            : await db.PlanLaunchTasks.AsNoTracking()
                .Where(t => t.AuthUserId == authUserId && t.SessionId != null
                            && sessionIds.Contains(t.SessionId.Value))
                .OrderBy(t => t.Id)
                .ToListAsync(ct);

        // A session normally has one task row. If legacy data left more than one, use the newest
        // for both D2's action text and D4's occurrence text so the two adapters cannot disagree.
        var latestTaskBySession = new Dictionary<int, PlanLaunchTaskEntity>();
        foreach (var task in taskRows)
            latestTaskBySession[task.SessionId!.Value] = task;

        var courseIds = sessions.Select(s => s.CourseId).Distinct().ToList();
        var subjects = courseIds.Count == 0
            ? []
            : await db.PlanSubjects.AsNoTracking()
                .Where(s => s.AuthUserId == authUserId && courseIds.Contains(s.CourseId))
                .OrderBy(s => s.Id)
                .ToListAsync(ct);

        // D7 school-day evidence: the effective policy + the last successful auto-scheduling
        // horizon. When there is no such evidence the snapshot keeps Day=[] (D2 then says
        // Unknown before the first / after the last class rather than guessing a full day).
        var policy = await EffectivePlanPolicy.LoadForUserAsync(db, authUserId, ct);
        var autoState = await db.PlanAutoScheduleStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.AuthUserId == authUserId, ct);

        // Keep today's already-ended occurrences as click locators for notifications still in the
        // shade (for example tapping the 10:50 Math notification at 10:56). They do not produce
        // future events: D2 always drops events at or before its evaluation instant.
        var retentionStart = ReminderSnapshotBuilder.ToInstant(localDayStart);
        var d2CoverageStart = retentionStart;
        var d2CoverageEnd = horizonEnd;
        if (sessions.Count > 0)
        {
            foreach (var session in sessions)
            {
                var start = ReminderSnapshotBuilder.ToInstant(session.StartTime);
                var end = ReminderSnapshotBuilder.ToInstant(session.EndTime);
                if (start < d2CoverageStart) d2CoverageStart = start;
                if (end > d2CoverageEnd) d2CoverageEnd = end;
            }
        }

        var evidence = CoreOnlySchoolDayEvidenceBuilder.Build(
            policy, autoState, sessions, d2CoverageStart, d2CoverageEnd);
        var snapshot = ExistingTimetableSnapshotMapper.Map(
            authUserId,
            now.ToUnixTimeMilliseconds(),
            now,
            d2CoverageStart,
            d2CoverageEnd,
            sessions,
            latestTaskBySession.Values,
            subjects,
            evidence.CompleteDays,
            evidence.Lunches,
            policy,
            evidence.Dismissals);

        return new CoreOnlyTimetableData(snapshot, sessions, latestTaskBySession, subjects);
    }
}

/// <summary>
/// D6 composition point for the two core-only server contracts. D2 owns classroom decisions and
/// event generation; D4 owns the minimal wire snapshot. This service only maps the existing rows
/// once, feeds the generated events into D4's snapshot builder and never changes schedule data.
/// </summary>
public sealed class CoreOnlyReminderSnapshotService(StudyLifeDb db, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    /// <summary>Product policy: no 5-minute wrap-up sound/vibration; preparation, class bells and
    /// the lunch-end pre-class reminder remain.</summary>
    public static readonly ReminderOptions ProductReminderOptions =
        new(WrapUpLeadMinutes: 0, LunchEndLeadMinutes: 5, PreparationLeadMinutes: 5);

    public async Task<ClassClockStatus> GetClockStatusAsync(
        int authUserId, DateTimeOffset? asOf = null, CancellationToken ct = default)
    {
        var now = asOf ?? _clock.GetUtcNow();
        var data = await new CoreOnlyTimetableLoader(db).LoadAsync(authUserId, now, ct);
        return ClassroomClock.GetStatus(data.Snapshot, now, ProductReminderOptions);
    }

    public async Task<ReminderScheduleSnapshotDto> BuildAsync(
        int authUserId, DateTimeOffset now, CancellationToken ct = default)
    {
        var data = await new CoreOnlyTimetableLoader(db).LoadAsync(authUserId, now, ct);
        var baseSnapshot = ReminderSnapshotBuilder.Build(
            authUserId,
            data.Sessions,
            new Dictionary<int, PlanLaunchTaskEntity>(data.LatestTaskBySession),
            now,
            events: null,
            coverageStart: ReminderSnapshotBuilder.ToInstant(
                TimeZoneInfo.ConvertTime(now, ReminderSnapshotBuilder.ShanghaiTimeZone).DateTime.Date));

        // Use D2's mapped/validated occurrence facts (including its subject fallbacks and its
        // verified-teacher rule) for the wire occurrences as well. Session identity and timestamps
        // remain D4's and are not derived from event text.
        var d2Classes = data.Snapshot.Classes
            .GroupBy(c => c.ClassId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var occurrence in baseSnapshot.Occurrences)
        {
            if (!TryToClassId(occurrence.OccurrenceId, out var classId)
                || !d2Classes.TryGetValue(classId, out var source))
            {
                continue;
            }
            occurrence.Subject = Clip(source.Subject, 120) ?? "";
            occurrence.Teacher = Clip(source.Teacher, 120);
            occurrence.Topic = Clip(source.Topic, 400);
            occurrence.ActionText = Clip(source.ActionText, 1600);
        }

        var result = ClassroomClock.Evaluate(data.Snapshot, now, ProductReminderOptions);
        var included = baseSnapshot.Occurrences
            .Select(o => o.OccurrenceId)
            .ToHashSet(StringComparer.Ordinal);
        var events = new List<ReminderEventDto>();
        if (result.Plan.Validity == SnapshotValidity.Valid)
        {
            foreach (var item in result.Plan.Events)
            {
                if (item.TriggerAt <= now || item.TriggerAt >= baseSnapshot.CoverageEnd) continue;
                if (!TryToOccurrenceId(item.SourceClassId, out var occurrenceId)
                    || !TryToOccurrenceId(item.TargetClassId, out var targetOccurrenceId)
                    || !included.Contains(occurrenceId)
                    || !included.Contains(targetOccurrenceId))
                {
                    continue;
                }

                events.Add(new ReminderEventDto
                {
                    OccurrenceId = occurrenceId,
                    EventType = WireType(item.Type),
                    TriggerAt = item.TriggerAt.ToUniversalTime(),
                    Version = "",
                    Title = Clip(item.Title, 200),
                    Body = Clip(item.Body, 1000),
                    TargetOccurrenceId = targetOccurrenceId,
                });
            }
        }

        // D7 already resolved the effective policy lunch windows into the timetable snapshot's
        // days. Expose exactly those real windows to the device; never invent one from a gap or
        // from fixed clock times. Only windows fully inside the effective D4 coverage are kept
        // so the native strict coverage check can never reject an otherwise valid snapshot.
        var lunchWindows = data.Snapshot.Days
            .Where(day => day?.Lunch is not null)
            .Select(day => new
            {
                StartAt = day.Lunch!.StartsAt.ToUniversalTime(),
                EndAt = day.Lunch.EndsAt.ToUniversalTime(),
            })
            .Where(window => window.StartAt < window.EndAt
                && window.StartAt >= baseSnapshot.CoverageStart
                && window.EndAt <= baseSnapshot.CoverageEnd)
            .GroupBy(window => (window.StartAt, window.EndAt))
            .Select(group => group.Key)
            .OrderBy(window => window.StartAt)
            .ThenBy(window => window.EndAt)
            .Select(window => new ReminderLunchWindowDto
            {
                StartAt = window.StartAt,
                EndAt = window.EndAt,
            })
            .ToList();

        var snapshot = new ReminderScheduleSnapshotDto
        {
            Schema = ReminderSyncContract.Schema,
            AccountScope = baseSnapshot.AccountScope,
            GeneratedAt = baseSnapshot.GeneratedAt,
            CoverageStart = baseSnapshot.CoverageStart,
            CoverageEnd = baseSnapshot.CoverageEnd,
            Occurrences = baseSnapshot.Occurrences,
            Events = events,
            LunchWindows = lunchWindows,
        };
        snapshot.PlanVersion = ReminderSnapshotBuilder.ComputePlanVersion(snapshot);
        return snapshot;
    }

    public static string WireType(ReminderEventType type) => type switch
    {
        ReminderEventType.Preparation => "preparation",
        ReminderEventType.ClassStart => "class_start",
        ReminderEventType.WrapUp => "wrap_up",
        ReminderEventType.ClassEnd => "class_end",
        ReminderEventType.ClassEndAndStart => "class_end_and_start",
        ReminderEventType.LunchEnd => "lunch_end",
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    public static string ToOccurrenceId(string classId)
    {
        if (!TryToOccurrenceId(classId, out var occurrenceId))
            throw new FormatException("Class id must be 's:<positive integer>'.");
        return occurrenceId;
    }

    public static bool TryToOccurrenceId(string classId, out string occurrenceId)
    {
        occurrenceId = "";
        if (!classId.StartsWith("s:", StringComparison.Ordinal)) return false;
        var raw = classId[2..];
        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            return false;
        occurrenceId = "session:" + id.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    private static bool TryToClassId(string occurrenceId, out string classId)
    {
        classId = "";
        if (!occurrenceId.StartsWith("session:", StringComparison.Ordinal)) return false;
        var raw = occurrenceId["session:".Length..];
        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            return false;
        classId = "s:" + id.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    private static string? Clip(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        return value.Length <= max ? value : value[..max];
    }
}
