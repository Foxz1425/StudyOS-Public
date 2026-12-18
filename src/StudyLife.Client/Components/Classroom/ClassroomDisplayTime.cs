// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Client.Services;

namespace StudyLife.Client.Components.Classroom;

/// <summary>
/// Display-only formatting in Asia/Shanghai. The study schedule never depends on the device's
/// local time zone; Shanghai has no daylight-saving transitions, so a fixed +08:00 offset is exact
/// and also works in the InvariantGlobalization WASM build.
/// </summary>
public static class ClassroomDisplayTime
{
    public static readonly TimeSpan ShanghaiOffset = TimeSpan.FromHours(8);

    public static DateTimeOffset Shanghai(DateTimeOffset value) => value.ToOffset(ShanghaiOffset);

    public static DateOnly ShanghaiDate(DateTimeOffset value) =>
        DateOnly.FromDateTime(Shanghai(value).DateTime);

    public static string Clock(long unixMs) =>
        Clock(DateTimeOffset.FromUnixTimeMilliseconds(unixMs));

    public static string Clock(DateTimeOffset value) =>
        LocalDate.Time(Shanghai(value).DateTime);

    public static string Seconds(DateTimeOffset value) =>
        LocalDate.TimeWithSeconds(Shanghai(value).DateTime);

    public static string DateLabel(DateOnly date)
    {
        var weekday = date.DayOfWeek switch
        {
            DayOfWeek.Monday => "一",
            DayOfWeek.Tuesday => "二",
            DayOfWeek.Wednesday => "三",
            DayOfWeek.Thursday => "四",
            DayOfWeek.Friday => "五",
            DayOfWeek.Saturday => "六",
            _ => "日",
        };
        return $"{date.Month}.{date.Day:00} 周{weekday}";
    }

    public static string DateLabel(DateTimeOffset value) => DateLabel(ShanghaiDate(value));

    public static string NextStartLabel(ClassroomLessonData lesson, DateOnly referenceDate)
    {
        var nextDate = ShanghaiDate(DateTimeOffset.FromUnixTimeMilliseconds(lesson.StartsAtMs));
        var dayDelta = nextDate.DayNumber - referenceDate.DayNumber;
        var clock = Clock(lesson.StartsAtMs);
        return dayDelta switch
        {
            0 => clock,
            1 => $"明天 {clock}",
            _ => $"{nextDate.Month}.{nextDate.Day:00} {clock}",
        };
    }

    public static string RemainingMmss(DateTimeOffset end, DateTimeOffset now)
    {
        var seconds = Math.Max(0L, (long)Math.Ceiling((end - now).TotalSeconds));
        return $"{seconds / 60:00}:{seconds % 60:00}";
    }
}
