// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Server.Auth;
using StudyLife.Server.Controllers;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Tests.CoreOnly.D7;

/// <summary>
/// U3 read-only history surface over D7's unified feedback. Proves that the records page can
/// show every original lesson of a range (including lessons without a record, withdrawn lessons
/// with an archived record, legacy-only lessons and unplaced legacy history) and that its
/// numbers are exactly the D7 unified statistics.
/// </summary>
public class UnifiedFeedbackHistoryTests
{
    private const int Account = 1;

    private static async Task<FeedbackSaveResult> SubmitAsync(
        HttpClient client, string lessonId, string submissionId, FeedbackRegistrationKind kind,
        int? minutes, long expectedRevision = 0, string? note = null, string? blocker = null)
    {
        var response = await client.PostAsJsonAsync(
            $"{CoreOnlyFeedbackController.RoutePrefix}/lessons/{lessonId}/submissions",
            new FeedbackSubmission
            {
                AccountId = Account,
                LessonId = lessonId,
                SubmissionId = submissionId,
                Kind = kind,
                ActualMinutes = minutes,
                ExpectedRevision = expectedRevision,
                SelfNote = note,
                Blocker = blocker,
            });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<FeedbackSaveResult>())!;
    }

    [Fact]
    public async Task History_shows_all_states_withdrawals_and_unplaced_legacy_and_matches_stats()
    {
        using var factory = new CustomWebApplicationFactory();
        var day1 = new DateTime(2026, 11, 2);
        var day2 = new DateTime(2026, 11, 4);
        var ids = new Dictionary<string, int>();
        await factory.WithDbAsync(async db =>
        {
            async Task<int> AddSession(string key, DateTime start, int minutes, string subject)
            {
                var session = new StudySessionEntity
                {
                    AuthUserId = Account, CourseId = 990000 + ids.Count, CourseName = subject,
                    StartTime = start, EndTime = start.AddMinutes(minutes), Topic = key + " topic",
                };
                db.Sessions.Add(session);
                await db.SaveChangesAsync();
                ids[key] = session.Id;
                return session.Id;
            }

            await AddSession("legacy", day1.AddHours(10), 50, "数学");
            await AddSession("unregistered", day1.AddHours(11), 50, "英语");
            await AddSession("merged", day1.AddHours(14), 50, "物理");
            await AddSession("timed", day2.AddHours(10), 50, "化学");
            await AddSession("zero", day2.AddHours(11), 50, "生物");
            await AddSession("whole", day2.AddHours(14), 45, "语文");
            await AddSession("withdrawn", day2.AddHours(20), 50, "数学");

            db.PlanLaunchTasks.AddRange(
                new PlanLaunchTaskEntity
                {
                    AuthUserId = Account, TaskKey = "u3-legacy", SessionId = ids["legacy"], SubjectId = "math",
                    CourseId = 1, TaskType = "practice", UpdatedAt = day1.AddHours(18),
                    ActualMinutes = 30, SelfNote = "旧记录备注",
                },
                new PlanLaunchTaskEntity
                {
                    AuthUserId = Account, TaskKey = "u3-merged-legacy", SessionId = ids["merged"], SubjectId = "physics",
                    CourseId = 1, TaskType = "practice", UpdatedAt = day1.AddHours(18),
                    ActualMinutes = 45, SelfNote = "旧备注（会被 D5 取代）",
                },
                new PlanLaunchTaskEntity
                {
                    AuthUserId = Account, TaskKey = "u3-timer", SessionId = ids["timed"], SubjectId = "chemistry",
                    CourseId = 1, TaskType = "practice", UpdatedAt = day2.AddHours(18),
                    RunStartedAt = day2.AddHours(10), AccumulatedSeconds = 120,
                },
                new PlanLaunchTaskEntity
                {
                    AuthUserId = Account, TaskKey = "u3-orphan", SessionId = null, SubjectId = "biology",
                    CourseId = 1, TaskType = "practice", UpdatedAt = day2.AddDays(-3),
                    ActualMinutes = 40,
                });
            await db.SaveChangesAsync();
        });

        var client = factory.CreateClient();

        // D5 record on a merged legacy lesson: explicit 20 wins over legacy 45.
        var merged = await SubmitAsync(client, "s:" + ids["merged"], "u3-hist-merged",
            FeedbackRegistrationKind.Partial, 20, note: "新备注");
        Assert.Equal(FeedbackSaveOutcome.Saved, merged.Outcome);
        // Explicit zero and whole-session (45 planned minutes).
        var zero = await SubmitAsync(client, "s:" + ids["zero"], "u3-hist-zero",
            FeedbackRegistrationKind.NotStudied, 0);
        Assert.Equal(FeedbackSaveOutcome.Saved, zero.Outcome);
        var whole = await SubmitAsync(client, "s:" + ids["whole"], "u3-hist-whole",
            FeedbackRegistrationKind.WholeSession, null);
        Assert.Equal(FeedbackSaveOutcome.Saved, whole.Outcome);
        Assert.Equal(45, whole.Current!.ConfirmedMinutes);
        // A record that is later withdrawn (session deleted): kept and visible on its archived day.
        var withdrawn = await SubmitAsync(client, "s:" + ids["withdrawn"], "u3-hist-withdrawn",
            FeedbackRegistrationKind.Partial, 15, note: "撤课后保留");
        Assert.Equal(FeedbackSaveOutcome.Saved, withdrawn.Outcome);
        await factory.WithDbAsync(async db =>
        {
            var session = await db.Sessions.IgnoreQueryFilters().SingleAsync(s => s.Id == ids["withdrawn"]);
            db.Sessions.Remove(session);
            await db.SaveChangesAsync();
        });

        var stats = await client.GetFromJsonAsync<UnifiedFeedbackStats>(
            $"{CoreOnlyFeedbackController.RoutePrefix}/stats?from=2026-11-01&to=2026-11-07");
        Assert.NotNull(stats);
        Assert.Equal(30 + 20 + 0 + 45 + 15, stats!.ConfirmedMinutes); // 110
        Assert.Equal(5, stats.RecordCount);
        Assert.Equal(4, stats.StudiedRecordCount);
        Assert.Equal(1, stats.Sources.LegacyConfirmedRecordCount); // legacy-only lesson A (30)
        Assert.Equal(4, stats.Sources.NewConfirmedRecordCount); // merged 20 + zero 0 + whole 45 + withdrawn 15
        Assert.Equal(1, stats.Sources.LegacySupersededRecordCount); // merged's legacy 45
        Assert.Equal(1, stats.Sources.UnplacedLegacyRecordCount); // orphan legacy task only
        Assert.Equal(40, stats.Sources.UnplacedLegacyConfirmedMinutes);
        Assert.Contains(stats.UnplacedLegacy, u => u.TaskKey == "u3-orphan" && u.ConfirmedMinutes == 40);

        var history = await client.GetFromJsonAsync<UnifiedFeedbackHistory>(
            $"{CoreOnlyFeedbackHistoryController.RoutePrefix}?from=2026-11-01&to=2026-11-07");
        Assert.NotNull(history);
        Assert.Equal(7, history!.Items.Count);
        var byId = history.Items.ToDictionary(i => i.LessonId);
        Assert.Equal(FeedbackState.LegacyRecorded, byId["s:" + ids["legacy"]].View.State);
        Assert.Equal(30, byId["s:" + ids["legacy"]].View.ConfirmedMinutes);
        Assert.Equal("legacy", byId["s:" + ids["legacy"]].View.RecordSource);
        // U3 regression: a legacy-only record must carry the original lesson's times (loaded
        // from Sessions), not PlanLaunchTasks.UpdatedAt as both start and end.
        var legacyItem = byId["s:" + ids["legacy"]];
        Assert.Equal(legacyItem.View.Lesson.StartsAt, legacyItem.StartsAt);
        Assert.Equal(legacyItem.View.Lesson.EndsAt, legacyItem.EndsAt);
        Assert.Equal(legacyItem.View.Lesson.StartsAt, legacyItem.View.Record!.LessonStartsAt);
        Assert.Equal(legacyItem.View.Lesson.EndsAt, legacyItem.View.Record!.LessonEndsAt);
        Assert.Equal(TimeSpan.FromMinutes(50),
            legacyItem.View.Record!.LessonEndsAt - legacyItem.View.Record!.LessonStartsAt);
        Assert.Equal(FeedbackState.Unregistered, byId["s:" + ids["unregistered"]].View.State);
        Assert.Null(byId["s:" + ids["unregistered"]].View.ConfirmedMinutes);
        Assert.False(byId["s:" + ids["unregistered"]].View.HasRecord);
        Assert.Equal(FeedbackState.Partial, byId["s:" + ids["merged"]].View.State);
        Assert.Equal(20, byId["s:" + ids["merged"]].View.ConfirmedMinutes);
        Assert.Equal("merged", byId["s:" + ids["merged"]].View.RecordSource);
        Assert.Equal("新备注", byId["s:" + ids["merged"]].View.Record!.SelfNote);
        Assert.Equal(FeedbackState.Timed, byId["s:" + ids["timed"]].View.State);
        Assert.Null(byId["s:" + ids["timed"]].View.ConfirmedMinutes);
        Assert.True(byId["s:" + ids["timed"]].View.TimerSeconds >= 120);
        Assert.Equal(FeedbackState.NotStudied, byId["s:" + ids["zero"]].View.State);
        Assert.Equal(0, byId["s:" + ids["zero"]].View.ConfirmedMinutes);
        Assert.True(byId["s:" + ids["zero"]].View.CountsAsConfirmedRecord);
        Assert.Equal(FeedbackState.WholeSession, byId["s:" + ids["whole"]].View.State);
        Assert.Equal(45, byId["s:" + ids["whole"]].View.ConfirmedMinutes);
        Assert.Equal(FeedbackState.Partial, byId["s:" + ids["withdrawn"]].View.State);
        Assert.True(byId["s:" + ids["withdrawn"]].View.Lesson.IsWithdrawn);
        Assert.Equal(15, byId["s:" + ids["withdrawn"]].View.ConfirmedMinutes);
        Assert.Equal("撤课后保留", byId["s:" + ids["withdrawn"]].View.Record!.SelfNote);

        // History sums equal the unified statistics - not a single minute counted twice.
        Assert.Equal(stats.ConfirmedMinutes, history.Items.Where(i => i.View.ConfirmedMinutes is not null)
            .Sum(i => i.View.ConfirmedMinutes!.Value));
        Assert.Equal(stats.RecordCount, history.Items.Count(i => i.View.CountsAsConfirmedRecord));
        Assert.Equal(stats.Sources, history.Sources);
        Assert.Equal(stats.UnplacedLegacy.Select(u => u.TaskKey), history.UnplacedLegacy.Select(u => u.TaskKey));
        Assert.DoesNotContain(history.Items, i => i.LessonId == "s:" + ids["withdrawn"] && i.StudyDate != new DateOnly(2026, 11, 4));
        // Day grouping: the archived date decides, not the query range or today's clock.
        Assert.All(history.Items.Where(i => i.StudyDate == new DateOnly(2026, 11, 2)),
            i => Assert.True(i.StartsAt < new DateTimeOffset(2026, 11, 3, 0, 0, 0, TimeSpan.FromHours(8))));
    }

    [Fact]
    public async Task Month_index_covers_cross_month_history_and_agrees_with_range_history()
    {
        using var factory = new CustomWebApplicationFactory();
        var oct = new DateTime(2026, 10, 12);
        var nov = new DateTime(2026, 11, 9);
        var dec = new DateTime(2026, 12, 1);
        var ids = new List<int>();
        await factory.WithDbAsync(async db =>
        {
            foreach (var (start, subject) in new[] { (oct, "数学"), (nov, "英语"), (dec, "物理"), (dec.AddHours(2), "化学"), (new DateTime(2026, 9, 3), "生物") })
            {
                var session = new StudySessionEntity
                {
                    AuthUserId = Account, CourseId = 880000 + ids.Count, CourseName = subject,
                    StartTime = start, EndTime = start.AddMinutes(40), Topic = subject + "专题",
                };
                db.Sessions.Add(session);
                await db.SaveChangesAsync();
                ids.Add(session.Id);
            }
        });
        var client = factory.CreateClient();
        await SubmitAsync(client, "s:" + ids[0], "u3-month-1", FeedbackRegistrationKind.Partial, 25, note: "十月");
        await SubmitAsync(client, "s:" + ids[1], "u3-month-2", FeedbackRegistrationKind.Partial, 30);
        await SubmitAsync(client, "s:" + ids[2], "u3-month-3", FeedbackRegistrationKind.NotStudied, 0);
        await SubmitAsync(client, "s:" + ids[3], "u3-month-4", FeedbackRegistrationKind.WholeSession, null);
        // September lesson stays unregistered: it must not create a month bucket on its own.

        var months = await client.GetFromJsonAsync<UnifiedFeedbackMonths>(
            $"{CoreOnlyFeedbackHistoryController.RoutePrefix}/months");
        Assert.NotNull(months);
        var list = months!.Months;
        Assert.Equal(new[] { new DateOnly(2026, 12, 1), new DateOnly(2026, 11, 1), new DateOnly(2026, 10, 1) },
            list.Select(m => m.Month).ToList());
        var decRow = list.Single(m => m.Month == new DateOnly(2026, 12, 1));
        Assert.Equal(0 + 40, decRow.ConfirmedMinutes);
        Assert.Equal(2, decRow.RecordCount);
        Assert.Equal(1, decRow.StudiedRecordCount); // zero-minute record is counted but not "studied"
        Assert.Equal(30, list.Single(m => m.Month == new DateOnly(2026, 11, 1)).ConfirmedMinutes);
        Assert.Equal(25, list.Single(m => m.Month == new DateOnly(2026, 10, 1)).ConfirmedMinutes);
        Assert.DoesNotContain(list, m => m.Month == new DateOnly(2026, 9, 1));

        // Each month's range history sum equals its month index entry (same unified口径).
        foreach (var month in list)
        {
            var from = month.Month;
            var to = month.Month.AddMonths(1).AddDays(-1);
            var history = await client.GetFromJsonAsync<UnifiedFeedbackHistory>(
                $"{CoreOnlyFeedbackHistoryController.RoutePrefix}?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
            Assert.NotNull(history);
            Assert.Equal(month.ConfirmedMinutes,
                history!.Items.Where(i => i.View.ConfirmedMinutes is not null)
                    .Sum(i => i.View.ConfirmedMinutes!.Value));
            Assert.Equal(month.RecordCount, history.Items.Count(i => i.View.CountsAsConfirmedRecord));
        }

        // A single-day range still returns the unregistered lesson with unknown minutes (never 0).
        var sep = await client.GetFromJsonAsync<UnifiedFeedbackHistory>(
            $"{CoreOnlyFeedbackHistoryController.RoutePrefix}?from=2026-09-03&to=2026-09-03");
        var sepItem = Assert.Single(sep!.Items);
        Assert.Equal(FeedbackState.Unregistered, sepItem.View.State);
        Assert.Null(sepItem.View.ConfirmedMinutes);
    }

    [Fact]
    public async Task History_and_month_index_are_scoped_to_the_authenticated_account()
    {
        using var factory = new CustomWebApplicationFactory();
        var start = new DateTime(2026, 11, 20, 10, 0, 0);
        var firstId = await factory.WithDbAsync(async db =>
        {
            var user = new AuthUserEntity { DisplayName = "U3 second user", CreatedAt = DateTime.UtcNow };
            db.AuthUsers.Add(user);
            var session = new StudySessionEntity
            {
                AuthUserId = Account, CourseId = 77, CourseName = "数学",
                StartTime = start, EndTime = start.AddMinutes(50), Topic = "第一账号",
            };
            db.Sessions.Add(session);
            await db.SaveChangesAsync();
            var other = new StudySessionEntity
            {
                AuthUserId = user.Id, CourseId = 78, CourseName = "英语",
                StartTime = start, EndTime = start.AddMinutes(50), Topic = "第二账号",
            };
            db.Sessions.Add(other);
            await db.SaveChangesAsync();
            return (First: session.Id, Second: other.Id, UserId: user.Id);
        });
        var first = factory.CreateClient();
        var secondToken = await factory.WithDbAsync(async db =>
        {
            var issued = AuthSessionService.IssueSession(db, firstId.UserId, DateTime.UtcNow);
            await db.SaveChangesAsync();
            return issued;
        });
        var second = factory.CreateClient();
        second.DefaultRequestHeaders.Remove(AuthSessionService.TokenHeaderName);
        second.DefaultRequestHeaders.Add(AuthSessionService.TokenHeaderName, secondToken);

        await SubmitAsync(first, "s:" + firstId.First, "u3-acct-a", FeedbackRegistrationKind.Partial, 22, note: "A 的备注");
        // Account 2 submits via its own session; AccountId in the body is ignored by the controller.
        var secondSubmit = await second.PostAsJsonAsync(
            $"{CoreOnlyFeedbackController.RoutePrefix}/lessons/s:{firstId.Second}/submissions",
            new FeedbackSubmission
            {
                AccountId = Account, LessonId = "s:" + firstId.First, SubmissionId = "u3-acct-b",
                Kind = FeedbackRegistrationKind.Partial, ActualMinutes = 33, ExpectedRevision = 0,
                SelfNote = "B 的备注",
            });
        Assert.Equal(HttpStatusCode.OK, secondSubmit.StatusCode);

        var firstHistory = await first.GetFromJsonAsync<UnifiedFeedbackHistory>(
            $"{CoreOnlyFeedbackHistoryController.RoutePrefix}?from=2026-11-16&to=2026-11-22");
        var secondHistory = await second.GetFromJsonAsync<UnifiedFeedbackHistory>(
            $"{CoreOnlyFeedbackHistoryController.RoutePrefix}?from=2026-11-16&to=2026-11-22");
        Assert.Equal(new[] { "s:" + firstId.First }, firstHistory!.Items.Select(i => i.LessonId).ToList());
        Assert.Equal(new[] { "s:" + firstId.Second }, secondHistory!.Items.Select(i => i.LessonId).ToList());
        Assert.Equal(22, firstHistory.Items[0].View.ConfirmedMinutes);
        Assert.DoesNotContain("B 的备注", firstHistory.Items[0].View.Record!.SelfNote ?? "");
        Assert.Equal(33, secondHistory.Items[0].View.ConfirmedMinutes);
        Assert.Equal("B 的备注", secondHistory.Items[0].View.Record!.SelfNote);

        var firstMonths = await first.GetFromJsonAsync<UnifiedFeedbackMonths>(
            $"{CoreOnlyFeedbackHistoryController.RoutePrefix}/months");
        var secondMonths = await second.GetFromJsonAsync<UnifiedFeedbackMonths>(
            $"{CoreOnlyFeedbackHistoryController.RoutePrefix}/months");
        Assert.Equal(22, Assert.Single(firstMonths!.Months).ConfirmedMinutes);
        Assert.Equal(33, Assert.Single(secondMonths!.Months).ConfirmedMinutes);
    }

    [Fact]
    public async Task History_rejects_reversed_or_excessive_ranges()
    {
        using var factory = new CustomWebApplicationFactory();
        var client = factory.CreateClient();
        var reversed = await client.GetAsync($"{CoreOnlyFeedbackHistoryController.RoutePrefix}?from=2026-11-02&to=2026-11-01");
        Assert.Equal(HttpStatusCode.BadRequest, reversed.StatusCode);
        var excessive = await client.GetAsync($"{CoreOnlyFeedbackHistoryController.RoutePrefix}?from=2025-01-01&to=2026-12-31");
        Assert.Equal(HttpStatusCode.BadRequest, excessive.StatusCode);
        var invalid = await client.GetAsync($"{CoreOnlyFeedbackHistoryController.RoutePrefix}?from=not-a-date&to=2026-11-01");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var fullYear = await client.GetAsync($"{CoreOnlyFeedbackHistoryController.RoutePrefix}?from=2026-01-01&to=2026-12-31");
        Assert.Equal(HttpStatusCode.OK, fullYear.StatusCode);
    }
}
