// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;

namespace StudyLife.Client.Models;

// Client-side wire models of the D5/D7 feedback API. Enum values are the numbers the server's
// System.Text.Json emits (no string-enum converter is configured server-side), so they are kept
// as int constants instead of client enums to make the wire contract explicit.

public static class FeedbackKinds
{
    public const int NotStudied = 0;
    public const int WholeSession = 1;
    public const int Partial = 2;
}

public static class FeedbackStates
{
    public const int Unregistered = 0;
    public const int Timed = 1;
    public const int NotStudied = 2;
    public const int WholeSession = 3;
    public const int Partial = 4;
    public const int LegacyRecorded = 5;
}

public static class FeedbackOutcomes
{
    public const int Saved = 0;
    public const int Corrected = 1;
    public const int Duplicate = 2;
    public const int ReplayedAfterFailure = 3;
    public const int Invalid = 4;
    public const int Forbidden = 5;
    public const int LessonNotFound = 6;
    public const int LessonWithdrawn = 7;
    public const int Conflict = 8;
    public const int Retryable = 9;
}

public sealed class FeedbackLessonDto
{
    public int AccountId { get; set; }
    public string LessonId { get; set; } = "";
    public string PlanVersion { get; set; } = "";
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public string SubjectId { get; set; } = "";
    public string? Teacher { get; set; }
    public string Topic { get; set; } = "";
    public bool IsWithdrawn { get; set; }
    public DateTimeOffset? WithdrawnAt { get; set; }
    public int PlannedMinutes => Math.Max(0, (int)Math.Floor((EndsAt - StartsAt).TotalMinutes));
}

