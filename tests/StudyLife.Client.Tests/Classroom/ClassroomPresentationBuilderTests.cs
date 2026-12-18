// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Client.Components.Classroom;
using StudyLife.Shared.CoreOnly;
using static StudyLife.Client.Tests.Classroom.ClassroomTestFixtures;

namespace StudyLife.Client.Tests.Classroom;

public class ClassroomPresentationBuilderTests
{
    [Fact]
    public void RealD7MathEnd_RemainsBreakUntilEnglishStarts()
    {
        var atEnd = StatusAt(At(10, 50));
        var duringBreak = StatusAt(At(10, 51));

        Assert.Equal(ClassPhase.Break, atEnd.Phase);
        Assert.Equal(ClassPhase.Break, duringBreak.Phase);
        Assert.Equal(MathClass.ClassId, duringBreak.PreviousClass?.ClassId);
        Assert.Equal(EnglishClass.ClassId, duringBreak.NextClass?.ClassId);
    }

    [Fact]
    public void InClass_UsesRealCurrentLessonAndCountdownEnd()
    {
        var presentation = Present(At(10, 20));
        var scene = presentation.Scene;
        var copy = presentation.Copy;

        Assert.Equal(ClassroomSceneKinds.InClass, scene.Kind);
        Assert.Equal("s:1", scene.Lesson?.ClassId);
        Assert.Equal("数学", scene.Lesson?.Subject);
        Assert.Equal("立体几何", scene.Lesson?.Title);
        Assert.Equal("s:2", scene.NextLesson?.ClassId);
        Assert.Equal(At(10, 0).ToUnixTimeMilliseconds(), scene.ProgressStartMs);
        Assert.Equal(At(10, 50).ToUnixTimeMilliseconds(), scene.ProgressEndMs);
        Assert.Equal(At(10, 50).ToUnixTimeMilliseconds(), scene.CountdownEndMs);
        Assert.True(scene.HasCountdown);
        Assert.False(scene.IsPreview);
        Assert.Equal("距下课", copy.Why);
        Assert.Equal("10:00", copy.LimitStart);
        Assert.Equal("10:50", copy.LimitEnd);
        Assert.Equal("立体几何", copy.Topic);
        Assert.Equal("示例主讲", copy.Side);
        Assert.Equal("第一步", copy.TaskCap);
        Assert.Contains("三道错题", copy.TaskAction);
        Assert.Equal("下一节 10:55 英语", copy.Foot);
        Assert.Equal("next", copy.FootAction);
        Assert.Equal("数学 · 上课中", copy.Brief);
        Assert.Equal("数学 · 上课中", copy.Kicker);
        Assert.Equal("数学", copy.IslandSmall);
        Assert.Equal("剩余", copy.IslandSmallSuffix);
        Assert.Equal("数学 · 立体几何", copy.IslandName);
        Assert.Equal("10:50 下课", copy.IslandEnd);
        Assert.Equal("本节步骤", copy.IslandSteps);
        Assert.Equal("12.18 周五", copy.DateLabel);
        Assert.Equal(At(10, 20).ToUnixTimeMilliseconds(), presentation.AsOfMs);
        Assert.True(presentation.Targets.TaskEnabled);
        Assert.Equal("s:1", presentation.Targets.TaskLesson?.ClassId);
        Assert.Equal("s:1", presentation.Targets.StepsLesson?.ClassId);
        Assert.Equal("s:2", presentation.Targets.FootLesson?.ClassId);
    }

    [Fact]
    public void CandidateTeacher_IsNeverPresentedAsVerified()
    {
        var presentation = Present(At(10, 56));

        Assert.Equal(ClassroomSceneKinds.InClass, presentation.Scene.Kind);
        Assert.Equal("英语", presentation.Scene.Lesson?.Subject);
        Assert.Equal("候选 周老师（待核实）", presentation.Copy.Side);
        Assert.DoesNotContain("老师：", presentation.Copy.Side);
    }

