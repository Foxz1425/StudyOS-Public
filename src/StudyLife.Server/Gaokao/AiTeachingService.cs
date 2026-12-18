// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Gaokao;

public interface IAiTeachingService
{
    IReadOnlyList<AiCoachRoleDto> GetRoles();
    Task<List<AiCoachSessionDto>> ListSessionsAsync(int userId, string? roleId, bool includeArchived, int offset = 0, int limit = 50);
    Task<ServiceResult<AiCoachSessionDto>> CreateSessionAsync(int userId, CreateAiCoachSessionRequestDto dto);
    Task<ServiceResult<AiCoachSessionDetailDto>> GetSessionAsync(int userId, int sessionId, int? beforeSequence = null, int limit = 50);
    Task<ServiceResult<AiCoachTurnResponseDto>> SendMessageAsync(int userId, int sessionId, AiCoachTurnRequestDto dto, CancellationToken ct);
    /// <summary>Creates a new head-coach thread and asks for a complete next natural week draft.
    /// Nothing is written to the timetable until the student explicitly confirms it.</summary>
    Task<ServiceResult<WeeklyScheduleStartDto>> StartNextWeekScheduleAsync(int userId, CancellationToken ct);
    Task<ServiceResult> ArchiveSessionAsync(int userId, int sessionId);
    Task<ServiceResult<AiTeachingSummaryDto>> SaveFeedbackAsync(int userId, int sessionId, AiTeachingFeedbackRequestDto dto, CancellationToken ct);
    Task<ServiceResult<AiTeachingSummaryDto>> FinishSessionAsync(int userId, int sessionId, FinishAiCoachSessionRequestDto dto, CancellationToken ct);
    Task<List<AiTeachingSummaryDto>> ListSummariesAsync(int userId, string? subjectId, int limit);
}

