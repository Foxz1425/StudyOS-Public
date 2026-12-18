// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;

namespace StudyLife.Shared.CoreOnly;

/// <summary>
/// D2 time contract: inputs may carry any UTC offset, comparisons use absolute instants, and all
/// user-facing clock strings are rendered in Asia/Shanghai. China has no daylight saving time, so
/// the display zone is the fixed +08:00 offset (no host-local-time dependency).
/// </summary>
public static class ClassroomTime
{
    public const string DisplayTimeZoneId = "Asia/Shanghai";
    public static readonly TimeSpan AsiaShanghaiOffset = TimeSpan.FromHours(8);

    /// <summary>
    /// Maps a legacy StudyOS naive/local wall clock (StudySessionEntity.StartTime/EndTime) to an
    /// absolute instant. The DateTime components are taken as Asia/Shanghai wall time regardless
    /// of DateTime.Kind; callers must never pass a UTC instant here.
    /// </summary>
    public static DateTimeOffset FromShanghaiWallClock(DateTime wallClock)
    {
        var unspecified = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, AsiaShanghaiOffset).ToUniversalTime();
    }

    public static DateTimeOffset Normalize(DateTimeOffset value) => value.ToUniversalTime();

    public static DateTimeOffset ToShanghai(DateTimeOffset value) => value.ToOffset(AsiaShanghaiOffset);

    public static DateOnly ShanghaiDate(DateTimeOffset value) =>
        DateOnly.FromDateTime(ToShanghai(value).DateTime);

    public static string FormatClock(DateTimeOffset value) =>
        ToShanghai(value).ToString("HH:mm", CultureInfo.InvariantCulture);

    public static string FormatDateTime(DateTimeOffset value) =>
        ToShanghai(value).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);

    public static DateTimeOffset ShanghaiDayStart(DateOnly date) =>
        new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), AsiaShanghaiOffset)
            .ToUniversalTime();
}