    [Fact]
    public void InClass_TaskCardShowsOnlyTheFirstRealActionSentence()
    {
        var withLongInstructions = MathClass with
        {
            ActionText = "先独立重做三道错题，标出第一处卡点；再对照解析只订正错因。\n最后把仍不会的题记到明日复盘。"
        };

        var presentation = Present(At(10, 20), classes: [withLongInstructions, EnglishClass]);

        Assert.Equal("先独立重做三道错题，标出第一处卡点", presentation.Copy.TaskAction);
        Assert.DoesNotContain("对照解析", presentation.Copy.TaskAction);
        Assert.DoesNotContain("明日复盘", presentation.Copy.TaskAction);
    }

    [Fact]
    public void InClass_EmptyActionStaysAnExplicitEmptyState()
    {
        var withoutAction = MathClass with { ActionText = null };

        var presentation = Present(At(10, 20), classes: [withoutAction, EnglishClass]);

        Assert.Equal("尚未写下第一步", presentation.Copy.TaskAction);
        Assert.Contains("没有提供具体动作", presentation.Copy.TaskDetail);
    }

    [Fact]
    public void WrapUp_IsTheSameLessonWithAnExplicitQuietTag()
    {
        var status = StatusAt(At(10, 46));
        var presentation = ClassroomPresentationBuilder.Build(status, null, 1, false);

        Assert.Equal(ClassPhase.WrapUp, status.Phase);
        Assert.Equal(ClassroomSceneKinds.WrapUp, presentation.Scene.Kind);
        Assert.Equal("收尾", presentation.Copy.SideTag);
        Assert.Equal("距下课", presentation.Copy.Why);
        Assert.Equal("数学 · 收尾中", presentation.Copy.Brief);
        Assert.Equal("数学 · 收尾中", presentation.Copy.Kicker);
        Assert.Equal("s:1", presentation.Scene.Lesson?.ClassId);
    }

    [Fact]
    public void BeforeAndPreparation_AreHonestPreviewsWithNoFabricatedLesson()
    {
        var before = Present(At(9, 30));
        Assert.Equal(ClassroomSceneKinds.Before, before.Scene.Kind);
        Assert.True(before.Scene.IsPreview);
        Assert.Equal("s:1", before.Scene.Lesson?.ClassId);
        Assert.Equal("距上课", before.Copy.Why);
        Assert.Equal("课前", before.Copy.SideTag);
        Assert.Equal("10:00", before.Copy.LimitStart);
        Assert.True(before.Scene.HasCountdown);
        Assert.Equal("数学 · 课前", before.Copy.Kicker);

        var gapDay = Snapshot(classes:
        [
            new("s:10", At(10, 0), At(10, 30), "语文", null, "文言文", "先读原文", null, null),
            new("s:11", At(11, 0), At(11, 30), "物理", null, "力学", "先画受力图", null, null),
        ]);
        var preparationStatus = StatusAt(At(10, 56), snapshot: gapDay);
        var preparation = ClassroomPresentationBuilder.Build(preparationStatus, null, 1, false);
        Assert.Equal(ClassPhase.Preparation, preparationStatus.Phase);
        Assert.Equal(ClassroomSceneKinds.Preparation, preparation.Scene.Kind);
        Assert.Equal("物理", preparation.Scene.Lesson?.Subject);
        Assert.Equal("预备", preparation.Copy.SideTag);
        Assert.Equal("距上课", preparation.Copy.Why);
        Assert.Equal("物理 · 预备", preparation.Copy.Brief);
        Assert.Equal("物理 · 预备", preparation.Copy.Kicker);
    }

