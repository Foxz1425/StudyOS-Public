// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Shared.CoreOnly;

namespace StudyLife.Client.Components.Classroom;

/// <summary>
/// Converts the read-only D7 classroom clock status into the presentation payload consumed by
/// classroom-visual.js. Copy is built here so every string is testable in C#; the browser owns
/// only timing, geometry, and DOM animation. No method here writes a record or invents a lesson.
/// </summary>
public static class ClassroomPresentationBuilder
{
    public const int BellDurationMs = 4000;

    public static ClassroomPresentation Build(
        ClassClockStatus? status,
        ClassroomBellData? bell,
        long revision,
        bool snap,
        string? error = null,
        DateTimeOffset? nowLocal = null)
    {
        var now = nowLocal ?? status?.AsOf ?? DateTimeOffset.UtcNow;
        var scene = BuildScene(status, error);
        var copy = BuildCopy(status, scene, bell, error, now);
        var targets = BuildTargets(scene);
        return new ClassroomPresentation(
            Revision: revision,
            AsOfMs: status?.AsOf.ToUnixTimeMilliseconds() ?? now.ToUnixTimeMilliseconds(),
            NextBoundaryMs: status is { Validity: SnapshotValidity.Valid }
                ? status.NextBoundary?.ToUnixTimeMilliseconds()
                : null,
            Scene: scene,
            Bell: bell,
            Copy: copy,
            Targets: targets,
            Snap: snap,
            Loading: false,
            Error: error);
    }

    public static ClassroomPresentation Loading(long revision, DateTimeOffset nowLocal) =>
        Build(null, null, revision, snap: true, error: null, nowLocal: nowLocal);

    public static ClassroomPresentation Unavailable(
        ClassClockStatus? lastStatus,
        string error,
        long revision,
        bool snap,
        DateTimeOffset nowLocal)
    {
        var kind = lastStatus?.Validity == SnapshotValidity.Expired
            ? ClassroomSceneKinds.Expired
            : ClassroomSceneKinds.Unknown;
        var scene = EmptyScene(kind);
        var copy = BuildCopy(lastStatus, scene, null, error, nowLocal);
        var targets = BuildTargets(scene);
        return new ClassroomPresentation(
            Revision: revision,
            AsOfMs: nowLocal.ToUnixTimeMilliseconds(),
            NextBoundaryMs: null,
            Scene: scene,
            Bell: null,
            Copy: copy,
            Targets: targets,
            Snap: snap,
            Loading: false,
            Error: error);
    }

    public static ClassroomSceneData BuildScene(ClassClockStatus? status, string? error = null)
    {
        if (status is null) return EmptyScene(ClassroomSceneKinds.Unknown);
        if (status.Validity == SnapshotValidity.Expired) return EmptyScene(ClassroomSceneKinds.Expired);
        if (status.Validity != SnapshotValidity.Valid) return EmptyScene(ClassroomSceneKinds.Unknown);

        var date = status.Date;
        var previous = SameDay(status.PreviousClass, date) ? ToLesson(status.PreviousClass) : null;
        var next = ToLesson(status.NextClass);
        switch (status.Phase)
        {
        case ClassPhase.InClass:
        case ClassPhase.WrapUp:
        {
            var lesson = ToLesson(status.CurrentClass);
            if (lesson is null) return EmptyScene(ClassroomSceneKinds.Unknown);
            var kind = status.Phase == ClassPhase.WrapUp
                ? ClassroomSceneKinds.WrapUp
                : ClassroomSceneKinds.InClass;
            return new ClassroomSceneData(
                kind, lesson, next, previous,
                lesson.StartsAtMs, lesson.EndsAtMs, lesson.EndsAtMs, true, false);
        }
        case ClassPhase.BeforeClass:
        case ClassPhase.Preparation:
        {
            if (next is null) return EmptyScene(ClassroomSceneKinds.Unknown);
            var kind = status.Phase == ClassPhase.Preparation
                ? ClassroomSceneKinds.Preparation
                : ClassroomSceneKinds.Before;
            return new ClassroomSceneData(
                kind, next, next, previous,
                next.StartsAtMs, next.EndsAtMs, next.StartsAtMs, true, true);
        }
        case ClassPhase.Break:
        case ClassPhase.LunchBreak:
        {
            var kind = status.Phase == ClassPhase.LunchBreak
                ? ClassroomSceneKinds.Lunch
                : ClassroomSceneKinds.Break;
            long? countdownEnd = next?.StartsAtMs;
            long? progressStart = status.Phase == ClassPhase.LunchBreak
                ? status.LunchStartsAt?.ToUnixTimeMilliseconds() ?? previous?.EndsAtMs
                : previous?.EndsAtMs;
            if (countdownEnd is null && status.Phase == ClassPhase.LunchBreak
                && status.LunchEndsAt is { } lunchEnd)
            {
                countdownEnd = lunchEnd.ToUnixTimeMilliseconds();
                progressStart ??= status.LunchStartsAt?.ToUnixTimeMilliseconds();
            }
            return new ClassroomSceneData(
                kind, null, next, previous,
                progressStart, countdownEnd, countdownEnd,
                countdownEnd is not null, false);
        }
        case ClassPhase.AfterSchool:
            return new ClassroomSceneData(
                ClassroomSceneKinds.AfterSchool, null, null, previous,
                null, null, null, false, false);
        case ClassPhase.NoClass:
            return new ClassroomSceneData(
                ClassroomSceneKinds.NoClass, null, null, null,
                null, null, null, false, false);
        default:
            return EmptyScene(ClassroomSceneKinds.Unknown);
        }
    }

