// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Client.Components.Classroom;
using StudyLife.Shared.CoreOnly;

namespace StudyLife.Client.Tests.Classroom;

/// <summary>
/// Deterministic D7 clock outputs for UI tests. These are test fixtures for the documented
/// handoff timeline (10:20–11:05) and never enter the production component or a real database.
/// </summary>
internal static class ClassroomTestFixtures
{
    internal static readonly TimeSpan Shanghai = TimeSpan.FromHours(8);
    internal static readonly DateOnly Date = new(2026, 12, 18);
    internal static readonly TimeSpan BellDuration = TimeSpan.FromMilliseconds(4000);

    internal static DateTimeOffset At(int hour, int minute, int second = 0, int millisecond = 0) =>
        new(2026, 12, 18, hour, minute, second, millisecond, Shanghai);

    internal static readonly ClassOccurrence MathClass = new(
        "s:1", At(10, 0), At(10, 50), "数学", "示例主讲", "立体几何",
        "先独立重做三道错题，标出第一处卡点", "示例主讲", "verified");

    internal static readonly ClassOccurrence EnglishClass = new(
        "s:2", At(10, 55), At(11, 30), "英语", null, "词汇与应用文",
        "先自测 20 分钟词汇，再读一篇应用文", "周老师", "selected_in_discussion");

    internal static TimetableSnapshot Snapshot(
        IReadOnlyList<ClassOccurrence>? classes = null,
        LunchWindow? lunch = null,
        DateTimeOffset? coverageStart = null,
        DateTimeOffset? coverageEnd = null,
        DateOnly? day = null)
    {
        var date = day ?? Date;
        var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), Shanghai);
        var end = start.AddDays(1);
        return new TimetableSnapshot(
            AccountId: 1,
            Version: 7,
            SyncedAt: start,
            CoverageStart: coverageStart ?? start,
            CoverageEnd: coverageEnd ?? end,
            Classes: classes ?? [MathClass, EnglishClass],
            Days: [new TimetableDay(date, IsComplete: true, Lunch: lunch)]);
    }

    internal static ClassClockStatus StatusAt(
        DateTimeOffset at, IReadOnlyList<ClassOccurrence>? classes = null,
        LunchWindow? lunch = null, TimetableSnapshot? snapshot = null)
    {
        return ClassroomClock.Evaluate(snapshot ?? Snapshot(classes, lunch), at).Status;
    }

    internal static ClassroomBellData EndBell(DateTimeOffset at) => new(
        ClassroomBellKinds.End,
        at.ToUnixTimeMilliseconds(),
        (int)BellDuration.TotalMilliseconds,
        "数学",
        FromRest: false,
        BoundaryMs: at.ToUnixTimeMilliseconds());

    internal static ClassroomBellData StartBell(DateTimeOffset at, string subject = "英语", bool fromRest = true) => new(
        ClassroomBellKinds.Start,
        at.ToUnixTimeMilliseconds(),
        (int)BellDuration.TotalMilliseconds,
        "数学",
        FromRest: fromRest,
        BoundaryMs: at.ToUnixTimeMilliseconds());

    internal static ClassroomPresentation Present(
        DateTimeOffset at, ClassroomBellData? bell = null, bool snap = false,
        IReadOnlyList<ClassOccurrence>? classes = null, LunchWindow? lunch = null,
        TimetableSnapshot? snapshot = null)
    {
        var status = StatusAt(at, classes, lunch, snapshot);
        return ClassroomPresentationBuilder.Build(status, bell, 1, snap, error: null, nowLocal: status.AsOf);
    }
}
