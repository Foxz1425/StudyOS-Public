// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Shared.CoreOnly;

/// <summary>
/// D2 pure classroom clock and reminder-event engine. It never reads or writes timers, feedback,
/// completion, mastery, network state or a database; the same normalized snapshot produces the
/// same status and event facts for any caller.
/// </summary>
public static class ClassroomClock
{
    public static ClassClockResult Evaluate(
        TimetableSnapshot? snapshot,
        DateTimeOffset asOf,
        ReminderOptions? options = null)
    {
        options ??= ReminderOptions.Default;
        options.Validate();
        var at = asOf.ToUniversalTime();
        var validation = TimetableSnapshotValidator.Validate(snapshot);
        var issues = validation.Issues;
        var normalized = validation.NormalizedSnapshot;
        var validity = SnapshotValidity.Unknown;

        if (snapshot is not null && validation.IsValid)
        {
            if (at < normalized!.CoverageStart)
            {
                validity = SnapshotValidity.Unknown;
                issues = [.. issues, new TimetableIssue(TimetableIssueCode.CoverageNotStarted, false)];
            }
            else if (at >= normalized.CoverageEnd)
            {
                validity = SnapshotValidity.Expired;
            }
            else
            {
                validity = SnapshotValidity.Valid;
            }
        }
        else if (snapshot is not null)
        {
            validity = SnapshotValidity.Invalid;
        }

        if (validity != SnapshotValidity.Valid)
        {
            var metadata = normalized ?? snapshot;
            var phase = validity == SnapshotValidity.Expired ? ClassPhase.Expired : ClassPhase.Unknown;
            var status = new ClassClockStatus(
                at,
                validity,
                phase,
                ClassroomTime.ShanghaiDate(at),
                null,
                null,
                null,
                null,
                false,
                false,
                issues);
            var plan = new ReminderPlan(
                metadata?.AccountId ?? 0,
                metadata?.Version ?? 0,
                metadata?.SyncedAt ?? default,
                metadata?.CoverageStart ?? default,
                metadata?.CoverageEnd ?? default,
                at,
                validity,
                [],
                issues);
            return new ClassClockResult(status, plan);
        }

        var schedule = BuildSchedule(normalized!, options);
        var core = ComputeCore(normalized!, schedule, at);
        var current = core.CurrentClassId is null ? null : schedule.ClassById[core.CurrentClassId];
        var next = core.NextClassId is null ? null : schedule.ClassById[core.NextClassId];
        var previous = schedule.Classes.LastOrDefault(c => c.EndsAt <= at);
        var boundary = FindNextBoundary(normalized!, schedule, at);
        var clockStatus = new ClassClockStatus(
            at,
            SnapshotValidity.Valid,
            core.Phase,
            core.Date,
            previous,
            current,
            next,
            boundary,
            schedule.DaysByDate.TryGetValue(core.Date, out var today) && today.IsComplete,
            schedule.ValidLunchByDate.ContainsKey(core.Date),
            issues,
            schedule.ValidLunchByDate.TryGetValue(core.Date, out var lunchToday) ? lunchToday.StartsAt : null,
            schedule.ValidLunchByDate.TryGetValue(core.Date, out var lunchTodayEnd) ? lunchTodayEnd.EndsAt : null);
        var futureEvents = schedule.AllEvents.Where(e => e.TriggerAt > at).ToList();
        var planResult = new ReminderPlan(
            normalized!.AccountId,
            normalized.Version,
            normalized.SyncedAt,
            normalized.CoverageStart,
            normalized.CoverageEnd,
            at,
            SnapshotValidity.Valid,
            futureEvents,
            issues);
        return new ClassClockResult(clockStatus, planResult);
    }

    public static ClassClockStatus GetStatus(
        TimetableSnapshot? snapshot,
        DateTimeOffset asOf,
        ReminderOptions? options = null) =>
        Evaluate(snapshot, asOf, options).Status;

