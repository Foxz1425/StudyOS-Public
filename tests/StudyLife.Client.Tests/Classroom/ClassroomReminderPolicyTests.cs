// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Client.Components.Classroom;
using StudyLife.Shared.CoreOnly;
using static StudyLife.Client.Tests.Classroom.ClassroomTestFixtures;

namespace StudyLife.Client.Tests.Classroom;

public class ClassroomReminderPolicyTests
{
    private static readonly long[] None = [];

    [Fact]
    public void ClassEnd_AtVisibleBoundary_ProducesOneEndBell()
    {
        var previous = StatusAt(At(10, 49, 59));
        var next = StatusAt(At(10, 50, 0));
        var decision = ClassroomReminderPolicy.Decide(
            previous, next, At(10, 50, 0, 200), true, false, None);

        Assert.Equal(ClassroomBellKinds.End, decision?.Kind);
        Assert.Equal(At(10, 50), decision?.Boundary);
        Assert.Equal("数学", decision?.PreviousSubject);
        Assert.False(decision?.FromRest ?? true);
    }

    [Fact]
    public void ClassStart_AfterBreak_ProducesStartBellFromRest()
    {
        var previous = StatusAt(At(10, 54, 59));
        var next = StatusAt(At(10, 55, 0));
        var decision = ClassroomReminderPolicy.Decide(
            previous, next, At(10, 55, 0, 200), true, false, None);

        Assert.Equal(ClassPhase.Break, previous.Phase);
        Assert.Equal(ClassPhase.InClass, next.Phase);
        Assert.Equal(ClassroomBellKinds.Start, decision?.Kind);
        Assert.Equal("英语", decision?.PreviousSubject);
        Assert.True(decision?.FromRest ?? false);
    }

    [Fact]
    public void AdjacentClasses_EmitOnlyTheNextClassStartBell()
    {
        var adjacent = new ClassOccurrence[]
        {
            new("s:1", At(10, 0), At(10, 50), "数学", null, "立体几何", "错题", null, null),
            new("s:2", At(10, 50), At(11, 30), "英语", null, "词汇", "自测", null, null),
        };
        var previous = StatusAt(At(10, 49, 59), adjacent);
        var next = StatusAt(At(10, 50, 0), adjacent);
        var decision = ClassroomReminderPolicy.Decide(
            previous, next, At(10, 50, 0, 200), true, false, None);

        Assert.Equal(ClassPhase.WrapUp, previous.Phase);
        Assert.Equal(ClassPhase.InClass, next.Phase);
        Assert.Equal("s:2", next.CurrentClass?.ClassId);
        Assert.Equal(ClassroomBellKinds.Start, decision?.Kind);
        Assert.Equal("数学", decision?.PreviousSubject);
        Assert.False(decision?.FromRest ?? true);
    }

    [Fact]
    public void LastClassEnd_ProducesEndBellEvenWhenTheNextPhaseIsAfterSchool()
    {
        var previous = StatusAt(At(11, 29, 59));
        var next = StatusAt(At(11, 30, 0));
        var decision = ClassroomReminderPolicy.Decide(
            previous, next, At(11, 30, 0, 200), true, false, None);

        Assert.Equal(ClassPhase.AfterSchool, next.Phase);
        Assert.Equal(ClassroomBellKinds.End, decision?.Kind);
        Assert.Equal("英语", decision?.PreviousSubject);
    }

    [Fact]
    public void FirstLoadResumeLostFocusDuplicatesAndLateFetches_NeverRing()
    {
        var previous = StatusAt(At(10, 49, 59));
        var next = StatusAt(At(10, 50, 0));
        var boundaryTicks = At(10, 50).UtcTicks;

        Assert.Null(ClassroomReminderPolicy.Decide(null, next, At(10, 50, 0, 200), true, false, None));
        Assert.Null(ClassroomReminderPolicy.Decide(previous, next, At(10, 50, 0, 200), false, false, None));
        Assert.Null(ClassroomReminderPolicy.Decide(previous, next, At(10, 50, 0, 200), true, true, None));
        Assert.Equal(ClassroomBellKinds.End,
            ClassroomReminderPolicy.Decide(previous, next, At(10, 50, 2), true, false, None)?.Kind);
        Assert.Null(ClassroomReminderPolicy.Decide(previous, next, At(10, 50, 10), true, false, None));
        Assert.Null(ClassroomReminderPolicy.Decide(previous, next, At(10, 50, 0, 200), true, false, [boundaryTicks]));
        Assert.Null(ClassroomReminderPolicy.Decide(previous, next, At(10, 49, 59, 800), true, false, None));
    }

    [Fact]
    public void QuietTransitionIntoWrapUp_DoesNotProduceABell()
    {
        var previous = StatusAt(At(10, 44, 59));
        var next = StatusAt(At(10, 45, 0));
        var decision = ClassroomReminderPolicy.Decide(
            previous, next, At(10, 45, 0, 200), true, false, None);

        Assert.Equal(ClassPhase.WrapUp, next.Phase);
        Assert.Equal(At(10, 45), previous.NextBoundary);
        Assert.Null(decision);
    }

    [Fact]
    public void BellCopy_UsesTheNewStateAndRealTimes()
    {
        var end = Present(At(10, 50), EndBell(At(10, 50)));
        var start = Present(At(10, 55), StartBell(At(10, 55)));

        Assert.Equal(ClassroomSceneKinds.Break, end.Scene.Kind);
        Assert.Equal("下课", end.Copy.Call);
        Assert.Equal("休息 5 分钟", end.Copy.Note);
        Assert.Equal("数学下课", end.Copy.BellBrief);
        Assert.Equal("数学下课", end.Copy.BellIslandName);
        Assert.Equal("课间休息", end.Copy.Brief);

        Assert.Equal(ClassroomSceneKinds.InClass, start.Scene.Kind);
        Assert.Equal("上课", start.Copy.Call);
        Assert.Equal("11:30 下课", start.Copy.Note);
        Assert.Equal("英语 10:55", start.Copy.BellBrief);
        Assert.Equal("英语 10:55", start.Copy.BellIslandName);
        Assert.Equal("英语 · 上课中", start.Copy.Brief);
    }
}