    [Fact]
    public void Break_CountsToNextClassAndKeepsPreviousRecordEntry()
    {
        var presentation = Present(At(10, 51));
        var scene = presentation.Scene;
        var copy = presentation.Copy;

        Assert.Equal(ClassroomSceneKinds.Break, scene.Kind);
        Assert.Null(scene.Lesson);
        Assert.Equal("s:2", scene.NextLesson?.ClassId);
        Assert.Equal("s:1", scene.PreviousLesson?.ClassId);
        Assert.Equal(At(10, 50).ToUnixTimeMilliseconds(), scene.ProgressStartMs);
        Assert.Equal(At(10, 55).ToUnixTimeMilliseconds(), scene.CountdownEndMs);
        Assert.True(scene.HasCountdown);
        Assert.Equal("距上课", copy.Why);
        Assert.Equal("10:55 英语", copy.Following);
        Assert.Equal("下一节 10:55–11:30", copy.TaskCap);
        Assert.Equal("英语 · 词汇与应用文", copy.TaskAction);
        Assert.Equal("补记上节 数学", copy.Foot);
        Assert.Equal("record", copy.FootAction);
        Assert.Equal("pen", copy.FootIcon);
        Assert.Equal("课间休息", copy.Brief);
        Assert.Equal("英语 · 课间", copy.Kicker);
        Assert.Equal("课间休息", copy.IslandName);
        Assert.Equal("课间休息", copy.IslandSmall);
        Assert.Equal("查看下节", copy.IslandSteps);
        Assert.Equal("s:2", presentation.Targets.TaskLesson?.ClassId);
        Assert.Equal("s:2", presentation.Targets.StepsLesson?.ClassId);
        Assert.Equal("s:1", presentation.Targets.FootLesson?.ClassId);
        Assert.Equal("record", presentation.Targets.FootAction);
    }

    [Fact]
    public void BigBreak_IsNamedFromTheRealTwentyMinuteGapAndCountsDownToNextClass()
    {
        var classes = new ClassOccurrence[]
        {
            new("s:1", At(11, 0), At(11, 50), "数学", null, "立体几何", "做题", null, null),
            new("s:2", At(12, 10), At(13, 0), "英语", null, "词汇", "朗读", null, null),
        };
        var presentation = Present(At(11, 50), classes: classes);
        Assert.Equal(ClassroomSceneKinds.Break, presentation.Scene.Kind);
        Assert.Equal("大课间", presentation.Copy.Brief);
        Assert.Equal("大课间", presentation.Copy.IslandName);
        Assert.Equal("大课间", presentation.Copy.IslandSmall);
        Assert.Equal("距上课", presentation.Copy.Why);
        Assert.Equal(At(11, 50).ToUnixTimeMilliseconds(), presentation.Scene.ProgressStartMs);
        Assert.Equal(At(12, 10).ToUnixTimeMilliseconds(), presentation.Scene.CountdownEndMs);
    }

    [Fact]
    public void Break_NameComesFromTheGapNotAFixedClockRemainder()
    {
        var classes = new ClassOccurrence[]
        {
            MathClass,
            new("s:2", At(11, 10), At(12, 0), "英语", null, "词汇", "朗读", null, null),
        };
        var presentation = Present(At(10, 55), classes: classes);
        Assert.Equal("大课间", presentation.Copy.Brief);
        Assert.Equal(At(11, 10).ToUnixTimeMilliseconds(), presentation.Scene.CountdownEndMs);
    }

