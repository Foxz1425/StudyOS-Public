// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text.Json;
using StudyLife.Shared;

namespace StudyLife.Server.Gaokao.CoreOnly.Feedback;

/// <summary>
/// D5 feedback domain service: validates a submission against the original lesson occurrence,
/// protects duplicate/retried saves, keeps completion/correctness/self-assessment independent
/// from duration, never touches a running timer, and computes confirmed-minute statistics from
/// stored records only.
/// </summary>
public sealed class FeedbackService
{
    private const int MaxMinutes = 24 * 60;
    private const int MaxNoteLength = 500;
    private const int MaxSubmissionIdLength = 100;

    private readonly IFeedbackStore _store;
    private readonly TimeProvider _clock;

    public FeedbackService(IFeedbackStore store, TimeProvider? clock = null)
    {
        _store = store;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<FeedbackLessonView?> GetLessonAsync(
        int accountId, string lessonId, CancellationToken ct = default)
    {
        if (accountId <= 0 || string.IsNullOrWhiteSpace(lessonId)) return null;
        var state = await _store.GetLessonAsync(accountId, lessonId, ct);
        return state is null ? null : BuildView(state, _clock.GetUtcNow());
    }

    public async Task<FeedbackSaveResult> SaveAsync(
        int authenticatedAccountId, FeedbackSubmission submission, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(submission);

        if (authenticatedAccountId <= 0 || submission.AccountId <= 0)
            return Rejected(FeedbackSaveOutcome.Invalid, FeedbackErrorCodes.AccountRequired, "accountId",
                "需要登录账号后才能登记。");
        if (submission.AccountId != authenticatedAccountId)
        {
            return Rejected(FeedbackSaveOutcome.Forbidden, FeedbackErrorCodes.AccountMismatch, "accountId",
                "提交的账号与当前登录账号不一致，未写入任何记录。");
        }

        var errors = ValidateSubmission(submission);
        if (errors.Count > 0)
            return new FeedbackSaveResult(FeedbackSaveOutcome.Invalid, null, errors);

        var state = await _store.GetLessonAsync(authenticatedAccountId, submission.LessonId, ct);
        if (state is null)
        {
            return Rejected(FeedbackSaveOutcome.LessonNotFound, FeedbackErrorCodes.LessonNotFound, "lessonId",
                "找不到该账号下的原课次，未写入任何记录。");
        }

        var now = _clock.GetUtcNow();
        var currentView = BuildView(state, now);
        errors = ValidateAgainstLesson(submission, state.Lesson, state.Record);
        if (errors.Count > 0)
            return new FeedbackSaveResult(FeedbackSaveOutcome.Invalid, currentView, errors);

        if (state.Lesson.IsWithdrawn)
        {
            return new FeedbackSaveResult(
                FeedbackSaveOutcome.LessonWithdrawn,
                currentView,
                [new FeedbackError(FeedbackErrorCodes.LessonWithdrawn, "lessonId",
                    "该课次已撤课；已有记录保持不变，但不再接受新的登记。")]);
        }

        var fingerprint = Fingerprint(submission);
        var receipt = await _store.GetSubmissionAsync(authenticatedAccountId, submission.SubmissionId, ct);
        if (receipt is not null)
        {
            if (receipt.LessonId == submission.LessonId && receipt.Fingerprint == fingerprint)
                return new FeedbackSaveResult(FeedbackSaveOutcome.Duplicate, currentView, []);
            return new FeedbackSaveResult(
                FeedbackSaveOutcome.Invalid,
                currentView,
                [new FeedbackError(FeedbackErrorCodes.SubmissionReused, "submissionId",
                    "同一个提交编号已被用于不同的内容；请生成新的提交编号。")]);
        }

        errors = [];
        var intended = BuildRecord(state, submission, fingerprint, now, errors);
        if (errors.Count > 0 || intended is null)
            return new FeedbackSaveResult(FeedbackSaveOutcome.Invalid, currentView, errors);

        if (state.Record is { } existing)
        {
            if (SameContent(existing, intended))
                return new FeedbackSaveResult(FeedbackSaveOutcome.Duplicate, currentView, []);
            if (submission.ExpectedRevision is null)
            {
                return new FeedbackSaveResult(
                    FeedbackSaveOutcome.Conflict,
                    currentView,
                    [new FeedbackError(FeedbackErrorCodes.AlreadyRegistered, "expectedRevision",
                        "该课次已有记录；请先读取当前记录，再带上 expectedRevision 明确更正。")]);
            }
            if (submission.ExpectedRevision != existing.Revision)
            {
                return new FeedbackSaveResult(
                    FeedbackSaveOutcome.Conflict,
                    currentView,
                    [new FeedbackError(FeedbackErrorCodes.RevisionConflict, "expectedRevision",
                        "记录已被其他保存修改；已返回最新状态，请在其基础上重试。")]);
            }
        }
        else if (submission.ExpectedRevision is > 0)
        {
            return new FeedbackSaveResult(
                FeedbackSaveOutcome.Conflict,
                currentView,
                [new FeedbackError(FeedbackErrorCodes.RevisionConflict, "expectedRevision",
                    "记录尚不存在，但提交带有非零的 expectedRevision。")]);
        }

        var expectedRevision = state.Record?.Revision ?? 0;
        var newReceipt = new FeedbackSubmissionReceipt(
            authenticatedAccountId,
            submission.SubmissionId,
            submission.LessonId,
            fingerprint,
            intended.Revision,
            now);
        var outcome = state.Record is null ? FeedbackSaveOutcome.Saved : FeedbackSaveOutcome.Corrected;

        try
        {
            await _store.SaveAsync(
                new FeedbackCommit(authenticatedAccountId, submission.LessonId, expectedRevision, intended, newReceipt),
                ct);
        }
        catch (FeedbackRevisionConflictException)
        {
            return await RecoverFromConflictAsync(
                authenticatedAccountId, submission, fingerprint, intended, now, ct);
        }
        catch (Exception ex) when (IsTransient(ex, ct))
        {
            return await RecoverAfterFailureAsync(
                authenticatedAccountId, submission, fingerprint, intended, now, ct);
        }

        return new FeedbackSaveResult(outcome, BuildView(state with { Record = intended }, now), []);
    }

    /// <summary>Confirmed minutes and record counts grouped by Beijing original study day and
    /// Monday–Sunday week. Reads saved records only; timers and planned minutes are never
    /// recomputed into totals.</summary>
    public async Task<FeedbackStats> GetStatsAsync(
        int accountId, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        if (accountId <= 0) throw new ArgumentOutOfRangeException(nameof(accountId));
        if (to < from)
            throw new ArgumentOutOfRangeException(nameof(to), "to must be on or after from");

        var fromUtc = StudyTime.StartOfDayUtc(from);
        var toUtc = StudyTime.StartOfDayUtc(to.AddDays(1));
        var records = await _store.ListRecordsAsync(accountId, fromUtc, toUtc, ct);
        return FeedbackStatistics.Build(records.Where(r => r.AccountId == accountId), from, to);
    }

    public async Task<IReadOnlyList<FeedbackDayStats>> GetConfirmedMinutesByDayAsync(
        int accountId, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        (await GetStatsAsync(accountId, from, to, ct)).Days;

    internal static FeedbackLessonView BuildView(FeedbackLessonState state, DateTimeOffset now)
    {
        var record = state.Record;
        var confirmed = record?.ActualMinutes;
        FeedbackState feedbackState;
        if (record is not null)
        {
            feedbackState = record.RegistrationKind switch
            {
                FeedbackRegistrationKind.NotStudied => FeedbackState.NotStudied,
                FeedbackRegistrationKind.WholeSession => FeedbackState.WholeSession,
                FeedbackRegistrationKind.Partial => FeedbackState.Partial,
                _ => record.ActualMinutes is not null
                    ? FeedbackState.LegacyRecorded
                    : HasTimerEvidence(state) ? FeedbackState.Timed : FeedbackState.Unregistered,
            };
        }
        else
        {
            feedbackState = HasTimerEvidence(state) ? FeedbackState.Timed : FeedbackState.Unregistered;
        }

        var timerSeconds = state.AccumulatedSeconds;
        if (state.RunStartedAt is { } anchor)
        {
            var running = Math.Max(0, (now - anchor).TotalSeconds);
            timerSeconds = (int)Math.Min(86_400, Math.Max(0, state.AccumulatedSeconds + running));
        }
        timerSeconds = Math.Clamp(timerSeconds, 0, 86_400);

        return new FeedbackLessonView
        {
            Lesson = state.Lesson,
            State = feedbackState,
            ConfirmedMinutes = confirmed,
            CountsAsConfirmedRecord = confirmed is not null,
            HasRecord = record is not null,
            TimerRunning = state.RunStartedAt is not null,
            RunStartedAt = state.RunStartedAt,
            AccumulatedSeconds = state.AccumulatedSeconds,
            TimerSeconds = timerSeconds,
            Record = record,
            RecordSource = record is not null ? "new" : "none",
        };
    }

    private static bool HasTimerEvidence(FeedbackLessonState state) =>
        state.RunStartedAt is not null || state.AccumulatedSeconds > 0;

    private static List<FeedbackError> ValidateSubmission(FeedbackSubmission s)
    {
        var errors = new List<FeedbackError>();
        if (s.AccountId <= 0)
            Add(errors, FeedbackErrorCodes.AccountRequired, "accountId", "缺少账号。");
        if (string.IsNullOrWhiteSpace(s.LessonId))
            Add(errors, FeedbackErrorCodes.LessonIdRequired, "lessonId", "缺少原课次标识。");
        if (string.IsNullOrWhiteSpace(s.SubmissionId) || s.SubmissionId.Length > MaxSubmissionIdLength)
            Add(errors, FeedbackErrorCodes.SubmissionIdRequired, "submissionId",
                "缺少提交编号（最多 100 个字符）。");
        if (s.Kind is { } kind && !Enum.IsDefined(kind))
            Add(errors, FeedbackErrorCodes.KindInvalid, "kind", "未知的时长登记类型。");
        if (s.ExpectedRevision is < 0)
            Add(errors, FeedbackErrorCodes.RevisionConflict, "expectedRevision",
                "expectedRevision 不能为负数。");

        if (s.Kind is null && s.ActualMinutes is not null)
            Add(errors, FeedbackErrorCodes.MinutesRequiresKind, "actualMinutes",
                "填写实际分钟时必须同时选择整节、部分或没学习。");

        if (s.Kind is { } registrationKind)
        {
            switch (registrationKind)
            {
                case FeedbackRegistrationKind.NotStudied:
                    if (s.ActualMinutes is not null && s.ActualMinutes != 0)
                        Add(errors, FeedbackErrorCodes.MinutesInvalid, "actualMinutes",
                            "确认没学习时分钟只能为 0 或留空。");
                    break;
                case FeedbackRegistrationKind.WholeSession:
                    if (s.ActualMinutes is < 0 or > MaxMinutes)
                        Add(errors, FeedbackErrorCodes.MinutesInvalid, "actualMinutes",
                            "整节登记的分钟不合法。");
                    break;
                case FeedbackRegistrationKind.Partial:
                    if (s.ActualMinutes is null)
                        Add(errors, FeedbackErrorCodes.MinutesRequired, "actualMinutes",
                            "部分学习必须填写实际分钟。");
                    else if (s.ActualMinutes is < 1 or > MaxMinutes)
                        Add(errors, FeedbackErrorCodes.MinutesInvalid, "actualMinutes",
                            "实际分钟必须在 1 到 1440 之间。");
                    break;
            }
        }

        var hasAnyField = s.Kind is not null
                          || s.Completed is not null
                          || s.CorrectCount is not null
                          || s.TotalCount is not null
                          || s.RawScore is not null
                          || s.SelfFeedback is not null
                          || s.SelfNote is not null
                          || s.Blocker is not null
                          || s.VideoResumeSeconds is not null;
        if (!hasAnyField)
            Add(errors, FeedbackErrorCodes.EmptySubmission, "", "没有要保存的内容。");

        if (s.CorrectCount is < 0)
            Add(errors, FeedbackErrorCodes.CorrectInvalid, "correctCount", "正确数不能为负数。");
        if (s.TotalCount is < 0)
            Add(errors, FeedbackErrorCodes.TotalInvalid, "totalCount", "作答数不能为负数。");
        if (s.CorrectCount is { } correct && s.TotalCount is { } total && correct > total)
            Add(errors, FeedbackErrorCodes.CorrectExceedsTotal, "correctCount",
                "正确数不能超过作答数。");

        if (s.RawScore is < 0 or > 750)
            Add(errors, FeedbackErrorCodes.RawScoreInvalid, "rawScore",
                "原始分必须在 0 到 750 之间。");

        if (s.SelfFeedback is not null)
        {
            var feedback = s.SelfFeedback.Trim();
            if (feedback.Length > 0 && !AiTeachingFeedback.IsValid(feedback))
                Add(errors, FeedbackErrorCodes.SelfFeedbackInvalid, "selfFeedback",
                    "掌握自评必须是 mastered、shaky、not_understood 或留空。");
        }

        if (s.SelfNote is not null && s.SelfNote.Trim().Length > MaxNoteLength)
            Add(errors, FeedbackErrorCodes.SelfNoteTooLong, "selfNote", "备注最多 500 个字符。");
        if (s.Blocker is not null && s.Blocker.Trim().Length > MaxNoteLength)
            Add(errors, FeedbackErrorCodes.BlockerTooLong, "blocker", "卡点最多 500 个字符。");
        if (s.VideoResumeSeconds is < 0 or > 86_400)
            Add(errors, FeedbackErrorCodes.ResumeInvalid, "videoResumeSeconds",
                "视频续播位置必须在 0 到 24 小时之间。");
        return errors;
    }

    private static List<FeedbackError> ValidateAgainstLesson(
        FeedbackSubmission s, FeedbackLesson lesson, FeedbackRecord? existing)
    {
        var errors = new List<FeedbackError>();
        if (lesson.AccountId != s.AccountId || !string.Equals(lesson.LessonId, s.LessonId, StringComparison.Ordinal))
        {
            Add(errors, FeedbackErrorCodes.LessonNotFound, "lessonId", "原课次与账号不匹配。");
            return errors;
        }
        if (string.IsNullOrWhiteSpace(lesson.SubjectId) || lesson.EndsAt <= lesson.StartsAt)
            Add(errors, FeedbackErrorCodes.LessonInvalid, "lessonId", "原课次事实不完整，无法登记。");

        if (s.Kind == FeedbackRegistrationKind.WholeSession)
        {
            // A correction keeps the archived occurrence snapshot. If the timetable later moved
            // the same lesson id, "whole" still means the original lesson's planned minutes.
            var hasArchivedDuration = existing is not null && existing.LessonEndsAt > existing.LessonStartsAt;
            var starts = hasArchivedDuration ? existing!.LessonStartsAt : lesson.StartsAt;
            var ends = hasArchivedDuration ? existing!.LessonEndsAt : lesson.EndsAt;
            var planned = (int)Math.Floor((ends - starts).TotalMinutes);
            if (planned is < 1 or > MaxMinutes)
                Add(errors, FeedbackErrorCodes.MinutesInvalid, "actualMinutes",
                    "该课次的计划分钟不可用于整节补记。");
            else if (s.ActualMinutes is { } typed && typed != planned)
                Add(errors, FeedbackErrorCodes.MinutesMismatch, "actualMinutes",
                    "整节登记使用原课次计划分钟，不能同时填写不同的实际分钟。");
        }
        return errors;
    }

    private static FeedbackRecord? BuildRecord(
        FeedbackLessonState state, FeedbackSubmission s, string fingerprint, DateTimeOffset now,
        List<FeedbackError> errors)
    {
        var existing = state.Record;
        var record = existing ?? new FeedbackRecord
        {
            AccountId = state.Lesson.AccountId,
            LessonId = state.Lesson.LessonId,
            PlanVersion = state.Lesson.PlanVersion,
            LessonStartsAt = state.Lesson.StartsAt,
            LessonEndsAt = state.Lesson.EndsAt,
            SubjectId = state.Lesson.SubjectId,
            Teacher = state.Lesson.Teacher,
            Topic = state.Lesson.Topic,
        };

        if (s.Kind is { } kind)
        {
            var minutes = kind switch
            {
                FeedbackRegistrationKind.NotStudied => 0,
                FeedbackRegistrationKind.WholeSession =>
                    (int)Math.Floor((record.LessonEndsAt - record.LessonStartsAt).TotalMinutes),
                FeedbackRegistrationKind.Partial => s.ActualMinutes!.Value,
                _ => 0,
            };
            var confirmedAt = existing?.ConfirmedAt ?? now;
            record = record with
            {
                RegistrationKind = kind,
                ActualMinutes = minutes,
                ConfirmedAt = confirmedAt,
            };
        }

        if (s.Completed is { } completed)
        {
            record = record with
            {
                Completed = completed,
                CompletedAt = completed ? existing?.CompletedAt ?? now : null,
            };
        }
        if (s.CorrectCount is { } correct) record = record with { CorrectCount = correct };
        if (s.TotalCount is { } total) record = record with { TotalCount = total };
        if (s.RawScore is { } raw) record = record with { RawScore = raw };
        if (s.SelfFeedback is not null)
        {
            var feedback = s.SelfFeedback.Trim();
            record = record with { SelfFeedback = feedback };
        }
        if (s.SelfNote is not null)
        {
            var note = s.SelfNote.Trim();
            record = record with { SelfNote = note.Length == 0 ? null : note };
        }
        if (s.Blocker is not null)
        {
            var blocker = s.Blocker.Trim();
            record = record with { Blocker = blocker.Length == 0 ? null : blocker };
        }
        if (s.VideoResumeSeconds is { } resume) record = record with { VideoResumeSeconds = resume };

        if (record.CorrectCount is { } finalCorrect && record.TotalCount is { } finalTotal
            && finalCorrect > finalTotal)
        {
            Add(errors, FeedbackErrorCodes.CorrectExceedsTotal, "correctCount",
                "正确数不能超过作答数。");
        }
        if (record.SelfFeedback.Length > 0 && !AiTeachingFeedback.IsValid(record.SelfFeedback))
            Add(errors, FeedbackErrorCodes.SelfFeedbackInvalid, "selfFeedback", "掌握自评不合法。");

        if (errors.Count > 0) return null;

        return record with
        {
            Revision = (existing?.Revision ?? 0) + 1,
            UpdatedAt = now,
            LastSubmissionId = s.SubmissionId,
            LastSubmissionFingerprint = fingerprint,
        };
    }

    private async Task<FeedbackSaveResult> RecoverFromConflictAsync(
        int accountId, FeedbackSubmission submission, string fingerprint, FeedbackRecord intended,
        DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            var receipt = await _store.GetSubmissionAsync(accountId, submission.SubmissionId, ct);
            if (receipt is not null)
            {
                if (receipt.LessonId == submission.LessonId && receipt.Fingerprint == fingerprint)
                {
                    var freshView = await CurrentViewAsync(accountId, submission.LessonId, now, ct);
                    return new FeedbackSaveResult(
                        freshView is null ? FeedbackSaveOutcome.LessonNotFound : FeedbackSaveOutcome.Duplicate,
                        freshView, []);
                }
                return new FeedbackSaveResult(
                    FeedbackSaveOutcome.Invalid,
                    await CurrentViewAsync(accountId, submission.LessonId, now, ct),
                    [new FeedbackError(FeedbackErrorCodes.SubmissionReused, "submissionId",
                        "同一个提交编号已被用于不同的内容。")]);
            }

            var fresh = await _store.GetLessonAsync(accountId, submission.LessonId, ct);
            if (fresh is null)
            {
                return Rejected(FeedbackSaveOutcome.LessonNotFound, FeedbackErrorCodes.LessonNotFound,
                    "lessonId", "找不到该账号下的原课次。");
            }
            var view = BuildView(fresh, now);
            if (fresh.Record is { } record
                && record.LastSubmissionId == submission.SubmissionId
                && record.LastSubmissionFingerprint == fingerprint)
            {
                return new FeedbackSaveResult(FeedbackSaveOutcome.ReplayedAfterFailure, view, []);
            }
            if (fresh.Record is { } current && SameContent(current, intended))
                return new FeedbackSaveResult(FeedbackSaveOutcome.Duplicate, view, []);
            return new FeedbackSaveResult(
                FeedbackSaveOutcome.Conflict,
                view,
                [new FeedbackError(FeedbackErrorCodes.AlreadyRegistered, "expectedRevision",
                    "该课次已被另一次保存写入；已返回最新状态，请核对后再决定是否更正。")]);
        }
        catch (Exception ex) when (IsTransient(ex, ct))
        {
            return new FeedbackSaveResult(
                FeedbackSaveOutcome.Retryable,
                null,
                [new FeedbackError(FeedbackErrorCodes.SaveResultUnknown, "",
                    "保存结果尚未确认；请用同一 SubmissionId 重试并回查。")]);
        }
    }

    private async Task<FeedbackSaveResult> RecoverAfterFailureAsync(
        int accountId, FeedbackSubmission submission, string fingerprint, FeedbackRecord intended,
        DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            var receipt = await _store.GetSubmissionAsync(accountId, submission.SubmissionId, ct);
            if (receipt is not null)
            {
                if (receipt.LessonId == submission.LessonId && receipt.Fingerprint == fingerprint)
                {
                    var freshView = await CurrentViewAsync(accountId, submission.LessonId, now, ct);
                    return new FeedbackSaveResult(
                        freshView is null ? FeedbackSaveOutcome.LessonNotFound : FeedbackSaveOutcome.ReplayedAfterFailure,
                        freshView, []);
                }
                return new FeedbackSaveResult(
                    FeedbackSaveOutcome.Invalid,
                    await CurrentViewAsync(accountId, submission.LessonId, now, ct),
                    [new FeedbackError(FeedbackErrorCodes.SubmissionReused, "submissionId",
                        "同一个提交编号已被用于不同的内容。")]);
            }

            var fresh = await _store.GetLessonAsync(accountId, submission.LessonId, ct);
            var view = fresh is null ? null : BuildView(fresh, now);
            if (fresh?.Record is { } record
                && (record.LastSubmissionId == submission.SubmissionId
                    || SameContent(record, intended)))
            {
                return new FeedbackSaveResult(FeedbackSaveOutcome.ReplayedAfterFailure, view, []);
            }
            return new FeedbackSaveResult(
                FeedbackSaveOutcome.Retryable,
                view,
                [new FeedbackError(FeedbackErrorCodes.SaveResultUnknown, "",
                    "保存结果尚未确认；请用同一 SubmissionId 重试并回查。")]);
        }
        catch (Exception ex) when (IsTransient(ex, ct))
        {
            return new FeedbackSaveResult(
                FeedbackSaveOutcome.Retryable,
                null,
                [new FeedbackError(FeedbackErrorCodes.SaveResultUnknown, "",
                    "保存结果尚未确认；请用同一 SubmissionId 重试并回查。")]);
        }
    }

