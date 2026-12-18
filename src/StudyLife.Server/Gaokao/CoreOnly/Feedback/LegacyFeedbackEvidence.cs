// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Server.Data;

namespace StudyLife.Server.Gaokao.CoreOnly.Feedback;

/// <summary>
/// One definition of "the legacy tables carry a real feedback record", shared by the unified
/// read and every protection/context path that decides whether an old task may be re-planned.
/// A subset of these fields in just one caller used to be enough for the unified view to show a
/// record while an AI rollback/replace treated the same lesson as untouched.
///
/// Timer evidence (RunStartedAt/AccumulatedSeconds or a TimerState row) is deliberately not part
/// of this predicate: it is not confirmed feedback and callers protect it separately. Likewise an
/// explicit 0 in ActualMinutes is a confirmed "not studied" record and is not the same as null
/// (unknown).
/// </summary>
public static class LegacyFeedbackEvidence
{
    /// <summary>The task-side fields that make up a PlanLaunchTasks feedback record.</summary>
    public static bool HasTaskRecord(PlanLaunchTaskEntity? task) =>
        task is not null
        && (task.ActualMinutes is not null
            || task.CompletedAt is not null
            || task.CorrectCount is not null
            || task.TotalCount is not null
            || task.RawScore is not null
            || !string.IsNullOrWhiteSpace(task.SelfFeedback)
            || task.SelfNote is not null
            || task.Blocker is not null
            || task.VideoResumeSeconds is not null);

    /// <summary>The task record plus legacy <c>Sessions.IsCompleted</c>, which is itself a
    /// completion record even when the task row never received any feedback field.</summary>
    public static bool HasLegacyRecord(PlanLaunchTaskEntity? task, StudySessionEntity? session) =>
        session?.IsCompleted == true || HasTaskRecord(task);
}