    [Fact]
    public void Lunch_UsesAuthoritativeWindowAndLunchEndWhenNoNextClassExists()
    {
        var lunchClasses = new ClassOccurrence[]
        {
            new("s:1", At(10, 0), At(10, 50), "数学", null, "立体几何", "错题", null, null),
        };
        var lunch = new LunchWindow(At(13, 0), At(13, 45));
        var status = StatusAt(At(13, 10), lunchClasses, lunch);
        var presentation = ClassroomPresentationBuilder.Build(status, null, 1, false);

        Assert.Equal(ClassPhase.LunchBreak, status.Phase);
        Assert.Equal(ClassroomSceneKinds.Lunch, presentation.Scene.Kind);
        Assert.Equal("距午休结束", presentation.Copy.Why);
        Assert.Equal("午休时间", presentation.Copy.Brief);
        Assert.Equal("午休时间", presentation.Copy.Kicker);
        Assert.Equal("午休时间", presentation.Copy.IslandSmall);
        Assert.Equal("午休时间", presentation.Copy.Topic);
        Assert.Equal("午休", presentation.Copy.SideTag);
        Assert.Equal("午休时间", presentation.Copy.IslandName);
        Assert.Equal("午休时间", presentation.Copy.IslandLead);
        Assert.Equal("没有可确认的下一节。", presentation.Copy.IslandHint);
        Assert.Equal("", presentation.Copy.IslandSteps);
        Assert.Equal("午休时间", presentation.Copy.TaskCap);
        Assert.Equal("午休中", presentation.Copy.TaskAction);
        Assert.False(presentation.Targets.TaskEnabled);
        Assert.False(presentation.Targets.StepsEnabled);
        Assert.True(presentation.Targets.FootEnabled);
        Assert.Equal("补记上节 数学", presentation.Copy.Foot);
        Assert.Equal("record", presentation.Copy.FootAction);
        Assert.Equal("13:45 午休结束", presentation.Copy.IslandEnd);
        Assert.Equal(At(13, 45).ToUnixTimeMilliseconds(), presentation.Scene.CountdownEndMs);
        Assert.True(presentation.Scene.HasCountdown);
    }

    [Fact]
    public void Lunch_WithAnAfternoonClass_CountsToItsStart()
    {
        var classes = new ClassOccurrence[]
        {
            MathClass,
            new("s:3", At(13, 55), At(14, 40), "化学", null, "化学平衡", "写反应式", null, null),
        };
        var lunch = new LunchWindow(At(13, 0), At(13, 45));
        var status = StatusAt(At(13, 20), classes, lunch);
        var presentation = ClassroomPresentationBuilder.Build(status, null, 1, false);

        Assert.Equal(ClassPhase.LunchBreak, status.Phase);
        Assert.Equal(ClassroomSceneKinds.Lunch, presentation.Scene.Kind);
        Assert.Equal("距上课", presentation.Copy.Why);
        Assert.Equal("13:55 化学", presentation.Copy.Following);
        Assert.Equal("化学 · 午休", presentation.Copy.Kicker);
        Assert.Equal(At(13, 55).ToUnixTimeMilliseconds(), presentation.Scene.CountdownEndMs);
        Assert.Equal("化学", presentation.Scene.NextLesson?.Subject);
        Assert.Equal("s:1", presentation.Targets.FootLesson?.ClassId);
    }

    [Fact]
    public void AfterSchool_OnlyOffersRealPreviousLessonRecordAndBoots()
    {
        var presentation = Present(At(11, 31));

        Assert.Equal(ClassroomSceneKinds.AfterSchool, presentation.Scene.Kind);
        Assert.False(presentation.Scene.HasCountdown);
        Assert.Null(presentation.Scene.CountdownEndMs);
        Assert.Null(presentation.Scene.NextLesson);
        Assert.Equal("放学", presentation.Copy.Topic);
        Assert.Equal("英语", presentation.Scene.PreviousLesson?.Subject);
        Assert.Equal("补记上节 英语", presentation.Copy.Foot);
        Assert.Equal("放学", presentation.Copy.Kicker);
        Assert.Equal("record", presentation.Copy.FootAction);
        Assert.Equal("今日回顾", presentation.Copy.TaskCap);
        Assert.Equal("查看上节", presentation.Copy.IslandSteps);
        Assert.Equal("s:2", presentation.Targets.StepsLesson?.ClassId);
        Assert.Equal("s:2", presentation.Targets.FootLesson?.ClassId);
    }

    [Fact]
    public void NoClass_IsOnlyShownForACompleteEmptyDay()
    {
        var empty = Snapshot(classes: []);
        var status = StatusAt(At(10, 20), snapshot: empty);
        var presentation = ClassroomPresentationBuilder.Build(status, null, 1, false);

        Assert.Equal(ClassPhase.NoClass, status.Phase);
        Assert.Equal(ClassroomSceneKinds.NoClass, presentation.Scene.Kind);
        Assert.Equal("今日无课", presentation.Copy.Topic);
        Assert.False(presentation.Scene.HasCountdown);
        Assert.False(presentation.Targets.TaskEnabled);
        Assert.False(presentation.Targets.StepsEnabled);
        Assert.False(presentation.Targets.FootEnabled);
    }

