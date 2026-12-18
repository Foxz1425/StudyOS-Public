// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Microsoft.AspNetCore.Components;
using StudyLife.Client.Models;
using StudyLife.Client.Services;
using StudyLife.Shared;

namespace StudyLife.Client.Pages;

/// <summary>
/// The records page (记录): this week's confirmed minutes by default, per-day details and
/// subject minutes, every lesson of the selected day (unregistered / timed / explicitly not
/// studied / partial / whole / legacy), an all-history month index across weeks and months, the
/// legacy history that cannot be placed on a day, and the real goal/exam/mastery facts.
/// Every number comes from the D7 unified read; unknown minutes never become 0, elapsed class
/// time is never added, and no mastery percentage is invented.
/// </summary>
public partial class Records : ComponentBase, IDisposable
{
    [Inject] private FeedbackClient Client { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;

    [SupplyParameterFromQuery(Name = "date")] public string? DateQuery { get; set; }
    /// <summary>Deep link from the timetable/classroom: original lesson id s:&lt;Sessions.Id&gt; (U6 integration contract).</summary>
    [SupplyParameterFromQuery(Name = "lesson")] public string? LessonQuery { get; set; }
    /// <summary>Deep link flag: record=1 opens the feedback sheet for the lesson (also when lesson is given without it).</summary>
    [SupplyParameterFromQuery(Name = "record")] public string? RecordQuery { get; set; }

    private bool _loaded;
    private string? _loadError;
    private DateOnly _today;
    private DateOnly _selectedDate;
    private DateOnly _weekStart;
    private DateOnly _month;

    private UnifiedFeedbackStatsDto? _weekStats;
    private UnifiedFeedbackHistoryDto? _dayHistory;
    private UnifiedFeedbackHistoryDto? _monthHistory;
    private UnifiedFeedbackMonthsDto? _months;
    private StudyPlanOverviewDto? _plan;

    private List<MonthCell> _monthCells = [];
    private List<DaySubjectTotal> _weekSubjects = [];
    private readonly Dictionary<DateOnly, FeedbackDayStatsDto> _weekDays = [];

    private bool _dayLoading;
    private bool _monthLoading;
    private bool _weekLoading;
    private int _dayRequest;
    private int _monthRequest;
    private int _weekRequest;
    private bool _disposed;
    private bool _deepLinkHandled;

    private string? _sheetLessonId;
    private string? _sheetSubjectId;
    private string? _sheetTopic;
    private DateTimeOffset? _sheetStarts;
    private DateTimeOffset? _sheetEnds;

    private sealed record MonthCell(DateOnly Date, int ConfirmedMinutes, int RecordCount, bool HasLesson, bool HasConfirmed);
    private sealed record DaySubjectTotal(string SubjectId, int Minutes, int Count);

    protected override async Task OnInitializedAsync()
    {
        _today = DateOnly.FromDateTime(FeedbackLabels.Beijing(Clock.GetUtcNow()).DateTime);
        _selectedDate = _today;
        if (!string.IsNullOrWhiteSpace(DateQuery)
            && DateOnly.TryParseExact(DateQuery.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var requested))
        {
            _selectedDate = requested;
        }
        _weekStart = MondayOf(_selectedDate);
        _month = new DateOnly(_selectedDate.Year, _selectedDate.Month, 1);
        await LoadAllAsync();
    }

    private async Task LoadAllAsync()
    {
        _loaded = false;
        _loadError = null;
        StateHasChanged();
        try
        {
            await Client.EnsureAccountAsync();
        }
        catch
        {
            // Account scope is best effort; reads below still use the session.
        }
        try
        {
            _plan = await Client.GetPlanAsync();
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            _plan = null;
        }
        await Task.WhenAll(LoadWeekAsync(), LoadDayAsync(), LoadMonthAsync(), LoadMonthsAsync());
        if (_weekStats is null && _dayHistory is null && _monthHistory is null && _months is null)
            _loadError ??= "读取记录失败，请检查网络后重试。";
        _loaded = true;
        if (!_deepLinkHandled && !string.IsNullOrWhiteSpace(LessonQuery))
        {
            _deepLinkHandled = true;
            await TryOpenDeepLinkAsync();
        }
    }

    /// <summary>
    /// U6 deep link (e.g. /records?date=2026-12-05&amp;lesson=s:10&amp;record=1): select the
    /// original lesson's day if needed and open the feedback sheet bound to that exact s:&lt;id&gt;.
    /// The sheet itself loads the authoritative unified view, so even a lesson outside the
    /// loaded day range (or a withdrawn one) still opens against its original id.
    /// </summary>
    private async Task TryOpenDeepLinkAsync()
    {
        var lessonId = LessonQuery!.Trim();
        if (!lessonId.StartsWith("s:", StringComparison.Ordinal)) return;
        if (string.Equals(RecordQuery, "0", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var item = _dayHistory?.Items.FirstOrDefault(i => string.Equals(i.LessonId, lessonId, StringComparison.Ordinal));
            if (item is not null)
            {
                OpenSheet(item);
                return;
            }
            var view = await Client.GetLessonAsync(lessonId);
            if (view is null) return;
            var starts = view.Record?.LessonStartsAt ?? view.Lesson.StartsAt;
            var ends = view.Record?.LessonEndsAt ?? view.Lesson.EndsAt;
            var date = DateOnly.FromDateTime(FeedbackLabels.Beijing(starts).DateTime);
            if (date != _selectedDate)
            {
                await SelectDateAsync(date);
                item = _dayHistory?.Items.FirstOrDefault(i => string.Equals(i.LessonId, lessonId, StringComparison.Ordinal));
                if (item is not null)
                {
                    OpenSheet(item);
                    return;
                }
            }
            _sheetLessonId = lessonId;
            _sheetSubjectId = view.Lesson.SubjectId;
            _sheetTopic = view.Lesson.Topic;
            _sheetStarts = starts;
            _sheetEnds = ends;
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            // A broken deep link must never take the records page down.
        }
    }

    private static bool IsRecoverable(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or NotSupportedException;

    private async Task LoadWeekAsync()
    {
        var version = ++_weekRequest;
        var start = _weekStart;
        _weekLoading = true;
        try
        {
            var stats = await Client.GetStatsAsync(start, start.AddDays(6));
            if (version != _weekRequest) return;
            _weekStats = stats;
            BuildWeek();
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            if (version == _weekRequest) _loadError ??= "本周统计加载失败，请重试。";
        }
        finally
        {
            if (version == _weekRequest) _weekLoading = false;
        }
    }

    private void BuildWeek()
    {
        _weekDays.Clear();
        _weekSubjects = [];
        if (_weekStats is null) return;
        foreach (var day in _weekStats.Days) _weekDays[day.Date] = day;
        _weekSubjects = _weekStats.Days
            .SelectMany(d => d.Subjects)
            .GroupBy(s => string.IsNullOrWhiteSpace(s.SubjectId) ? "unknown" : s.SubjectId, StringComparer.Ordinal)
            .Select(g => new DaySubjectTotal(g.Key, g.Sum(s => s.ConfirmedMinutes), g.Sum(s => s.RecordCount)))
            .OrderBy(s => SubjectOrder(s.SubjectId))
            .ThenBy(s => s.SubjectId, StringComparer.Ordinal)
            .ToList();
    }

    private async Task LoadDayAsync()
    {
        var version = ++_dayRequest;
        var date = _selectedDate;
        _dayLoading = true;
        try
        {
            var history = await Client.GetHistoryAsync(date, date);
            if (version != _dayRequest) return;
            _dayHistory = history;
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            if (version == _dayRequest)
            {
                _dayHistory = null;
                _loadError ??= "当日明细加载失败，请重试。";
            }
        }
        finally
        {
            if (version == _dayRequest) _dayLoading = false;
        }
    }

    private async Task LoadMonthAsync()
    {
        var version = ++_monthRequest;
        var month = _month;
        _monthLoading = true;
        try
        {
            var history = await Client.GetHistoryAsync(month, month.AddMonths(1).AddDays(-1));
            if (version != _monthRequest) return;
            _monthHistory = history;
            BuildMonthCells();
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            if (version == _monthRequest)
            {
                _monthHistory = null;
                _monthCells = [];
                _loadError ??= "月历加载失败，请重试。";
            }
        }
        finally
        {
            if (version == _monthRequest) _monthLoading = false;
        }
    }

    private async Task LoadMonthsAsync()
    {
        try
        {
            var months = await Client.GetMonthsAsync();
            if (_disposed) return;
            _months = months;
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            _loadError ??= "历史月份索引加载失败，请重试。";
        }
    }

    private void BuildMonthCells()
    {
        _monthCells = [];
        var first = _month;
        var daysInMonth = DateTime.DaysInMonth(first.Year, first.Month);
        var leading = ((int)first.DayOfWeek + 6) % 7; // Monday first
        var byDate = (_monthHistory?.Items ?? [])
            .GroupBy(i => i.StudyDate)
            .ToDictionary(g => g.Key, g => g.ToList());
        for (var i = 0; i < leading; i++) _monthCells.Add(null!);
        for (var day = 1; day <= daysInMonth; day++)
        {
            var date = new DateOnly(first.Year, first.Month, day);
            byDate.TryGetValue(date, out var items);
            var confirmed = items?.Where(i => i.View.CountsAsConfirmedRecord).ToList() ?? [];
            _monthCells.Add(new MonthCell(
                date,
                confirmed.Sum(i => i.View.ConfirmedMinutes ?? 0),
                confirmed.Count,
                items is { Count: > 0 },
                confirmed.Count > 0));
        }
    }

    private static DateOnly MondayOf(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    private static int SubjectOrder(string? subjectId) => FeedbackLabels.SubjectName(subjectId) switch
    {
        "语文" => 0,
        "数学" => 1,
        "英语" => 2,
        "物理" => 3,
        "化学" => 4,
        "生物" => 5,
        _ => 9,
    };

    private async Task SelectDateAsync(DateOnly date)
    {
        if (date == _selectedDate) return;
        _selectedDate = date;
        var newWeek = MondayOf(date);
        var newMonth = new DateOnly(date.Year, date.Month, 1);
        var tasks = new List<Task> { LoadDayAsync() };
        if (newWeek != _weekStart)
        {
            _weekStart = newWeek;
            tasks.Add(LoadWeekAsync());
        }
        if (newMonth != _month)
        {
            _month = newMonth;
            tasks.Add(LoadMonthAsync());
        }
        await Task.WhenAll(tasks);
        StateHasChanged();
    }

    private async Task ShiftWeekAsync(int delta)
    {
        await SelectDateAsync(_selectedDate.AddDays(7 * delta));
    }

    private async Task GoTodayAsync()
    {
        if (_month != new DateOnly(_today.Year, _today.Month, 1))
        {
            _month = new DateOnly(_today.Year, _today.Month, 1);
            await LoadMonthAsync();
        }
        await SelectDateAsync(_today);
    }

    private async Task ShiftMonthAsync(int delta)
    {
        _month = _month.AddMonths(delta);
        await LoadMonthAsync();
        StateHasChanged();
    }

    private async Task JumpToMonthAsync(FeedbackMonthSummaryDto month)
    {
        _month = new DateOnly(month.Month.Year, month.Month.Month, 1);
        await LoadMonthAsync();
        var firstRecorded = _monthHistory?.Items
            .Where(i => i.View.CountsAsConfirmedRecord)
            .OrderBy(i => i.StartsAt)
            .FirstOrDefault() ?? _monthHistory?.Items.FirstOrDefault();
        if (firstRecorded is not null)
        {
            await SelectDateAsync(firstRecorded.StudyDate);
        }
        StateHasChanged();
    }

    private void OpenSheet(UnifiedFeedbackHistoryItemDto item)
    {
        _sheetLessonId = item.LessonId;
        _sheetSubjectId = item.View.Lesson.SubjectId;
        _sheetTopic = item.View.Lesson.Topic;
        _sheetStarts = item.StartsAt;
        _sheetEnds = item.EndsAt;
    }

    private void CloseSheet() => _sheetLessonId = null;

    private async Task OnSavedAsync(FeedbackLessonViewDto view)
    {
        await Task.WhenAll(LoadWeekAsync(), LoadDayAsync(), LoadMonthAsync(), LoadMonthsAsync());
        StateHasChanged();
    }

    // ── Presentation helpers ────────────────────────────────────────────────

    private string TodayLabel => $"{LocalDate.DayMonth(FeedbackLabels.Beijing(Clock.GetUtcNow()).DateTime)} {FeedbackLabels.Weekday(_today)}";
    private string SelectedDateLabel => FeedbackLabels.DateLong(_selectedDate);
    private bool IsCurrentWeek => _weekStart == MondayOf(_today);
    private string WeekEyebrow => (IsCurrentWeek ? "本周" : $"{FeedbackLabels.DateShort(_weekStart)} – {FeedbackLabels.DateShort(_weekStart.AddDays(6))}") + " · 实际登记";
    private string WeekRange => $"{FeedbackLabels.DateShort(_weekStart)} – {FeedbackLabels.DateShort(_weekStart.AddDays(6))}";
    private string WeekTotalLabel => FeedbackLabels.HeroTotal(_weekStats?.RecordCount ?? 0, _weekStats?.ConfirmedMinutes ?? 0);
    private IReadOnlyList<DateOnly> WeekDates => Enumerable.Range(0, 7).Select(i => _weekStart.AddDays(i)).ToList();

    private FeedbackDayStatsDto? DayStat(DateOnly date) => _weekDays.GetValueOrDefault(date);

    private string DayStripLabel(DateOnly date)
    {
        if (_weekStats is null) return "";
        var stat = DayStat(date);
        if (stat is null || stat.RecordCount == 0) return "—";
        return stat.ConfirmedMinutes.ToString(CultureInfo.InvariantCulture);
    }

    private string DayStripClass(DateOnly date)
    {
        var classes = "u3-day";
        if (date == _selectedDate) classes += " is-selected";
        if (date == _today) classes += " is-today";
        var stat = DayStat(date);
        if (stat is { RecordCount: > 0 }) classes += " has-record";
        return classes;
    }

    private IReadOnlyList<UnifiedFeedbackHistoryItemDto> DayItems => _dayHistory?.Items ?? [];
    private int DayConfirmedMinutes => DayItems.Where(i => i.View.ConfirmedMinutes is not null).Sum(i => i.View.ConfirmedMinutes!.Value);
    private int DayRecordCount => DayItems.Count(i => i.View.CountsAsConfirmedRecord);
    private string DayTotalText => _dayLoading ? "读取中…" : DayRecordCount == 0 ? "没有已登记的时长" : $"{FeedbackLabels.Minutes(DayConfirmedMinutes)} · {DayRecordCount} 条登记";

    private IReadOnlyList<UnplacedLegacyFeedbackDto> UnplacedLegacy =>
        _dayHistory?.UnplacedLegacy ?? _monthHistory?.UnplacedLegacy ?? [];

    private string MonthTitle => FeedbackLabels.MonthLabel(_month);
    private int MonthConfirmedMinutes => (_monthHistory?.Items ?? []).Where(i => i.View.ConfirmedMinutes is not null).Sum(i => i.View.ConfirmedMinutes!.Value);
    private int MonthRecordCount => (_monthHistory?.Items ?? []).Count(i => i.View.CountsAsConfirmedRecord);
    private string MonthSummary => _monthLoading
        ? "读取中…"
        : MonthRecordCount == 0 ? "这个月还没有已登记的时长" : $"本月已登记 {FeedbackLabels.Minutes(MonthConfirmedMinutes)} · {MonthRecordCount} 条";

    private IReadOnlyList<FeedbackMonthSummaryDto> Months => _months?.Months ?? [];

    private bool GoalAvailable => _plan is not null;
    private int? DaysToExam => _plan?.ExamFirstDay is { } exam
        ? Math.Max(0, DateOnly.FromDateTime(exam).DayNumber - _today.DayNumber)
        : null;
    private PlanPhaseDto? CurrentPhase => _plan?.Phases.FirstOrDefault(p => p.IsCurrent);
    private IReadOnlyList<ExamResultDto> RecentExams =>
        (_plan?.ExamResults ?? []).OrderByDescending(e => e.ExamDate).ToList();
    private (int Mastered, int Weak, int Unassessed) MasteryCounts
    {
        get
        {
            var mastered = 0; var weak = 0; var unassessed = 0;
            foreach (var m in _plan?.Mastery ?? [])
            {
                if (m.Level is "L3" or "L4") mastered++;
                else if (m.Level is "L0" or "L1" or "L2") weak++;
                else unassessed++;
            }
            return (mastered, weak, unassessed);
        }
    }

    private static string MinutesText(int minutes) => FeedbackLabels.Minutes(minutes);

    private static string ItemFactsShort(UnifiedFeedbackHistoryItemDto item)
    {
        var record = item.View.Record;
        if (record is null) return "";
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(record.SelfFeedback)) parts.Add("自评 " + FeedbackLabels.SelfFeedbackLabel(record.SelfFeedback));
        if (record.CorrectCount is not null || record.TotalCount is not null)
            parts.Add($"正确 {(record.CorrectCount?.ToString(CultureInfo.InvariantCulture) ?? "—")}/{record.TotalCount?.ToString(CultureInfo.InvariantCulture) ?? "—"}");
        if (record.RawScore is not null) parts.Add($"原始分 {record.RawScore.Value.ToString("0.##", CultureInfo.InvariantCulture)}");
        if (record.VideoResumeSeconds is { } resume && resume > 0) parts.Add("续播 " + FeedbackFormModel.FormatDuration(resume));
        return string.Join(" · ", parts);
    }

    private static bool HasDayLongFacts(UnifiedFeedbackHistoryItemDto item) =>
        item.View.Record is { } rec && (!string.IsNullOrWhiteSpace(rec.SelfNote) || !string.IsNullOrWhiteSpace(rec.Blocker));

    private static string TimeRange(UnifiedFeedbackHistoryItemDto item) =>
        item.EndsAt <= item.StartsAt
            ? FeedbackLabels.Time(item.StartsAt)
            : $"{FeedbackLabels.Time(item.StartsAt)}–{FeedbackLabels.Time(item.EndsAt)}";

    public void Dispose()
    {
        _disposed = true;
    }
}