    public static ClassroomCopyData BuildCopy(
        ClassClockStatus? status,
        ClassroomSceneData scene,
        ClassroomBellData? bell,
        string? error,
        DateTimeOffset nowLocal)
    {
        var kind = scene.Kind;
        var date = status?.Date ?? ClassroomDisplayTime.ShanghaiDate(nowLocal);
        var referenceNow = status?.AsOf ?? nowLocal;
        var lesson = scene.Lesson;
        var next = scene.NextLesson;
        var previous = scene.PreviousLesson;
        var loading = status is null && error is null;
        var targets = ResolveTargets(scene);
        var (call, note) = BuildNotice(status, scene, bell, loading, error, referenceNow);
        var why = CountdownLabel(scene, next, kind);
        var hasCountdown = scene.HasCountdown && scene.CountdownEndMs is not null;
        var remaining = hasCountdown
            ? Math.Max(0, (long)Math.Ceiling((
                DateTimeOffset.FromUnixTimeMilliseconds(scene.CountdownEndMs!.Value) - referenceNow).TotalSeconds))
            : 0;
        var remainingText = remaining >= 3600
            ? $"{remaining / 3600:00}:{remaining % 3600 / 60:00}:{remaining % 60:00}"
            : $"{remaining / 60:00}:{remaining % 60:00}";
        var following = kind is ClassroomSceneKinds.Break or ClassroomSceneKinds.Lunch && next is not null
            ? $"{ClassroomDisplayTime.NextStartLabel(next, date)} {next.Subject}"
            : "";

        var (topic, side, sideTag) = HeadingCopy(scene, next, loading, error);
        var (taskCap, taskAction, taskDetail, taskIcon) = TaskCopy(scene, next, previous, loading, error);
        var foot = targets.FootLesson is { } footLesson
            ? targets.FootAction == "next"
                ? $"下一节 {ClassroomDisplayTime.NextStartLabel(footLesson, date)} {footLesson.Subject}"
                : $"补记上节 {footLesson.Subject}"
            : "";
        if (targets.FootAction == "record" && kind is ClassroomSceneKinds.InClass or ClassroomSceneKinds.WrapUp)
        {
            foot = $"补记本节 {targets.FootLesson!.Subject}";
        }
        var footIcon = targets.FootAction == "record" ? ClassroomIconKinds.Pen : "";

        var active = kind switch
        {
            ClassroomSceneKinds.InClass or ClassroomSceneKinds.WrapUp => lesson,
            ClassroomSceneKinds.Before or ClassroomSceneKinds.Preparation => lesson,
            ClassroomSceneKinds.Break or ClassroomSceneKinds.Lunch => next,
            ClassroomSceneKinds.AfterSchool => previous,
            _ => null,
        };
        var brief = kind switch
        {
            ClassroomSceneKinds.InClass when active is not null => $"{active.Subject} · 上课中",
            ClassroomSceneKinds.WrapUp when active is not null => $"{active.Subject} · 收尾中",
            ClassroomSceneKinds.Before when active is not null => $"{active.Subject} · 课前",
            ClassroomSceneKinds.Preparation when active is not null => $"{active.Subject} · 预备",
            ClassroomSceneKinds.Break => BreakLabel(scene),
            ClassroomSceneKinds.Lunch => "午休时间",
            ClassroomSceneKinds.AfterSchool => "放学",
            ClassroomSceneKinds.NoClass => "今日无课",
            ClassroomSceneKinds.Expired => "课表已过期",
            _ => loading ? "正在同步" : "课程状态未知",
        };
        // Merged-native Today header kicker: a quiet subject + state line before the topic.
        // It is derived from the authoritative scene only; old layouts keep it hidden in CSS.
        var kicker = active is not null
            && kind is (ClassroomSceneKinds.InClass or ClassroomSceneKinds.WrapUp
                or ClassroomSceneKinds.Before or ClassroomSceneKinds.Preparation)
            ? $"{active.Subject} · {kind switch
            {
                ClassroomSceneKinds.WrapUp => "收尾中",
                ClassroomSceneKinds.Before => "课前",
                ClassroomSceneKinds.Preparation => "预备",
                _ => "上课中",
            }}"
            : next is not null && kind is (ClassroomSceneKinds.Break or ClassroomSceneKinds.Lunch)
                ? $"{next.Subject} · {(kind == ClassroomSceneKinds.Lunch ? "午休" : "课间")}"
                : brief;
        var bellBrief = "";
        if (bell is not null)
        {
            bellBrief = bell.Kind == ClassroomBellKinds.Start
                ? $"{lesson?.Subject ?? "下一节"} {ClassroomDisplayTime.Clock(bell.BoundaryMs)}"
                : $"{bell.PreviousSubject ?? previous?.Subject ?? "课堂"}下课";
        }

