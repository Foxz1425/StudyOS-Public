// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Server.Gaokao.CoreOnly.Feedback;

namespace StudyLife.Server.Tests.CoreOnly.D5;

public class FeedbackServiceTests
{
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);

    private static DateTimeOffset At(int year, int month, int day, int hour, int minute) =>
        new(year, month, day, hour, minute, 0, Beijing);

    private static FeedbackLesson Lesson(
        string lessonId,
        DateTimeOffset start,
        int minutes = 50,
        string subject = "math",
        int account = 1,
        string planVersion = "plan-v1") =>
        new(account, lessonId, planVersion, start, start.AddMinutes(minutes), subject, "老师", "原任务主题");

    private static FeedbackSubmission Submission(
        int account,
        string lessonId,
        string submissionId,
        FeedbackRegistrationKind? kind = null,
        int? minutes = null,
        long? expectedRevision = null) =>
        new()
        {
            AccountId = account,
            LessonId = lessonId,
            SubmissionId = submissionId,
            Kind = kind,
            ActualMinutes = minutes,
            ExpectedRevision = expectedRevision,
        };

    [Fact]
    public async Task An_unregistered_lesson_is_unknown_and_never_counted()
    {
        var now = At(2026, 12, 18, 12, 0);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0)));
        var service = new FeedbackService(store, new FixedTimeProvider(now));

        var view = await service.GetLessonAsync(1, "math-1");
        var stats = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));

        Assert.NotNull(view);
        Assert.Equal(FeedbackState.Unregistered, view!.State);
        Assert.Null(view.ConfirmedMinutes);
        Assert.False(view.CountsAsConfirmedRecord);
        Assert.False(view.TimerRunning);
        Assert.Equal(0, view.TimerSeconds);
        Assert.Null(view.Record);
        Assert.Equal(0, stats.ConfirmedMinutes);
        Assert.Equal(0, stats.RecordCount);
        Assert.Equal(0, stats.StudiedRecordCount);
        Assert.All(stats.Days, d => Assert.Equal(0, d.RecordCount));
    }

    [Fact]
    public async Task A_whole_session_without_a_timer_uses_the_planned_minutes_once()
    {
        var now = At(2026, 12, 18, 12, 0);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0)));
        var service = new FeedbackService(store, new FixedTimeProvider(now));

        var saved = await service.SaveAsync(1, Submission(1, "math-1", "sub-1", FeedbackRegistrationKind.WholeSession));
        var view = await service.GetLessonAsync(1, "math-1");
        var stats = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));

        Assert.Equal(FeedbackSaveOutcome.Saved, saved.Outcome);
        Assert.Equal(FeedbackState.WholeSession, view!.State);
        Assert.Equal(50, view.ConfirmedMinutes);
        Assert.True(view.CountsAsConfirmedRecord);
        Assert.Equal(FeedbackRegistrationKind.WholeSession, view.Record!.RegistrationKind);
        Assert.False(view.TimerRunning);
        Assert.Equal(0, view.AccumulatedSeconds);
        Assert.Equal(50, stats.ConfirmedMinutes);
        Assert.Equal(1, stats.RecordCount);
        Assert.Equal(1, stats.StudiedRecordCount);
        var math = Assert.Single(stats.Days.Single(d => d.Date == new DateOnly(2026, 12, 18)).Subjects);
        Assert.Equal("math", math.SubjectId);
        Assert.Equal(50, math.ConfirmedMinutes);
        Assert.Equal(1, math.RecordCount);
    }

    [Fact]
    public async Task A_partial_record_uses_the_entered_minutes_not_the_planned_minutes()
    {
        var now = At(2026, 12, 18, 12, 0);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0)));
        var service = new FeedbackService(store, new FixedTimeProvider(now));

        var saved = await service.SaveAsync(1,
            Submission(1, "math-1", "sub-1", FeedbackRegistrationKind.Partial, minutes: 20));
        var stats = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));

        Assert.Equal(FeedbackSaveOutcome.Saved, saved.Outcome);
        Assert.Equal(FeedbackState.Partial, saved.Current!.State);
        Assert.Equal(20, saved.Current.ConfirmedMinutes);
        Assert.Equal(20, stats.ConfirmedMinutes);
        Assert.Equal(1, stats.RecordCount);
    }

    [Fact]
    public async Task Not_studied_records_zero_minutes_as_a_confirmed_zero_minute_record()
    {
        var now = At(2026, 12, 18, 12, 0);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0)));
        var service = new FeedbackService(store, new FixedTimeProvider(now));

        var saved = await service.SaveAsync(1, Submission(1, "math-1", "sub-1", FeedbackRegistrationKind.NotStudied));
        var stats = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));

        Assert.Equal(FeedbackSaveOutcome.Saved, saved.Outcome);
        Assert.Equal(FeedbackState.NotStudied, saved.Current!.State);
        Assert.Equal(0, saved.Current.ConfirmedMinutes);
        Assert.True(saved.Current.CountsAsConfirmedRecord);
        Assert.Equal(0, stats.ConfirmedMinutes);
        Assert.Equal(1, stats.RecordCount);
        Assert.Equal(0, stats.StudiedRecordCount);
        var day = stats.Days.Single(d => d.Date == new DateOnly(2026, 12, 18));
        Assert.Equal(1, day.RecordCount);
        var math = Assert.Single(day.Subjects);
        Assert.Equal(0, math.ConfirmedMinutes);
        Assert.Equal(1, math.RecordCount);
    }

    [Fact]
    public async Task A_running_timer_is_timed_only_until_confirmed_and_a_record_never_stops_or_recomputes_it()
    {
        var now = At(2026, 12, 18, 10, 10);
        var anchor = now.AddMinutes(-4);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0)), runStartedAt: anchor, accumulatedSeconds: 300);
        var service = new FeedbackService(store, new FixedTimeProvider(now));

        var before = await service.GetLessonAsync(1, "math-1");
        var beforeStats = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));

        Assert.Equal(FeedbackState.Timed, before!.State);
        Assert.Null(before.ConfirmedMinutes);
        Assert.False(before.CountsAsConfirmedRecord);
        Assert.True(before.TimerRunning);
        Assert.Equal(anchor, before.RunStartedAt);
        Assert.Equal(300, before.AccumulatedSeconds);
        Assert.InRange(before.TimerSeconds, 535, 545);
        Assert.Equal(0, beforeStats.ConfirmedMinutes);
        Assert.Equal(0, beforeStats.RecordCount);

        var saved = await service.SaveAsync(1, Submission(1, "math-1", "sub-1", FeedbackRegistrationKind.WholeSession));
        var after = await service.GetLessonAsync(1, "math-1");
        var afterStats = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));

        Assert.Equal(FeedbackSaveOutcome.Saved, saved.Outcome);
        Assert.Equal(FeedbackState.WholeSession, after!.State);
        Assert.Equal(50, after.ConfirmedMinutes);
        Assert.True(after.TimerRunning);
        Assert.Equal(anchor, after.RunStartedAt);
        Assert.Equal(300, after.AccumulatedSeconds);
        Assert.Equal(50, afterStats.ConfirmedMinutes);
        Assert.Equal(1, afterStats.RecordCount);
        var stored = (await store.GetLessonAsync(1, "math-1"))!;
        Assert.Equal(anchor, stored.RunStartedAt);
        Assert.Equal(300, stored.AccumulatedSeconds);
    }

    [Fact]
    public async Task Completion_correctness_self_feedback_and_duration_are_independent_and_missing_values_stay_missing()
    {
        var now = At(2026, 12, 18, 12, 0);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0)));
        var service = new FeedbackService(store, new FixedTimeProvider(now));

        var completedOnly = await service.SaveAsync(1, new FeedbackSubmission
        {
            AccountId = 1,
            LessonId = "math-1",
            SubmissionId = "sub-complete",
            Completed = true,
        });

        Assert.Equal(FeedbackSaveOutcome.Saved, completedOnly.Outcome);
        var afterComplete = completedOnly.Current!;
        Assert.Equal(FeedbackState.Unregistered, afterComplete.State);
        Assert.Null(afterComplete.ConfirmedMinutes);
        Assert.False(afterComplete.CountsAsConfirmedRecord);
        Assert.True(afterComplete.Record!.Completed);
        Assert.NotNull(afterComplete.Record.CompletedAt);
        Assert.Null(afterComplete.Record.ActualMinutes);
        Assert.Null(afterComplete.Record.CorrectCount);
        Assert.Null(afterComplete.Record.TotalCount);
        Assert.Null(afterComplete.Record.RawScore);
        Assert.Equal("", afterComplete.Record.SelfFeedback);
        Assert.Null(afterComplete.Record.SelfNote);
        var noMinutesStats = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));
        Assert.Equal(0, noMinutesStats.ConfirmedMinutes);
        Assert.Equal(0, noMinutesStats.RecordCount);

        var correctOnly = await service.SaveAsync(1, new FeedbackSubmission
        {
            AccountId = 1,
            LessonId = "math-1",
            SubmissionId = "sub-correct",
            ExpectedRevision = 1,
            CorrectCount = 3,
        });
        Assert.Equal(FeedbackSaveOutcome.Corrected, correctOnly.Outcome);
        Assert.Equal(3, correctOnly.Current!.Record!.CorrectCount);
        Assert.Null(correctOnly.Current.Record.TotalCount);
        Assert.True(correctOnly.Current.Record.Completed);
        Assert.Null(correctOnly.Current.Record.ActualMinutes);
        Assert.Equal(FeedbackState.Unregistered, correctOnly.Current.State);

        var badTotal = await service.SaveAsync(1, new FeedbackSubmission
        {
            AccountId = 1,
            LessonId = "math-1",
            SubmissionId = "sub-bad-total",
            ExpectedRevision = 2,
            TotalCount = 2,
        });
        Assert.Equal(FeedbackSaveOutcome.Invalid, badTotal.Outcome);
        Assert.Contains(FeedbackErrorCodes.CorrectExceedsTotal, badTotal.Errors.Select(e => e.Code));
        var unchanged = (await service.GetLessonAsync(1, "math-1"))!;
        Assert.Equal(3, unchanged.Record!.CorrectCount);
        Assert.Null(unchanged.Record.TotalCount);
        Assert.Equal(2, unchanged.Record.Revision);

        var rest = await service.SaveAsync(1, new FeedbackSubmission
        {
            AccountId = 1,
            LessonId = "math-1",
            SubmissionId = "sub-rest",
            ExpectedRevision = 2,
            TotalCount = 5,
            SelfFeedback = "shaky",
            SelfNote = "最后一步还不稳",
            Blocker = "步骤不熟",
            VideoResumeSeconds = 750,
        });
        Assert.Equal(FeedbackSaveOutcome.Corrected, rest.Outcome);
        Assert.Equal(5, rest.Current!.Record!.TotalCount);
        Assert.Equal(3, rest.Current.Record.CorrectCount);
        Assert.Equal("shaky", rest.Current.Record.SelfFeedback);
        Assert.Equal("最后一步还不稳", rest.Current.Record.SelfNote);
        Assert.Equal("步骤不熟", rest.Current.Record.Blocker);
        Assert.Equal(750, rest.Current.Record.VideoResumeSeconds);
        Assert.True(rest.Current.Record.Completed);

        var conflicted = await service.SaveAsync(1,
            Submission(1, "math-1", "sub-partial-without-revision", FeedbackRegistrationKind.Partial, minutes: 30));
        Assert.Equal(FeedbackSaveOutcome.Conflict, conflicted.Outcome);
        Assert.Contains(FeedbackErrorCodes.AlreadyRegistered, conflicted.Errors.Select(e => e.Code));
        Assert.Equal(FeedbackState.Unregistered, conflicted.Current!.State);

        var partial = await service.SaveAsync(1, new FeedbackSubmission
        {
            AccountId = 1,
            LessonId = "math-1",
            SubmissionId = "sub-partial",
            ExpectedRevision = 3,
            Kind = FeedbackRegistrationKind.Partial,
            ActualMinutes = 30,
        });
        Assert.Equal(FeedbackSaveOutcome.Corrected, partial.Outcome);
        Assert.Equal(FeedbackState.Partial, partial.Current!.State);
        Assert.Equal(30, partial.Current.ConfirmedMinutes);
        Assert.True(partial.Current.Record!.Completed);
        Assert.Equal(3, partial.Current.Record.CorrectCount);
        Assert.Equal(5, partial.Current.Record.TotalCount);
        Assert.Equal("shaky", partial.Current.Record.SelfFeedback);
        var stats = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));
        Assert.Equal(30, stats.ConfirmedMinutes);
        Assert.Equal(1, stats.StudiedRecordCount);

        var cleared = await service.SaveAsync(1, new FeedbackSubmission
        {
            AccountId = 1,
            LessonId = "math-1",
            SubmissionId = "sub-clear-note",
            ExpectedRevision = 4,
            SelfFeedback = "",
            SelfNote = "",
        });
        Assert.Equal(FeedbackSaveOutcome.Corrected, cleared.Outcome);
        Assert.Equal("", cleared.Current!.Record!.SelfFeedback);
        Assert.Null(cleared.Current.Record.SelfNote);
        Assert.Equal(30, cleared.Current.Record.ActualMinutes);
        Assert.Equal(3, cleared.Current.Record.CorrectCount);
    }

    [Fact]
    public async Task Invalid_submissions_are_rejected_without_writing_any_record()
    {
        var now = At(2026, 12, 18, 12, 0);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0)));
        var service = new FeedbackService(store, new FixedTimeProvider(now));

        async Task Rejects(string code, FeedbackSubmission submission, int authenticatedAccount = 1)
        {
            var result = await service.SaveAsync(authenticatedAccount, submission);
            Assert.Equal(FeedbackSaveOutcome.Invalid, result.Outcome);
            Assert.Contains(code, result.Errors.Select(e => e.Code));
        }

        await Rejects(FeedbackErrorCodes.MinutesRequired,
            Submission(1, "math-1", "bad-1", FeedbackRegistrationKind.Partial));
        await Rejects(FeedbackErrorCodes.MinutesInvalid,
            Submission(1, "math-1", "bad-2", FeedbackRegistrationKind.Partial, minutes: 0));
        await Rejects(FeedbackErrorCodes.MinutesInvalid,
            Submission(1, "math-1", "bad-3", FeedbackRegistrationKind.Partial, minutes: 1441));
        await Rejects(FeedbackErrorCodes.MinutesMismatch,
            Submission(1, "math-1", "bad-4", FeedbackRegistrationKind.WholeSession, minutes: 49));
        await Rejects(FeedbackErrorCodes.MinutesInvalid,
            Submission(1, "math-1", "bad-5", FeedbackRegistrationKind.NotStudied, minutes: 5));
        await Rejects(FeedbackErrorCodes.MinutesRequiresKind,
            Submission(1, "math-1", "bad-6", kind: null, minutes: 10));
        await Rejects(FeedbackErrorCodes.EmptySubmission,
            Submission(1, "math-1", "bad-7"));
        await Rejects(FeedbackErrorCodes.KindInvalid,
            Submission(1, "math-1", "bad-8", (FeedbackRegistrationKind)99));
        await Rejects(FeedbackErrorCodes.RevisionConflict, new FeedbackSubmission
        {
            AccountId = 1, LessonId = "math-1", SubmissionId = "bad-revision",
            Kind = FeedbackRegistrationKind.WholeSession, ExpectedRevision = -1,
        });
        await Rejects(FeedbackErrorCodes.SubmissionIdRequired,
            Submission(1, "math-1", "   "));
        await Rejects(FeedbackErrorCodes.CorrectInvalid, new FeedbackSubmission
        {
            AccountId = 1, LessonId = "math-1", SubmissionId = "bad-9", CorrectCount = -1,
        });
        await Rejects(FeedbackErrorCodes.TotalInvalid, new FeedbackSubmission
        {
            AccountId = 1, LessonId = "math-1", SubmissionId = "bad-10", TotalCount = -1,
        });
        await Rejects(FeedbackErrorCodes.CorrectExceedsTotal, new FeedbackSubmission
        {
            AccountId = 1, LessonId = "math-1", SubmissionId = "bad-11", CorrectCount = 7, TotalCount = 6,
        });
        await Rejects(FeedbackErrorCodes.RawScoreInvalid, new FeedbackSubmission
        {
            AccountId = 1, LessonId = "math-1", SubmissionId = "bad-12", RawScore = 751,
        });
        await Rejects(FeedbackErrorCodes.SelfFeedbackInvalid, new FeedbackSubmission
        {
            AccountId = 1, LessonId = "math-1", SubmissionId = "bad-13", SelfFeedback = "great",
        });
        await Rejects(FeedbackErrorCodes.SelfNoteTooLong, new FeedbackSubmission
        {
            AccountId = 1, LessonId = "math-1", SubmissionId = "bad-14", SelfNote = new string('a', 501),
        });
        await Rejects(FeedbackErrorCodes.BlockerTooLong, new FeedbackSubmission
        {
            AccountId = 1, LessonId = "math-1", SubmissionId = "bad-15", Blocker = new string('a', 501),
        });
        await Rejects(FeedbackErrorCodes.ResumeInvalid, new FeedbackSubmission
        {
            AccountId = 1, LessonId = "math-1", SubmissionId = "bad-16", VideoResumeSeconds = 86_401,
        });

        var forged = await service.SaveAsync(2,
            Submission(1, "math-1", "bad-account", FeedbackRegistrationKind.WholeSession));
        Assert.Equal(FeedbackSaveOutcome.Forbidden, forged.Outcome);
        Assert.Contains(FeedbackErrorCodes.AccountMismatch, forged.Errors.Select(e => e.Code));

        var stats = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));
        Assert.Equal(0, stats.ConfirmedMinutes);
        Assert.Equal(0, stats.RecordCount);
        Assert.Null((await service.GetLessonAsync(1, "math-1"))!.Record);
    }

    [Fact]
    public async Task Duplicate_and_same_content_submissions_never_double_count_and_corrections_need_the_current_revision()
    {
        var now = At(2026, 12, 18, 12, 0);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0)));
        var service = new FeedbackService(store, new FixedTimeProvider(now));
        var whole = Submission(1, "math-1", "sub-whole", FeedbackRegistrationKind.WholeSession);

        var first = await service.SaveAsync(1, whole);
        var sameId = await service.SaveAsync(1, whole);
        var sameContentNewId = await service.SaveAsync(1,
            Submission(1, "math-1", "sub-whole-retry", FeedbackRegistrationKind.WholeSession));
        var sameIdRepeatedAgain = await service.SaveAsync(1, whole);

        Assert.Equal(FeedbackSaveOutcome.Saved, first.Outcome);
        Assert.Equal(FeedbackSaveOutcome.Duplicate, sameId.Outcome);
        Assert.Equal(FeedbackSaveOutcome.Duplicate, sameContentNewId.Outcome);
        Assert.Equal(FeedbackSaveOutcome.Duplicate, sameIdRepeatedAgain.Outcome);
        Assert.Equal(1, first.Current!.Record!.Revision);
        Assert.Equal(1, sameId.Current!.Record!.Revision);
        Assert.Equal(1, sameContentNewId.Current!.Record!.Revision);

        var conflict = await service.SaveAsync(1,
            Submission(1, "math-1", "sub-partial", FeedbackRegistrationKind.Partial, minutes: 20));
        Assert.Equal(FeedbackSaveOutcome.Conflict, conflict.Outcome);
        Assert.Contains(FeedbackErrorCodes.AlreadyRegistered, conflict.Errors.Select(e => e.Code));
        Assert.Equal(50, conflict.Current!.ConfirmedMinutes);

        var corrected = await service.SaveAsync(1,
            Submission(1, "math-1", "sub-partial", FeedbackRegistrationKind.Partial, minutes: 20,
                expectedRevision: 1));
        Assert.Equal(FeedbackSaveOutcome.Corrected, corrected.Outcome);
        Assert.Equal(2, corrected.Current!.Record!.Revision);
        Assert.Equal(20, corrected.Current.ConfirmedMinutes);

        var replayedOldId = await service.SaveAsync(1, whole);
        Assert.Equal(FeedbackSaveOutcome.Duplicate, replayedOldId.Outcome);
        Assert.Equal(2, replayedOldId.Current!.Record!.Revision);
        Assert.Equal(20, replayedOldId.Current.ConfirmedMinutes);

        var samePartialAgain = await service.SaveAsync(1,
            Submission(1, "math-1", "sub-partial", FeedbackRegistrationKind.Partial, minutes: 20,
                expectedRevision: 1));
        Assert.Equal(FeedbackSaveOutcome.Duplicate, samePartialAgain.Outcome);
        Assert.Equal(2, samePartialAgain.Current!.Record!.Revision);

        var stats = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));
        Assert.Equal(20, stats.ConfirmedMinutes);
        Assert.Equal(1, stats.RecordCount);
    }

    [Fact]
    public async Task Reusing_a_submission_id_with_a_different_payload_is_rejected()
    {
        var now = At(2026, 12, 18, 12, 0);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0)));
        var service = new FeedbackService(store, new FixedTimeProvider(now));
        await service.SaveAsync(1, Submission(1, "math-1", "sub-1", FeedbackRegistrationKind.WholeSession));

        var reused = await service.SaveAsync(1,
            Submission(1, "math-1", "sub-1", FeedbackRegistrationKind.Partial, minutes: 20, expectedRevision: 1));

        Assert.Equal(FeedbackSaveOutcome.Invalid, reused.Outcome);
        Assert.Contains(FeedbackErrorCodes.SubmissionReused, reused.Errors.Select(e => e.Code));
        var current = (await service.GetLessonAsync(1, "math-1"))!;
        Assert.Equal(50, current.ConfirmedMinutes);
        Assert.Equal(1, current.Record!.Revision);
    }

    [Fact]
    public async Task A_retry_after_a_failure_before_commit_can_succeed_exactly_once()
    {
        var now = At(2026, 12, 18, 12, 0);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0)));
        var faulty = new FaultInjectingFeedbackStore(store) { FailNextSaveBeforeCommit = true };
        var service = new FeedbackService(faulty, new FixedTimeProvider(now));
        var submission = Submission(1, "math-1", "sub-1", FeedbackRegistrationKind.WholeSession);

        var failed = await service.SaveAsync(1, submission);
        var afterFailure = await service.GetLessonAsync(1, "math-1");
        var failedStats = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));

        Assert.Equal(FeedbackSaveOutcome.Retryable, failed.Outcome);
        Assert.Contains(FeedbackErrorCodes.SaveResultUnknown, failed.Errors.Select(e => e.Code));
        Assert.Equal(FeedbackState.Unregistered, afterFailure!.State);
        Assert.Equal(0, failedStats.ConfirmedMinutes);
        Assert.Equal(0, failedStats.RecordCount);

        var retried = await service.SaveAsync(1, submission);
        var retriedAgain = await service.SaveAsync(1, submission);
        var stats = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));

        Assert.Equal(FeedbackSaveOutcome.Saved, retried.Outcome);
        Assert.Equal(FeedbackSaveOutcome.Duplicate, retriedAgain.Outcome);
        Assert.Equal(50, stats.ConfirmedMinutes);
        Assert.Equal(1, stats.RecordCount);
        Assert.Equal(1, retried.Current!.Record!.Revision);
    }

    [Fact]
    public async Task A_failure_after_commit_is_recovered_by_the_followup_read_without_double_counting()
    {
        var now = At(2026, 12, 18, 12, 0);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0)));
        var faulty = new FaultInjectingFeedbackStore(store) { FailNextSaveAfterCommit = true };
        var service = new FeedbackService(faulty, new FixedTimeProvider(now));
        var submission = Submission(1, "math-1", "sub-1", FeedbackRegistrationKind.WholeSession);

        var recovered = await service.SaveAsync(1, submission);
        var retried = await service.SaveAsync(1, submission);
        var stats = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));

        Assert.Equal(FeedbackSaveOutcome.ReplayedAfterFailure, recovered.Outcome);
        Assert.Equal(FeedbackState.WholeSession, recovered.Current!.State);
        Assert.Equal(50, recovered.Current.ConfirmedMinutes);
        Assert.Equal(FeedbackSaveOutcome.Duplicate, retried.Outcome);
        Assert.Equal(50, stats.ConfirmedMinutes);
        Assert.Equal(1, stats.RecordCount);
        Assert.Equal(1, recovered.Current.Record!.Revision);
    }

    [Fact]
    public async Task Two_concurrent_first_submissions_leave_one_record_and_one_revision()
    {
        var now = At(2026, 12, 18, 12, 0);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0)));
        var service = new FeedbackService(store, new FixedTimeProvider(now));
        var whole = Submission(1, "math-1", "sub-whole", FeedbackRegistrationKind.WholeSession);
        var partial = Submission(1, "math-1", "sub-partial", FeedbackRegistrationKind.Partial, minutes: 20);

        var results = await Task.WhenAll(service.SaveAsync(1, whole), service.SaveAsync(1, partial));

        Assert.Single(results, r => r.Outcome == FeedbackSaveOutcome.Saved);
        Assert.Single(results, r => r.Outcome == FeedbackSaveOutcome.Conflict);
        var view = await service.GetLessonAsync(1, "math-1");
        var stats = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));
        Assert.Equal(1, view!.Record!.Revision);
        Assert.Contains(view.Record.RegistrationKind!.Value,
            new[] { FeedbackRegistrationKind.WholeSession, FeedbackRegistrationKind.Partial });
        Assert.Equal(1, stats.RecordCount);
        Assert.Contains(stats.ConfirmedMinutes, new[] { 20, 50 });
    }

    [Fact]
    public async Task An_old_notification_can_only_register_its_own_original_lesson()
    {
        var now = At(2026, 12, 18, 10, 56);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-20261218", At(2026, 12, 18, 10, 0), minutes: 50, subject: "math"));
        store.AddLesson(Lesson("english-20261218", At(2026, 12, 18, 10, 55), minutes: 35, subject: "english"));
        var service = new FeedbackService(store, new FixedTimeProvider(now));

        var saved = await service.SaveAsync(1,
            Submission(1, "math-20261218", "sub-math", FeedbackRegistrationKind.WholeSession));
        var math = await service.GetLessonAsync(1, "math-20261218");
        var english = await service.GetLessonAsync(1, "english-20261218");
        var stats = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));

        Assert.Equal(FeedbackSaveOutcome.Saved, saved.Outcome);
        Assert.Equal(FeedbackState.WholeSession, math!.State);
        Assert.Equal(50, math.ConfirmedMinutes);
        Assert.Equal(FeedbackState.Unregistered, english!.State);
        Assert.Null(english.ConfirmedMinutes);
        Assert.Equal(50, stats.ConfirmedMinutes);
        Assert.Equal(1, stats.RecordCount);
        var subject = Assert.Single(stats.Weeks.Single(w => w.WeekStart == new DateOnly(2026, 12, 14)).Subjects);
        Assert.Equal("math", subject.SubjectId);
        Assert.Equal(50, subject.ConfirmedMinutes);
    }

    [Fact]
    public async Task A_rescheduled_lesson_does_not_trigger_a_save_and_an_existing_record_keeps_its_original_study_day()
    {
        var now = At(2026, 12, 18, 12, 0);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0)));
        var service = new FeedbackService(store, new FixedTimeProvider(now));
        await service.SaveAsync(1, Submission(1, "math-1", "sub-1", FeedbackRegistrationKind.WholeSession));

        store.UpdateLesson(Lesson("math-1", At(2026, 12, 21, 10, 0), minutes: 60, planVersion: "plan-v2"));
        var view = await service.GetLessonAsync(1, "math-1");
        var firstWeek = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));
        var secondWeek = await service.GetStatsAsync(1, new DateOnly(2026, 12, 21), new DateOnly(2026, 12, 27));

        Assert.Equal(FeedbackState.WholeSession, view!.State);
        Assert.Equal(50, view.ConfirmedMinutes);
        Assert.Equal(1, view.Record!.Revision);
        Assert.Equal(At(2026, 12, 18, 10, 0), view.Record.LessonStartsAt);
        Assert.Equal("plan-v1", view.Record.PlanVersion);
        Assert.Equal(50, firstWeek.ConfirmedMinutes);
        Assert.Equal(1, firstWeek.RecordCount);
        Assert.Equal(0, secondWeek.ConfirmedMinutes);
        Assert.Equal(0, secondWeek.RecordCount);
    }

    [Fact]
    public async Task Correcting_a_whole_record_after_a_reschedule_uses_the_archived_planned_minutes()
    {
        var now = At(2026, 12, 18, 12, 0);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0)));
        var service = new FeedbackService(store, new FixedTimeProvider(now));
        await service.SaveAsync(1, Submission(1, "math-1", "sub-1", FeedbackRegistrationKind.WholeSession));
        store.UpdateLesson(Lesson("math-1", At(2026, 12, 21, 10, 0), minutes: 60, planVersion: "plan-v2"));

        var corrected = await service.SaveAsync(1, new FeedbackSubmission
        {
            AccountId = 1,
            LessonId = "math-1",
            SubmissionId = "sub-2",
            Kind = FeedbackRegistrationKind.WholeSession,
            ActualMinutes = 50,
            ExpectedRevision = 1,
            SelfNote = "重新确认整节",
        });
        var wrongMismatch = await service.SaveAsync(1,
            Submission(1, "math-1", "sub-3", FeedbackRegistrationKind.WholeSession,
                minutes: 60, expectedRevision: 2));

        Assert.Equal(FeedbackSaveOutcome.Corrected, corrected.Outcome);
        Assert.Equal(50, corrected.Current!.ConfirmedMinutes);
        Assert.Equal(2, corrected.Current.Record!.Revision);
        Assert.Equal(FeedbackSaveOutcome.Invalid, wrongMismatch.Outcome);
        Assert.Contains(FeedbackErrorCodes.MinutesMismatch, wrongMismatch.Errors.Select(e => e.Code));
    }

    [Fact]
    public async Task A_withdrawn_lesson_rejects_new_writes_but_keeps_its_saved_record_and_minutes()
    {
        var now = At(2026, 12, 18, 12, 0);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0)));
        store.AddLesson(Lesson("math-2", At(2026, 12, 18, 14, 0)));
        var service = new FeedbackService(store, new FixedTimeProvider(now));
        await service.SaveAsync(1, Submission(1, "math-1", "sub-1", FeedbackRegistrationKind.WholeSession));
        store.WithdrawLesson(1, "math-1", now);
        store.WithdrawLesson(1, "math-2", now);

        var existing = await service.GetLessonAsync(1, "math-1");
        var rejected = await service.SaveAsync(1, Submission(1, "math-1", "sub-2",
            FeedbackRegistrationKind.Partial, minutes: 10, expectedRevision: 1));
        var rejectedNew = await service.SaveAsync(1,
            Submission(1, "math-2", "sub-3", FeedbackRegistrationKind.WholeSession));
        var stats = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));

        Assert.True(existing!.Lesson.IsWithdrawn);
        Assert.Equal(FeedbackState.WholeSession, existing.State);
        Assert.Equal(50, existing.ConfirmedMinutes);
        Assert.Equal(FeedbackSaveOutcome.LessonWithdrawn, rejected.Outcome);
        Assert.Equal(FeedbackSaveOutcome.LessonWithdrawn, rejectedNew.Outcome);
        Assert.Equal(50, stats.ConfirmedMinutes);
        Assert.Equal(1, stats.RecordCount);
        Assert.Equal(1, (await service.GetLessonAsync(1, "math-1"))!.Record!.Revision);
        Assert.Null((await service.GetLessonAsync(1, "math-2"))!.Record);
    }

    [Fact]
    public async Task Switching_accounts_isolates_reads_writes_and_statistics()
    {
        var now = At(2026, 12, 18, 12, 0);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0), account: 1));
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0), account: 2));
        var service = new FeedbackService(store, new FixedTimeProvider(now));
        await service.SaveAsync(1, Submission(1, "math-1", "sub-a1", FeedbackRegistrationKind.WholeSession));

        var otherRead = await service.GetLessonAsync(2, "math-1");
        var forgedAccountInBody = await service.SaveAsync(2,
            Submission(1, "math-1", "sub-a1-stolen", FeedbackRegistrationKind.Partial, minutes: 10));
        var ownSave = await service.SaveAsync(2,
            Submission(2, "math-1", "sub-a2", FeedbackRegistrationKind.Partial, minutes: 10));
        var stats1 = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));
        var stats2 = await service.GetStatsAsync(2, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));

        Assert.NotNull(otherRead);
        Assert.Equal(FeedbackState.Unregistered, otherRead!.State);
        Assert.Equal(FeedbackSaveOutcome.Forbidden, forgedAccountInBody.Outcome);
        Assert.Contains(FeedbackErrorCodes.AccountMismatch, forgedAccountInBody.Errors.Select(e => e.Code));
        Assert.Equal(FeedbackSaveOutcome.Saved, ownSave.Outcome);
        Assert.Equal(50, stats1.ConfirmedMinutes);
        Assert.Equal(1, stats1.RecordCount);
        Assert.Equal(10, stats2.ConfirmedMinutes);
        Assert.Equal(1, stats2.RecordCount);
    }

    [Fact]
    public async Task An_unknown_lesson_or_other_accounts_lesson_is_not_found_and_changes_nothing()
    {
        var now = At(2026, 12, 18, 12, 0);
        var store = new InMemoryFeedbackStore();
        store.AddLesson(Lesson("math-1", At(2026, 12, 18, 10, 0), account: 1));
        var service = new FeedbackService(store, new FixedTimeProvider(now));

        var unknown = await service.SaveAsync(1,
            Submission(1, "nope", "sub-1", FeedbackRegistrationKind.WholeSession));
        var otherAccount = await service.SaveAsync(2,
            Submission(2, "math-1", "sub-2", FeedbackRegistrationKind.WholeSession));

        Assert.Equal(FeedbackSaveOutcome.LessonNotFound, unknown.Outcome);
        Assert.Equal(FeedbackSaveOutcome.LessonNotFound, otherAccount.Outcome);
        var stats1 = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));
        var stats2 = await service.GetStatsAsync(2, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20));
        Assert.Equal(0, stats1.RecordCount);
        Assert.Equal(0, stats2.RecordCount);
    }

    [Fact]
    public async Task A_cross_week_backfill_is_counted_in_the_original_week_and_beijing_day()
    {
        var mondayMorning = At(2026, 12, 21, 8, 0);
        var store = new InMemoryFeedbackStore();
        var friday = Lesson("fri", At(2026, 12, 18, 10, 0), minutes: 50);
        var sundayLate = Lesson("sun-late", At(2026, 12, 20, 23, 20), minutes: 30);
        // 2026-12-20T16:30Z is already Monday 00:30 in Beijing.
        var mondayEarly = new FeedbackLesson(1, "mon-early", "plan-v1",
            new DateTimeOffset(2026, 12, 20, 16, 30, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 20, 16, 55, 0, TimeSpan.Zero), "english", null, "早读");
        store.AddLesson(friday);
        store.AddLesson(sundayLate);
        store.AddLesson(mondayEarly);
        var service = new FeedbackService(store, new FixedTimeProvider(mondayMorning));

        await service.SaveAsync(1, Submission(1, "fri", "sub-fri", FeedbackRegistrationKind.WholeSession));
        await service.SaveAsync(1, Submission(1, "sun-late", "sub-sun", FeedbackRegistrationKind.WholeSession));
        await service.SaveAsync(1, Submission(1, "mon-early", "sub-mon", FeedbackRegistrationKind.WholeSession));
        var stats = await service.GetStatsAsync(1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 27));

        Assert.Equal(105, stats.ConfirmedMinutes);
        Assert.Equal(3, stats.RecordCount);
        Assert.Equal(50, stats.Days.Single(d => d.Date == new DateOnly(2026, 12, 18)).ConfirmedMinutes);
        Assert.Equal(30, stats.Days.Single(d => d.Date == new DateOnly(2026, 12, 20)).ConfirmedMinutes);
        Assert.Equal(25, stats.Days.Single(d => d.Date == new DateOnly(2026, 12, 21)).ConfirmedMinutes);
        Assert.Equal(0, stats.Days.Single(d => d.Date == new DateOnly(2026, 12, 19)).ConfirmedMinutes);
        var week1 = stats.Weeks.Single(w => w.WeekStart == new DateOnly(2026, 12, 14));
        var week2 = stats.Weeks.Single(w => w.WeekStart == new DateOnly(2026, 12, 21));
        Assert.Equal(new DateOnly(2026, 12, 20), week1.WeekEnd);
        Assert.Equal(new DateOnly(2026, 12, 27), week2.WeekEnd);
        Assert.Equal(80, week1.ConfirmedMinutes);
        Assert.Equal(2, week1.RecordCount);
        Assert.Equal(25, week2.ConfirmedMinutes);
        Assert.Equal(1, week2.RecordCount);
        Assert.Equal("english", week2.Subjects.Single().SubjectId);
        Assert.Equal(25, week2.Subjects.Single().ConfirmedMinutes);
        var byDay = await service.GetConfirmedMinutesByDayAsync(
            1, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 27));
        Assert.Equal(105, byDay.Sum(d => d.ConfirmedMinutes));
        Assert.Equal(3, byDay.Sum(d => d.RecordCount));
    }
}