    public static ReminderPlan PlanReminders(
        TimetableSnapshot? snapshot,
        DateTimeOffset asOf,
        ReminderOptions? options = null) =>
        Evaluate(snapshot, asOf, options).Plan;

    /// <summary>
    /// Compares the old plan with a freshly evaluated plan. D4 must replace pending registrations
    /// with the current plan and use EventId for its fired ledger: same id under a new version is
    /// Updated (no re-ring), a shifted/removed class is Removed/Added, and events at or before
    /// AsOf are never emitted as new.
    /// </summary>
    public static ReminderReconciliation Reconcile(
        ReminderPlan? previous,
        ReminderPlan current,
        DateTimeOffset asOf)
    {
        var at = asOf.ToUniversalTime();
        if (previous is not null
            && previous.AccountId != 0
            && current.AccountId != 0
            && previous.AccountId != current.AccountId)
        {
            throw new ArgumentException("Reminder plans belong to different accounts.", nameof(current));
        }

        var previousEvents = previous?.Events ?? [];
        var previousById = new Dictionary<string, ReminderEvent>(StringComparer.Ordinal);
        foreach (var item in previousEvents) previousById.TryAdd(item.EventId, item);

        var effectiveCurrent = current.Validity == SnapshotValidity.Valid
            ? current.Events.Where(e => e.TriggerAt > at).ToList()
            : [];
        var ignoredCurrent = current.Events.Where(e => e.TriggerAt <= at || current.Validity != SnapshotValidity.Valid).ToList();
        var effectiveById = new Dictionary<string, ReminderEvent>(StringComparer.Ordinal);
        foreach (var item in effectiveCurrent) effectiveById.TryAdd(item.EventId, item);

        var added = new List<ReminderEvent>();
        var updated = new List<ReminderEvent>();
        var unchanged = new List<ReminderEvent>();
        foreach (var item in effectiveCurrent)
        {
            if (!previousById.TryGetValue(item.EventId, out var old))
            {
                added.Add(item);
            }
            else if (SameEventFacts(old, item))
            {
                unchanged.Add(item);
            }
            else
            {
                updated.Add(item);
            }
        }

        var removed = previousEvents
            .Where(e => !effectiveById.ContainsKey(e.EventId))
            .ToList();
        var coverageChanged = previous is not null
            && (previous.CoverageStart != current.CoverageStart || previous.CoverageEnd != current.CoverageEnd);
        var coverageGap = previous is not null && current.CoverageStart > previous.CoverageEnd;
        return new ReminderReconciliation(
            at,
            previous,
            current,
            added,
            updated,
            unchanged,
            removed,
            ignoredCurrent,
            coverageChanged,
            coverageGap);
    }

    private sealed class EffectiveSchedule
    {
        public IReadOnlyList<ClassOccurrence> Classes { get; init; } = [];
        public IReadOnlyList<ReminderEvent> AllEvents { get; init; } = [];
        public IReadOnlyDictionary<string, ClassOccurrence> ClassById { get; init; } =
            new Dictionary<string, ClassOccurrence>(StringComparer.Ordinal);
        public IReadOnlyDictionary<DateOnly, IReadOnlyList<ClassOccurrence>> ClassesByDate { get; init; } =
            new Dictionary<DateOnly, IReadOnlyList<ClassOccurrence>>();
        public IReadOnlyDictionary<DateOnly, TimetableDay> DaysByDate { get; init; } =
            new Dictionary<DateOnly, TimetableDay>();
        public IReadOnlyDictionary<DateOnly, LunchWindow> ValidLunchByDate { get; init; } =
            new Dictionary<DateOnly, LunchWindow>();
        public IReadOnlyDictionary<string, DateTimeOffset> PreparationTriggersByClass { get; init; } =
            new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        public IReadOnlyDictionary<string, DateTimeOffset> WrapUpTriggersByClass { get; init; } =
            new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
    }