        var islandName = kind switch
        {
            ClassroomSceneKinds.InClass or ClassroomSceneKinds.WrapUp
                or ClassroomSceneKinds.Before or ClassroomSceneKinds.Preparation
                when active is not null => $"{active.Subject} · {active.Title}",
            ClassroomSceneKinds.Break => BreakLabel(scene),
            ClassroomSceneKinds.Lunch => "午休时间",
            ClassroomSceneKinds.AfterSchool => "今日课表结束",
            ClassroomSceneKinds.NoClass => "今日无课",
            ClassroomSceneKinds.Expired => "课表已过期",
            _ => loading ? "正在同步" : "课堂状态未知",
        };
        var bellIslandName = bellBrief.Length > 0 ? bellBrief : islandName;
        var islandSmall = kind switch
        {
            ClassroomSceneKinds.InClass or ClassroomSceneKinds.WrapUp => active?.Subject ?? "",
            ClassroomSceneKinds.Before or ClassroomSceneKinds.Preparation => active?.Subject ?? "",
            ClassroomSceneKinds.Break => BreakLabel(scene),
            ClassroomSceneKinds.Lunch => "午休时间",
            ClassroomSceneKinds.AfterSchool => "放学",
            ClassroomSceneKinds.NoClass => "无课",
            ClassroomSceneKinds.Expired => "过期",
            _ => loading ? "同步" : "未知",
        };
        var islandSmallSuffix = hasCountdown
            ? kind is ClassroomSceneKinds.Before or ClassroomSceneKinds.Preparation ? "距上课" : "剩余"
            : "";
        var islandLead = kind switch
        {
            ClassroomSceneKinds.InClass or ClassroomSceneKinds.WrapUp => active?.ActionText ?? "查看本节安排",
            ClassroomSceneKinds.Before or ClassroomSceneKinds.Preparation => next?.ActionText ?? "查看下一节安排",
            ClassroomSceneKinds.Break or ClassroomSceneKinds.Lunch => next is not null
                ? next.ActionText ?? "查看下一节安排"
                : kind == ClassroomSceneKinds.Lunch ? "午休时间" : BreakLabel(scene),
            ClassroomSceneKinds.AfterSchool => previous is not null
                ? $"补记上节 {previous.Subject}"
                : "今日课表结束",
            ClassroomSceneKinds.NoClass => "今日无课",
            ClassroomSceneKinds.Expired => "刷新课表",
            _ => loading ? "正在同步" : "等待有效课表",
        };
        var islandHint = kind switch
        {
            ClassroomSceneKinds.InClass or ClassroomSceneKinds.WrapUp => "先完成这一步，再按真实情况补记。",
            ClassroomSceneKinds.Before or ClassroomSceneKinds.Preparation => "到点自动切换，无需签到或开始。",
            ClassroomSceneKinds.Break or ClassroomSceneKinds.Lunch => next is not null
                ? "系统不会自动记学习分钟。"
                : "没有可确认的下一节。",
            ClassroomSceneKinds.AfterSchool => "只补记真实完成的分钟。",
            ClassroomSceneKinds.NoClass => "完整学习日没有课程。",
            ClassroomSceneKinds.Expired => "旧快照不再生效。",
            _ => error ?? (loading ? "正在读取生效课表。" : "没有有效数据时保持未知。"),
        };
        var islandEnd = "";
        if (kind is ClassroomSceneKinds.InClass or ClassroomSceneKinds.WrapUp
                or ClassroomSceneKinds.Before or ClassroomSceneKinds.Preparation && active is not null)
        {
            islandEnd = $"{ClassroomDisplayTime.Clock(active.EndsAtMs)} 下课";
        }
        else if (kind is ClassroomSceneKinds.Break or ClassroomSceneKinds.Lunch)
        {
            if (next is not null) islandEnd = $"{ClassroomDisplayTime.Clock(next.StartsAtMs)} 上课";
            else if (kind == ClassroomSceneKinds.Lunch && status?.LunchEndsAt is { } lunchEnd)
                islandEnd = $"{ClassroomDisplayTime.Clock(lunchEnd)} 午休结束";
        }
        var islandSteps = kind switch
        {
            ClassroomSceneKinds.InClass or ClassroomSceneKinds.WrapUp => "本节步骤",
            ClassroomSceneKinds.Before or ClassroomSceneKinds.Preparation or ClassroomSceneKinds.Break
                or ClassroomSceneKinds.Lunch when next is not null => "查看下节",
            ClassroomSceneKinds.AfterSchool when previous is not null => "查看上节",
            _ => "",
        };