public sealed class FeedbackRecordDto
{
    public int AccountId { get; set; }
    public string LessonId { get; set; } = "";
    public string PlanVersion { get; set; } = "";
    public DateTimeOffset LessonStartsAt { get; set; }
    public DateTimeOffset LessonEndsAt { get; set; }
    public string SubjectId { get; set; } = "";
    public string? Teacher { get; set; }
    public string Topic { get; set; } = "";
    public int? RegistrationKind { get; set; }
    public int? ActualMinutes { get; set; }
    public bool Completed { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public int? CorrectCount { get; set; }
    public int? TotalCount { get; set; }
    public decimal? RawScore { get; set; }
    public string SelfFeedback { get; set; } = "";
    public string? SelfNote { get; set; }
    public string? Blocker { get; set; }
    public int? VideoResumeSeconds { get; set; }
    public long Revision { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? LastSubmissionId { get; set; }
    public string? LastSubmissionFingerprint { get; set; }
}

public sealed class FeedbackLessonViewDto
{
    public FeedbackLessonDto Lesson { get; set; } = new();
    public int State { get; set; }
    public int? ConfirmedMinutes { get; set; }
    public bool CountsAsConfirmedRecord { get; set; }
    public bool HasRecord { get; set; }
    public bool TimerRunning { get; set; }
    public DateTimeOffset? RunStartedAt { get; set; }
    public int AccumulatedSeconds { get; set; }
    public int TimerSeconds { get; set; }
    public FeedbackRecordDto? Record { get; set; }
    public string RecordSource { get; set; } = "none";
}

public sealed class FeedbackErrorDto
{
    public string Code { get; set; } = "";
    public string Field { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class FeedbackSaveResultDto
{
    public int Outcome { get; set; }
    public FeedbackLessonViewDto? Current { get; set; }
    public List<FeedbackErrorDto> Errors { get; set; } = [];
    public bool IsSuccess => Outcome is FeedbackOutcomes.Saved or FeedbackOutcomes.Corrected
        or FeedbackOutcomes.Duplicate or FeedbackOutcomes.ReplayedAfterFailure;
}

public sealed class FeedbackSubjectStatsDto
{
    public string SubjectId { get; set; } = "";
    public int ConfirmedMinutes { get; set; }
    public int RecordCount { get; set; }
}

public sealed class FeedbackDayStatsDto
{
    public DateOnly Date { get; set; }
    public int ConfirmedMinutes { get; set; }
    public int RecordCount { get; set; }
    public int StudiedRecordCount { get; set; }
    public List<FeedbackSubjectStatsDto> Subjects { get; set; } = [];
}

public sealed class FeedbackWeekStatsDto
{
    public DateOnly WeekStart { get; set; }
    public DateOnly WeekEnd { get; set; }
    public int ConfirmedMinutes { get; set; }
    public int RecordCount { get; set; }
    public int StudiedRecordCount { get; set; }
    public List<FeedbackSubjectStatsDto> Subjects { get; set; } = [];
}

public sealed class UnifiedFeedbackSourcesDto
{
    public int NewConfirmedRecordCount { get; set; }
    public int LegacyConfirmedRecordCount { get; set; }
    public int LegacySupersededRecordCount { get; set; }
    public int UnplacedLegacyRecordCount { get; set; }
    public int UnplacedLegacyConfirmedMinutes { get; set; }
}

public sealed class UnplacedLegacyFeedbackDto
{
    public string TaskKey { get; set; } = "";
    public string SubjectId { get; set; } = "unknown";
    public int ConfirmedMinutes { get; set; }
    public DateTimeOffset RecordedAtApprox { get; set; }
}

public sealed class UnifiedFeedbackStatsDto
{
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public int ConfirmedMinutes { get; set; }
    public int RecordCount { get; set; }
    public int StudiedRecordCount { get; set; }
    public List<FeedbackDayStatsDto> Days { get; set; } = [];
    public List<FeedbackWeekStatsDto> Weeks { get; set; } = [];
    public UnifiedFeedbackSourcesDto Sources { get; set; } = new();
    public List<UnplacedLegacyFeedbackDto> UnplacedLegacy { get; set; } = [];
}

public sealed class UnifiedFeedbackHistoryItemDto
{
    public string LessonId { get; set; } = "";
    public DateOnly StudyDate { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public FeedbackLessonViewDto View { get; set; } = new();
}

public sealed class UnifiedFeedbackHistoryDto
{
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public List<UnifiedFeedbackHistoryItemDto> Items { get; set; } = [];
    public UnifiedFeedbackSourcesDto Sources { get; set; } = new();
    public List<UnplacedLegacyFeedbackDto> UnplacedLegacy { get; set; } = [];
}

public sealed class FeedbackMonthSummaryDto
{
    public DateOnly Month { get; set; }
    public int ConfirmedMinutes { get; set; }
    public int RecordCount { get; set; }
    public int StudiedRecordCount { get; set; }
}

public sealed class UnifiedFeedbackMonthsDto
{
    public List<FeedbackMonthSummaryDto> Months { get; set; } = [];
    public int UnplacedLegacyRecordCount { get; set; }
    public int UnplacedLegacyConfirmedMinutes { get; set; }
}

/// <summary>Body of POST /api/core-only/feedback/lessons/{lessonId}/submissions (D5 protocol).</summary>
public sealed class FeedbackSubmissionDto
{
    public int AccountId { get; set; }
    public string LessonId { get; set; } = "";
    public string SubmissionId { get; set; } = "";
    public int? Kind { get; set; }
    public int? ActualMinutes { get; set; }
    public long? ExpectedRevision { get; set; }
    public bool? Completed { get; set; }
    public int? CorrectCount { get; set; }
    public int? TotalCount { get; set; }
    public decimal? RawScore { get; set; }
    public string? SelfFeedback { get; set; }
    public string? SelfNote { get; set; }
    public string? Blocker { get; set; }
    public int? VideoResumeSeconds { get; set; }
}

/// <summary>Result of one submit call: either a parsed protocol result (2xx or a 4xx/503 protocol body) or a transport/HTTP failure.</summary>
public sealed record FeedbackSubmitResponse(
    int StatusCode,
    FeedbackSaveResultDto? Result,
    string? TransportError)
{
    public bool TransportFailed => TransportError is not null || Result is null;
}

/// <summary>Editable form state that survives lesson switches and page refreshes per account + lesson.</summary>
public sealed class FeedbackDraft
{
    /// <summary>-1 = duration registration untouched (null on the wire); otherwise FeedbackKinds.</summary>
    public int KindCode { get; set; } = -1;
    public string Minutes { get; set; } = "";
    public bool Completed { get; set; }
    public string Correct { get; set; } = "";
    public string Total { get; set; } = "";
    public string Score { get; set; } = "";
    public string SelfFeedback { get; set; } = "";
    public string SelfNote { get; set; } = "";
    public string Blocker { get; set; } = "";
    public string Resume { get; set; } = "";
    /// <summary>A submission whose outcome is unknown (network failure / Retryable). Retried with the SAME submissionId &amp; payload.</summary>
    public FeedbackSubmissionDto? Pending { get; set; }
    public DateTimeOffset SavedAt { get; set; }
}

/// <summary>
/// Pure form model: maps between the unified lesson view, the editable fields and the D5
/// submission. Validation mirrors the server rules so routine mistakes never leave the browser.
/// </summary>
public sealed class FeedbackFormModel
{
    public int? Kind { get; set; }
    public string Minutes { get; set; } = "";
    public bool Completed { get; set; }
    public string Correct { get; set; } = "";
    public string Total { get; set; } = "";
    public string Score { get; set; } = "";
    public string SelfFeedback { get; set; } = "";
    public string SelfNote { get; set; } = "";
    public string Blocker { get; set; } = "";
    public string Resume { get; set; } = "";

    public static FeedbackFormModel FromView(FeedbackLessonViewDto view, int? suggestedMinutes = null)
    {
        var record = view.Record;
        var model = new FeedbackFormModel
        {
            Kind = record?.RegistrationKind,
            Minutes = record?.ActualMinutes is { } existing && existing > 0
                ? existing.ToString(CultureInfo.InvariantCulture)
                : suggestedMinutes is > 0 and <= 1440
                    ? suggestedMinutes.Value.ToString(CultureInfo.InvariantCulture)
                    : "",
            Completed = record?.Completed ?? false,
            Correct = record?.CorrectCount?.ToString(CultureInfo.InvariantCulture) ?? "",
            Total = record?.TotalCount?.ToString(CultureInfo.InvariantCulture) ?? "",
            Score = record?.RawScore?.ToString("0.##", CultureInfo.InvariantCulture) ?? "",
            SelfFeedback = record?.SelfFeedback ?? "",
            SelfNote = record?.SelfNote ?? "",
            Blocker = record?.Blocker ?? "",
            Resume = record?.VideoResumeSeconds is { } seconds ? FormatDuration(seconds) : "",
        };
        return model;
    }

    public static FeedbackFormModel FromDraft(FeedbackDraft draft) => new()
    {
        Kind = draft.KindCode < 0 ? null : draft.KindCode,
        Minutes = draft.Minutes,
        Completed = draft.Completed,
        Correct = draft.Correct,
        Total = draft.Total,
        Score = draft.Score,
        SelfFeedback = draft.SelfFeedback,
        SelfNote = draft.SelfNote,
        Blocker = draft.Blocker,
        Resume = draft.Resume,
    };

    public FeedbackDraft ToDraft(FeedbackSubmissionDto? pending, DateTimeOffset now) => new()
    {
        KindCode = Kind ?? -1,
        Minutes = Minutes,
        Completed = Completed,
        Correct = Correct,
        Total = Total,
        Score = Score,
        SelfFeedback = SelfFeedback,
        SelfNote = SelfNote,
        Blocker = Blocker,
        Resume = Resume,
        Pending = pending,
        SavedAt = now,
    };

    /// <summary>True when a brand-new, untouched form has nothing meaningful to save.</summary>
    public bool IsEmpty(FeedbackLessonViewDto view)
    {
        var record = view.Record;
        if (Kind is not null) return false;
        if (!string.IsNullOrWhiteSpace(SelfNote) || !string.IsNullOrWhiteSpace(Blocker)) return false;
        if (!string.IsNullOrWhiteSpace(SelfFeedback)) return false;
        if (!string.IsNullOrWhiteSpace(Correct) || !string.IsNullOrWhiteSpace(Total)
            || !string.IsNullOrWhiteSpace(Score) || !string.IsNullOrWhiteSpace(Resume)) return false;
        return Completed == (record?.Completed ?? false);
    }

    public static bool IsBlank(FeedbackFormModel m) =>
        m.Kind is null && string.IsNullOrWhiteSpace(m.Minutes) && !m.Completed
        && string.IsNullOrWhiteSpace(m.Correct) && string.IsNullOrWhiteSpace(m.Total)
        && string.IsNullOrWhiteSpace(m.Score) && string.IsNullOrWhiteSpace(m.SelfFeedback)
        && string.IsNullOrWhiteSpace(m.SelfNote) && string.IsNullOrWhiteSpace(m.Blocker)
        && string.IsNullOrWhiteSpace(m.Resume);

    /// <summary>Builds the D5 submission. All editable fields are sent so clearing a note/self
    /// rating or switching "completed" off is persisted; numeric fields that are left empty are
    /// sent as null (= do not touch), exactly like the server contract defines.</summary>
    public bool TryBuildSubmission(
        string lessonId, int accountId, long expectedRevision, string submissionId,
        out FeedbackSubmissionDto? submission, out List<string> errors)
    {
        errors = [];
        submission = null;

        int? minutes = null;
        if (Kind == FeedbackKinds.Partial)
        {
            if (!int.TryParse(Minutes.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                || parsed is < 1 or > 1440)
                errors.Add("部分学习需要填写 1 到 1440 之间的实际分钟。");
            else minutes = parsed;
        }

        if (!TryOptionalInt(Correct, out var correct)) errors.Add("正确数需要是不小于 0 的整数，或留空表示不修改。");
        if (!TryOptionalInt(Total, out var total)) errors.Add("总数需要是不小于 0 的整数，或留空表示不修改。");
        if (correct is { } c && total is { } t && c > t) errors.Add("正确数不能超过总数。");
        if (correct is > 100000 || total is > 100000) errors.Add("正确数 / 总数过大。");

        decimal? score = null;
        if (!string.IsNullOrWhiteSpace(Score))
        {
            if (!decimal.TryParse(Score.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedScore)
                || parsedScore is < 0 or > 750)
                errors.Add("原始分需要在 0 到 750 之间，或留空表示不修改。");
            else score = parsedScore;
        }

        var note = SelfNote.Trim();
        var blocker = Blocker.Trim();
        if (note.Length > 500) errors.Add("备注最多 500 个字符。");
        if (blocker.Length > 500) errors.Add("卡点最多 500 个字符。");

        var selfFeedback = SelfFeedback.Trim();
        if (selfFeedback is not ("" or "mastered" or "shaky" or "not_understood"))
            errors.Add("自评只能是 掌握 / 有点不稳 / 没听懂。");

        if (!TryResumeSeconds(Resume, out var resumeSeconds)) errors.Add("续播位置请填写 mm:ss、h:mm:ss 或 0–86400 的秒数，或留空表示不修改。");

        if (errors.Count > 0) return false;

        submission = new FeedbackSubmissionDto
        {
            AccountId = accountId,
            LessonId = lessonId,
            SubmissionId = submissionId,
            Kind = Kind,
            ActualMinutes = Kind switch
            {
                FeedbackKinds.NotStudied => 0,
                FeedbackKinds.WholeSession => null,
                FeedbackKinds.Partial => minutes,
                _ => null,
            },
            ExpectedRevision = expectedRevision,
            Completed = Completed,
            CorrectCount = correct,
            TotalCount = total,
            RawScore = score,
            SelfFeedback = selfFeedback,
            SelfNote = note,
            Blocker = blocker,
            VideoResumeSeconds = resumeSeconds,
        };
        return true;
    }

    public static string FormatDuration(int seconds)
    {
        if (seconds < 0) seconds = 0;
        return seconds >= 3600
            ? $"{seconds / 3600}:{seconds % 3600 / 60:00}:{seconds % 60:00}"
            : $"{seconds / 60}:{seconds % 60:00}";
    }

    public static bool TryResumeSeconds(string? text, out int? seconds)
    {
        seconds = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        var trimmed = text.Trim();
        if (trimmed.Contains(':'))
        {
            var parts = trimmed.Split(':');
            if (parts.Length is < 2 or > 3) return false;
            var total = 0;
            foreach (var part in parts)
            {
                if (part.Length == 0 || !int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                    return false;
                total = total * 60 + parsed;
            }
            if (total < 0 || total > 86400) return false;
            seconds = total;
            return true;
        }
        if (!int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var plain) || plain is < 0 or > 86400)
            return false;
        seconds = plain;
        return true;
    }

    private static bool TryOptionalInt(string? text, out int? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) return false;
        value = parsed;
        return true;
    }
}