/// <summary>
/// V5.3 teaching core: persistent conversations with the seven fixed roles, layered/budgeted
/// context (see <see cref="AiTeachingContextBuilder"/>), and structured end-of-session summaries.
///
/// Reuse, not reimplementation:
/// - provider calls go through the existing <see cref="AiProviderClient"/> with the existing
///   per-user <see cref="AiEndpointEntity"/> and its consent gate;
/// - head-coach schedule turns reuse <see cref="IAiCoachService.CoachAsync"/> unchanged, so the
///   preview → apply → rollback flow and its validator stay the only write path;
/// - mastery is never written here. A summary's AI weak points are inference only.
///
/// The transcript is stored in full even when the context builder compresses old turns; the
/// builder only decides what the model sees.
/// </summary>
public sealed class AiTeachingService(
    StudyLifeDb db,
    SecretBox secrets,
    AiProviderClient client,
    AiTeachingContextBuilder contextBuilder,
    IAiCoachService coach,
    IOptions<AiContextOptions> options,
    ILogger<AiTeachingService> logger) : IAiTeachingService
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public IReadOnlyList<AiCoachRoleDto> GetRoles() => AiCoachRoleCatalog.All
        .Select(r => new AiCoachRoleDto
        {
            Id = r.Id,
            Name = r.Name,
            SubjectId = r.SubjectId,
            Kind = r.Kind,
            Description = r.Description,
            CanSchedule = r.Kind == "head",
        })
        .ToList();

    public async Task<List<AiCoachSessionDto>> ListSessionsAsync(
        int userId, string? roleId, bool includeArchived, int offset = 0, int limit = 50)
    {
        var query = db.AiCoachSessions.AsNoTracking().Where(s => s.AuthUserId == userId);
        if (!includeArchived) query = query.Where(s => s.ArchivedAt == null);
        if (!string.IsNullOrWhiteSpace(roleId)) query = query.Where(s => s.RoleId == roleId.Trim());
        var sessions = await query
            .OrderByDescending(s => s.LastMessageAt ?? s.UpdatedAt)
            .ThenByDescending(s => s.Id)
            .Skip(Math.Max(0, offset))
            .Take(Math.Clamp(limit, 1, 100))
            .ToListAsync();
        var ids = sessions.Select(s => s.Id).ToList();
        var summarized = ids.Count == 0
            ? new HashSet<int>()
            : (await db.AiTeachingSummaries.AsNoTracking()
                .Where(s => s.AuthUserId == userId && ids.Contains(s.AiCoachSessionId))
                .Select(s => s.AiCoachSessionId).Distinct().ToListAsync()).ToHashSet();
        return sessions.Select(s => ToSessionDto(s, summarized.Contains(s.Id))).ToList();
    }

    public async Task<ServiceResult<AiCoachSessionDto>> CreateSessionAsync(int userId, CreateAiCoachSessionRequestDto dto)
    {
        var role = AiCoachRoleCatalog.Find(dto.RoleId);
        if (role is null) return ServiceResult<AiCoachSessionDto>.Invalid("未知的教练角色。");

        PlanLaunchTaskEntity? task = null;
        StudySessionEntity? calendar = null;
        var taskKey = (dto.TaskKey ?? "").Trim();
        if (taskKey.Length > 0)
        {
            task = await db.PlanLaunchTasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.AuthUserId == userId && t.TaskKey == taskKey);
            if (task is null) return ServiceResult<AiCoachSessionDto>.NotFound();
        }
        if (dto.CalendarSessionId is int requestedSessionId)
        {
            calendar = await db.Sessions.AsNoTracking()
                .FirstOrDefaultAsync(s => s.AuthUserId == userId && s.Id == requestedSessionId);
            if (calendar is null) return ServiceResult<AiCoachSessionDto>.NotFound();
        }
        if (task?.SessionId is int taskSessionId)
        {
            calendar ??= await db.Sessions.AsNoTracking()
                .FirstOrDefaultAsync(s => s.AuthUserId == userId && s.Id == taskSessionId);
        }
        else if (calendar is not null)
        {
            task = await db.PlanLaunchTasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.AuthUserId == userId && t.SessionId == calendar.Id);
        }
        if (task?.SessionId is int linkedSession && calendar is not null && linkedSession != calendar.Id)
            return ServiceResult<AiCoachSessionDto>.Invalid("任务与课表条目不一致。");
        var taskSubject = task?.SubjectId
                          ?? (calendar is null ? "" : EffectivePlanPolicy.Current.SubjectIdForCourseName(calendar.CourseName) ?? "");
        if (role.Kind == "subject" && taskSubject.Length > 0
            && !string.Equals(taskSubject, role.SubjectId, StringComparison.Ordinal))
            return ServiceResult<AiCoachSessionDto>.Invalid("该学习任务不属于当前学科老师。");

        var topic = calendar?.Topic ?? Truncate(task?.Instructions, 120) ?? "";
        var title = string.IsNullOrWhiteSpace(dto.Title)
            ? Truncate($"{role.Name} · {(topic.Length > 0 ? topic : DateTime.Now.ToString("MM-dd HH:mm"))}", 80)
            : Truncate(dto.Title.Trim(), 80);
        var entity = new AiCoachSessionEntity
        {
            AuthUserId = userId,
            RoleId = role.Id,
            Title = title,
            TaskKey = taskKey.Length > 0 ? taskKey : null,
            CalendarSessionId = calendar?.Id,
            Topic = topic,
            CreatedAt = DateTime.Now,
            UpdatedAt = DateTime.Now,
        };
        db.AiCoachSessions.Add(entity);
        await db.SaveChangesAsync();
        return ServiceResult<AiCoachSessionDto>.Success(ToSessionDto(entity, false));
    }

    public async Task<ServiceResult<AiCoachSessionDetailDto>> GetSessionAsync(
        int userId, int sessionId, int? beforeSequence = null, int limit = 50)
    {
        var session = await db.AiCoachSessions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.AuthUserId == userId && s.Id == sessionId);
        if (session is null) return ServiceResult<AiCoachSessionDetailDto>.NotFound();
        var hasSummary = await db.AiTeachingSummaries.AsNoTracking()
            .AnyAsync(s => s.AuthUserId == userId && s.AiCoachSessionId == session.Id);
        var take = Math.Clamp(limit, 1, 100);
        var query = db.AiCoachMessages.AsNoTracking()
            .Where(m => m.AuthUserId == userId && m.AiCoachSessionId == session.Id);
        if (beforeSequence is int before) query = query.Where(m => m.Sequence < before);
        var messages = await query
            .OrderByDescending(m => m.Sequence).Take(take + 1).ToListAsync();
        var hasMore = messages.Count > take;
        if (hasMore) messages.RemoveAt(messages.Count - 1);
        messages.Reverse();
        var proposalStatuses = await db.AiChangeSets.AsNoTracking()
            .Where(c => c.AuthUserId == userId && c.Kind == "schedule")
            .ToDictionaryAsync(c => c.Id, c => c.Status);
        return ServiceResult<AiCoachSessionDetailDto>.Success(new AiCoachSessionDetailDto
        {
            Session = ToSessionDto(session, hasSummary),
            Messages = messages.Select(m => ToMessageDto(m, proposalStatuses)).ToList(),
            HasMore = hasMore,
            NextBeforeSequence = hasMore && messages.Count > 0 ? messages[0].Sequence : null,
        });
    }

    public async Task<ServiceResult<WeeklyScheduleStartDto>> StartNextWeekScheduleAsync(int userId, CancellationToken ct)
    {
        var (_, _, forbidden) = await TryLoadGatewayAsync(userId, ct);
        if (forbidden is not null)
            return ServiceResult<WeeklyScheduleStartDto>.Forbidden(forbidden);
        if (!await db.PlanProfiles.AsNoTracking().AnyAsync(p => p.AuthUserId == userId && p.Status == "active", ct))
            return ServiceResult<WeeklyScheduleStartDto>.Invalid("尚未导入学习计划，无法生成下一周排课建议。");

        var today = DateTime.Today;
        var weekStart = StartOfIsoWeek(today).AddDays(7);
        var weekEnd = weekStart.AddDays(6);
        var created = await CreateSessionAsync(userId, new CreateAiCoachSessionRequestDto
        {
            RoleId = "head_coach",
            Title = Truncate($"下一周排课 · {weekStart:MM-dd}～{weekEnd:MM-dd}", 80),
        });
        if (created.Outcome != ServiceOutcome.Success || created.Value is null)
            return ServiceResult<WeeklyScheduleStartDto>.Invalid("无法创建总教练排课会话。");

        var sessionId = created.Value.Id;
        var policy = await EffectivePlanPolicy.LoadForUserAsync(db, userId, ct);
        var content =
            $"请根据我当前的真实学习记录和阶段目标，为下一自然周（{weekStart:yyyy-MM-dd} 周一至 {weekEnd:yyyy-MM-dd} 周日）生成完整的一周排课建议。\n" +
            "要求：\n" +
            $"1. 覆盖这 7 天的每一天（周六、周日也照常安排）。固定七节作息：每节 50 分钟，只能使用 " +
            string.Join("、", policy.Periods.Select(p => $"{p.StartsAt:HH:mm}–{p.EndsAt:HH:mm}")) +
            $" 这些固定课节；正常日 7 节，整周 {policy.WeeklyMinutes} 分钟，每日不超过 {policy.NormalDayMinutes} 分钟，{policy.StartAnchor:HH:mm} 开始、{policy.LatestEnd:HH:mm} 放学且不冲突。课间（含大课间）和午休禁止排课；同一科最多连续两节。\n" +
            "2. 先读 calendar 中这 7 天已有的任务和容量；不重复添加同科同内容。需要调整已有任务时用 replace/defer 并指明目标，保护已完成、有真实记录、已计时和手工任务。\n" +
            "3. 按每条任务的日期使用 rollingTargets.upcoming 中对应滚动窗口的专题；超过滚动期限时按 program.phaseGoal、阶段目标和真实学习反馈提议，并说明需要我确认。\n" +
            "4. 每项写清学科、具体专题、日期、开始时间、分钟、任务类型、执行步骤和验收标准，优先使用资源目录中真实存在的条目并如实标出待绑定。\n" +
            "只生成待确认的建议，不要写入日历；我会预览后自己确认。";
        var turn = await SendMessageAsync(userId, sessionId, new AiCoachTurnRequestDto
        {
            Content = content,
            RequestSchedule = true,
            EnforceFixedSlotPolicy = true,
            ClientMessageId = $"next-week-{weekStart:yyyyMMdd}-{Guid.NewGuid():N}",
        }, ct);
        if (turn.Outcome != ServiceOutcome.Success || turn.Value is null)
        {
            return turn.Outcome switch
            {
                ServiceOutcome.Forbidden => ServiceResult<WeeklyScheduleStartDto>.Forbidden(turn.Error ?? "ai-unavailable"),
                ServiceOutcome.NotFound => ServiceResult<WeeklyScheduleStartDto>.NotFound(),
                _ => ServiceResult<WeeklyScheduleStartDto>.Invalid(turn.Error ?? "生成下一周排课建议失败，未写入任何任务。"),
            };
        }
        return ServiceResult<WeeklyScheduleStartDto>.Success(new WeeklyScheduleStartDto
        {
            SessionId = sessionId,
            WeekStart = weekStart,
            WeekEnd = weekEnd,
            Turn = turn.Value,
        });
    }

    public async Task<ServiceResult<AiCoachTurnResponseDto>> SendMessageAsync(
        int userId, int sessionId, AiCoachTurnRequestDto dto, CancellationToken ct)
    {
        var requestedContent = (dto.Content ?? "").Trim();
        if (requestedContent.Length > 4000)
            return ServiceResult<AiCoachTurnResponseDto>.Invalid("问题不能为空且不超过 4000 字。");

        var session = await db.AiCoachSessions.FirstOrDefaultAsync(
            s => s.AuthUserId == userId && s.Id == sessionId, ct);
        if (session is null) return ServiceResult<AiCoachTurnResponseDto>.NotFound();
        if (session.ArchivedAt is not null)
            return ServiceResult<AiCoachTurnResponseDto>.Invalid("该会话已归档，不能继续提问。");
        var role = AiCoachRoleCatalog.Find(session.RoleId);
        if (role is null) return ServiceResult<AiCoachTurnResponseDto>.Invalid("未知的教练角色。");
        if (dto.RequestSchedule && role.Kind != "head")
            return ServiceResult<AiCoachTurnResponseDto>.Invalid("只有总教练可以调整课表；学科老师只负责教学与答疑。");

        var clientMessageId = string.IsNullOrWhiteSpace(dto.ClientMessageId) ? null : dto.ClientMessageId.Trim();
        AiCoachMessageEntity? priorUser = null;
        if (clientMessageId is not null)
        {
            priorUser = await db.AiCoachMessages.FirstOrDefaultAsync(
                m => m.AuthUserId == userId && m.AiCoachSessionId == session.Id
                     && m.Author == "user" && m.ClientMessageId == clientMessageId, ct);
            if (priorUser is not null)
            {
                var priorAssistant = await db.AiCoachMessages.AsNoTracking().FirstOrDefaultAsync(
                    m => m.AuthUserId == userId && m.AiCoachSessionId == session.Id
                         && m.Author == "assistant" && m.Sequence == priorUser.Sequence + 1, ct);
                if (priorAssistant is not null)
                    return ServiceResult<AiCoachTurnResponseDto>.Success(BuildTurn(priorUser, priorAssistant, role));
            }
        }

        // A retry may omit the text entirely: the stored question is reused by clientMessageId.
        if (priorUser is null && requestedContent.Length == 0)
            return ServiceResult<AiCoachTurnResponseDto>.Invalid("问题不能为空且不超过 4000 字。");

        // The question is persisted before the provider call: a failed/unconfigured turn keeps it,
        // and the same ClientMessageId can retry it after configuration without a second row.
        var content = priorUser?.Content ?? requestedContent;
        var currentSequence = priorUser?.Sequence ?? session.MessageCount + 1;
        var history = await db.AiCoachMessages.AsNoTracking()
            .Where(m => m.AuthUserId == userId && m.AiCoachSessionId == session.Id && m.Sequence < currentSequence)
            .OrderByDescending(m => m.Sequence).Take(40).ToListAsync(ct);
        history.Reverse();

        AiCoachMessageEntity userMessage;
        if (priorUser is not null)
        {
            var cutoff = DateTime.Now.AddMinutes(-Math.Max(1, options.Value.ProcessingLeaseMinutes));
            var claimed = await db.AiCoachMessages
                .Where(m => m.Id == priorUser.Id
                            && (m.Status == "failed"
                                || (m.Status == "processing"
                                    && (m.ProcessingStartedAt == null || m.ProcessingStartedAt < cutoff))))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(m => m.Status, "processing")
                    .SetProperty(m => m.ProcessingStartedAt, DateTime.Now), ct);
            if (claimed == 0)
            {
                // The first request may have completed between the initial read and the claim.
                // Return that completed turn instead of treating it as an in-progress retry.
                var completed = await db.AiCoachMessages.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.Id == priorUser.Id, ct);
                var completedAssistant = completed is { Status: "completed" }
                    ? await db.AiCoachMessages.AsNoTracking().FirstOrDefaultAsync(
                        m => m.AuthUserId == userId && m.AiCoachSessionId == session.Id
                             && m.Author == "assistant" && m.Sequence == completed.Sequence + 1, ct)
                    : null;
                if (completed is not null && completedAssistant is not null)
                    return ServiceResult<AiCoachTurnResponseDto>.Success(
                        BuildTurn(completed, completedAssistant, role));
                return ServiceResult<AiCoachTurnResponseDto>.Invalid("该消息正在处理中，请稍候再试。");
            }
            userMessage = await db.AiCoachMessages.FirstAsync(m => m.Id == priorUser.Id, ct);
            content = userMessage.Content;
        }
        else
        {
            userMessage = new AiCoachMessageEntity
            {
                AuthUserId = userId,
                AiCoachSessionId = session.Id,
                Sequence = currentSequence,
                Author = "user",
                Content = content,
                CreatedAt = DateTime.Now,
                ClientMessageId = clientMessageId,
                Status = "processing",
                ProcessingStartedAt = DateTime.Now,
            };
            db.AiCoachMessages.Add(userMessage);
            session.MessageCount = currentSequence;
            session.LastMessageAt = DateTime.Now;
            session.UpdatedAt = DateTime.Now;
            if (session.Title.Length == 0 || session.Title.StartsWith("新会话", StringComparison.Ordinal))
                session.Title = Truncate(content, 40);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex)
            {
                logger.LogWarning(ex, "AI teaching turn raced in session {SessionId}", session.Id);
                return ServiceResult<AiCoachTurnResponseDto>.Invalid("会话正在处理另一条消息，请稍后再试。");
            }
        }

        var (endpoint, apiKey, forbidden) = await TryLoadGatewayAsync(userId, ct);
        if (forbidden is not null)
        {
            await MarkMessageFailedAsync(userMessage, ct);
            return ServiceResult<AiCoachTurnResponseDto>.Forbidden(forbidden);
        }

        try
        {
            if (role.Kind == "head" && dto.RequestSchedule)
            {
                // A schedule switch that stayed on must not turn a normal question into a proposal:
                // without an explicit scheduling request the message is answered as a consultation.
                if (AiScheduleIntent.HasExplicitIntent(content))
            return await ScheduleTurnAsync(userId, session, role, userMessage, content, dto.EnforceFixedSlotPolicy, ct);
                const string declined =
                    "（这次按普通咨询回答，没有生成课表建议。如果你确实要调整课表，请明确说比如“把周四的英语调到 15:00”。）";
                return await TeachingTurnAsync(
                    userId, session, role, userMessage, history, content, endpoint!, apiKey!, ct, declined);
            }
            return await TeachingTurnAsync(
                userId, session, role, userMessage, history, content, endpoint!, apiKey!, ct);
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "AI teaching turn could not persist in session {SessionId}", session.Id);
            return ServiceResult<AiCoachTurnResponseDto>.Invalid("会话正在处理另一条消息，请稍后再试。");
        }
    }

    private async Task<ServiceResult<AiCoachTurnResponseDto>> TeachingTurnAsync(
        int userId, AiCoachSessionEntity session, AiCoachRole role, AiCoachMessageEntity userMessage,
        List<AiCoachMessageEntity> history, string content, AiEndpointEntity configured, string apiKey,
        CancellationToken ct, string? appendix = null)
    {
        var systemPrompt = AiCoachRoleCatalog.BuildSystemPrompt(role);
        var built = await contextBuilder.BuildAsync(userId, role, session, history, content, systemPrompt, ct);
        var requestChars = systemPrompt.Length + built.Json.Length + content.Length
                           + built.History.Sum(m => m.Content.Length);
        if (built.Report.EstimatedInputTokens > built.Report.InputBudgetTokens
            || requestChars > options.Value.MaxRequestChars)
        {
            await MarkMessageFailedAsync(userMessage, ct);
            return ServiceResult<AiCoachTurnResponseDto>.Invalid(
                "本次问题需要的上下文超过输入预算，已停止调用模型；请缩短问题或新开会话。");
        }

        var messages = new List<AiChatMessage>
        {
            new("system", systemPrompt),
            new("system", "当前学习数据（JSON，已按预算裁剪）：\n" + built.Json),
        };
        messages.AddRange(built.History.Select(m => new AiChatMessage(m.Author, m.Content)));
        messages.Add(new AiChatMessage("user", content));

        var completion = await client.CompleteAsync(
            configured.BaseUrl, apiKey, configured.Model, configured.TimeoutSeconds,
            messages, maxTokens: options.Value.OutputMaxTokens, temperature: 0.3, ct);
        if (!completion.Ok)
        {
            await MarkMessageFailedAsync(userMessage, ct);
            return ServiceResult<AiCoachTurnResponseDto>.Invalid(
                completion.Error ?? "AI 调用失败，未生成回复。");
        }

        var assistant = new AiCoachMessageEntity
        {
            AuthUserId = userId,
            AiCoachSessionId = session.Id,
            Sequence = userMessage.Sequence + 1,
            Author = "assistant",
            Content = ToDisplayText(completion.Content, appendix),
            CreatedAt = DateTime.Now,
            Status = "completed",
            PromptTokens = completion.PromptTokens,
            CompletionTokens = completion.CompletionTokens,
            ContextJson = JsonSerializer.Serialize(built.Report, Json),
        };
        db.AiCoachMessages.Add(assistant);
        userMessage.Status = "completed";
        userMessage.ProcessingStartedAt = null;
        configured.TotalPromptTokens += completion.PromptTokens ?? 0;
        configured.TotalCompletionTokens += completion.CompletionTokens ?? 0;
        configured.UpdatedAt = DateTime.Now;
        session.MessageCount = userMessage.Sequence + 1;
        session.LastMessageAt = DateTime.Now;
        session.UpdatedAt = DateTime.Now;
        await db.SaveChangesAsync(ct);
        return ServiceResult<AiCoachTurnResponseDto>.Success(BuildTurn(userMessage, assistant, role));
    }

    private async Task MarkMessageFailedAsync(AiCoachMessageEntity message, CancellationToken ct)
    {
        message.Status = "failed";
        message.ProcessingStartedAt = null;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Could not mark AI teaching message {MessageId} as failed", message.Id);
        }
    }

    public async Task<ServiceResult> ArchiveSessionAsync(int userId, int sessionId)
    {
        var session = await db.AiCoachSessions.FirstOrDefaultAsync(
            s => s.AuthUserId == userId && s.Id == sessionId);
        if (session is null) return ServiceResult.NotFound();
        if (session.ArchivedAt is null)
        {
            session.ArchivedAt = DateTime.Now;
            session.UpdatedAt = DateTime.Now;
            await db.SaveChangesAsync();
        }
        return ServiceResult.Success();
    }

    public async Task<ServiceResult<AiTeachingSummaryDto>> SaveFeedbackAsync(
        int userId, int sessionId, AiTeachingFeedbackRequestDto dto, CancellationToken ct) =>
        await FinishCoreAsync(userId, sessionId, dto.Feedback, dto.Note, dto.TaskKey, includeAiInference: false, ct);

    public async Task<ServiceResult<AiTeachingSummaryDto>> FinishSessionAsync(
        int userId, int sessionId, FinishAiCoachSessionRequestDto dto, CancellationToken ct) =>
        await FinishCoreAsync(userId, sessionId, dto.Feedback, dto.Note, dto.TaskKey, dto.IncludeAiInference, ct);

    public async Task<List<AiTeachingSummaryDto>> ListSummariesAsync(int userId, string? subjectId, int limit)
    {
        var query = db.AiTeachingSummaries.AsNoTracking().Where(s => s.AuthUserId == userId);
        if (!string.IsNullOrWhiteSpace(subjectId)) query = query.Where(s => s.SubjectId == subjectId.Trim());
        var rows = await query.OrderByDescending(s => s.CreatedAt)
            .Take(Math.Clamp(limit, 1, 50)).ToListAsync();
        return rows.Select(ToSummaryDto).ToList();
    }

    // ── head coach schedule turn: reuse the V5.2 preview/apply flow unchanged ──────────────
    private async Task<ServiceResult<AiCoachTurnResponseDto>> ScheduleTurnAsync(
        int userId, AiCoachSessionEntity session, AiCoachRole role,
        AiCoachMessageEntity userMessage, string content, bool enforceFixedSlotPolicy, CancellationToken ct)
    {
        var result = await coach.CoachAsync(userId, new AiCoachRequestDto
        {
            Message = content,
            RequestSchedule = true,
            EnforceFixedSlotPolicy = enforceFixedSlotPolicy,
        });
        if (result.Outcome != ServiceOutcome.Success || result.Value is null)
        {
            await MarkMessageFailedAsync(userMessage, ct);
            return result.Outcome switch
            {
                ServiceOutcome.Forbidden => ServiceResult<AiCoachTurnResponseDto>.Forbidden(result.Error ?? "ai-unavailable"),
                ServiceOutcome.NotFound => ServiceResult<AiCoachTurnResponseDto>.NotFound(),
                _ => ServiceResult<AiCoachTurnResponseDto>.Invalid(result.Error ?? "AI 调用失败，未写入任何内容。"),
            };
        }

        var value = result.Value;
        var report = new AiContextReportDto
        {
            InputBudgetTokens = options.Value.SchedulingInputTokenBudget,
            OutputMaxTokens = options.Value.OutputMaxTokens,
            EstimatedInputTokens = value.PromptTokens ?? 0,
            HistoryMessagesIncluded = 0,
            HistoryMessagesOmitted = 0,
            Sections = [new AiContextSectionDto { Name = "schedulingContext", Kept = true, Detail = "V5.2 排课上下文（复用既有预览/确认流程）" }],
        };
        var assistant = new AiCoachMessageEntity
        {
            AuthUserId = userId,
            AiCoachSessionId = session.Id,
            Sequence = userMessage.Sequence + 1,
            Author = "assistant",
            Content = ToDisplayText(value.Reply),
            CreatedAt = DateTime.Now,
            Status = "completed",
            PromptTokens = value.PromptTokens,
            CompletionTokens = value.CompletionTokens,
            ContextJson = JsonSerializer.Serialize(report, Json),
            ProposalJson = value.Proposal is null ? null : JsonSerializer.Serialize(value.Proposal, Json),
            MasteryJson = value.MasterySuggestions.Count == 0 ? null : JsonSerializer.Serialize(value.MasterySuggestions, Json),
        };
        db.AiCoachMessages.Add(assistant);
        userMessage.Status = "completed";
        userMessage.ProcessingStartedAt = null;
        session.MessageCount = userMessage.Sequence + 1;
        session.LastMessageAt = DateTime.Now;
        session.UpdatedAt = DateTime.Now;
        await db.SaveChangesAsync(ct);
        return ServiceResult<AiCoachTurnResponseDto>.Success(BuildTurn(userMessage, assistant, role));
    }

    private async Task<ServiceResult<AiTeachingSummaryDto>> FinishCoreAsync(
        int userId, int sessionId, string feedback, string? note, string? taskKey, bool includeAiInference, CancellationToken ct)
    {
        var feedbackValue = (feedback ?? "").Trim();
        if (!AiTeachingFeedback.IsValid(feedbackValue))
            return ServiceResult<AiTeachingSummaryDto>.Invalid("反馈必须是 mastered、shaky 或 not_understood。");
        var session = await db.AiCoachSessions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.AuthUserId == userId && s.Id == sessionId, ct);
        if (session is null) return ServiceResult<AiTeachingSummaryDto>.NotFound();
        var role = AiCoachRoleCatalog.Find(session.RoleId);
        var resolvedTaskKey = (taskKey ?? session.TaskKey ?? "").Trim();
        var idempotencyKey = $"{session.Id}:{resolvedTaskKey}";

        var transcript = await db.AiCoachMessages.AsNoTracking()
            .Where(m => m.AuthUserId == userId && m.AiCoachSessionId == session.Id)
            .OrderByDescending(m => m.Sequence).Take(30).ToListAsync(ct);
        transcript.Reverse();
        var latestMessageId = transcript.Count == 0 ? (int?)null : transcript.Max(m => m.Id);
        var studentQuestions = transcript.Where(m => m.Author == "user")
            .TakeLast(5).Select(m => Truncate(m.Content, 300)).ToList();
        var evidence = transcript.TakeLast(10).Select(m => $"message:{m.Id}").ToList();
        if (resolvedTaskKey.Length > 0) evidence.Add($"task:{resolvedTaskKey}");

        var existing = await db.AiTeachingSummaries
            .FirstOrDefaultAsync(s => s.AuthUserId == userId && s.IdempotencyKey == idempotencyKey, ct);
        var now = DateTime.Now;
        var leaseCutoff = now.AddMinutes(-Math.Max(1, options.Value.ProcessingLeaseMinutes));
        if (existing is { Source: "processing" } && existing.UpdatedAt > leaseCutoff)
            return ServiceResult<AiTeachingSummaryDto>.Invalid("摘要正在生成，请稍候再试。");

        var hasNewEvidence = latestMessageId is int latest && (existing?.LastSummarizedMessageId ?? 0) < latest;
        var needsAi = includeAiInference && (existing is null
            || existing.Source == "processing"
            || (existing.Source == "fallback"
                && (existing.AiGenerationAttemptedAt is null || hasNewEvidence))
            || (existing.Source != "processing" && hasNewEvidence));

        if (!needsAi)
        {
            if (existing is null)
            {
                var created = NewSummary(
                    userId, session, role, idempotencyKey, resolvedTaskKey, transcript, studentQuestions,
                    evidence, feedbackValue, note, "fallback", latestMessageId, null, now);
                db.AiTeachingSummaries.Add(created);
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException)
                {
                    var raced = await db.AiTeachingSummaries.AsNoTracking()
                        .FirstOrDefaultAsync(s => s.AuthUserId == userId && s.IdempotencyKey == idempotencyKey, ct);
                    if (raced is not null) return ServiceResult<AiTeachingSummaryDto>.Success(ToSummaryDto(raced));
                    return ServiceResult<AiTeachingSummaryDto>.Invalid("保存摘要失败，请重试。");
                }
                return ServiceResult<AiTeachingSummaryDto>.Success(ToSummaryDto(created));
            }
            existing.StudentFeedback = feedbackValue;
            existing.StudentNote = Truncate(note, 1000);
            existing.StudentQuestionsJson = JsonSerializer.Serialize(studentQuestions, Json);
            existing.EvidenceJson = JsonSerializer.Serialize(evidence, Json);
            if (existing.Source == "processing") existing.Source = "fallback";
            existing.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
            return ServiceResult<AiTeachingSummaryDto>.Success(ToSummaryDto(existing));
        }

        AiTeachingSummaryEntity summary;
        if (existing is null)
        {
            summary = NewSummary(
                userId, session, role, idempotencyKey, resolvedTaskKey, transcript, studentQuestions,
                evidence, feedbackValue, note, "processing", null, null, now);
            db.AiTeachingSummaries.Add(summary);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                db.Entry(summary).State = EntityState.Detached;
                existing = await db.AiTeachingSummaries.AsNoTracking()
                    .FirstOrDefaultAsync(s => s.AuthUserId == userId && s.IdempotencyKey == idempotencyKey, ct);
                if (existing is null) return ServiceResult<AiTeachingSummaryDto>.Invalid("保存摘要失败，请重试。");
                if (existing.Source == "processing" && existing.UpdatedAt > leaseCutoff)
                    return ServiceResult<AiTeachingSummaryDto>.Invalid("摘要正在生成，请稍候再试。");
                // The competing request may already have completed while we were inserting: only
                // claim and call again when there is actually new evidence (or an un-attempted
                // fallback), otherwise return the summary it produced without a second call.
                var hasNewEvidenceNow = latestMessageId is int latestNow
                                        && (existing.LastSummarizedMessageId ?? 0) < latestNow;
                var needsAiNow = includeAiInference && (existing.Source == "fallback"
                    ? (existing.AiGenerationAttemptedAt is null || hasNewEvidenceNow)
                    : (existing.Source != "processing" && hasNewEvidenceNow));
                if (!needsAiNow)
                {
                    existing.StudentFeedback = feedbackValue;
                    existing.StudentNote = Truncate(note, 1000);
                    existing.StudentQuestionsJson = JsonSerializer.Serialize(studentQuestions, Json);
                    existing.EvidenceJson = JsonSerializer.Serialize(evidence, Json);
                    existing.UpdatedAt = now;
                    db.AiTeachingSummaries.Update(existing);
                    await db.SaveChangesAsync(ct);
                    return ServiceResult<AiTeachingSummaryDto>.Success(ToSummaryDto(existing));
                }
                if (!await TryClaimSummaryAsync(existing.Id, leaseCutoff, now, userIsolation: userId, ct))
                    return ServiceResult<AiTeachingSummaryDto>.Invalid("摘要正在生成，请稍候再试。");
                summary = await db.AiTeachingSummaries.FirstAsync(s => s.Id == existing.Id, ct);
            }
        }
        else
        {
            if (!await TryClaimSummaryAsync(existing.Id, leaseCutoff, now, userIsolation: userId, ct))
                return ServiceResult<AiTeachingSummaryDto>.Invalid("摘要正在生成，请稍候再试。");
            summary = await db.AiTeachingSummaries.FirstAsync(s => s.Id == existing.Id, ct);
        }

        summary.RoleId = session.RoleId;
        summary.SubjectId = role?.SubjectId ?? "";
        summary.TaskKey = resolvedTaskKey.Length > 0 ? resolvedTaskKey : null;
        summary.StudentQuestionsJson = JsonSerializer.Serialize(studentQuestions, Json);
        summary.StudentFeedback = feedbackValue;
        summary.StudentNote = Truncate(note, 1000);
        summary.EvidenceJson = JsonSerializer.Serialize(evidence, Json);
        summary.UpdatedAt = now;

        var weakPoints = new List<string>();
        var recommendations = new List<string>();
        var source = "fallback";
        var model = "";
        if (includeAiInference)
        {
            summary.AiGenerationAttemptedAt = now;
            var (endpoint, apiKey, _) = await TryLoadGatewayAsync(userId, ct);
            if (endpoint is not null && apiKey is not null)
            {
                var transcriptText = string.Join("\n", transcript.Select(m =>
                    $"{(m.Author == "user" ? "学生" : "老师")}：{Truncate(m.Content, 700)}"));
                var budgetChars = Math.Max(
                    800,
                    (int)(Math.Max(1000, options.Value.SummaryInputTokenBudget) * Math.Max(1.0, options.Value.CharsPerToken))
                    - AiCoachRoleCatalog.SummaryPrompt.Length - 500);
                var payload = JsonSerializer.Serialize(new
                {
                    role = role?.Name,
                    subject = role?.SubjectId,
                    topic = session.Topic,
                    taskKey = resolvedTaskKey,
                    studentFeedback = feedbackValue,
                    studentNote = Truncate(note, 500),
                    transcript = Truncate(transcriptText, budgetChars),
                }, Json);
                if (payload.Length + AiCoachRoleCatalog.SummaryPrompt.Length > options.Value.MaxRequestChars)
                {
                    logger.LogInformation("Summary request for session {SessionId} exceeded the request size limit", session.Id);
                }
                else
                {
                    var completion = await client.CompleteAsync(
                        endpoint.BaseUrl, apiKey, endpoint.Model, Math.Min(endpoint.TimeoutSeconds, 60),
                        [new AiChatMessage("system", AiCoachRoleCatalog.SummaryPrompt), new AiChatMessage("user", payload)],
                        maxTokens: 600, temperature: 0.2, ct);
                    if (completion.Ok)
                    {
                        var parsed = ParseSummary(completion.Content ?? "");
                        if (parsed is not null)
                        {
                            weakPoints = parsed.WeakPoints
                                .Select(v => AiUserFacingText.Clean(v))
                                .Where(v => v.Length > 0).ToList();
                            recommendations = parsed.Recommendations
                                .Select(v => AiUserFacingText.Clean(v))
                                .Where(v => v.Length > 0).ToList();
                            if (parsed.Topic.Length > 0)
                                summary.Topic = Truncate(AiUserFacingText.Clean(parsed.Topic), 200);
                            source = "ai";
                            model = completion.Model;
                            endpoint.TotalPromptTokens += completion.PromptTokens ?? 0;
                            endpoint.TotalCompletionTokens += completion.CompletionTokens ?? 0;
                            endpoint.UpdatedAt = DateTime.Now;
                        }
                    }
                    else
                    {
                        logger.LogInformation("Summary call failed for session {SessionId}: {Error}", session.Id, completion.Error);
                    }
                }
            }
        }
        summary.AiWeakPointsJson = JsonSerializer.Serialize(weakPoints, Json);
        summary.AiRecommendationsJson = JsonSerializer.Serialize(recommendations, Json);
        summary.Source = source;
        summary.Model = model;
        summary.LastSummarizedMessageId = latestMessageId;
        summary.UpdatedAt = DateTime.Now;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Summary raced for session {SessionId}", session.Id);
            var raced = await db.AiTeachingSummaries.AsNoTracking()
                .FirstOrDefaultAsync(s => s.AuthUserId == userId && s.IdempotencyKey == idempotencyKey, ct);
            if (raced is null) return ServiceResult<AiTeachingSummaryDto>.Invalid("保存摘要失败，请重试。");
            summary = raced;
        }
        return ServiceResult<AiTeachingSummaryDto>.Success(ToSummaryDto(summary));
    }

    private async Task<bool> TryClaimSummaryAsync(
        int id, DateTime leaseCutoff, DateTime now, int userIsolation, CancellationToken ct) =>
        await db.AiTeachingSummaries
            .Where(s => s.Id == id && s.AuthUserId == userIsolation
                        && (s.Source != "processing" || s.UpdatedAt < leaseCutoff))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.Source, "processing")
                .SetProperty(s => s.UpdatedAt, now), ct) == 1;

    private AiTeachingSummaryEntity NewSummary(
        int userId, AiCoachSessionEntity session, AiCoachRole? role, string idempotencyKey,
        string taskKey, List<AiCoachMessageEntity> transcript, List<string> studentQuestions,
        List<string> evidence, string feedback, string? note, string source,
        int? lastSummarizedMessageId, DateTime? attemptedAt, DateTime now) => new()
        {
            AuthUserId = userId,
            AiCoachSessionId = session.Id,
            IdempotencyKey = idempotencyKey,
            RoleId = session.RoleId,
            SubjectId = role?.SubjectId ?? "",
            TaskKey = taskKey.Length > 0 ? taskKey : null,
            Topic = session.Topic,
            StudentQuestionsJson = JsonSerializer.Serialize(studentQuestions, Json),
            StudentFeedback = feedback,
            StudentNote = Truncate(note, 1000),
            AiWeakPointsJson = "[]",
            AiRecommendationsJson = "[]",
            EvidenceJson = JsonSerializer.Serialize(evidence, Json),
            Source = source,
            Model = "",
            LastSummarizedMessageId = lastSummarizedMessageId,
            AiGenerationAttemptedAt = attemptedAt,
            CreatedAt = now,
            UpdatedAt = now,
        };

    private sealed record ParsedSummary(string Topic, List<string> WeakPoints, List<string> Recommendations);

    private static ParsedSummary? ParseSummary(string content)
    {
        var text = content.Trim();
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            var root = doc.RootElement;
            var topic = root.TryGetProperty("topic", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
            var weak = ReadStringArray(root, "weakPoints");
            var rec = ReadStringArray(root, "recommendations");
            return new ParsedSummary(topic, weak, rec);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<string> ReadStringArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array) return [];
        return value.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => Truncate(e.GetString(), 200))
            .Where(v => v.Length > 0)
            .Take(5)
            .ToList();
    }

    // ── persistence helpers ──────────────────────────────────────────────────────────────
    private async Task<(AiEndpointEntity? Endpoint, string? ApiKey, string? Forbidden)> TryLoadGatewayAsync(int userId, CancellationToken ct)
    {
        var endpoint = await db.AiEndpoints.FirstOrDefaultAsync(e => e.AuthUserId == userId, ct);
        if (endpoint is null || string.IsNullOrEmpty(endpoint.ProtectedApiKey)) return (null, null, "ai-key-missing");
        if (endpoint.ConsentGivenAt is null) return (null, null, "ai-consent-required");
        if (!endpoint.Enabled) return (null, null, "ai-disabled");
        var apiKey = await secrets.UnprotectAsync(endpoint.ProtectedApiKey);
        return string.IsNullOrEmpty(apiKey) ? (null, null, "ai-key-unreadable") : (endpoint, apiKey, null);
    }

    // ── DTO mapping ──────────────────────────────────────────────────────────────────────
    private static AiCoachSessionDto ToSessionDto(AiCoachSessionEntity s, bool hasSummary) => new()
    {
        Id = s.Id,
        RoleId = s.RoleId,
        RoleName = AiCoachRoleCatalog.Find(s.RoleId)?.Name ?? s.RoleId,
        SubjectId = AiCoachRoleCatalog.Find(s.RoleId)?.SubjectId ?? "",
        Title = s.Title,
        TaskKey = s.TaskKey,
        CalendarSessionId = s.CalendarSessionId,
        Topic = s.Topic,
        CreatedAt = s.CreatedAt,
        UpdatedAt = s.UpdatedAt,
        LastMessageAt = s.LastMessageAt,
        MessageCount = s.MessageCount,
        Archived = s.ArchivedAt is not null,
        HasSummary = hasSummary,
    };

    private static ScheduleProposalDto? ToProposalDto(
        string? json, IReadOnlyDictionary<int, string>? statuses = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        var proposal = SafeDeserialize<ScheduleProposalDto>(json);
        if (proposal is null) return null;
        if (statuses is not null && statuses.TryGetValue(proposal.ChangeSetId, out var status))
        {
            proposal.Status = status;
            if (!string.Equals(status, "draft", StringComparison.Ordinal)) proposal.CanApply = false;
        }
        return proposal;
    }

    private static AiCoachMessageDto ToMessageDto(
        AiCoachMessageEntity m, IReadOnlyDictionary<int, string>? proposalStatuses = null) => new()
    {
        Id = m.Id,
        Author = m.Author,
        Content = m.Content,
        CreatedAt = m.CreatedAt,
        Status = m.Status,
        ClientMessageId = m.ClientMessageId,
        PromptTokens = m.PromptTokens,
        CompletionTokens = m.CompletionTokens,
        Context = string.IsNullOrWhiteSpace(m.ContextJson)
            ? null
            : SafeDeserialize<AiContextReportDto>(m.ContextJson),
        Proposal = ToProposalDto(m.ProposalJson, proposalStatuses),
    };

    private static AiTeachingSummaryDto ToSummaryDto(AiTeachingSummaryEntity s) => new()
    {
        Id = s.Id,
        SessionId = s.AiCoachSessionId,
        RoleId = s.RoleId,
        SubjectId = s.SubjectId,
        TaskKey = s.TaskKey,
        Topic = s.Topic,
        StudentQuestions = SafeDeserialize<List<string>>(s.StudentQuestionsJson) ?? [],
        StudentFeedback = s.StudentFeedback,
        StudentNote = s.StudentNote,
        AiWeakPoints = SafeDeserialize<List<string>>(s.AiWeakPointsJson) ?? [],
        AiRecommendations = SafeDeserialize<List<string>>(s.AiRecommendationsJson) ?? [],
        Evidence = SafeDeserialize<List<string>>(s.EvidenceJson) ?? [],
        Source = s.Source,
        Model = s.Model,
        LastSummarizedMessageId = s.LastSummarizedMessageId,
        CreatedAt = s.CreatedAt,
        UpdatedAt = s.UpdatedAt,
    };

    private static AiCoachTurnResponseDto BuildTurn(
        AiCoachMessageEntity userMessage, AiCoachMessageEntity assistant, AiCoachRole role) => new()
        {
            UserMessage = ToMessageDto(userMessage),
            AssistantMessage = ToMessageDto(assistant),
            Model = "",
            PromptTokens = assistant.PromptTokens,
            CompletionTokens = assistant.CompletionTokens,
            Context = string.IsNullOrWhiteSpace(assistant.ContextJson)
            ? new AiContextReportDto()
            : SafeDeserialize<AiContextReportDto>(assistant.ContextJson) ?? new AiContextReportDto(),
        Proposal = ToProposalDto(assistant.ProposalJson),
        MasterySuggestions = string.IsNullOrWhiteSpace(assistant.MasteryJson)
            ? []
            : SafeDeserialize<List<AiMasterySuggestionDto>>(assistant.MasteryJson) ?? [],
            Parsed = true,
        };

    private static T? SafeDeserialize<T>(string json)
    {
        try { return JsonSerializer.Deserialize<T>(json, Json); }
        catch (JsonException) { return default; }
    }

    private static string Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";

    private static DateTime StartOfIsoWeek(DateTime date)
    {
        var diff = ((int)date.DayOfWeek + 6) % 7;
        return date.Date.AddDays(-diff);
    }

    /// <summary>Model text → the stored, student-visible message: internal codes removed, and an
    /// explicit note when a schedule request was answered as a normal consultation.</summary>
    private static string ToDisplayText(string? raw, string? appendix = null)
    {
        var cleaned = AiUserFacingText.Clean(raw);
        if (cleaned.Length == 0) cleaned = "模型这次没有返回可显示的文字，请重试。";
        return string.IsNullOrWhiteSpace(appendix) ? cleaned : cleaned + "\n\n" + appendix;
    }
}