        var stringsDescription = kind switch
        {
            ClassroomSceneKinds.InClass or ClassroomSceneKinds.WrapUp
                or ClassroomSceneKinds.Before or ClassroomSceneKinds.Preparation
                => $"八条弦表示{active?.Subject ?? "本学科"}的课堂波形；主弦上的时间点位于 {{percent}}%。",
            ClassroomSceneKinds.Break or ClassroomSceneKinds.Lunch
                => "八条弦形成课间闭环；主弦上的时间点沿环行走到 {percent}%。",
            ClassroomSceneKinds.AfterSchool or ClassroomSceneKinds.NoClass
                => "八条弦合成闭环，当前没有进行中的课堂时间点。",
            _ => "当前没有有效的课堂波形。",
        };

        var announcement = Announcement(kind, scene, next, previous, bell, call, note, hasCountdown,
            why, remainingText, loading, error, status, referenceNow);

        return new ClassroomCopyData(
            DateLabel: ClassroomDisplayTime.DateLabel(date),
            Topic: topic,
            Side: side,
            SideTag: sideTag,
            Call: call,
            Note: note,
            Why: why,
            Following: following,
            LimitStart: active is not null && kind is ClassroomSceneKinds.InClass or ClassroomSceneKinds.WrapUp
                or ClassroomSceneKinds.Before or ClassroomSceneKinds.Preparation
                ? ClassroomDisplayTime.Clock(active.StartsAtMs) : "",
            LimitEnd: active is not null && kind is ClassroomSceneKinds.InClass or ClassroomSceneKinds.WrapUp
                or ClassroomSceneKinds.Before or ClassroomSceneKinds.Preparation
                ? ClassroomDisplayTime.Clock(active.EndsAtMs) : "",
            TaskCap: taskCap,
            TaskAction: taskAction,
            TaskDetail: taskDetail,
            TaskIcon: taskIcon,
            Foot: foot,
            FootIcon: footIcon,
            FootAction: targets.FootAction,
            Brief: brief,
            BellBrief: bellBrief,
            IslandName: islandName,
            BellIslandName: bellIslandName,
            IslandSmall: islandSmall,
            IslandSmallSuffix: islandSmallSuffix,
            IslandLead: islandLead,
            IslandHint: islandHint,
            IslandEnd: islandEnd,
            IslandSteps: islandSteps,
            StringsDescription: stringsDescription,
            Announcement: announcement,
            Kicker: kicker);
    }

    public static ClassroomTargetsData BuildTargets(ClassroomSceneData scene)
    {
        var resolved = ResolveTargets(scene);
        return new ClassroomTargetsData(
            TaskEnabled: resolved.TaskLesson is not null,
            TaskLesson: resolved.TaskLesson,
            StepsEnabled: resolved.StepsLesson is not null,
            StepsLesson: resolved.StepsLesson,
            FootEnabled: resolved.FootLesson is not null,
            FootLesson: resolved.FootLesson,
            FootAction: resolved.FootAction);
    }

    private static (string Call, string Note) BuildNotice(
        ClassClockStatus? status,
        ClassroomSceneData scene,
        ClassroomBellData? bell,
        bool loading,
        string? error,
        DateTimeOffset referenceNow)
    {
        var kind = scene.Kind;
        var lesson = scene.Lesson;
        var next = scene.NextLesson;
        if (bell is not null)
        {
            if (bell.Kind == ClassroomBellKinds.Start)
            {
                return ("上课", lesson is null
                    ? ""
                    : $"{ClassroomDisplayTime.Clock(lesson.EndsAtMs)} 下课");
            }
            return ("下课", EndBellNote(status, scene, bell));
        }
        return kind switch
        {
            ClassroomSceneKinds.InClass or ClassroomSceneKinds.WrapUp
                or ClassroomSceneKinds.Before or ClassroomSceneKinds.Preparation
                => ("上课", lesson is null ? "" : $"{ClassroomDisplayTime.Clock(lesson.EndsAtMs)} 下课"),
            ClassroomSceneKinds.Break => ("下课", BreakNote(scene)),
            ClassroomSceneKinds.Lunch => ("下课", LunchNote(status, scene)),
            ClassroomSceneKinds.AfterSchool => ("下课", "今日课程结束"),
            ClassroomSceneKinds.Expired => ("", "旧课表不再生效"),
            ClassroomSceneKinds.NoClass => ("", ""),
            _ => ("", loading ? "正在同步" : error ?? ""),
        };
    }

    private static string EndBellNote(ClassClockStatus? status, ClassroomSceneData scene, ClassroomBellData bell)
    {
        return scene.Kind switch
        {
            ClassroomSceneKinds.Break => BreakMinutes(scene, bell.BoundaryMs),
            ClassroomSceneKinds.Lunch => LunchMinutes(status),
            ClassroomSceneKinds.AfterSchool => "今日课程结束",
            ClassroomSceneKinds.NoClass => "今日无课",
            _ => "课间休息",
        };
    }

    private static string BreakMinutes(ClassroomSceneData scene, long? boundaryMs)
    {
        if (scene.NextLesson is { } next && boundaryMs is { } boundary && next.StartsAtMs > boundary)
        {
            var minutes = Math.Max(1, (int)Math.Round((next.StartsAtMs - boundary) / 60000d, MidpointRounding.AwayFromZero));
            return $"休息 {minutes} 分钟";
        }
        if (scene.NextLesson is { } next2 && scene.ProgressStartMs is { } start && next2.StartsAtMs > start)
        {
            var minutes = (int)Math.Round((next2.StartsAtMs - start) / 60000d, MidpointRounding.AwayFromZero);
            return minutes > 0 ? $"休息 {minutes} 分钟" : "课间休息";
        }
        return "课间休息";
    }

    private static string LunchMinutes(ClassClockStatus? status)
    {
        if (status?.LunchStartsAt is { } start && status.LunchEndsAt is { } end && end > start)
        {
            var minutes = (int)Math.Round((end - start).TotalMinutes, MidpointRounding.AwayFromZero);
            return minutes > 0 ? $"午休 {minutes} 分钟" : "午休";
        }
        return "午休";
    }

    private static string BreakNote(ClassroomSceneData scene) => scene.Kind switch
    {
        ClassroomSceneKinds.Break => BreakMinutes(scene, null),
        _ => "",
    };

    private static string LunchNote(ClassClockStatus? status, ClassroomSceneData scene) => LunchMinutes(status);

    private static string CountdownLabel(ClassroomSceneData scene, ClassroomLessonData? next, string kind)
    {
        if (!scene.HasCountdown || scene.CountdownEndMs is null) return "";
        return kind switch
        {
            ClassroomSceneKinds.InClass or ClassroomSceneKinds.WrapUp => "距下课",
            ClassroomSceneKinds.Break => "距上课",
            ClassroomSceneKinds.Lunch => next is not null ? "距上课" : "距午休结束",
            ClassroomSceneKinds.Before or ClassroomSceneKinds.Preparation => "距上课",
            _ => "",
        };
    }

    private static (string Topic, string Side, string SideTag) HeadingCopy(
        ClassroomSceneData scene, ClassroomLessonData? next, bool loading, string? error)
    {
        var kind = scene.Kind;
        var lesson = scene.Lesson;
        return kind switch
        {
            ClassroomSceneKinds.InClass or ClassroomSceneKinds.WrapUp when lesson is not null
                => (lesson.Title, TeacherLine(lesson), kind == ClassroomSceneKinds.WrapUp ? "收尾" : ""),
            ClassroomSceneKinds.Before or ClassroomSceneKinds.Preparation when lesson is not null
                => (lesson.Title, TeacherLine(lesson), kind == ClassroomSceneKinds.Preparation ? "预备" : "课前"),
            ClassroomSceneKinds.Break or ClassroomSceneKinds.Lunch when next is not null
                => (next.Title, TeacherLine(next), kind == ClassroomSceneKinds.Lunch ? "午休时间" : BreakLabel(scene)),
            ClassroomSceneKinds.Break => (BreakLabel(scene), "", "课间"),
            ClassroomSceneKinds.Lunch => ("午休时间", "", "午休"),
            ClassroomSceneKinds.AfterSchool => ("放学", "今日课表结束", ""),
            ClassroomSceneKinds.NoClass => ("今日无课", "完整学习日", ""),
            ClassroomSceneKinds.Expired => ("课表已过期", "请刷新课表", ""),
            _ => (loading ? "正在同步课堂状态" : "课堂状态未知",
                error ?? (loading ? "StudyOS" : "等待有效课表"), ""),
        };
    }

    private static (string Cap, string Action, string Detail, string Icon) TaskCopy(
        ClassroomSceneData scene, ClassroomLessonData? next, ClassroomLessonData? previous,
        bool loading, string? error)
    {
        var kind = scene.Kind;
        var lesson = scene.Lesson;
        switch (kind)
        {
        case ClassroomSceneKinds.InClass:
            return ("第一步", lesson?.ActionText ?? "尚未写下第一步",
                lesson?.ActionText is null ? "生效课表没有提供具体动作。" : "先做这一步，完成后按真实情况补记。",
                ClassroomIconKinds.Flag);
        case ClassroomSceneKinds.WrapUp:
            return ("收尾", lesson?.ActionText ?? "尚未写下第一步",
                "收尾提醒已到；先完成手头这一步，再如实补记。", ClassroomIconKinds.Flag);
        case ClassroomSceneKinds.Before:
        case ClassroomSceneKinds.Preparation:
            return (kind == ClassroomSceneKinds.Preparation ? "预备 · 第一步" : "课前 · 第一件事",
                next?.ActionText ?? "查看本节安排",
                next?.ActionText is null ? "生效课表没有提供具体动作。" : "到点自动进入本节，无需签到或开始。",
                ClassroomIconKinds.Flag);
        case ClassroomSceneKinds.Break:
        case ClassroomSceneKinds.Lunch when next is not null:
        case ClassroomSceneKinds.Lunch:
            if (next is null)
            {
                return (kind == ClassroomSceneKinds.Lunch ? "午休时间" : BreakLabel(scene),
                    kind == ClassroomSceneKinds.Lunch ? "午休中" : BreakLabel(scene), "没有可确认的下一节。",
                    ClassroomIconKinds.Calendar);
            }
            return ($"下一节 {ClassroomDisplayTime.Clock(next.StartsAtMs)}–{ClassroomDisplayTime.Clock(next.EndsAtMs)}",
                $"{next.Subject} · {next.Title}",
                next.ActionText ?? "生效课表未提供具体动作。",
                ClassroomIconKinds.Calendar);
        case ClassroomSceneKinds.AfterSchool:
            return previous is not null
                ? ("今日回顾", $"补记上节 {previous.Subject}", "只记录真实完成的分钟，不自动计时。", ClassroomIconKinds.Pen)
                : ("今日课表结束", "查看课表或休息", "完整学习日已结束。", ClassroomIconKinds.Pen);
        case ClassroomSceneKinds.NoClass:
            return ("今日无课", "按自己的节奏安排", "完整学习日没有课程。", ClassroomIconKinds.Calendar);
        case ClassroomSceneKinds.Expired:
            return ("课表已过期", "刷新以获取当前课表", "旧快照不再决定当前课堂状态。", ClassroomIconKinds.Flag);
        default:
            return (loading ? "正在同步" : "状态不可用",
                "等待有效课表",
                error ?? (loading ? "只读取真实课堂状态，不生成学习分钟。" : "没有有效课表时，不显示倒计时或下一节。"),
                ClassroomIconKinds.Flag);
        }
    }

    private static string Announcement(
        string kind, ClassroomSceneData scene, ClassroomLessonData? next, ClassroomLessonData? previous,
        ClassroomBellData? bell, string call, string note, bool hasCountdown, string why,
        string remaining, bool loading, string? error, ClassClockStatus? status, DateTimeOffset referenceNow)
    {
        if (bell is not null)
        {
            if (bell.Kind == ClassroomBellKinds.Start)
            {
                var started = scene.Lesson;
                return started is null
                    ? "上课。"
                    : $"{started.Subject}上课，{ClassroomDisplayTime.Clock(started.EndsAtMs)} 下课。";
            }
            return $"下课，{note}。";
        }
        var lesson = scene.Lesson;
        return kind switch
        {
            ClassroomSceneKinds.InClass or ClassroomSceneKinds.WrapUp when lesson is not null =>
                $"{lesson.Subject} · {lesson.Title}，{(kind == ClassroomSceneKinds.WrapUp ? "收尾" : "上课中")}"
                + (hasCountdown ? $"，{why} {remaining}。" : "。"),
            ClassroomSceneKinds.Before or ClassroomSceneKinds.Preparation when lesson is not null =>
                $"{lesson.Subject} · {lesson.Title}，{(kind == ClassroomSceneKinds.Preparation ? "预备" : "课前")}"
                + (hasCountdown ? $"，{why} {remaining}。" : "。"),
            ClassroomSceneKinds.Break or ClassroomSceneKinds.Lunch =>
                (kind == ClassroomSceneKinds.Lunch ? "午休时间" : BreakLabel(scene))
                + (next is not null ? $"，下一节 {ClassroomDisplayTime.Clock(next.StartsAtMs)} {next.Subject}。" : "。")
                + (hasCountdown ? $"{why} {remaining}。" : ""),
            ClassroomSceneKinds.AfterSchool => "今日课程结束。",
            ClassroomSceneKinds.NoClass => "今日无课。",
            ClassroomSceneKinds.Expired => "课表已过期，旧快照不再生效。",
            _ => loading ? "正在同步课堂状态。" : error ?? "课堂状态未知。",
        };
    }

    private static string TeacherLine(ClassroomLessonData lesson)
    {
        if (!string.IsNullOrWhiteSpace(lesson.VerifiedTeacher)) return lesson.VerifiedTeacher.Trim();
        if (!string.IsNullOrWhiteSpace(lesson.TeacherCandidate))
            return $"候选 {lesson.TeacherCandidate.Trim()}（待核实）";
        return lesson.Subject;
    }

    private static (ClassroomLessonData? TaskLesson, ClassroomLessonData? StepsLesson,
        ClassroomLessonData? FootLesson, string FootAction) ResolveTargets(ClassroomSceneData scene)
    {
        var kind = scene.Kind;
        var lesson = scene.Lesson;
        var next = scene.NextLesson;
        var previous = scene.PreviousLesson;
        return kind switch
        {
            ClassroomSceneKinds.InClass or ClassroomSceneKinds.WrapUp => (
                lesson, lesson,
                next ?? lesson,
                next is not null ? "next" : lesson is not null ? "record" : "none"),
            ClassroomSceneKinds.Before or ClassroomSceneKinds.Preparation => (
                next, next, previous, previous is not null ? "record" : "none"),
            ClassroomSceneKinds.Break or ClassroomSceneKinds.Lunch => (
                next, next, previous, previous is not null ? "record" : "none"),
            ClassroomSceneKinds.AfterSchool => (
                previous, previous, previous, previous is not null ? "record" : "none"),
            _ => (null, null, null, "none"),
        };
    }

    private static ClassroomSceneData EmptyScene(string kind) =>
        new(kind, null, null, null, null, null, null, false, false);

    private static bool SameDay(ClassOccurrence? lesson, DateOnly date) =>
        lesson is not null && ClassroomDisplayTime.ShanghaiDate(lesson.StartsAt) == date;

    private static ClassroomLessonData? ToLesson(ClassOccurrence? lesson)
    {
        if (lesson is null) return null;
        var subject = lesson.Subject.Trim();
        var title = string.IsNullOrWhiteSpace(lesson.Topic) ? subject : lesson.Topic.Trim();
        return new ClassroomLessonData(
            ClassId: lesson.ClassId,
            Subject: subject,
            Title: title,
            VerifiedTeacher: Clean(lesson.Teacher),
            TeacherCandidate: Clean(lesson.TeacherCandidate),
            TeacherStatus: Clean(lesson.TeacherStatus),
            ActionText: FirstActionText(lesson.ActionText),
            StartsAtMs: lesson.StartsAt.ToUnixTimeMilliseconds(),
            EndsAtMs: lesson.EndsAt.ToUnixTimeMilliseconds());
    }

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Break wording follows the real gap between the two stored lessons. A 20-minute
    /// gap is the big break; a 10-minute gap is an ordinary break. No fixed weekday schedule is
    /// duplicated in the client.</summary>
    private static string BreakLabel(ClassroomSceneData scene)
    {
        if (scene.PreviousLesson is { } previous && scene.NextLesson is { } next)
        {
            var minutes = (int)Math.Round((next.StartsAtMs - previous.EndsAtMs) / 60000.0,
                MidpointRounding.AwayFromZero);
            if (minutes >= 20) return "大课间";
        }
        return "课间休息";
    }

    /// <summary>
    /// The timetable's ActionText intentionally carries the complete real instructions (the
    /// notification builder and timetable detail need all of them). The Today card is explicitly
    /// the "first action" surface, so it uses the same first-sentence rule as the existing
    /// StudyLaunchService.FirstActionFor / ReminderTextBuilder.ExtractFirstStep. This is derived
    /// from the task data, never a fixed suggestion; an empty instruction stays absent.
    /// </summary>
    private static string? FirstActionText(string? actionText)
    {
        if (string.IsNullOrWhiteSpace(actionText)) return null;
        var first = actionText
            .Split(['。', '；', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        return string.IsNullOrWhiteSpace(first) ? null : first;
    }
}