internal sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;

    public override DateTimeOffset GetUtcNow() => _now.ToUniversalTime();

    public void Advance(TimeSpan delta) => _now += delta;
}

internal sealed class FaultInjectingFeedbackStore(IFeedbackStore inner) : IFeedbackStore
{
    public bool FailNextSaveBeforeCommit { get; set; }
    public bool FailNextSaveAfterCommit { get; set; }

    public Task<FeedbackLessonState?> GetLessonAsync(int accountId, string lessonId, CancellationToken ct = default) =>
        inner.GetLessonAsync(accountId, lessonId, ct);

    public Task<FeedbackSubmissionReceipt?> GetSubmissionAsync(int accountId, string submissionId, CancellationToken ct = default) =>
        inner.GetSubmissionAsync(accountId, submissionId, ct);

    public async Task SaveAsync(FeedbackCommit commit, CancellationToken ct = default)
    {
        if (FailNextSaveBeforeCommit)
        {
            FailNextSaveBeforeCommit = false;
            throw new IOException("simulated failure before commit");
        }
        await inner.SaveAsync(commit, ct);
        if (FailNextSaveAfterCommit)
        {
            FailNextSaveAfterCommit = false;
            throw new IOException("simulated failure after commit");
        }
    }

    public Task<IReadOnlyList<FeedbackRecord>> ListRecordsAsync(
        int accountId, DateTimeOffset fromInclusiveUtc, DateTimeOffset toExclusiveUtc, CancellationToken ct = default) =>
        inner.ListRecordsAsync(accountId, fromInclusiveUtc, toExclusiveUtc, ct);
}
