// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;

namespace StudyLife.Server.Gaokao.CoreOnly.Feedback;

/// <summary>
/// D6 durable implementation of D5's persistence port.
///
/// <p>Lesson facts and timer evidence are read from the existing Sessions/PlanLaunchTasks tables
/// (never written here); confirmed feedback, immutable lesson archives and idempotency receipts
/// live in the two dedicated core-only tables. A missing Session row turns an existing record
/// into the "withdrawn" lesson view without deleting or rewriting the record.</p>
/// </summary>
public sealed class CoreOnlyFeedbackStore(StudyLifeDb db) : IFeedbackStore
{
    public async Task<FeedbackLessonState?> GetLessonAsync(
        int accountId, string lessonId, CancellationToken ct = default)
    {
        if (accountId <= 0 || string.IsNullOrWhiteSpace(lessonId)) return null;

        var stored = await db.CoreOnlyFeedbackRecords.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(r => r.AuthUserId == accountId && r.LessonId == lessonId, ct);
        StudySessionEntity? session = null;
        if (TryParseLessonId(lessonId, out var sessionId))
        {
            session = await db.Sessions.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(s => s.AuthUserId == accountId && s.Id == sessionId, ct);
        }

        if (session is null && stored is null) return null;
        if (session is null)
        {
            var record = MapRecord(stored!);
            var withdrawn = new FeedbackLesson(
                accountId,
                lessonId,
                record.PlanVersion,
                record.LessonStartsAt,
                record.LessonEndsAt,
                record.SubjectId,
                record.Teacher,
                record.Topic,
                IsWithdrawn: true,
                WithdrawnAt: record.UpdatedAt);
            return new FeedbackLessonState(withdrawn, null, 0, record);
        }

        var task = await db.PlanLaunchTasks.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.AuthUserId == accountId && t.SessionId == session.Id)
            .OrderByDescending(t => t.Id)
            .FirstOrDefaultAsync(ct);
        var subject = await db.PlanSubjects.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.AuthUserId == accountId && s.CourseId == session.CourseId)
            .OrderBy(s => s.Id)
            .FirstOrDefaultAsync(ct);

        var starts = StudyTime.FromBeijingWallClock(session.StartTime);
        var ends = StudyTime.FromBeijingWallClock(session.EndTime);
        var subjectId = !string.IsNullOrWhiteSpace(task?.SubjectId)
            ? task!.SubjectId.Trim()
            : !string.IsNullOrWhiteSpace(session.CourseName) ? session.CourseName.Trim() : "unknown";
        var teacher = subject is not null
            && string.Equals(subject.TeacherStatus, "verified", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(subject.TeacherMain)
                ? subject.TeacherMain.Trim()
                : null;
        var lesson = new FeedbackLesson(
            accountId,
            lessonId,
            "d6:" + session.Id.ToString(CultureInfo.InvariantCulture) + ":"
                + starts.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) + ":"
                + ends.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            starts,
            ends,
            subjectId,
            teacher,
            session.Topic ?? "",
            IsWithdrawn: false,
            WithdrawnAt: null);
        var runStarted = task?.RunStartedAt is { } anchor
            ? StudyTime.FromBeijingWallClock(anchor)
            : (DateTimeOffset?)null;
        return new FeedbackLessonState(
            lesson,
            runStarted,
            Math.Clamp(task?.AccumulatedSeconds ?? 0, 0, 86_400),
            stored is null ? null : MapRecord(stored));
    }

    public async Task<FeedbackSubmissionReceipt?> GetSubmissionAsync(
        int accountId, string submissionId, CancellationToken ct = default)
    {
        if (accountId <= 0 || string.IsNullOrWhiteSpace(submissionId)) return null;
        var row = await db.CoreOnlyFeedbackSubmissions.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(r => r.AuthUserId == accountId && r.SubmissionId == submissionId, ct);
        return row is null ? null : MapReceipt(row);
    }

    public async Task SaveAsync(FeedbackCommit commit, CancellationToken ct = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        try
        {
            var row = await db.CoreOnlyFeedbackRecords.IgnoreQueryFilters()
                .FirstOrDefaultAsync(r => r.AuthUserId == commit.AccountId && r.LessonId == commit.LessonId, ct);
            var currentRevision = row?.Revision ?? 0L;
            if (currentRevision != commit.ExpectedRevision)
                throw new FeedbackRevisionConflictException();

            if (commit.Record is { } record)
            {
                if (record.AccountId != commit.AccountId || record.LessonId != commit.LessonId)
                    throw new InvalidOperationException("The record does not belong to the committed account/lesson.");
                if (record.Revision != commit.ExpectedRevision + 1)
                    throw new InvalidOperationException(
                        "The committed record revision must be exactly one after the expected revision.");
                if (row is null)
                {
                    row = new CoreOnlyFeedbackRecordEntity
                    {
                        AuthUserId = commit.AccountId,
                        LessonId = commit.LessonId,
                        PlanVersion = record.PlanVersion,
                        LessonStartsAtUtc = ToUtc(record.LessonStartsAt),
                        LessonEndsAtUtc = ToUtc(record.LessonEndsAt),
                        SubjectId = record.SubjectId,
                        Teacher = record.Teacher,
                        Topic = record.Topic,
                    };
                    db.CoreOnlyFeedbackRecords.Add(row);
                }
                ApplyFeedbackFields(row, record);
            }

            if (commit.Receipt is { } receipt)
            {
                if (receipt.AccountId != commit.AccountId || string.IsNullOrWhiteSpace(receipt.SubmissionId))
                    throw new InvalidOperationException("The submission receipt is not valid for this commit.");
                var existing = await db.CoreOnlyFeedbackSubmissions.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(r => r.AuthUserId == commit.AccountId
                                              && r.SubmissionId == receipt.SubmissionId, ct);
                if (existing is not null)
                {
                    if (!string.Equals(existing.Fingerprint, receipt.Fingerprint, StringComparison.Ordinal))
                    {
                        throw new FeedbackRevisionConflictException();
                    }
                    // Exact concurrent replay: the record/receipt already committed. Leave them
                    // untouched and let FeedbackService's post-conflict read report Duplicate.
                    throw new FeedbackRevisionConflictException();
                }
                db.CoreOnlyFeedbackSubmissions.Add(new CoreOnlyFeedbackSubmissionEntity
                {
                    AuthUserId = commit.AccountId,
                    SubmissionId = receipt.SubmissionId,
                    LessonId = receipt.LessonId,
                    Fingerprint = receipt.Fingerprint,
                    RecordRevision = receipt.RecordRevision,
                    RecordedAtUtc = ToUtc(receipt.RecordedAt),
                });
            }

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (FeedbackRevisionConflictException)
        {
            throw;
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new FeedbackRevisionConflictException();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            throw new FeedbackRevisionConflictException();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            throw new TimeoutException("The feedback store is busy; retry the same submission id.", ex);
        }
    }

    public async Task<IReadOnlyList<FeedbackRecord>> ListRecordsAsync(
        int accountId, DateTimeOffset fromInclusiveUtc, DateTimeOffset toExclusiveUtc, CancellationToken ct = default)
    {
        var from = ToUtc(fromInclusiveUtc);
        var to = ToUtc(toExclusiveUtc);
        var rows = await db.CoreOnlyFeedbackRecords.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.AuthUserId == accountId
                        && r.LessonStartsAtUtc >= from && r.LessonStartsAtUtc < to)
            .OrderBy(r => r.LessonStartsAtUtc).ThenBy(r => r.LessonId)
            .ToListAsync(ct);
        return rows.Select(MapRecord).ToList();
    }

    private static void ApplyFeedbackFields(CoreOnlyFeedbackRecordEntity row, FeedbackRecord record)
    {
        row.RegistrationKind = record.RegistrationKind is { } kind ? (int)kind : null;
        row.ActualMinutes = record.ActualMinutes;
        row.Completed = record.Completed;
        row.CompletedAtUtc = record.CompletedAt is { } completedAt ? ToUtc(completedAt) : null;
        row.CorrectCount = record.CorrectCount;
        row.TotalCount = record.TotalCount;
        row.RawScore = record.RawScore;
        row.SelfFeedback = record.SelfFeedback ?? "";
        row.SelfNote = record.SelfNote;
        row.Blocker = record.Blocker;
        row.VideoResumeSeconds = record.VideoResumeSeconds;
        row.Revision = record.Revision;
        row.ConfirmedAtUtc = record.ConfirmedAt is { } confirmedAt ? ToUtc(confirmedAt) : null;
        row.UpdatedAtUtc = ToUtc(record.UpdatedAt);
        row.LastSubmissionId = record.LastSubmissionId;
        row.LastSubmissionFingerprint = record.LastSubmissionFingerprint;
    }

    private static FeedbackRecord MapRecord(CoreOnlyFeedbackRecordEntity row) => new()
    {
        AccountId = row.AuthUserId,
        LessonId = row.LessonId,
        PlanVersion = row.PlanVersion,
        LessonStartsAt = FromUtc(row.LessonStartsAtUtc),
        LessonEndsAt = FromUtc(row.LessonEndsAtUtc),
        SubjectId = row.SubjectId,
        Teacher = row.Teacher,
        Topic = row.Topic,
        RegistrationKind = row.RegistrationKind is { } kind && Enum.IsDefined(typeof(FeedbackRegistrationKind), kind)
            ? (FeedbackRegistrationKind)kind
            : null,
        ActualMinutes = row.ActualMinutes,
        Completed = row.Completed,
        CompletedAt = row.CompletedAtUtc is { } completedAt ? FromUtc(completedAt) : null,
        CorrectCount = row.CorrectCount,
        TotalCount = row.TotalCount,
        RawScore = row.RawScore,
        SelfFeedback = row.SelfFeedback ?? "",
        SelfNote = row.SelfNote,
        Blocker = row.Blocker,
        VideoResumeSeconds = row.VideoResumeSeconds,
        Revision = row.Revision,
        ConfirmedAt = row.ConfirmedAtUtc is { } confirmedAt ? FromUtc(confirmedAt) : null,
        UpdatedAt = FromUtc(row.UpdatedAtUtc),
        LastSubmissionId = row.LastSubmissionId,
        LastSubmissionFingerprint = row.LastSubmissionFingerprint,
    };

    private static FeedbackSubmissionReceipt MapReceipt(CoreOnlyFeedbackSubmissionEntity row) => new(
        row.AuthUserId,
        row.SubmissionId,
        row.LessonId,
        row.Fingerprint,
        row.RecordRevision,
        FromUtc(row.RecordedAtUtc));

    private static bool TryParseLessonId(string lessonId, out int sessionId)
    {
        sessionId = 0;
        if (!lessonId.StartsWith("s:", StringComparison.Ordinal)) return false;
        return int.TryParse(lessonId.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out sessionId)
               && sessionId > 0;
    }

    private static DateTime ToUtc(DateTimeOffset value) => value.UtcDateTime;

    private static DateTimeOffset FromUtc(DateTime value) =>
        new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static bool IsUniqueViolation(DbUpdateException ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqlite && sqlite.SqliteErrorCode == 19) return true;
            if (current.Message.Contains("duplicate key", StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