    private readonly record struct ClockCore(
        SnapshotValidity Validity,
        ClassPhase Phase,
        DateOnly Date,
        string? CurrentClassId,
        string? NextClassId)
    {
        public bool SameSignature(ClockCore other) =>
            Validity == other.Validity
            && Phase == other.Phase
            && Date == other.Date
            && CurrentClassId == other.CurrentClassId
            && NextClassId == other.NextClassId;
    }

    private sealed record AuxCandidate(
        ReminderEventType Type,
        DateTimeOffset TriggerAt,
        ClassOccurrence Target,
        DateTimeOffset? LunchEndsAt);

    private static EffectiveSchedule BuildSchedule(TimetableSnapshot snapshot, ReminderOptions options)
    {
        var classes = snapshot.Classes.OrderBy(c => c.StartsAt).ToList();
        var byId = classes.ToDictionary(c => c.ClassId, StringComparer.Ordinal);
        var days = snapshot.Days.ToDictionary(d => d.Date);
        var validLunch = days.Values
            .Where(d => d.Lunch is not null)
            .ToDictionary(d => d.Date, d => d.Lunch!);
        var byDate = classes
            .GroupBy(c => ClassroomTime.ShanghaiDate(c.StartsAt))
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ClassOccurrence>)g.OrderBy(c => c.StartsAt).ToList());
        var lastByDate = byDate.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.OrderBy(c => c.EndsAt).ThenBy(c => c.ClassId, StringComparer.Ordinal).Last());
        var startAt = classes.GroupBy(c => c.StartsAt.UtcDateTime.Ticks).ToDictionary(g => g.Key, g => g.First());
        var endAt = classes.GroupBy(c => c.EndsAt.UtcDateTime.Ticks).ToDictionary(g => g.Key, g => g.First());
        var coverageStart = snapshot.CoverageStart;
        var coverageEnd = snapshot.CoverageEnd;

        bool IsDismissal(ClassOccurrence anchor)
        {
            var date = ClassroomTime.ShanghaiDate(anchor.StartsAt);
            return days.TryGetValue(date, out var day)
                && day.IsComplete
                && lastByDate.TryGetValue(date, out var last)
                && last.ClassId == anchor.ClassId;
        }

        ReminderEvent Create(
            ReminderEventType type,
            DateTimeOffset trigger,
            ClassOccurrence source,
            ClassOccurrence target,
            ClassOccurrence? next,
            int leadMinutes,
            bool isDismissal,
            DateTimeOffset? lunchEndsAt)
        {
            var text = ReminderTextBuilder.Build(
                type,
                target,
                endingClass: type == ReminderEventType.ClassEndAndStart ? source : null,
                nextClass: next,
                leadMinutes: leadMinutes,
                isDismissal: isDismissal,
                lunchEndsAt: lunchEndsAt);
            IReadOnlyList<string> related = source.ClassId == target.ClassId
                ? [source.ClassId]
                : [source.ClassId, target.ClassId];
            return new ReminderEvent(
                ReminderEventIdentity.Create(snapshot.AccountId, source.ClassId, type, trigger),
                snapshot.AccountId,
                snapshot.Version,
                source.ClassId,
                target.ClassId,
                related,
                type,
                trigger,
                type is ReminderEventType.ClassStart or ReminderEventType.ClassEnd or ReminderEventType.ClassEndAndStart,
                isDismissal,
                target.Subject,
                text.FirstStep,
                target.ActionText,
                target.Topic,
                target.StartsAt,
                target.EndsAt,
                text.Title,
                text.ShortText,
                text.Body);
        }

        ClassOccurrence? NextAfter(ClassOccurrence item)
        {
            foreach (var candidate in classes)
            {
                if (candidate.StartsAt >= item.EndsAt) return candidate;
            }
            return null;
        }

        var primary = new List<ReminderEvent>();
        foreach (var item in classes)
        {
            if (!endAt.ContainsKey(item.StartsAt.UtcDateTime.Ticks)
                && item.StartsAt >= coverageStart
                && item.StartsAt < coverageEnd)
            {
                primary.Add(Create(
                    ReminderEventType.ClassStart,
                    item.StartsAt,
                    item,
                    item,
                    NextAfter(item),
                    0,
                    false,
                    null));
            }

            if (item.EndsAt > coverageStart && item.EndsAt < coverageEnd)
            {
                if (startAt.TryGetValue(item.EndsAt.UtcDateTime.Ticks, out var starting))
                {
                    primary.Add(Create(
                        ReminderEventType.ClassEndAndStart,
                        item.EndsAt,
                        item,
                        starting,
                        NextAfter(starting),
                        0,
                        IsDismissal(item),
                        null));
                }
                else
                {
                    primary.Add(Create(
                        ReminderEventType.ClassEnd,
                        item.EndsAt,
                        item,
                        item,
                        NextAfter(item),
                        0,
                        IsDismissal(item),
                        null));
                }
            }
        }

        var primaryTicks = primary.Select(e => e.TriggerAt.UtcDateTime.Ticks).ToHashSet();
        var aux = new List<AuxCandidate>();
        foreach (var item in classes)
        {
            var duration = item.EndsAt - item.StartsAt;
            if (options.PreparationLeadMinutes > 0
                && duration.TotalMinutes >= options.MinimumAuxiliaryClassMinutes
                && duration > TimeSpan.FromMinutes(options.PreparationLeadMinutes))
            {
                var trigger = item.StartsAt - TimeSpan.FromMinutes(options.PreparationLeadMinutes);
                if (trigger >= coverageStart && trigger < coverageEnd)
                    aux.Add(new AuxCandidate(ReminderEventType.Preparation, trigger, item, null));
            }
            if (options.WrapUpLeadMinutes > 0
                && duration.TotalMinutes >= options.MinimumAuxiliaryClassMinutes
                && duration > TimeSpan.FromMinutes(options.WrapUpLeadMinutes))
            {
                var trigger = item.EndsAt - TimeSpan.FromMinutes(options.WrapUpLeadMinutes);
                if (trigger >= coverageStart && trigger < coverageEnd)
                    aux.Add(new AuxCandidate(ReminderEventType.WrapUp, trigger, item, null));
            }
        }

        if (options.LunchEndLeadMinutes > 0)
        {
            foreach (var day in days.Values.OrderBy(d => d.Date))
            {
                if (day.Lunch is null) continue;
                if (!byDate.TryGetValue(day.Date, out var dayClasses)) continue;
                var anchor = dayClasses.FirstOrDefault(c => c.StartsAt >= day.Lunch.EndsAt);
                if (anchor is null) continue;
                var lunchDuration = day.Lunch.EndsAt - day.Lunch.StartsAt;
                if (lunchDuration <= TimeSpan.FromMinutes(options.LunchEndLeadMinutes)) continue;
                var trigger = day.Lunch.EndsAt - TimeSpan.FromMinutes(options.LunchEndLeadMinutes);
                if (trigger < coverageStart || trigger >= coverageEnd) continue;
                aux.Add(new AuxCandidate(ReminderEventType.LunchEnd, trigger, anchor, day.Lunch.EndsAt));
            }
        }

        var acceptedTriggers = new HashSet<long>();
        var auxEvents = new List<ReminderEvent>();
        var lunchWindows = validLunch.Values.ToList();
        foreach (var candidate in aux
                     .OrderBy(a => a.TriggerAt)
                     .ThenBy(a => AuxPriority(a.Type))
                     .ThenBy(a => a.Target.ClassId, StringComparer.Ordinal))
        {
            var ticks = candidate.TriggerAt.UtcDateTime.Ticks;
            if (primaryTicks.Contains(ticks)) continue;
            if (candidate.Type == ReminderEventType.Preparation)
            {
                if (classes.Any(c => c.StartsAt <= candidate.TriggerAt && candidate.TriggerAt < c.EndsAt)) continue;
                if (lunchWindows.Any(l => l.StartsAt <= candidate.TriggerAt && candidate.TriggerAt < l.EndsAt)) continue;
            }
            else if (candidate.Type == ReminderEventType.LunchEnd)
            {
                if (classes.Any(c => c.StartsAt <= candidate.TriggerAt && candidate.TriggerAt < c.EndsAt)) continue;
            }
            else if (candidate.Type == ReminderEventType.WrapUp)
            {
                if (candidate.TriggerAt <= candidate.Target.StartsAt
                    || candidate.TriggerAt >= candidate.Target.EndsAt) continue;
            }

            if (!acceptedTriggers.Add(ticks)) continue;
            var lead = candidate.Type switch
            {
                ReminderEventType.Preparation => options.PreparationLeadMinutes,
                ReminderEventType.WrapUp => options.WrapUpLeadMinutes,
                _ => 0,
            };
            auxEvents.Add(Create(
                candidate.Type,
                candidate.TriggerAt,
                candidate.Target,
                candidate.Target,
                NextAfter(candidate.Target),
                lead,
                false,
                candidate.LunchEndsAt));
        }

        var allEvents = primary.Concat(auxEvents)
            .OrderBy(e => e.TriggerAt)
            .ThenByDescending(e => e.IsPrimary)
            .ThenBy(e => e.SourceClassId, StringComparer.Ordinal)
            .ThenBy(e => e.Type)
            .ToList();
        var preparation = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var wrapUp = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var item in allEvents)
        {
            if (item.Type == ReminderEventType.Preparation) preparation[item.TargetClassId] = item.TriggerAt;
            if (item.Type == ReminderEventType.WrapUp) wrapUp[item.TargetClassId] = item.TriggerAt;
        }

        return new EffectiveSchedule
        {
            Classes = classes,
            AllEvents = allEvents,
            ClassById = byId,
            ClassesByDate = byDate,
            DaysByDate = days,
            ValidLunchByDate = validLunch,
            PreparationTriggersByClass = preparation,
            WrapUpTriggersByClass = wrapUp,
        };
    }

    private static int AuxPriority(ReminderEventType type) => type switch
    {
        ReminderEventType.Preparation => 0,
        ReminderEventType.LunchEnd => 1,
        ReminderEventType.WrapUp => 2,
        _ => 3,
    };

    private static ClockCore ComputeCore(
        TimetableSnapshot snapshot,
        EffectiveSchedule schedule,
        DateTimeOffset at)
    {
        var date = ClassroomTime.ShanghaiDate(at);
        if (at < snapshot.CoverageStart)
            return new ClockCore(SnapshotValidity.Unknown, ClassPhase.Unknown, date, null, null);
        if (at >= snapshot.CoverageEnd)
            return new ClockCore(SnapshotValidity.Expired, ClassPhase.Expired, date, null, null);

        var current = schedule.Classes.FirstOrDefault(c => c.StartsAt <= at && at < c.EndsAt);
        var next = schedule.Classes.FirstOrDefault(c => c.StartsAt > at);
        ClassPhase phase;
        if (current is not null)
        {
            phase = schedule.WrapUpTriggersByClass.TryGetValue(current.ClassId, out var wrapUpAt)
                && at >= wrapUpAt
                && at < current.EndsAt
                ? ClassPhase.WrapUp
                : ClassPhase.InClass;
        }
        else if (schedule.ValidLunchByDate.TryGetValue(date, out var lunch)
                 && at >= lunch.StartsAt
                 && at < lunch.EndsAt)
        {
            phase = ClassPhase.LunchBreak;
        }
        else if (next is not null
                 && schedule.PreparationTriggersByClass.TryGetValue(next.ClassId, out var preparationAt)
                 && at >= preparationAt
                 && at < next.StartsAt)
        {
            phase = ClassPhase.Preparation;
        }
        else
        {
            var complete = schedule.DaysByDate.TryGetValue(date, out var day) && day.IsComplete;
            var todays = schedule.ClassesByDate.TryGetValue(date, out var items)
                ? items
                : Array.Empty<ClassOccurrence>();
            if (complete)
            {
                if (todays.Count == 0) phase = ClassPhase.NoClass;
                else if (at < todays[0].StartsAt) phase = ClassPhase.BeforeClass;
                // StudyOS Sunset: after school is judged only from the effective timetable.
                // A complete day with at least one lesson is "放学" exactly when its last valid
                // lesson has ended and no later lesson of the same day remains. The policy's
                // advisory dismissal clock (18:00) is not a phase boundary: an adjusted day whose
                // last lesson ends earlier (or a day without lessons) must not stay in a fake
                // "课间" gap, and the time is never hard-coded here. Incomplete days, empty days,
                // unknown/expired snapshots and gaps between lessons never reach this branch.
                else if (at >= todays[^1].EndsAt) phase = ClassPhase.AfterSchool;
                else phase = ClassPhase.Break;
            }
            else
            {
                phase = todays.Count > 0 && at > todays[0].StartsAt && at < todays[^1].EndsAt
                    ? ClassPhase.Break
                    : ClassPhase.Unknown;
            }
        }

        return new ClockCore(
            SnapshotValidity.Valid,
            phase,
            date,
            current?.ClassId,
            next?.ClassId);
    }

    private static DateTimeOffset? FindNextBoundary(
        TimetableSnapshot snapshot,
        EffectiveSchedule schedule,
        DateTimeOffset now)
    {
        var candidates = new HashSet<DateTimeOffset>();
        foreach (var item in schedule.AllEvents)
        {
            if (item.TriggerAt > now && item.TriggerAt < snapshot.CoverageEnd)
                candidates.Add(item.TriggerAt);
        }
        foreach (var day in schedule.ValidLunchByDate.Values)
        {
            if (day.StartsAt > now && day.StartsAt < snapshot.CoverageEnd) candidates.Add(day.StartsAt);
            if (day.EndsAt > now && day.EndsAt < snapshot.CoverageEnd) candidates.Add(day.EndsAt);
        }
        foreach (var day in schedule.DaysByDate.Values)
        {
            if (day.DismissalAt is { } dismissal
                && dismissal > now && dismissal < snapshot.CoverageEnd)
                candidates.Add(dismissal);
        }

        var cursor = ClassroomTime.ShanghaiDayStart(ClassroomTime.ShanghaiDate(now).AddDays(1));
        while (cursor < snapshot.CoverageEnd)
        {
            if (cursor > now) candidates.Add(cursor);
            cursor = cursor.AddDays(1);
        }
        candidates.Add(snapshot.CoverageEnd);

        var current = ComputeCore(snapshot, schedule, now);
        foreach (var candidate in candidates.Where(c => c > now && c <= snapshot.CoverageEnd).Order())
        {
            var core = ComputeCore(snapshot, schedule, candidate);
            if (!core.SameSignature(current)) return candidate;
        }
        return null;
    }

    private static bool SameEventFacts(ReminderEvent left, ReminderEvent right)
    {
        if (left.EventId != right.EventId
            || left.AccountId != right.AccountId
            || left.Version != right.Version
            || left.SourceClassId != right.SourceClassId
            || left.TargetClassId != right.TargetClassId
            || left.Type != right.Type
            || left.TriggerAt != right.TriggerAt
            || left.IsPrimary != right.IsPrimary
            || left.IsDismissal != right.IsDismissal
            || left.Subject != right.Subject
            || left.FirstStep != right.FirstStep
            || left.OriginalActionText != right.OriginalActionText
            || left.Topic != right.Topic
            || left.ClassStartsAt != right.ClassStartsAt
            || left.ClassEndsAt != right.ClassEndsAt
            || left.Title != right.Title
            || left.ShortText != right.ShortText
            || left.Body != right.Body)
        {
            return false;
        }

        if (left.RelatedClassIds.Count != right.RelatedClassIds.Count) return false;
        for (var i = 0; i < left.RelatedClassIds.Count; i++)
        {
            if (left.RelatedClassIds[i] != right.RelatedClassIds[i]) return false;
        }
        return true;
    }
}
