// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.JSInterop;
using StudyLife.Client.Models;
using StudyLife.Client.Services;
using StudyLife.Shared;

namespace StudyLife.Client.Tests;

/// <summary>In-memory localStorage for the client tests (bUnit's loose JSInterop does not persist).</summary>
internal sealed class MemoryJsRuntime : IJSRuntime
{
    public readonly Dictionary<string, string> Store = new(StringComparer.Ordinal);

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
        InvokeAsync<TValue>(identifier, CancellationToken.None, args);

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
    {
        object? result = null;
        switch (identifier)
        {
            case "localStorage.getItem" when args is [string key, ..]:
                result = Store.TryGetValue(key, out var stored) ? stored : null;
                break;
            case "localStorage.setItem" when args is [string key, string value, ..]:
                Store[key] = value;
                break;
            case "localStorage.removeItem" when args is [string key, ..]:
                Store.Remove(key);
                break;
        }
        return ValueTask.FromResult(result is null ? default! : (TValue)result);
    }
}

internal sealed class FixedFeedbackClock(DateTimeOffset utcNow) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => utcNow;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

internal sealed class FakeLesson
{
    public string LessonId { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string? Topic { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public bool Withdrawn { get; set; }
    public bool TimerRunning { get; set; }
    public DateTimeOffset? RunStartedAt { get; set; }
    public int AccumulatedSeconds { get; set; }
    public FeedbackRecordDto? Record { get; set; }
    public bool HadLegacy { get; set; }

    public string RecordSource => Record is null
        ? "none"
        : Record.Revision == 0 ? "legacy" : HadLegacy ? "merged" : "new";
}

/// <summary>
/// A small in-memory mimic of the D5/D7 feedback surface for bUnit tests: the same routes the
/// client calls, the same outcomes (Saved/Corrected/Duplicate/Conflict/Withdrawn/Retryable), a
/// network failure switch and a way for a test to mutate a record "from another device".
/// It implements the protocol independently from the server code so client behaviour is tested
/// against the documented wire contract, not against itself.
/// </summary>
internal sealed class FakeFeedbackServer : HttpMessageHandler
{
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private static readonly JsonSerializerOptions Json = StudyLifeJson.Options;

    private readonly object _gate = new();
    private readonly Dictionary<string, (string LessonId, string Fingerprint)> _receipts = new(StringComparer.Ordinal);
    private readonly Dictionary<int, Dictionary<string, FakeLesson>> _accounts = new();

    public int AccountId { get; set; } = 1;
    public List<FeedbackSubmissionDto> Received { get; } = [];
    public List<UnplacedLegacyFeedbackDto> Unplaced { get; } = [];
    public bool FailNextPostWithNetwork { get; set; }
    public int RetryablePostsRemaining { get; set; }
    public StudyPlanOverviewDto? Plan { get; set; }

    public void AddLesson(int account, FakeLesson lesson)
    {
        if (!_accounts.TryGetValue(account, out var map))
        {
            map = new Dictionary<string, FakeLesson>(StringComparer.Ordinal);
            _accounts[account] = map;
        }
        map[lesson.LessonId] = lesson;
    }

    public FakeLesson Lesson(int account, string lessonId) => _accounts[account][lessonId];

    public void AddUnplaced(string subjectId, int minutes, DateTimeOffset recordedAt) =>
        Unplaced.Add(new UnplacedLegacyFeedbackDto
        {
            TaskKey = "u3-orphan-" + Unplaced.Count,
            SubjectId = subjectId,
            ConfirmedMinutes = minutes,
            RecordedAtApprox = recordedAt,
        });

    private Dictionary<string, FakeLesson> Current =>
        _accounts.TryGetValue(AccountId, out var map) ? map : new Dictionary<string, FakeLesson>();

    private static DateOnly DateOf(DateTimeOffset instant) =>
        DateOnly.FromDateTime(instant.ToOffset(Beijing).DateTime);

    private static DateTimeOffset EffectiveStart(FakeLesson lesson) =>
        lesson.Record is not null ? lesson.Record.LessonStartsAt : lesson.StartsAt;

    private static DateTimeOffset EffectiveEnd(FakeLesson lesson) =>
        lesson.Record is not null ? lesson.Record.LessonEndsAt : lesson.EndsAt;

    private static int StateOf(FakeLesson lesson)
    {
        var record = lesson.Record;
        var timer = lesson.TimerRunning || lesson.AccumulatedSeconds > 0;
        if (record is null) return timer ? FeedbackStates.Timed : FeedbackStates.Unregistered;
        if (record.RegistrationKind is int kind)
        {
            return kind switch
            {
                FeedbackKinds.NotStudied => FeedbackStates.NotStudied,
                FeedbackKinds.WholeSession => FeedbackStates.WholeSession,
                FeedbackKinds.Partial => FeedbackStates.Partial,
                _ => FeedbackStates.LegacyRecorded,
            };
        }
        if (record.ActualMinutes is not null) return FeedbackStates.LegacyRecorded;
        return timer ? FeedbackStates.Timed : FeedbackStates.Unregistered;
    }

    private static FeedbackLessonViewDto View(FakeLesson lesson, DateTimeOffset now)
    {
        var timerSeconds = lesson.AccumulatedSeconds;
        if (lesson.TimerRunning && lesson.RunStartedAt is { } anchor)
        {
            timerSeconds = (int)Math.Min(86_400, Math.Max(0, lesson.AccumulatedSeconds + Math.Max(0, (now - anchor).TotalSeconds)));
        }
        return new FeedbackLessonViewDto
        {
            Lesson = new FeedbackLessonDto
            {
                AccountId = 0, LessonId = lesson.LessonId, PlanVersion = "test",
                StartsAt = lesson.StartsAt, EndsAt = lesson.EndsAt, SubjectId = lesson.SubjectId,
                Topic = lesson.Topic ?? "", IsWithdrawn = lesson.Withdrawn,
            },
            State = StateOf(lesson),
            ConfirmedMinutes = lesson.Record?.ActualMinutes,
            CountsAsConfirmedRecord = lesson.Record?.ActualMinutes is not null,
            HasRecord = lesson.Record is not null,
            TimerRunning = lesson.TimerRunning,
            RunStartedAt = lesson.RunStartedAt,
            AccumulatedSeconds = lesson.AccumulatedSeconds,
            TimerSeconds = Math.Clamp(timerSeconds, 0, 86_400),
            Record = lesson.Record,
            RecordSource = lesson.RecordSource,
        };
    }

    private static DateTimeOffset Now() => DateTimeOffset.UtcNow;

    private UnifiedFeedbackStatsDto BuildStats(DateOnly from, DateOnly to)
    {
        var confirmed = Current.Values
            .Where(l => l.Record?.ActualMinutes is not null)
            .Select(l => (Lesson: l, Date: DateOf(EffectiveStart(l))))
            .Where(x => x.Date >= from && x.Date <= to)
            .ToList();
        var days = new List<FeedbackDayStatsDto>();
        for (var date = from; date <= to; date = date.AddDays(1))
        {
            var rows = confirmed.Where(x => x.Date == date).ToList();
            days.Add(new FeedbackDayStatsDto
            {
                Date = date,
                ConfirmedMinutes = rows.Sum(x => x.Lesson.Record!.ActualMinutes ?? 0),
                RecordCount = rows.Count,
                StudiedRecordCount = rows.Count(x => (x.Lesson.Record!.ActualMinutes ?? 0) > 0),
                Subjects = rows
                    .GroupBy(x => x.Lesson.Record!.SubjectId, StringComparer.Ordinal)
                    .Select(g => new FeedbackSubjectStatsDto
                    {
                        SubjectId = g.Key,
                        ConfirmedMinutes = g.Sum(x => x.Lesson.Record!.ActualMinutes ?? 0),
                        RecordCount = g.Count(),
                    })
                    .ToList(),
            });
        }
        return new UnifiedFeedbackStatsDto
        {
            From = from,
            To = to,
            ConfirmedMinutes = confirmed.Sum(x => x.Lesson.Record!.ActualMinutes ?? 0),
            RecordCount = confirmed.Count,
            StudiedRecordCount = confirmed.Count(x => (x.Lesson.Record!.ActualMinutes ?? 0) > 0),
            Days = days,
            Weeks = [],
            Sources = new UnifiedFeedbackSourcesDto
            {
                NewConfirmedRecordCount = confirmed.Count(x => x.Lesson.Record!.Revision > 0 && x.Lesson.Record!.RegistrationKind is not null),
                LegacyConfirmedRecordCount = confirmed.Count(x => x.Lesson.Record!.Revision == 0),
                UnplacedLegacyRecordCount = Unplaced.Count,
                UnplacedLegacyConfirmedMinutes = Unplaced.Sum(u => u.ConfirmedMinutes),
            },
            UnplacedLegacy = Unplaced.ToList(),
        };
    }

    private UnifiedFeedbackHistoryDto BuildHistory(DateOnly from, DateOnly to)
    {
        var now = Now();
        var items = Current.Values
            .Select(l => (Lesson: l, Date: DateOf(EffectiveStart(l))))
            .Where(x => x.Date >= from && x.Date <= to)
            .OrderBy(x => x.Date).ThenBy(x => EffectiveStart(x.Lesson)).ThenBy(x => x.Lesson.LessonId, StringComparer.Ordinal)
            .Select(x => new UnifiedFeedbackHistoryItemDto
            {
                LessonId = x.Lesson.LessonId,
                StudyDate = x.Date,
                StartsAt = EffectiveStart(x.Lesson),
                EndsAt = EffectiveEnd(x.Lesson),
                View = View(x.Lesson, now),
            })
            .ToList();
        var stats = BuildStats(from, to);
        return new UnifiedFeedbackHistoryDto
        {
            From = from, To = to, Items = items, Sources = stats.Sources, UnplacedLegacy = Unplaced.ToList(),
        };
    }

    private UnifiedFeedbackMonthsDto BuildMonths()
    {
        var months = Current.Values
            .Where(l => l.Record?.ActualMinutes is not null)
            .GroupBy(l =>
            {
                var date = DateOf(EffectiveStart(l));
                return new DateOnly(date.Year, date.Month, 1);
            })
            .Select(g => new FeedbackMonthSummaryDto
            {
                Month = g.Key,
                ConfirmedMinutes = g.Sum(l => l.Record!.ActualMinutes ?? 0),
                RecordCount = g.Count(),
                StudiedRecordCount = g.Count(l => (l.Record!.ActualMinutes ?? 0) > 0),
            })
            .OrderByDescending(m => m.Month)
            .ToList();
        return new UnifiedFeedbackMonthsDto
        {
            Months = months,
            UnplacedLegacyRecordCount = Unplaced.Count,
            UnplacedLegacyConfirmedMinutes = Unplaced.Sum(u => u.ConfirmedMinutes),
        };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/api/auth/account-info", StringComparison.Ordinal))
            return JsonResponse(200, new AccountInfoDto { UserId = AccountId });
        if (path.EndsWith("/api/studyplan", StringComparison.Ordinal))
            return Plan is null ? new HttpResponseMessage(HttpStatusCode.NoContent) : JsonResponse(200, Plan);

        const string lessonsPrefix = "/api/core-only/feedback/lessons/";
        if (path.StartsWith(lessonsPrefix, StringComparison.Ordinal))
        {
            if (request.Method == HttpMethod.Get)
            {
                var id = Uri.UnescapeDataString(path[lessonsPrefix.Length..]);
                return Current.TryGetValue(id, out var lesson)
                    ? JsonResponse(200, View(lesson, Now()))
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/submissions", StringComparison.Ordinal))
            {
                var id = Uri.UnescapeDataString(path[lessonsPrefix.Length..^"/submissions".Length]);
                return await HandleSubmitAsync(request, id);
            }
        }
        if (path.EndsWith("/api/core-only/feedback/stats", StringComparison.Ordinal))
        {
            var (from, to) = Range(request.RequestUri);
            return JsonResponse(200, BuildStats(from, to));
        }
        if (path.EndsWith("/api/core-only/feedback/history/months", StringComparison.Ordinal))
            return JsonResponse(200, BuildMonths());
        if (path.EndsWith("/api/core-only/feedback/history", StringComparison.Ordinal))
        {
            var (from, to) = Range(request.RequestUri);
            return JsonResponse(200, BuildHistory(from, to));
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private async Task<HttpResponseMessage> HandleSubmitAsync(HttpRequestMessage request, string lessonId)
    {
        var submission = await request.Content!.ReadFromJsonAsync<FeedbackSubmissionDto>(StudyLifeJson.Options);
        if (submission is null) return new HttpResponseMessage(HttpStatusCode.BadRequest);
        if (FailNextPostWithNetwork)
        {
            FailNextPostWithNetwork = false;
            Received.Add(submission);
            throw new HttpRequestException("simulated network failure");
        }
        lock (_gate)
        {
            Received.Add(submission);
            var now = Now();
            if (RetryablePostsRemaining > 0)
            {
                RetryablePostsRemaining--;
                return JsonResponse(503, new FeedbackSaveResultDto
                {
                    Outcome = FeedbackOutcomes.Retryable,
                    Errors = [new FeedbackErrorDto { Code = "save_result_unknown", Message = "保存结果尚未确认。" }],
                });
            }
            if (!Current.TryGetValue(lessonId, out var lesson))
            {
                return JsonResponse(404, new FeedbackSaveResultDto
                {
                    Outcome = FeedbackOutcomes.LessonNotFound,
                    Errors = [new FeedbackErrorDto { Code = "lesson_not_found", Message = "找不到该账号下的原课次，未写入任何记录。" }],
                });
            }
            if (lesson.Withdrawn)
            {
                return JsonResponse(409, new FeedbackSaveResultDto
                {
                    Outcome = FeedbackOutcomes.LessonWithdrawn,
                    Current = View(lesson, now),
                    Errors = [new FeedbackErrorDto { Code = "lesson_withdrawn", Message = "该课次已撤课；已有记录保持不变，但不再接受新的登记。" }],
                });
            }
            var fingerprint = JsonSerializer.Serialize(submission, Json);
            if (_receipts.TryGetValue(submission.SubmissionId, out var receipt))
            {
                if (receipt.LessonId == lessonId && receipt.Fingerprint == fingerprint)
                {
                    return JsonResponse(200, new FeedbackSaveResultDto
                    {
                        Outcome = FeedbackOutcomes.Duplicate, Current = View(lesson, now),
                    });
                }
                return JsonResponse(400, new FeedbackSaveResultDto
                {
                    Outcome = FeedbackOutcomes.Invalid, Current = View(lesson, now),
                    Errors = [new FeedbackErrorDto { Code = "submission_reused", Message = "同一个提交编号已被用于不同的内容；请生成新的提交编号。" }],
                });
            }
            var existing = lesson.Record;
            if (existing is not null)
            {
                if (submission.ExpectedRevision is null)
                {
                    return JsonResponse(409, new FeedbackSaveResultDto
                    {
                        Outcome = FeedbackOutcomes.Conflict, Current = View(lesson, now),
                        Errors = [new FeedbackErrorDto { Code = "already_registered", Message = "该课次已有记录；请先读取当前记录，再带上 expectedRevision 明确更正。" }],
                    });
                }
                if (submission.ExpectedRevision != existing.Revision)
                {
                    return JsonResponse(409, new FeedbackSaveResultDto
                    {
                        Outcome = FeedbackOutcomes.Conflict, Current = View(lesson, now),
                        Errors = [new FeedbackErrorDto { Code = "revision_conflict", Message = "记录已被其他保存修改；已返回最新状态，请在其基础上重试。" }],
                    });
                }
            }
            else if (submission.ExpectedRevision is > 0)
            {
                return JsonResponse(409, new FeedbackSaveResultDto
                {
                    Outcome = FeedbackOutcomes.Conflict, Current = View(lesson, now),
                    Errors = [new FeedbackErrorDto { Code = "revision_conflict", Message = "记录尚不存在，但提交带有非零的 expectedRevision。" }],
                });
            }

            var intended = existing is null
                ? new FeedbackRecordDto
                {
                    AccountId = AccountId, LessonId = lessonId, PlanVersion = "d7-test",
                    LessonStartsAt = lesson.StartsAt, LessonEndsAt = lesson.EndsAt,
                    SubjectId = lesson.SubjectId, Topic = lesson.Topic ?? "", SelfFeedback = "",
                }
                : Clone(existing);
            if (submission.Kind is int kind)
            {
                intended.RegistrationKind = kind;
                intended.ActualMinutes = kind switch
                {
                    FeedbackKinds.NotStudied => 0,
                    FeedbackKinds.WholeSession => (int)Math.Floor((intended.LessonEndsAt - intended.LessonStartsAt).TotalMinutes),
                    FeedbackKinds.Partial => submission.ActualMinutes ?? 0,
                    _ => intended.ActualMinutes,
                };
                intended.ConfirmedAt = existing?.ConfirmedAt ?? now;
            }
            if (submission.Completed is bool completed)
            {
                intended.Completed = completed;
                intended.CompletedAt = completed ? existing?.CompletedAt ?? now : null;
            }
            if (submission.CorrectCount is int correct) intended.CorrectCount = correct;
            if (submission.TotalCount is int total) intended.TotalCount = total;
            if (submission.RawScore is decimal raw) intended.RawScore = raw;
            if (submission.SelfFeedback is not null) intended.SelfFeedback = submission.SelfFeedback.Trim();
            if (submission.SelfNote is not null)
                intended.SelfNote = submission.SelfNote.Trim().Length == 0 ? null : submission.SelfNote.Trim();
            if (submission.Blocker is not null)
                intended.Blocker = submission.Blocker.Trim().Length == 0 ? null : submission.Blocker.Trim();
            if (submission.VideoResumeSeconds is int resume) intended.VideoResumeSeconds = resume;

            if (existing is not null && SameContent(existing, intended))
            {
                return JsonResponse(200, new FeedbackSaveResultDto
                {
                    Outcome = FeedbackOutcomes.Duplicate, Current = View(lesson, now),
                });
            }

            intended.Revision = (existing?.Revision ?? 0) + 1;
            intended.UpdatedAt = now;
            intended.LastSubmissionId = submission.SubmissionId;
            intended.LastSubmissionFingerprint = fingerprint;
            lesson.Record = intended;
            _receipts[submission.SubmissionId] = (lessonId, fingerprint);
            return JsonResponse(200, new FeedbackSaveResultDto
            {
                Outcome = existing is null ? FeedbackOutcomes.Saved : FeedbackOutcomes.Corrected,
                Current = View(lesson, now),
            });
        }
    }

    private static bool SameContent(FeedbackRecordDto a, FeedbackRecordDto b) =>
        a.RegistrationKind == b.RegistrationKind && a.ActualMinutes == b.ActualMinutes
        && a.Completed == b.Completed && a.CorrectCount == b.CorrectCount && a.TotalCount == b.TotalCount
        && a.RawScore == b.RawScore && string.Equals(a.SelfFeedback, b.SelfFeedback, StringComparison.Ordinal)
        && string.Equals(a.SelfNote, b.SelfNote, StringComparison.Ordinal)
        && string.Equals(a.Blocker, b.Blocker, StringComparison.Ordinal)
        && a.VideoResumeSeconds == b.VideoResumeSeconds;

    private static FeedbackRecordDto Clone(FeedbackRecordDto r) => new()
    {
        AccountId = r.AccountId, LessonId = r.LessonId, PlanVersion = r.PlanVersion,
        LessonStartsAt = r.LessonStartsAt, LessonEndsAt = r.LessonEndsAt, SubjectId = r.SubjectId,
        Teacher = r.Teacher, Topic = r.Topic, RegistrationKind = r.RegistrationKind,
        ActualMinutes = r.ActualMinutes, Completed = r.Completed, CompletedAt = r.CompletedAt,
        CorrectCount = r.CorrectCount, TotalCount = r.TotalCount, RawScore = r.RawScore,
        SelfFeedback = r.SelfFeedback, SelfNote = r.SelfNote, Blocker = r.Blocker,
        VideoResumeSeconds = r.VideoResumeSeconds, Revision = r.Revision, ConfirmedAt = r.ConfirmedAt,
        UpdatedAt = r.UpdatedAt, LastSubmissionId = r.LastSubmissionId,
        LastSubmissionFingerprint = r.LastSubmissionFingerprint,
    };

    private static (DateOnly From, DateOnly To) Range(Uri uri)
    {
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p.Length > 1 ? p[1] : ""));
        return (DateOnly.ParseExact(query["from"], "yyyy-MM-dd"), DateOnly.ParseExact(query["to"], "yyyy-MM-dd"));
    }

    private static HttpResponseMessage JsonResponse(int status, object body) =>
        new((HttpStatusCode)status)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), Json), Encoding.UTF8, "application/json"),
        };
}
