// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Client.Components.Classroom;

public static class ClassroomSceneKinds
{
    public const string Unknown = "unknown";
    public const string Expired = "expired";
    public const string Before = "before";
    public const string Preparation = "preparation";
    public const string InClass = "inClass";
    public const string WrapUp = "wrapUp";
    public const string Break = "break";
    public const string Lunch = "lunch";
    public const string AfterSchool = "afterSchool";
    public const string NoClass = "noClass";
}

public static class ClassroomBellKinds
{
    public const string End = "end";
    public const string Start = "start";
}

public static class ClassroomIconKinds
{
    public const string Flag = "flag";
    public const string Calendar = "cal";
    public const string Pen = "pen";
}

public enum ClassroomView
{
    Hidden,
    Today,
    Timetable,
}

public sealed record ClassroomLessonData(
    string ClassId,
    string Subject,
    string Title,
    string? VerifiedTeacher,
    string? TeacherCandidate,
    string? TeacherStatus,
    string? ActionText,
    long StartsAtMs,
    long EndsAtMs);

/// <summary>The lesson and the interaction that requested it.</summary>
public sealed record ClassroomLessonRequest(
    ClassroomLessonData Lesson,
    string Context);

public sealed record ClassroomSceneData(
    string Kind,
    ClassroomLessonData? Lesson,
    ClassroomLessonData? NextLesson,
    ClassroomLessonData? PreviousLesson,
    long? ProgressStartMs,
    long? ProgressEndMs,
    long? CountdownEndMs,
    bool HasCountdown,
    bool IsPreview);

public sealed record ClassroomBellData(
    string Kind,
    long StartedAtMs,
    int DurationMs,
    string? PreviousSubject,
    bool FromRest,
    long BoundaryMs);

public sealed record ClassroomCopyData(
    string DateLabel,
    string Topic,
    string Side,
    string SideTag,
    string Call,
    string Note,
    string Why,
    string Following,
    string LimitStart,
    string LimitEnd,
    string TaskCap,
    string TaskAction,
    string TaskDetail,
    string TaskIcon,
    string Foot,
    string FootIcon,
    string FootAction,
    string Brief,
    string BellBrief,
    string IslandName,
    string BellIslandName,
    string IslandSmall,
    string IslandSmallSuffix,
    string IslandLead,
    string IslandHint,
    string IslandEnd,
    string IslandSteps,
    string StringsDescription,
    string Announcement,
    string Kicker = "");

public sealed record ClassroomTargetsData(
    bool TaskEnabled,
    ClassroomLessonData? TaskLesson,
    bool StepsEnabled,
    ClassroomLessonData? StepsLesson,
    bool FootEnabled,
    ClassroomLessonData? FootLesson,
    string FootAction);

public sealed record ClassroomPresentation(
    long Revision,
    long AsOfMs,
    long? NextBoundaryMs,
    ClassroomSceneData Scene,
    ClassroomBellData? Bell,
    ClassroomCopyData Copy,
    ClassroomTargetsData Targets,
    bool Snap,
    bool Loading,
    string? Error);

internal sealed record ClassroomBellDecision(
    string Kind,
    DateTimeOffset Boundary,
    string? PreviousSubject,
    bool FromRest);