    private async Task<FeedbackLessonView?> CurrentViewAsync(
        int accountId, string lessonId, DateTimeOffset now, CancellationToken ct)
    {
        var state = await _store.GetLessonAsync(accountId, lessonId, ct);
        return state is null ? null : BuildView(state, now);
    }

    private static bool SameContent(FeedbackRecord existing, FeedbackRecord intended) =>
        existing.RegistrationKind == intended.RegistrationKind
        && existing.ActualMinutes == intended.ActualMinutes
        && existing.Completed == intended.Completed
        && existing.CompletedAt == intended.CompletedAt
        && existing.CorrectCount == intended.CorrectCount
        && existing.TotalCount == intended.TotalCount
        && existing.RawScore == intended.RawScore
        && string.Equals(existing.SelfFeedback, intended.SelfFeedback, StringComparison.Ordinal)
        && string.Equals(existing.SelfNote, intended.SelfNote, StringComparison.Ordinal)
        && string.Equals(existing.Blocker, intended.Blocker, StringComparison.Ordinal)
        && existing.VideoResumeSeconds == intended.VideoResumeSeconds;

    private static string Fingerprint(FeedbackSubmission s)
    {
        var canonical = new
        {
            s.AccountId,
            s.LessonId,
            Kind = s.Kind is { } kind ? ((int)kind).ToString(CultureInfo.InvariantCulture) : null,
            s.ActualMinutes,
            s.ExpectedRevision,
            s.Completed,
            s.CorrectCount,
            s.TotalCount,
            RawScore = s.RawScore?.ToString("G29", CultureInfo.InvariantCulture),
            s.SelfFeedback,
            s.SelfNote,
            s.Blocker,
            s.VideoResumeSeconds,
        };
        return JsonSerializer.Serialize(canonical);
    }

    private static FeedbackSaveResult Rejected(
        FeedbackSaveOutcome outcome, string code, string field, string message) =>
        new(outcome, null, [new FeedbackError(code, field, message)]);

    private static void Add(List<FeedbackError> errors, string code, string field, string message) =>
        errors.Add(new FeedbackError(code, field, message));

    private static bool IsTransient(Exception ex, CancellationToken ct) =>
        !(ex is OperationCanceledException && ct.IsCancellationRequested)
        && ex is IOException or TimeoutException or FeedbackStoreTransientException;
}

public sealed class FeedbackStoreTransientException : Exception
{
    public FeedbackStoreTransientException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}
