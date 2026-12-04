// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Http.Json;
using StudyLife.Client.Services;
using StudyLife.Client.Shared;
using StudyLife.Shared;

namespace StudyLife.Client.Components.Stats;

/// <summary>
/// V5.3 mobile progress page: only three questions - how much was actually studied, what is
/// mastered / still weak, and how far the current goal is. Every number comes from the real plan
/// and execution records; missing data says "not assessed" instead of inventing a percentage.
/// </summary>
public partial class MobileProgress : LocalizedComponentBase<I18nText.StatsText>
{
    [Microsoft.AspNetCore.Components.Inject]
    private HttpClient Http { get; set; } = default!;

    private StudyPlanOverviewDto? _plan;
    private bool _loaded;
    private readonly List<(DateTime Date, int Recorded, int Planned)> _days = [];
    private int _todayRecorded;
    private int _todayPlanned;
    private int _weekRecorded;
    private int _maxDayMinutes = 1;
    private int _masteredCount;
    private int _weakCount;
    private int _unassessedCount;
    private List<MasteryRecordDto> _mastery = [];
    private List<MasteryRecordDto> _weakTopics = [];
    private Dictionary<string, string> _levelLabels = new(StringComparer.Ordinal);
    private PlanPhaseDto? _currentPhase;
    private int? _daysToExam;

    protected override async Task OnTextLoadedAsync() => await LoadAsync();

    private async Task LoadAsync()
    {
        _loaded = false;
        try
        {
            _plan = await Http.GetFromJsonAsync<StudyPlanOverviewDto>("api/studyplan", StudyLifeJson.Options);
        }
        catch (HttpRequestException)
        {
            _plan = null;
        }

        if (_plan is not null)
        {
            _levelLabels = _plan.MasteryScale
                .Where(s => !string.IsNullOrWhiteSpace(s.Level))
                .GroupBy(s => s.Level, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Label, StringComparer.Ordinal);
            _currentPhase = _plan.Phases.FirstOrDefault(p => p.IsCurrent);
            _daysToExam = _plan.ExamFirstDay is { } exam
                ? Math.Max(0, (exam.Date - DateTime.Today).Days)
                : null;

            _mastery = _plan.Mastery;
            _masteredCount = _mastery.Count(m => m.Level is "L3" or "L4");
            _weakCount = _mastery.Count(m => m.Level is "L0" or "L1" or "L2");
            _unassessedCount = _mastery.Count(m => string.IsNullOrWhiteSpace(m.Level) || m.Level == "unassessed");
            _weakTopics = _mastery
                .Where(m => m.Level is "L0" or "L1" or "L2")
                .OrderBy(m => m.Level, StringComparer.Ordinal)
                .ThenByDescending(m => m.AssessedAt)
                .Take(6)
                .ToList();

            for (var offset = 6; offset >= 0; offset--)
            {
                var date = DateTime.Today.AddDays(-offset);
                StudyDayDto? day = null;
                try
                {
                    day = await Http.GetFromJsonAsync<StudyDayDto>(
                        $"api/studyplan/day?date={date:yyyy-MM-dd}", StudyLifeJson.Options);
                }
                catch (HttpRequestException)
                {
                    // one missing day must not take the whole progress page down
                }

                var recorded = day?.RecordedMinutes ?? 0;
                var planned = day?.PlannedMinutes ?? 0;
                _days.Add((date, recorded, planned));
                if (offset == 0)
                {
                    _todayRecorded = recorded;
                    _todayPlanned = planned;
                }
            }

            _weekRecorded = _days.Sum(d => d.Recorded);
            _maxDayMinutes = Math.Max(1, _days.Max(d => d.Recorded));
        }

        _loaded = true;
    }

    private string BarWidth(int minutes) =>
        $"{Math.Clamp(minutes * 100 / _maxDayMinutes, 0, 100).ToString(System.Globalization.CultureInfo.InvariantCulture)}%";

    private string LevelLabel(string level) =>
        _levelLabels.TryGetValue(level, out var label) && !string.IsNullOrWhiteSpace(label) ? label : level;
}
