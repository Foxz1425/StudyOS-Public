// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Shared.CoreOnly;

namespace StudyLife.Shared.Tests.CoreOnly;

internal static class D2TestData
{
    public const int AccountId = 7;
    public const long Version = 42;
    public const string MathId = "math-20261218";
    public const string EnglishId = "english-20261218";
    public const string MathAction = "先读题干，标出已知条件。再做第 1–3 题。";
    public const string EnglishAction = "先朗读单词表 10 分钟。";

    public static readonly DateOnly Day = new(2026, 12, 18);
    public static readonly DateTimeOffset CoverageStart = At(18, 0, 0);
    public static readonly DateTimeOffset CoverageEnd = At(19, 0, 0);

    /// <summary>2026-12-{day} HH:mm:ss in Asia/Shanghai.</summary>
    public static DateTimeOffset At(int day, int hour, int minute, int second = 0) =>
        new(2026, 12, day, hour, minute, second, TimeSpan.FromHours(8));

    public static ClassOccurrence Math(
        DateTimeOffset? start = null,
        DateTimeOffset? end = null,
        string id = MathId,
        string subject = "数学",
        string? topic = "函数",
        string? action = MathAction) =>
        new(id, start ?? At(18, 10, 0), end ?? At(18, 10, 50), subject, null, topic, action);

    public static ClassOccurrence English(
        DateTimeOffset? start = null,
        DateTimeOffset? end = null,
        string id = EnglishId,
        string subject = "英语",
        string? topic = "Unit 3 单词",
        string? action = EnglishAction) =>
        new(id, start ?? At(18, 10, 55), end ?? At(18, 11, 30), subject, null, topic, action);

    public static TimetableSnapshot Snapshot(
        IReadOnlyList<ClassOccurrence> classes,
        IReadOnlyList<TimetableDay>? days = null,
        long version = Version,
        int accountId = AccountId,
        DateTimeOffset? syncedAt = null,
        DateTimeOffset? coverageStart = null,
        DateTimeOffset? coverageEnd = null) =>
        new(
            accountId,
            version,
            syncedAt ?? At(18, 0, 0),
            coverageStart ?? CoverageStart,
            coverageEnd ?? CoverageEnd,
            classes,
            days ?? []);

    public static TimetableSnapshot SharedSnapshot(
        IReadOnlyList<TimetableDay>? days = null,
        long version = Version,
        DateTimeOffset? coverageEnd = null,
        DateTimeOffset? syncedAt = null) =>
        Snapshot([Math(), English()], days, version, syncedAt: syncedAt, coverageEnd: coverageEnd);

    public static TimetableSnapshot CompleteSharedSnapshot(long version = Version) =>
        Snapshot([Math(), English()], [new TimetableDay(Day, true)], version);
}