    [Fact]
    public void UnknownExpiredAndInvalid_NeverInventANextClassOrCountdown()
    {
        var unknown = ClassroomPresentationBuilder.Build(
            StatusAt(At(10, 20), snapshot: Snapshot()),
            null, 1, false);
        // Before coverage is not part of the day snapshot; force a real Unknown via a null status.
        var noData = ClassroomPresentationBuilder.Unavailable(
            null, "网络不可用，正在重试", 2, true, At(10, 20));
        var expiredStatus = StatusAt(new DateTimeOffset(2026, 12, 19, 1, 0, 0, Shanghai), snapshot: Snapshot());
        var expired = ClassroomPresentationBuilder.Build(expiredStatus, null, 3, false);
        var invalidSnapshot = Snapshot(classes:
        [
            new("s:1", At(10, 0), At(10, 50), "数学", null, "立体几何", "a", null, null),
            new("s:2", At(10, 30), At(11, 30), "英语", null, "词汇", "b", null, null),
        ]);
        var invalid = ClassroomPresentationBuilder.Build(
            StatusAt(At(10, 20), snapshot: invalidSnapshot), null, 4, false);

        Assert.Equal(SnapshotValidity.Valid, StatusAt(At(10, 20)).Validity);
        Assert.Equal(ClassroomSceneKinds.InClass, unknown.Scene.Kind); // sanity: fixture is valid first
        Assert.Equal(ClassroomSceneKinds.Unknown, noData.Scene.Kind);
        Assert.Equal("unknown", invalid.Scene.Kind);
        Assert.Equal("expired", expired.Scene.Kind);
        foreach (var item in new[] { noData, invalid, expired })
        {
            Assert.False(item.Scene.HasCountdown);
            Assert.Null(item.Scene.Lesson);
            Assert.Null(item.Scene.NextLesson);
            Assert.Null(item.Scene.CountdownEndMs);
            Assert.False(item.Targets.TaskEnabled);
            Assert.False(item.Targets.StepsEnabled);
            Assert.False(item.Targets.FootEnabled);
        }
        Assert.Equal("课表已过期", expired.Copy.Topic);
        Assert.Equal("课堂状态未知", noData.Copy.Topic);
        Assert.Null(invalid.NextBoundaryMs);
        Assert.Null(expired.NextBoundaryMs);
    }

    [Fact]
    public void YesterdayPreviousClass_IsNotOfferedAsTodaysMakeUpEntry()
    {
        var yesterday = new ClassOccurrence(
            "s:old", At(10, 0).AddDays(-1), At(10, 50).AddDays(-1), "语文", null, "文言文", "读原文", null, null);
        var snapshot = new TimetableSnapshot(
            AccountId: 1, Version: 7, SyncedAt: At(0, 0).AddDays(-1),
            CoverageStart: At(0, 0).AddDays(-1), CoverageEnd: At(0, 0).AddDays(1),
            Classes: [yesterday, MathClass, EnglishClass],
            Days: [new TimetableDay(Date.AddDays(-1), true), new TimetableDay(Date, true)]);
        var status = StatusAt(At(9, 30), snapshot: snapshot);
        var presentation = ClassroomPresentationBuilder.Build(status, null, 1, false);

        Assert.Equal(ClassPhase.BeforeClass, status.Phase);
        Assert.Equal(ClassroomSceneKinds.Before, presentation.Scene.Kind);
        // D2 PreviousClass may be yesterday's occurrence, but Today must not offer it as a make-up.
        Assert.Null(presentation.Scene.PreviousLesson);
        Assert.False(presentation.Targets.FootEnabled);
    }
}
