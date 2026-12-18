// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Shared;

namespace StudyLife.Server.Gaokao;

/// <summary>
/// D4 server adapter: turns the existing Sessions (+ optional PlanLaunchTasks for the task text)
/// into the minimal reminder snapshot that the authenticated page hands to the device store.
///
/// It does NOT create, move or complete anything. It does NOT generate reminder events (that is
/// D2's business layer) - <see cref="ReminderEventDto"/> rows passed in by a future D2 mapping are
/// versioned and returned unchanged. No note, completion flag, timer state or credential leaves
/// this class.
/// </summary>
public static class ReminderSnapshotBuilder
{
    private static readonly TimeZoneInfo Shanghai = ResolveShanghai();

    /// <summary>Schedule wall-clock times are Beijing wall-clock (the product's fixed display zone).</summary>
    public static TimeZoneInfo ShanghaiTimeZone => Shanghai;

    public static DateTimeOffset ToInstant(DateTime wallClock)
    {
        var unspecified = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, Shanghai.GetUtcOffset(unspecified)).ToUniversalTime();
    }

    public static string AccountScopeFor(int authUserId) => "account:" + authUserId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Pure snapshot construction. <paramref name="sessions"/> must be the user's rows that can
    /// intersect [now, now + horizon); the builder applies the intersection check itself.
    /// </summary>
    public static ReminderScheduleSnapshotDto Build(
        int authUserId,
        IEnumerable<StudySessionEntity> sessions,
        IReadOnlyDictionary<int, PlanLaunchTaskEntity>? latestTaskBySession,
        DateTimeOffset generatedAt,
        IReadOnlyList<ReminderEventDto>? events = null,
        DateTimeOffset? coverageStart = null)
    {
        var effectiveStart = (coverageStart ?? generatedAt).ToUniversalTime();
        var coverageStartAt = effectiveStart;
        var coverageEnd = generatedAt.AddDays(ReminderSyncContract.HorizonDays);
        var startWall = TimeZoneInfo.ConvertTime(coverageStartAt, Shanghai).DateTime;
        var endWall = TimeZoneInfo.ConvertTime(coverageEnd, Shanghai).DateTime;

        var ordered = sessions
            .Where(s => s.EndTime > startWall && s.StartTime < endWall)
            .Select(s => (Session: s, Start: ToInstant(s.StartTime), End: ToInstant(s.EndTime)))
            .Where(x => x.End > coverageStartAt && x.Start < coverageEnd && x.End > x.Start)
            .OrderBy(x => x.Start).ThenBy(x => x.Session.Id)
            .ToList();

        var occurrences = new List<ReminderOccurrenceDto>();
        var usedBytes = 0;
        var effectiveCoverageEnd = coverageEnd;
        foreach (var (session, start, end) in ordered)
        {
            if (occurrences.Count >= ReminderSyncContract.MaxOccurrences)
            {
                effectiveCoverageEnd = Earlier(effectiveCoverageEnd, start);
                break;
            }

            PlanLaunchTaskEntity? task = null;
            if (latestTaskBySession != null && session.Id != 0)
                latestTaskBySession.TryGetValue(session.Id, out task);

            var action = Clip(NormalizeText(task?.Instructions), 1600);
            var topic = Clip(NormalizeText(session.Topic), 400);
            var subject = Clip(NormalizeText(session.CourseName), 120);
            var occurrence = new ReminderOccurrenceDto
            {
                OccurrenceId = "session:" + session.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                StartAt = start,
                EndAt = end,
                Subject = subject ?? "",
                Teacher = null, // no per-session teacher exists in the current data; never guessed
                Topic = topic,
                ActionText = action,
            };

            var entryBytes = EstimateBytes(occurrence);
            if (usedBytes + entryBytes > ReminderSyncContract.MaxOccurrenceBytes && occurrences.Count > 0)
            {
                // Coverage stops at the first omitted class: the client keeps its older plan
                // beyond this point instead of treating the missing tail as "no classes".
                effectiveCoverageEnd = Earlier(effectiveCoverageEnd, start);
                break;
            }
            occurrences.Add(occurrence);
            usedBytes += entryBytes;
        }

        var snapshot = new ReminderScheduleSnapshotDto
        {
            Schema = ReminderSyncContract.Schema,
            AccountScope = AccountScopeFor(authUserId),
            GeneratedAt = generatedAt,
            CoverageStart = coverageStartAt,
            CoverageEnd = effectiveCoverageEnd,
            Occurrences = occurrences,
            Events = events?.ToList() ?? [],
        };
        snapshot.PlanVersion = ComputePlanVersion(snapshot);
        return snapshot;
    }

    /// <summary>
    /// Content digest of the snapshot's plan data (not of coverage or generation time). Stable
    /// across restarts and repeated reads; changes whenever any occurrence field or event field
    /// changes. D2's event list is included, so a new event/body forces a new version. Optional
    /// lunch windows are appended (sorted by start/end) ONLY when present, so snapshots without
    /// lunches keep the exact legacy hash and a lunch-only change still yields a new version.
    /// </summary>
    public static string ComputePlanVersion(ReminderScheduleSnapshotDto snapshot)
    {
        var sb = new StringBuilder();
        sb.Append("v1\n").Append(snapshot.AccountScope).Append('\n');
        foreach (var o in snapshot.Occurrences.OrderBy(o => o.OccurrenceId, StringComparer.Ordinal))
        {
            sb.Append("o\u001f").Append(o.OccurrenceId)
                .Append('\u001f').Append(o.StartAt.ToUnixTimeMilliseconds())
                .Append('\u001f').Append(o.EndAt.ToUnixTimeMilliseconds())
                .Append('\u001f').Append(o.Subject)
                .Append('\u001f').Append(NullMark(o.Teacher))
                .Append('\u001f').Append(NullMark(o.Topic))
                .Append('\u001f').Append(NullMark(o.ActionText))
                .Append('\n');
        }
        foreach (var e in snapshot.Events
                     .OrderBy(e => e.OccurrenceId, StringComparer.Ordinal)
                     .ThenBy(e => e.EventType, StringComparer.Ordinal)
                     .ThenBy(e => e.TriggerAt.ToUnixTimeMilliseconds())
                     .ThenBy(e => e.TargetOccurrenceId ?? "", StringComparer.Ordinal))
        {
            sb.Append("e\u001f").Append(e.OccurrenceId)
                .Append('\u001f').Append(e.EventType)
                .Append('\u001f').Append(e.TriggerAt.ToUnixTimeMilliseconds())
                .Append('\u001f').Append(e.Version)
                .Append('\u001f').Append(NullMark(e.Title))
                .Append('\u001f').Append(NullMark(e.Body))
                .Append('\u001f').Append(NullMark(e.TargetOccurrenceId))
                .Append('\n');
        }
        if (snapshot.LunchWindows is { Count: > 0 } lunchWindows)
        {
            foreach (var l in lunchWindows
                         .OrderBy(l => l.StartAt.ToUnixTimeMilliseconds())
                         .ThenBy(l => l.EndAt.ToUnixTimeMilliseconds()))
            {
                sb.Append("l\u001f").Append(l.StartAt.ToUnixTimeMilliseconds())
                    .Append('\u001f').Append(l.EndAt.ToUnixTimeMilliseconds())
                    .Append('\n');
            }
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return "v1-" + Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string NullMark(string? value) => value is null ? "\u0000" : "=" + value;

    private static DateTimeOffset Earlier(DateTimeOffset a, DateTimeOffset b) => a <= b ? a : b;

    private static string? NormalizeText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Clip(string? value, int max)
    {
        if (value is null) return null;
        return value.Length <= max ? value : value[..max];
    }

    private static int EstimateBytes(ReminderOccurrenceDto o) =>
        128 + Encoding.UTF8.GetByteCount(o.OccurrenceId)
            + Encoding.UTF8.GetByteCount(o.Subject)
            + Encoding.UTF8.GetByteCount(o.Teacher ?? "")
            + Encoding.UTF8.GetByteCount(o.Topic ?? "")
            + Encoding.UTF8.GetByteCount(o.ActionText ?? "");

    private static TimeZoneInfo ResolveShanghai()
    {
        foreach (var id in new[] { "Asia/Shanghai", "China Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("Asia/Shanghai", TimeSpan.FromHours(8), "Asia/Shanghai", "Asia/Shanghai");
    }
}

/// <summary>
/// Reads the snapshot inputs for one authenticated account. Query-only: no writes, no cache, no
/// change signals. Returns only the fields listed in <see cref="ReminderOccurrenceDto"/>.
/// </summary>
public sealed class ReminderSnapshotService(StudyLifeDb db)
{
    public async Task<ReminderScheduleSnapshotDto> BuildAsync(int authUserId, DateTimeOffset now, CancellationToken ct)
    {
        var localNow = TimeZoneInfo.ConvertTime(now, ReminderSnapshotBuilder.ShanghaiTimeZone).DateTime;
        var localEnd = TimeZoneInfo.ConvertTime(now.AddDays(ReminderSyncContract.HorizonDays),
            ReminderSnapshotBuilder.ShanghaiTimeZone).DateTime;

        var sessions = await db.Sessions.AsNoTracking()
            .Where(s => s.AuthUserId == authUserId && s.EndTime > localNow && s.StartTime < localEnd)
            .OrderBy(s => s.StartTime).ThenBy(s => s.Id)
            .Select(s => new StudySessionEntity
            {
                Id = s.Id, AuthUserId = s.AuthUserId, CourseId = s.CourseId, CourseName = s.CourseName,
                StartTime = s.StartTime, EndTime = s.EndTime, Topic = s.Topic,
            })
            .ToListAsync(ct);

        var ids = sessions.Select(s => s.Id).ToList();
        var tasks = ids.Count == 0
            ? []
            : await db.PlanLaunchTasks.AsNoTracking()
                .Where(t => t.AuthUserId == authUserId && t.SessionId != null && ids.Contains(t.SessionId.Value))
                .OrderBy(t => t.Id)
                .Select(t => new { t.SessionId, t.Instructions })
                .ToListAsync(ct);
        var taskBySession = new Dictionary<int, PlanLaunchTaskEntity>();
        foreach (var t in tasks)
        {
            // A session normally has one task row; if an old flow left more, the newest wins.
            taskBySession[t.SessionId!.Value] = new PlanLaunchTaskEntity { Instructions = t.Instructions };
        }

        return ReminderSnapshotBuilder.Build(authUserId, sessions, taskBySession, now);
    }
}
