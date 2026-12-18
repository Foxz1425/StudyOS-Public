// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Server.Gaokao.CoreOnly.Feedback;
using Xunit.Abstractions;

namespace StudyLife.Server.Tests.CoreOnly.D5;

/// <summary>One isolated scenario per fresh store; each row records the account totals before
/// and after the action so a reviewer can see minutes and record count side by side.</summary>
public class FeedbackScenarioMatrixTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private static readonly DateOnly WeekOneFrom = new(2026, 12, 14);
    private static readonly DateOnly WeekOneTo = new(2026, 12, 20);
    private static readonly DateOnly WeekTwoFrom = new(2026, 12, 21);
    private static readonly DateOnly WeekTwoTo = new(2026, 12, 27);

    private static DateTimeOffset At(int day, int hour, int minute) =>
        new(2026, 12, day, hour, minute, 0, Beijing);

    private static FeedbackLesson Lesson(string id, int day, int hour, int minute, int minutes, string subject = "math") =>
        new(1, id, "plan-v1", At(day, hour, minute), At(day, hour, minute).AddMinutes(minutes),
            subject, "老师", "原任务");

    private static FeedbackSubmission Submission(
        string lessonId, string submissionId, FeedbackRegistrationKind? kind = null,
        int? minutes = null, long? expectedRevision = null, int account = 1) =>
        new()
        {
            AccountId = account,
            LessonId = lessonId,
            SubmissionId = submissionId,
            Kind = kind,
            ActualMinutes = minutes,
            ExpectedRevision = expectedRevision,
        };

    private void Row(string name, FeedbackStats before, FeedbackStats after)
    {
        output.WriteLine($"{name} | before={before.ConfirmedMinutes}min/{before.RecordCount}rec | after={after.ConfirmedMinutes}min/{after.RecordCount}rec");
    }

    [Fact]
    public async Task Isolated_scenarios_record_minutes_and_count_before_and_after()
    {
        var now = At(18, 12, 0);

        // 未登记: no action, still unknown.
        {
            var store = new InMemoryFeedbackStore();
            store.AddLesson(Lesson("unregistered", 18, 10, 0, 50));
            var service = new FeedbackService(store, new FixedTimeProvider(now));
            var before = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            var after = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            Row("未登记(不保存)", before, after);
            Assert.Equal((0, 0), (after.ConfirmedMinutes, after.RecordCount));
        }

        // 无计时整节: explicit whole-session confirmation uses the planned minutes.
        {
            var store = new InMemoryFeedbackStore();
            store.AddLesson(Lesson("whole", 18, 10, 0, 50));
            var service = new FeedbackService(store, new FixedTimeProvider(now));
            var before = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            await service.SaveAsync(1, Submission("whole", "s-whole", FeedbackRegistrationKind.WholeSession));
            var after = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            Row("无计时整节", before, after);
            Assert.Equal((50, 1), (after.ConfirmedMinutes, after.RecordCount));
        }

        // 部分学习: the entered minutes win over the 50 planned minutes.
        {
            var store = new InMemoryFeedbackStore();
            store.AddLesson(Lesson("partial", 18, 10, 0, 50));
            var service = new FeedbackService(store, new FixedTimeProvider(now));
            var before = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            await service.SaveAsync(1, Submission("partial", "s-partial", FeedbackRegistrationKind.Partial, 20));
            var after = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            Row("部分学习", before, after);
            Assert.Equal((20, 1), (after.ConfirmedMinutes, after.RecordCount));
        }

        // 没学习: zero minutes, but the explicit confirmation is a record (not unknown).
        {
            var store = new InMemoryFeedbackStore();
            store.AddLesson(Lesson("none", 18, 10, 0, 50));
            var service = new FeedbackService(store, new FixedTimeProvider(now));
            var before = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            await service.SaveAsync(1, Submission("none", "s-none", FeedbackRegistrationKind.NotStudied));
            var after = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            Row("没学习(确认0分钟)", before, after);
            Assert.Equal((0, 1), (after.ConfirmedMinutes, after.RecordCount));
            Assert.Equal(0, after.StudiedRecordCount);
        }

        // 跨节补记/旧通知: at 10:56 the old math notification can only register math.
        {
            var store = new InMemoryFeedbackStore();
            store.AddLesson(Lesson("math", 18, 10, 0, 50));
            store.AddLesson(Lesson("english", 18, 10, 55, 35, "english"));
            var service = new FeedbackService(store, new FixedTimeProvider(At(18, 10, 56)));
            var before = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            await service.SaveAsync(1, Submission("math", "s-math", FeedbackRegistrationKind.WholeSession));
            var after = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            Row("跨节/旧通知只记原课次", before, after);
            Assert.Equal((50, 1), (after.ConfirmedMinutes, after.RecordCount));
            Assert.Equal(FeedbackState.Unregistered, (await service.GetLessonAsync(1, "english"))!.State);
        }

        // 重试: failure before commit leaves 0/0; the same submission id then writes 50/1.
        {
            var store = new InMemoryFeedbackStore();
            store.AddLesson(Lesson("retry", 18, 10, 0, 50));
            var faulty = new FaultInjectingFeedbackStore(store) { FailNextSaveBeforeCommit = true };
            var service = new FeedbackService(faulty, new FixedTimeProvider(now));
            var before = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            await service.SaveAsync(1, Submission("retry", "s-retry", FeedbackRegistrationKind.WholeSession));
            var afterFailure = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            await service.SaveAsync(1, Submission("retry", "s-retry", FeedbackRegistrationKind.WholeSession));
            var afterRetry = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            Row("重试(提交前失败)", before, afterFailure);
            Row("重试(同一提交编号重试)", afterFailure, afterRetry);
            Assert.Equal((0, 0), (afterFailure.ConfirmedMinutes, afterFailure.RecordCount));
            Assert.Equal((50, 1), (afterRetry.ConfirmedMinutes, afterRetry.RecordCount));
        }

        // 重复提交: same payload (same or new submission id) never adds minutes or a record.
        {
            var store = new InMemoryFeedbackStore();
            store.AddLesson(Lesson("dup", 18, 10, 0, 50));
            var service = new FeedbackService(store, new FixedTimeProvider(now));
            var before = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            await service.SaveAsync(1, Submission("dup", "s-dup", FeedbackRegistrationKind.WholeSession));
            var afterFirst = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            await service.SaveAsync(1, Submission("dup", "s-dup", FeedbackRegistrationKind.WholeSession));
            await service.SaveAsync(1, Submission("dup", "s-dup-new", FeedbackRegistrationKind.WholeSession));
            var afterDuplicate = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            Row("重复提交(首次)", before, afterFirst);
            Row("重复提交(同编号/新编号同内容)", afterFirst, afterDuplicate);
            Assert.Equal((50, 1), (afterDuplicate.ConfirmedMinutes, afterDuplicate.RecordCount));
        }

        // 换账号: account 2 cannot inherit account 1's recorded minutes.
        {
            var store = new InMemoryFeedbackStore();
            store.AddLesson(Lesson("account", 18, 10, 0, 50));
            var service = new FeedbackService(store, new FixedTimeProvider(now));
            var before = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            await service.SaveAsync(1, Submission("account", "s-account", FeedbackRegistrationKind.WholeSession));
            var after = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            var otherBefore = await service.GetStatsAsync(2, WeekOneFrom, WeekOneTo);
            var forged = await service.SaveAsync(2,
                Submission("account", "s-forged", FeedbackRegistrationKind.Partial, 10, account: 1));
            var otherAfter = await service.GetStatsAsync(2, WeekOneFrom, WeekOneTo);
            Row("换账号(原账号)", before, after);
            Row("换账号(新账号)", otherBefore, otherAfter);
            Assert.Equal((50, 1), (after.ConfirmedMinutes, after.RecordCount));
            Assert.Equal((0, 0), (otherAfter.ConfirmedMinutes, otherAfter.RecordCount));
            Assert.Equal(FeedbackSaveOutcome.Forbidden, forged.Outcome);
        }

        // 跨周补记: on Monday, backfill both Friday (last week) and Monday (this week).
        {
            var store = new InMemoryFeedbackStore();
            store.AddLesson(Lesson("fri", 18, 10, 0, 50));
            store.AddLesson(Lesson("mon", 21, 10, 0, 25, "english"));
            var service = new FeedbackService(store, new FixedTimeProvider(At(21, 8, 0)));
            var beforeWeek1 = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            var beforeWeek2 = await service.GetStatsAsync(1, WeekTwoFrom, WeekTwoTo);
            await service.SaveAsync(1, Submission("fri", "s-fri", FeedbackRegistrationKind.WholeSession));
            await service.SaveAsync(1, Submission("mon", "s-mon", FeedbackRegistrationKind.WholeSession));
            var afterWeek1 = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            var afterWeek2 = await service.GetStatsAsync(1, WeekTwoFrom, WeekTwoTo);
            Row("跨周补记(补上周五)", beforeWeek1, afterWeek1);
            Row("跨周补记(本周一)", beforeWeek2, afterWeek2);
            Assert.Equal((50, 1), (afterWeek1.ConfirmedMinutes, afterWeek1.RecordCount));
            Assert.Equal((25, 1), (afterWeek2.ConfirmedMinutes, afterWeek2.RecordCount));
        }

        // 旧计时还在跑: before registering it is Timed, not confirmed; saving does not stop it.
        {
            var store = new InMemoryFeedbackStore();
            store.AddLesson(Lesson("timed", 18, 10, 0, 50), runStartedAt: now.AddMinutes(-3), accumulatedSeconds: 120);
            var service = new FeedbackService(store, new FixedTimeProvider(now));
            var before = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            var timed = await service.GetLessonAsync(1, "timed");
            await service.SaveAsync(1, Submission("timed", "s-timed", FeedbackRegistrationKind.WholeSession));
            var after = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            var afterView = await service.GetLessonAsync(1, "timed");
            Row("旧计时还在跑(未登记)", before, before);
            Row("旧计时还在跑(整节确认后)", before, after);
            Assert.Equal(FeedbackState.Timed, timed!.State);
            Assert.Null(timed.ConfirmedMinutes);
            Assert.Equal((50, 1), (after.ConfirmedMinutes, after.RecordCount));
            Assert.True(afterView!.TimerRunning);
            Assert.Equal(timed.RunStartedAt, afterView.RunStartedAt);
            Assert.Equal(120, afterView.AccumulatedSeconds);
        }

        // 只保存完成/自评: no duration was selected, so minutes stay unknown and count 0/0.
        {
            var store = new InMemoryFeedbackStore();
            store.AddLesson(Lesson("complete-only", 18, 10, 0, 50));
            var service = new FeedbackService(store, new FixedTimeProvider(now));
            var before = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            await service.SaveAsync(1, new FeedbackSubmission
            {
                AccountId = 1,
                LessonId = "complete-only",
                SubmissionId = "s-complete",
                Completed = true,
                SelfFeedback = "shaky",
            });
            var after = await service.GetStatsAsync(1, WeekOneFrom, WeekOneTo);
            Row("只确认完成/自评(不补时长)", before, after);
            Assert.Equal((0, 0), (after.ConfirmedMinutes, after.RecordCount));
        }
    }
}
