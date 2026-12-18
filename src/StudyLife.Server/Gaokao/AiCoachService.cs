// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Gaokao;

public interface IAiCoachService
{
    Task<AiSettingsDto> GetSettingsAsync(int userId);
    Task<ServiceResult<AiSettingsDto>> SaveSettingsAsync(int userId, AiSettingsUpdateDto dto);
    Task<AiTestResultDto> TestAsync(int userId);
    Task<ServiceResult<AiCoachResponseDto>> CoachAsync(int userId, AiCoachRequestDto dto);
    Task<ServiceResult<ScheduleProposalDto>> GetProposalAsync(int userId, int changeSetId);
    Task<ServiceResult<ScheduleApplyResultDto>> ApplyAsync(int userId, int changeSetId, bool confirmShortWeek = false);
    Task<ServiceResult<ScheduleRollbackResultDto>> RollbackAsync(int userId, int changeSetId);
    /// <summary>Retires a still-unconfirmed schedule draft without touching any calendar row or
    /// study record. Used when a newer policy makes earlier suggestions obsolete.</summary>
    Task<ServiceResult> DiscardDraftAsync(int userId, int changeSetId);
    Task<List<ScheduleChangeSetDto>> ListChangesAsync(int userId);
}

/// <summary>
/// AI 学习教练: reads the current plan/progress, asks the user's OpenAI-compatible provider for a
/// reply plus an optional structured schedule proposal, validates every proposal deterministically
/// (<see cref="AiScheduleValidator"/>), then waits for explicit confirmation before writing.
///
/// Hard rules (PROJECT_MASTER.md §5/§6):
/// - the model output is data, never a command: nothing is written from the model response alone;
/// - an API failure or non-JSON answer writes nothing;
/// - mastery is only ever suggested, never applied automatically;
/// - applied tasks are real calendar entries created through ISessionService (same validation,
///   webhook and history bookkeeping as a manually created session) and are also written as V5
///   launch tasks so the home card, /today and the calendar agree (they read different tables);
/// - rollback only removes tasks nobody has studied yet.
///
/// V5.1: the request is built from the *effective* plan (<see cref="EffectivePlanPolicy"/>: 14:30
/// anchor, 22:30 ceiling, 240-minute normal day, V5 teachers and rolling December targets) and from
/// the real V5 execution records (actual minutes, independent correct/total, raw score, blocker and
/// video resume point). Before this, the coach only saw the V1 weekly chapters and generic session
/// rows, so it could not tell "2 of 8 correct, video half watched" from "not started".
/// </summary>
public sealed partial class AiCoachService : IAiCoachService
{
    private const string DefaultBaseUrl = "https://api.deepseek.com/v1";
    private const string DefaultModel = "deepseek-chat";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly StudyLifeDb db;
    private readonly SecretBox secrets;
    private readonly AiProviderClient client;
    private readonly AiScheduleValidator validator;
    private readonly ISessionService sessions;
    private readonly IStudyResourceService resources;
    private readonly ILogger<AiCoachService> logger;
    private readonly AiContextOptions contextOptions;

    public AiCoachService(
        StudyLifeDb db,
        SecretBox secrets,
        AiProviderClient client,
        AiScheduleValidator validator,
        ISessionService sessions,
        IStudyResourceService resources,
        ILogger<AiCoachService> logger,
        IOptions<AiContextOptions>? contextOptions = null)
    {
        this.db = db;
        this.secrets = secrets;
        this.client = client;
        this.validator = validator;
        this.sessions = sessions;
        this.resources = resources;
        this.logger = logger;
        this.contextOptions = contextOptions?.Value ?? new AiContextOptions();
    }

    /// <summary>Launch task keys the app created (V5 import or a confirmed AI change set). Anything
    /// else is a hand-made session and is never adjusted by a suggestion.</summary>
    private static bool IsAppGeneratedTaskKey(string? taskKey) =>
        taskKey is { Length: > 0 } && (taskKey.StartsWith("v4-launch-", StringComparison.Ordinal)
                                       || taskKey.StartsWith("ai-", StringComparison.Ordinal));

    public async Task<ServiceResult<AiCoachResponseDto>> CoachAsync(int userId, AiCoachRequestDto request)
    {
        var message = (request.Message ?? "").Trim();
        if (message.Length is 0 or > 4000)
            return ServiceResult<AiCoachResponseDto>.Invalid("问题不能为空且不超过 4000 字。");

        var endpoint = await db.AiEndpoints.FirstOrDefaultAsync(e => e.AuthUserId == userId);
        if (endpoint is null || string.IsNullOrEmpty(endpoint.ProtectedApiKey))
            return ServiceResult<AiCoachResponseDto>.Forbidden("ai-key-missing");
        if (endpoint.ConsentGivenAt is null)
            return ServiceResult<AiCoachResponseDto>.Forbidden("ai-consent-required");
        if (!endpoint.Enabled)
            return ServiceResult<AiCoachResponseDto>.Forbidden("ai-disabled");
        var apiKey = await secrets.UnprotectAsync(endpoint.ProtectedApiKey);
        if (string.IsNullOrEmpty(apiKey))
            return ServiceResult<AiCoachResponseDto>.Forbidden("ai-key-unreadable");

        var policy = await EffectivePlanPolicy.LoadForUserAsync(db, userId);
        var context = await BuildContextAsync(userId, policy);
        var systemPrompt = BuildSystemPrompt(policy);
        // This endpoint is a direct API call: RequestSchedule=true IS the explicit request. The
        // chat path (AiTeachingService) additionally checks the message, because its composer
        // switch can stay on across ordinary questions.
        var scheduleRequested = request.RequestSchedule;
        var promptTokens = AiContextOptions.EstimateTokens(systemPrompt, contextOptions.CharsPerToken);
        var questionTokens = AiContextOptions.EstimateTokens(message, contextOptions.CharsPerToken);
        var contextBudget = Math.Max(800, contextOptions.SchedulingInputTokenBudget - promptTokens - questionTokens - 512);
        if (!AiRequestBudget.TryTrimSchedulingContext(
                context, contextBudget, contextOptions.CharsPerToken, out var trimmedContext, out var contextTokens))
        {
            return ServiceResult<AiCoachResponseDto>.Invalid(
                "本次排课需要的学习数据超过输入预算，已停止调用模型；请缩小范围（例如只排一天）后重试。");
        }
        context = trimmedContext;
        if (systemPrompt.Length + context.Length + message.Length > contextOptions.MaxRequestChars)
            return ServiceResult<AiCoachResponseDto>.Invalid("本次排课请求超过大小上限，未调用模型；请缩小范围后重试。");
        logger.LogInformation("Scheduling context for user {UserId}: {Tokens} estimated input tokens (budget {Budget})",
            userId, promptTokens + questionTokens + contextTokens, contextOptions.SchedulingInputTokenBudget);
        var messages = new List<AiChatMessage>
        {
            new("system", systemPrompt),
            new("user", $"当前学习数据（JSON）：\n{context}\n\n用户问题：{message}"
                        + (scheduleRequested
                            ? "\n\n学生明确要求调整课表：请给出具体的排课建议（sessions 至少一条），并说明为什么这样排。"
                            : "\n\n学生只是提问或咨询：不要生成排课建议，sessions 用空数组，直接回答。")),
        };

        var completion = await client.CompleteAsync(
            endpoint.BaseUrl, apiKey, endpoint.Model, endpoint.TimeoutSeconds,
            // A complete seven-day proposal (three to four tasks per day, each with steps and
            // acceptance criteria) needs more headroom than a single-day adjustment. DeepSeek's
            // chat models accept 8K output; the cap only bounds the response, it is not a target.
            messages, maxTokens: 8192, temperature: 0.3, CancellationToken.None);

        if (!completion.Ok)
            return ServiceResult<AiCoachResponseDto>.Invalid(completion.Error ?? "AI 调用失败，未写入任何内容。");

        endpoint.TotalPromptTokens += completion.PromptTokens ?? 0;
        endpoint.TotalCompletionTokens += completion.CompletionTokens ?? 0;
        endpoint.UpdatedAt = DateTime.Now;
        await db.SaveChangesAsync();

            var parsed = ParseAnswer(completion.Content ?? "", request.EnforceFixedSlotPolicy);
        var response = new AiCoachResponseDto
        {
            Reply = AiUserFacingText.Clean(parsed.Reply),
            Model = completion.Model,
            PromptTokens = completion.PromptTokens,
            CompletionTokens = completion.CompletionTokens,
            Parsed = parsed.IsJson,
            MasterySuggestions = parsed.Mastery,
        };

        // A JSON-only answer that was cut off by max_tokens parses as garbage. Say so instead of
        // showing the user a half sentence, and never turn it into a proposal.
        if (!parsed.IsJson && (completion.FinishReason == "length"
                               || (completion.Content ?? "").TrimStart().StartsWith('{')))
        {
            response.Reply = completion.FinishReason == "length"
                ? "模型这次输出达到了长度上限被截断，因此没有生成可确认的排课建议。可以让我“一次只排一天”，或减少任务条数后重试。"
                : "模型这次返回的不是完整 JSON，本次没有生成可确认的排课建议。可以让我一次只排一天后重试。";
            logger.LogInformation("AI answer for user {UserId} was not usable JSON (finishReason {FinishReason})",
                userId, completion.FinishReason ?? "unknown");
        }

        if (scheduleRequested && parsed.IsJson && parsed.Sessions.Count > 0)
        {
            var profile = await db.PlanProfiles.AsNoTracking()
                .Where(p => p.AuthUserId == userId && p.Status == "active").OrderByDescending(p => p.Id).FirstOrDefaultAsync();
            if (profile is null)
            {
                response.Reply += "\n\n（尚未导入学习计划，无法校验排课；请先在“备考方案”中导入。）";
                return ServiceResult<AiCoachResponseDto>.Success(response);
            }
            var validation = await validator.ValidateAsync(userId, profile.Id, parsed.Sessions);
            var summary = AiUserFacingText.Clean(parsed.Summary);
            var modelWarnings = parsed.Warnings
                .Select(w => AiUserFacingText.Clean(w))
                .Where(w => w.Length > 0).ToList();
            foreach (var item in validation.Items)
            {
                item.Topic = AiUserFacingText.Clean(item.Topic);
                item.Instructions = AiUserFacingText.Clean(item.Instructions);
                item.Acceptance = AiUserFacingText.Clean(item.Acceptance);
                item.Reason = AiUserFacingText.Clean(item.Reason);
            }
            var proposal = new ScheduleProposalDto
            {
                Title = summary.Length > 0 ? Truncate(summary, 200) : $"AI 排课建议（{DateTime.Today:MM-dd}）",
                Summary = summary,
                RequestText = AiUserFacingText.Clean(message),
                Model = completion.Model,
                Items = validation.Items.OrderBy(i => i.Start).ToList(),
                Conflicts = validation.Conflicts,
                Warnings = modelWarnings.Concat(validation.Warnings).Distinct().ToList(),
                CanApply = validation.Items.Any(i => i.Valid),
                WeeklyBudgets = validation.WeeklyBudgets,
                DayLoads = validation.DayLoads,
                RequiresBudgetConfirmation = validation.WeeklyBudgets.Any(b => b.RequiresConfirmation),
            };
            var changeSet = new AiChangeSetEntity
            {
                AuthUserId = userId,
                Kind = "schedule",
                Status = "draft",
                Title = Truncate(proposal.Title, 200),
                RequestText = message,
                Model = completion.Model,
                PayloadJson = JsonSerializer.Serialize(proposal, Json),
                ValidationJson = JsonSerializer.Serialize(new { validation.Conflicts, validation.Warnings }, Json),
                PromptTokens = completion.PromptTokens,
                CompletionTokens = completion.CompletionTokens,
                CreatedAt = DateTime.Now,
            };
            db.AiChangeSets.Add(changeSet);
            await db.SaveChangesAsync();
            proposal.ChangeSetId = changeSet.Id;
            changeSet.PayloadJson = JsonSerializer.Serialize(proposal, Json);
            await db.SaveChangesAsync();
            response.Proposal = proposal;
        }

        return ServiceResult<AiCoachResponseDto>.Success(response);
    }

    // ── Model output parsing (untrusted data) ──────────────────────────────

    private sealed record ParsedAnswer(
        bool IsJson,
        string Reply,
        List<ScheduleProposalItemDto> Sessions,
        List<AiMasterySuggestionDto> Mastery,
        string Summary,
        List<string> Warnings);

    private static ParsedAnswer ParseAnswer(string content, bool enforceFixedSlotPolicy = false)
    {
        var text = content.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstLine = text.IndexOf('\n');
            var lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (firstLine > 0 && lastFence > firstLine)
                text = text[(firstLine + 1)..lastFence].Trim();
        }
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
            return new ParsedAnswer(false, content.Trim(), [], [], "", []);

        try
        {
            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            var root = doc.RootElement;
            var reply = root.TryGetProperty("reply", out var r) && r.ValueKind == JsonValueKind.String
                ? r.GetString() ?? "" : "";
            var summary = root.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String
                ? s.GetString() ?? "" : "";
            var warnings = new List<string>();
            if (root.TryGetProperty("warnings", out var w) && w.ValueKind == JsonValueKind.Array)
                warnings.AddRange(w.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!).Where(v => !string.IsNullOrWhiteSpace(v)));

            var sessions = new List<ScheduleProposalItemDto>();
            if (root.TryGetProperty("sessions", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var item in list.EnumerateArray())
                {
                    index++;
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var date = GetString(item, "date");
                    var startTime = GetString(item, "start");
                    var minutes = GetInt(item, "minutes") ?? 0;
                    var dto = new ScheduleProposalItemDto
                    {
                        TempId = $"ai-{index}",
                        CourseName = GetString(item, "course") ?? GetString(item, "courseName") ?? "",
                        SubjectId = GetString(item, "subject") ?? GetString(item, "subjectId") ?? "",
                        Topic = GetString(item, "topic"),
                        TaskType = GetString(item, "taskType") ?? "",
                        Instructions = GetString(item, "instructions") ?? GetString(item, "steps"),
                        Acceptance = GetString(item, "acceptance"),
                        Minutes = minutes,
                        Resources = ParseResources(item),
                        MappingKeys = ParseStringList(item, "mappingKeys", "mappings"),
                        Action = NormalizeAction(GetString(item, "action")),
                        TargetTaskKey = GetKeyRef(item, "targetKey") ?? GetKeyRef(item, "replace")
                                        ?? GetKeyRef(item, "defer") ?? GetKeyRef(item, "move"),
                        TargetSessionId = GetInt(item, "targetSessionId") ?? GetInt(item, "sessionId"),
                        Reason = GetString(item, "reason") ?? GetString(item, "why") ?? "",
                        StrictSlotPolicy = enforceFixedSlotPolicy,
                    };
                    if (DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                        && TimeOnly.TryParseExact(startTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                    {
                        dto.Start = day.ToDateTime(time);
                        dto.End = dto.Start.AddMinutes(minutes);
                    }
                    sessions.Add(dto);
                }
            }

            var mastery = new List<AiMasterySuggestionDto>();
            if (root.TryGetProperty("mastery", out var masteryList) && masteryList.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in masteryList.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var level = NormalizeLevel(GetString(item, "level"));
                    if (level is null) continue;
                    mastery.Add(new AiMasterySuggestionDto
                    {
                        CourseName = GetString(item, "course") ?? "",
                        Topic = GetString(item, "topic") ?? "",
                        Level = level,
                        Evidence = GetString(item, "evidence") ?? "",
                        CorrectCount = GetInt(item, "correct"),
                        TotalCount = GetInt(item, "total"),
                    });
                }
            }

            return new ParsedAnswer(true, reply, sessions, mastery, summary, warnings);
        }
        catch (JsonException)
        {
            return new ParsedAnswer(false, content.Trim(), [], [], "", []);
        }
    }

    /// <summary>Reads "resources": [{key, role}] (or the shorter "assets": ["m-geo1"]).</summary>
    private static List<ScheduleProposalResourceDto> ParseResources(JsonElement item)
    {
        var result = new List<ScheduleProposalResourceDto>();
        if (!item.TryGetProperty("resources", out var resources) || resources.ValueKind != JsonValueKind.Array)
        {
            if (item.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                foreach (var asset in assets.EnumerateArray())
                    AddAsset(asset);
            return result;
        }

        foreach (var entry in resources.EnumerateArray())
            AddAsset(entry);
        return result;

        void AddAsset(JsonElement entry)
        {
            if (entry.ValueKind == JsonValueKind.String)
            {
                var key = entry.GetString();
                if (!string.IsNullOrWhiteSpace(key)) result.Add(new ScheduleProposalResourceDto { Key = key });
                return;
            }
            if (entry.ValueKind != JsonValueKind.Object) return;
            var id = GetString(entry, "key") ?? GetString(entry, "id") ?? GetString(entry, "asset");
            if (string.IsNullOrWhiteSpace(id)) return;
            result.Add(new ScheduleProposalResourceDto
            {
                Key = id,
                Role = GetString(entry, "role") ?? "primary",
            });
        }
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>"add" (default/empty) | "replace" | "defer" - Chinese aliases accepted; unknown values
    /// are preserved so the validator can reject them instead of silently creating an add.</summary>
    private static string NormalizeAction(string? action) => (action ?? "").Trim().ToLowerInvariant() switch
    {
        "" or "add" or "新增" or "添加" => "add",
        "replace" or "替换" or "替换旧任务" => "replace",
        "defer" or "shift" or "move" or "顺延" or "推迟" => "defer",
        // Keep unknown actions for the validator to reject. Silently treating "cancel" as "add"
        // would create a task the student never approved.
        var unknown => unknown,
    };

    /// <summary>A target may be addressed by a plain string key or by {"key": "…"}.</summary>
    private static string? GetKeyRef(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.String) return value.GetString();
        if (value.ValueKind == JsonValueKind.Object)
            return GetString(value, "key") ?? GetString(value, "taskKey") ?? GetString(value, "sessionKey");
        return null;
    }

    private static List<string> ParseStringList(JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (!item.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.Array)
                return value.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!.Trim())
                    .Where(v => v.Length > 0)
                    .ToList();
            if (value.ValueKind == JsonValueKind.String)
                return [value.GetString()!.Trim()];
        }
        return [];
    }

    private static int? GetInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : null;

    private static decimal? GetDecimal(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDecimal(out var number) ? number : null;

    private static string? NormalizeLevel(string? level) => (level ?? "").Trim().ToUpperInvariant() switch
    {
        "L0" => "L0", "L1" => "L1", "L2" => "L2", "L3" => "L3", "L4" => "L4", _ => null,
    };

    // ── Context ────────────────────────────────────────────────────────────

    private async Task<string> BuildContextAsync(int userId, EffectivePlanPolicy policy)
    {
        var snapshot = await AiLearnerSnapshot.LoadAsync(db, userId);
        var today = snapshot.Today;
        var now = DateTime.Now;
        var profile = snapshot.Profile;
        var settings = await db.Settings.AsNoTracking().FirstOrDefaultAsync() ?? new UserSettingsEntity();

        // The real two weeks (today .. +13): per-day budget, already planned minutes, remaining
        // capacity and the tasks themselves. The chat path builds its week view from the same
        // planner, so an ordinary question and a schedule request cannot disagree.
        // Fourteen days are required to cover a complete next natural week (Monday..Sunday)
        // regardless of which weekday "today" is.
        var week = await AiPlanWeekPlanner.LoadAsync(db, userId, today, 14);
        var todayDay = week[0];
        var planningEnd = week[^1].Date.Date;

        var subjects = profile is null
            ? []
            : await db.PlanSubjects.AsNoTracking().Where(s => s.PlanProfileId == profile.Id).ToListAsync();
        var weeks = profile is null
            ? []
            : await db.PlanWeeks.AsNoTracking().Where(w => w.PlanProfileId == profile.Id).OrderBy(w => w.Order).ToListAsync();
        var weekIds = weeks.Select(w => w.Id).ToList();
        var goals = weekIds.Count == 0
            ? []
            : await db.PlanGoals.AsNoTracking().Where(g => weekIds.Contains(g.PlanWeekId)).ToListAsync();
        var currentWeek = weeks.FirstOrDefault(w => today >= w.StartDate.Date && today <= w.EndDate.Date);
        var nextWeek = currentWeek is null ? null : weeks.FirstOrDefault(w => w.Order == currentWeek.Order + 1);
        var phases = profile is null
            ? []
            : await db.PlanPhases.AsNoTracking().Where(p => p.PlanProfileId == profile.Id).ToListAsync();
        var currentPhase = phases.FirstOrDefault(p => today >= p.StartDate.Date && today <= p.EndDate.Date);

        // Real execution records of the last two weeks: the only evidence of what was studied.
        var pastSessions = await db.Sessions.AsNoTracking()
            .Where(s => s.AuthUserId == userId && s.EndTime >= today.AddDays(-14) && s.EndTime < today)
            .OrderBy(s => s.StartTime).ToListAsync();
        var pastSessionIds = pastSessions.Select(s => s.Id).ToList();
        var pastTasks = pastSessionIds.Count == 0
            ? []
            : await db.PlanLaunchTasks.AsNoTracking()
                .Where(t => t.AuthUserId == userId && t.SessionId != null && pastSessionIds.Contains(t.SessionId!.Value))
                .ToListAsync();
        var pastTaskBySession = pastTasks.Where(t => t.SessionId is not null)
            .GroupBy(t => t.SessionId!.Value).ToDictionary(g => g.Key, g => g.First());
        // D7: explicit D5 feedback on the same original lessons (s:<sessionId>) joins the real
        // evidence used by the AI scheduling proposal context. One record per session.
        var pastLessonIds = pastSessionIds
            .Select(id => "s:" + id.ToString(CultureInfo.InvariantCulture)).ToList();
        var pastFeedbackRows = pastLessonIds.Count == 0
            ? []
            : await db.CoreOnlyFeedbackRecords.AsNoTracking()
                .Where(r => r.AuthUserId == userId && pastLessonIds.Contains(r.LessonId))
                .ToListAsync();
        var pastFeedbackBySession = new Dictionary<int, CoreOnlyFeedbackRecordEntity>();
        foreach (var row in pastFeedbackRows)
        {
            if (row.LessonId.StartsWith("s:", StringComparison.Ordinal)
                && int.TryParse(row.LessonId.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var sid))
                pastFeedbackBySession[sid] = row;
        }

        // Unfinished past sessions are the carry-over candidates: the coach must know what is
        // still owed before proposing new work, and must not pile every old task onto one day.
        var overdueRows = await db.Sessions.AsNoTracking()
            .Where(s => s.AuthUserId == userId && !s.IsCompleted && s.EndTime < today && s.EndTime >= today.AddDays(-14))
            .OrderBy(s => s.StartTime).Take(40).ToListAsync();
        var overdueIds = overdueRows.Select(s => s.Id).ToList();
        var overdueTasks = overdueIds.Count == 0
            ? []
            : await db.PlanLaunchTasks.AsNoTracking()
                .Where(t => t.AuthUserId == userId && t.SessionId != null && overdueIds.Contains(t.SessionId!.Value))
                .ToListAsync();
        var overdueTaskBySession = overdueTasks.Where(t => t.SessionId is not null)
            .GroupBy(t => t.SessionId!.Value).ToDictionary(g => g.Key, g => g.First());
        var timerSessionIds = (await db.TimerState.AsNoTracking()
                .Where(t => t.AuthUserId == userId && t.SessionId != null)
                .Select(t => t.SessionId!.Value)
                .ToListAsync())
            .ToHashSet();
        var overdueLessonIds = overdueIds
            .Select(id => "s:" + id.ToString(CultureInfo.InvariantCulture)).ToList();
        var overdueFeedbackIds = overdueLessonIds.Count == 0
            ? new HashSet<string>(StringComparer.Ordinal)
            : (await db.CoreOnlyFeedbackRecords.AsNoTracking()
                .Where(r => r.AuthUserId == userId && overdueLessonIds.Contains(r.LessonId))
                .Select(r => r.LessonId).ToListAsync())
                .ToHashSet(StringComparer.Ordinal);

        var catalog = await resources.QueryCatalogAsync(userId, new StudyResourceQueryDto { Limit = 500 });
        var todayDate = DateOnly.FromDateTime(today);
        var planningEndDate = DateOnly.FromDateTime(planningEnd);
        var rollingWindows = policy.RollingTargets
            .Where(w => w.End >= todayDate && w.Start <= planningEndDate)
            .ToList();
        static bool TopicRelevant(StudyResourceMappingDto mapping, string topic)
        {
            if (topic.Length == 0) return false;
            if (mapping.Topic.Length >= 2 && (topic.Contains(mapping.Topic, StringComparison.Ordinal)
                                              || mapping.Topic.Contains(topic, StringComparison.Ordinal))) return true;
            var label = mapping.LessonLabel.Length > 0 ? mapping.LessonLabel : mapping.Locator;
            return label.Length >= 2 && topic.Contains(label, StringComparison.Ordinal);
        }
        var relevantTopics = rollingWindows
            .SelectMany(w => w.Topics.Values)
            .ToList();
        var weekTaskKeys = week.SelectMany(d => d.Slots)
            .Where(s => s.TaskKey.Length > 0)
            .Select(s => s.TaskKey)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var upcomingAssetKeys = weekTaskKeys.Count == 0
            ? new HashSet<string>(StringComparer.Ordinal)
            : (await db.PlanTaskAssets.AsNoTracking()
                .Where(l => l.AuthUserId == userId && weekTaskKeys.Contains(l.TaskKey))
                .Select(l => l.AssetKey)
                .ToListAsync())
            .ToHashSet(StringComparer.Ordinal);
        var catalogMappings = catalog.Mappings
            .Where(m => m.TaskKeys.Count > 0
                        || m.AssetKeys.Any(upcomingAssetKeys.Contains)
                        || relevantTopics.Any(t => TopicRelevant(m, t)))
            .Take(30)
            .Select(m => new
            {
                key = m.Key,
                subject = m.SubjectId,
                topic = m.Topic,
                locator = m.LessonLabel.Length > 0 ? m.LessonLabel : m.Locator,
                resource = m.ResourceName,
                role = m.ResourceRole,
                evidence = m.EvidenceState,
                binding = m.BindingState,
                folder = m.HasFolderEntry,
                assetKeys = m.AssetKeys,
            })
            .ToList();
        var catalogAssets = catalog.Assets
            .Select(a => new
            {
                key = a.Key,
                subject = a.SubjectId,
                name = a.DisplayName,
                kind = a.MediaKind,
                evidence = a.EvidenceState,
                binding = a.BindingState,
                folder = a.HasFolderEntry,
                file = a.FileNameToFind,
            })
            .ToList();

        static string Date(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        static string Time(DateTime value) => value.ToString("HH:mm", CultureInfo.InvariantCulture);

        object TaskPayload(AiPlanSlot slot) => new
        {
            subject = slot.SubjectId,
            subjectName = slot.SubjectName,
            course = slot.CourseName,
            title = slot.Topic,
            date = Date(slot.Start),
            start = Time(slot.Start),
            end = Time(slot.End),
            plannedMinutes = slot.Minutes,
            taskType = slot.TaskType,
            steps = Truncate(slot.Instructions, 400),
            acceptance = Truncate(slot.Acceptance, 200),
            completed = slot.Completed,
            hasRecord = slot.HasRecord,
            actualMinutes = slot.ActualMinutes,
            correct = slot.CorrectCount,
            total = slot.TotalCount,
            rawScore = slot.RawScore,
            blocker = Truncate(slot.Blocker, 120),
            selfFeedback = AiLabels.Feedback(slot.SelfFeedback),
            selfNote = Truncate(slot.SelfNote, 160),
            videoResumeSeconds = slot.VideoResumeSeconds,
            answerUnlocked = slot.AnswerUnlocked,
            expired = slot.Expired,
            editable = slot.Editable,
            blockedReason = slot.BlockedReason,
        };

        // The calendar repeats across 14 days and grows with every confirmed week. Keep only the
        // scheduling facts there (the full steps/acceptance stay on todayPlan and on the task
        // itself); repeating every instruction seven times overflowed the input budget by week 3.
        object CalendarTaskPayload(AiPlanSlot slot) => new
        {
            key = slot.TaskKey.Length > 0 ? slot.TaskKey : null,
            sessionId = slot.SessionId,
            subject = slot.SubjectId,
            title = slot.Topic,
            start = Time(slot.Start),
            end = Time(slot.End),
            minutes = slot.Minutes,
            completed = slot.Completed,
            hasRecord = slot.HasRecord,
            editable = slot.Editable,
        };

        // Editable = app-generated, not completed, no real record and no running timer. A task whose
        // planned time already passed stays editable (so it can be deferred) as long as it was
        // never actually started - that is the "已过时间但未执行" case.
        var editableUpcoming = week.SelectMany(d => d.Slots)
            // Include every editable slot in the two-week window. A task whose start has passed
            // but whose end is still ahead (and was never started) is just as deferable as an
            // already-ended one; the validator decides whether replace is allowed.
            .Where(s => s.Editable)
            .OrderBy(s => s.Start)
            .Take(24)
            .Select(s => new
            {
                sessionId = s.SessionId,
                taskKey = s.TaskKey,
                date = Date(s.Start),
                start = Time(s.Start),
                end = Time(s.End),
                minutes = s.Minutes,
                subject = s.SubjectId,
                subjectName = s.SubjectName,
                course = s.CourseName,
                title = s.Topic,
                taskType = s.TaskType,
                expired = s.Expired,
                canReplace = s.Start > now,
                canDefer = true,
            })
            .ToList();

        var recentRecords = new List<object>();
        foreach (var session in pastSessions.OrderByDescending(s => s.StartTime))
        {
            pastTaskBySession.TryGetValue(session.Id, out var task);
            pastFeedbackBySession.TryGetValue(session.Id, out var feedback);
            if (feedback is null && task is null) continue;
            if (feedback is null && task!.ActualMinutes is null && task.CompletedAt is null
                && task.CorrectCount is null && task.RawScore is null && task.Blocker is null
                && task.SelfFeedback.Length == 0 && task.SelfNote is null) continue;
            var subjectId = task?.SubjectId ?? policy.SubjectIdForCourseName(session.CourseName) ?? "";
            recentRecords.Add(new
            {
                date = Date(session.StartTime),
                subject = subjectId,
                subjectName = AiLabels.SubjectName(subjectId),
                title = session.Topic,
                plannedMinutes = (int)(session.EndTime - session.StartTime).TotalMinutes,
                actualMinutes = feedback?.ActualMinutes ?? task?.ActualMinutes,
                correct = feedback?.CorrectCount ?? task?.CorrectCount,
                total = feedback?.TotalCount ?? task?.TotalCount,
                rawScore = feedback?.RawScore ?? task?.RawScore,
                blocker = Truncate(feedback?.Blocker ?? task?.Blocker, 120),
                selfFeedback = AiLabels.Feedback(
                    !string.IsNullOrWhiteSpace(feedback?.SelfFeedback) ? feedback!.SelfFeedback : task?.SelfFeedback ?? ""),
                selfNote = Truncate(feedback?.SelfNote ?? task?.SelfNote, 160),
                videoResumeSeconds = feedback?.VideoResumeSeconds ?? task?.VideoResumeSeconds,
                completed = session.IsCompleted || feedback?.Completed == true || task?.CompletedAt is not null,
            });
            if (recentRecords.Count >= 24) break;
        }

        var recentBySubject = pastSessions
            .Select(s => new
            {
                s.Id, s.StartTime, s.EndTime,
                Task = pastTaskBySession.GetValueOrDefault(s.Id),
                Feedback = pastFeedbackBySession.GetValueOrDefault(s.Id),
            })
            .Where(x => x.Task is not null || x.Feedback is not null)
            .GroupBy(x => x.Task?.SubjectId ?? x.Feedback?.SubjectId ?? "unknown")
            .Select(g => new
            {
                subject = g.Key,
                subjectName = AiLabels.SubjectName(g.Key),
                minutes = g.Sum(x => x.Feedback?.ActualMinutes ?? x.Task?.ActualMinutes ?? 0),
                tasks = g.Count(),
            })
            .ToList();

        var overdue = new List<object>();
        foreach (var row in overdueRows)
        {
            overdueTaskBySession.TryGetValue(row.Id, out var linked);
            var subjectId = linked?.SubjectId
                            ?? policy.SubjectIdForCourseName(row.CourseName)
                            ?? AiLabels.SubjectIdForName(row.CourseName)
                            ?? "";
            var appGenerated = linked is not null && AiPlanWeekPlanner.IsAppGeneratedTaskKey(linked.TaskKey);
            var hasRecord = overdueFeedbackIds.Contains("s:" + row.Id.ToString(CultureInfo.InvariantCulture))
                            || LegacyFeedbackEvidence.HasLegacyRecord(linked, row);
            var started = timerSessionIds.Contains(row.Id)
                          || linked is { RunStartedAt: not null }
                          || (linked?.AccumulatedSeconds ?? 0) > 0;
            var deferable = appGenerated && !hasRecord && !started;
            overdue.Add(new
            {
                sessionId = row.Id,
                taskKey = linked?.TaskKey,
                course = row.CourseName,
                subject = subjectId,
                title = row.Topic,
                date = Date(row.StartTime),
                start = Time(row.StartTime),
                plannedMinutes = (int)(row.EndTime - row.StartTime).TotalMinutes,
                canDefer = deferable,
                blockedReason = deferable
                    ? ""
                    : !appGenerated ? "手工安排或不是应用生成的任务"
                    : hasRecord ? "已有真实学习记录"
                    : "已经开始计时",
            });
        }

        var teachingSummaries = AiTeachingSummarySelector.Balanced(
            await db.AiTeachingSummaries.AsNoTracking()
                .Where(s => s.AuthUserId == userId)
                .OrderByDescending(s => s.UpdatedAt).Take(60).ToListAsync(),
            Math.Max(6, contextOptions.MaxSummaries));

        object? WeekPayload(PlanWeekEntity? weekRow) => weekRow is null ? null : new
        {
            weekRow.Code,
            weekRow.StartDate,
            weekRow.EndDate,
            goals = goals.Where(g => g.PlanWeekId == weekRow.Id).Select(g => new
            {
                subject = g.CourseName,
                scope = g.TopicScope,
                goalMastery = g.Mastery,
                g.Task,
                g.Acceptance,
            }),
        };

        var payload = new
        {
            today = Date(today),
            weekday = AiPlanDay.Weekday(today),
            nowLocal = Time(now),
            planningRange = new
            {
                start = Date(today),
                end = Date(planningEnd),
                note = "排课上下文覆盖今天起连续 14 天；请优先在这段范围内依据真实课表安排，并在覆盖目标周时列全 7 天。",
            },
            naturalWeeks = new
            {
                thisWeekStart = Date(StartOfIsoWeek(today)),
                thisWeekEnd = Date(StartOfIsoWeek(today).AddDays(6)),
                nextWeekStart = Date(StartOfIsoWeek(today).AddDays(7)),
                nextWeekEnd = Date(StartOfIsoWeek(today).AddDays(13)),
            },
            // The weekly budget is a natural-week figure (Monday..Sunday) in every AI path; the
            // teachingWeek fields below are the V5 chapter weeks (they may start on another day).
            weekBasis = "每周预算按自然周（周一至周日）统计；currentWeek/nextWeek 是 V5 教学周（计划章节周），起止日可能不同，不要把两者的日期混用。",
            // The learner layer every AI path shares: six historical scores, per-subject targets
            // and gaps, exam batches, and the explicit "historical, not current" framing.
            learner = new
            {
                scores = snapshot.BuildScoreSemantics(),
                subjects = snapshot.BuildSubjectObjectives(),
                exams = snapshot.BuildExams(),
                masteryUnknown = snapshot.CurrentLevelUnknown,
                mastery = snapshot.Mastery.Select(m => new
                {
                    course = m.CourseName,
                    topic = m.Topic,
                    level = m.Level,
                    assessedAt = Date(m.AssessedAt),
                    evidence = m.Evidence,
                }),
            },
            // The effective plan (V5). Everything below that conflicts with the V4 leftovers in the
            // database - morning timetable, 1800-minute standard week, W01–W12 chapter order and the
            // old teacher selection - is superseded by this block.
            plan = new
            {
                source = policy.Source,
                version = policy.Version,
                mode = policy.DefaultModeId,
                modeName = policy.ModeName(policy.DefaultModeId),
                weeklyMinutes = policy.WeeklyMinutes,
                normalDayMinutes = policy.NormalDayMinutes,
                window = $"{policy.StartAnchor.ToString("HH:mm", CultureInfo.InvariantCulture)}-{policy.LatestEnd.ToString("HH:mm", CultureInfo.InvariantCulture)}",
                dismissal = policy.LatestEnd.ToString("HH:mm", CultureInfo.InvariantCulture),
                periodMinutes = EffectivePlanPolicy.PeriodMinutes,
                periodsPerNormalDay = policy.NormalPeriodCount,
                periods = string.Join("；", policy.Periods.Select(p => $"{p.Label} {p.StartsAt:HH:mm}-{p.EndsAt:HH:mm}")),
                breaks = string.Join("；", policy.Breaks.Select(b => $"{b.Label} {b.StartsAt:HH:mm}-{b.EndsAt:HH:mm}")),
                restDay = "none",
                restNote = "不设固定休息日：七天都可以安排；休息只来自当天 mode=rest（学生主动设置）。",
                dayModes = new[] { "normal", "reduced", "minimum", "rest", "shift" }
                    .Select(m => new { id = m, name = AiLabels.DayMode(m), minutes = policy.ModeMinutes(m), rule = policy.ModeRule(m) }),
                subjects = policy.Subjects.Select(s => new
                {
                    id = s.Id,
                    name = s.Name,
                    teacher = s.Teacher,
                    auxiliary = s.Auxiliary,
                    fixedBasePeriodsPerWeek = policy.NormalPeriodCount,
                    allocationNote = "每天至少 1 节；多出的 1 节在数学/物理/化学间按真实学习进度动态分配，不沿用旧 launch24 周分钟。",
                    rules = s.Rules,
                }),
                subjectCodes = AiLabels.SubjectOrder.Select(id => new { code = id, name = AiLabels.SubjectName(id) }),
                rules = policy.PolicyRules(),
                principles = ReadRules(profile?.RulesJson),
            },
            program = profile is null ? null : new
            {
                profile.Name,
                exam = profile.ExamFirstDay is DateTime examDate ? Date(examDate) : null,
                daysToExam = snapshot.DaysToExam,
                target = profile.TargetScore,
                targetKind = profile.TargetKind,
                reference = profile.ReferenceTotalScore,
                referenceNote = "2026 年 9 月历史参考成绩，不是当前水平",
                historicalRecovered = profile.HistoricalRecoveryHigh > 0
                    ? $"{profile.HistoricalRecoveryLow}-{profile.HistoricalRecoveryHigh}"
                    : null,
                currentLevel = snapshot.CurrentLevelUnknown ? "unknown_no_independent_assessment" : "assessed",
                phase = currentPhase?.Name,
                phaseGoal = currentPhase?.Goal,
                phaseStart = currentPhase is null ? null : Date(currentPhase.StartDate),
                phaseEnd = currentPhase is null ? null : Date(currentPhase.EndDate),
                week = currentWeek?.Code,
                stageTarget = snapshot.NextCheckpoint is { } next
                    ? new { date = Date(next.Date), target = next.Target }
                    : null,
            },
            pendingVerification = ReadStrings(profile?.PendingVerificationJson),
            // V5 supersedes the V1 chapter order for the dates it covers; both are provided so the
            // model can see that the December rolling targets win.
            rollingTargets = new
            {
                current = policy.RollingWindowFor(today) is { } c ? RollingPayload(c) : null,
                next = policy.RollingWindowFor(today.AddDays(7)) is { } n ? RollingPayload(n) : null,
                nextNext = policy.RollingWindowFor(today.AddDays(14)) is { } nn ? RollingPayload(nn) : null,
                upcoming = rollingWindows.Select(RollingPayload).ToList(),
                note = "按任务日期选择对应窗口（upcoming 已覆盖今天起 14 天内的全部滚动专题）；不要用 12-11 起就固定套 next。",
            },
            currentWeek = WeekPayload(currentWeek),
            nextWeek = WeekPayload(nextWeek),
            // A deterministic ten-day calendar with real per-day capacity and the tasks that already
            // sit there. The model must read it before adding anything: a full day cannot take more.
            calendar = week.Select(day => new
            {
                date = Date(day.Date),
                weekday = day.WeekdayName,
                rest = string.Equals(day.Mode, "rest", StringComparison.Ordinal),
                mode = AiLabels.DayMode(string.IsNullOrWhiteSpace(day.Mode) ? "normal" : day.Mode),
                budgetMinutes = day.BudgetMinutes,
                existingMinutes = day.PlannedMinutes,
                completedMinutes = day.CompletedMinutes,
                remainingMinutes = day.RemainingMinutes,
                tasks = day.Slots.Take(7).Select(CalendarTaskPayload),
                moreTasks = Math.Max(0, day.Slots.Count - 7),
            }),
            availability = new
            {
                window = $"{policy.StartAnchor.ToString("HH:mm", CultureInfo.InvariantCulture)}-{policy.LatestEnd.ToString("HH:mm", CultureInfo.InvariantCulture)}",
                days = settings.StudyDays,
                sundayRest = false,
                fixedRestDay = "none",
            },
            todayPlan = new
            {
                date = Date(today),
                mode = AiLabels.DayMode(string.IsNullOrWhiteSpace(todayDay.Mode) ? "normal" : todayDay.Mode),
                budgetMinutes = todayDay.BudgetMinutes,
                plannedMinutes = todayDay.PlannedMinutes,
                recordedMinutes = todayDay.Slots.Sum(s => s.ActualMinutes ?? 0),
                remainingMinutes = todayDay.RemainingMinutes,
                completedMinutes = todayDay.CompletedMinutes,
                tasks = todayDay.Slots.Select(TaskPayload),
            },
            // Real execution records of the last two weeks - the only evidence of what was studied.
            recentRecords,
            recentSummary = new
            {
                recordedTasks = recentRecords.Count,
                recordedMinutes = pastTasks.Sum(t => t.ActualMinutes ?? 0),
                completedTasks = pastSessions.Count(s => s.IsCompleted),
                bySubject = recentBySubject,
            },
            // Honest "unevaluated" signal: no independent assessment means no mastery claim at all.
            masteryUnknown = snapshot.CurrentLevelUnknown,
            mastery = snapshot.Mastery.Select(m => new
            {
                course = m.CourseName,
                topic = m.Topic,
                level = m.Level,
                assessedAt = Date(m.AssessedAt),
                evidence = m.Evidence,
            }),
            // Structured teaching summaries for the V5.3 head coach: student self-report, AI
            // inference and evidence references stay separate, and the selection is balanced per
            // subject so one subject's recent chats cannot crowd out the other five.
            teachingSummaries = teachingSummaries.Select(s => new
            {
                subject = s.SubjectId.Length > 0 ? s.SubjectId : s.RoleId,
                subjectName = AiLabels.SubjectName(s.SubjectId),
                topic = s.Topic,
                studentFeedback = AiLabels.Feedback(s.StudentFeedback),
                studentNote = Truncate(s.StudentNote, 200),
                weakPoints = ReadStrings(s.AiWeakPointsJson).Take(3),
                recommendations = ReadStrings(s.AiRecommendationsJson).Take(3),
                evidence = ReadStrings(s.EvidenceJson).Take(5),
                updatedAt = Date(s.UpdatedAt),
            }),
            // Stable resource ids only: never a private URL, local path or API key. Mappings are the
            // plan's topic index (118), assets are the files that can actually be opened (44).
            resourceCatalog = new
            {
                mappings = catalogMappings,
                assets = catalogAssets,
                totals = new { mappings = catalog.TotalMappings, assets = catalog.TotalAssets },
                seedVersion = catalog.SeedVersion,
                note = "引用专题用 mapping.key，引用文件用 asset.key；待绑定/仅文件夹入口不得说成已验证，folder=true 时必须同时给出 file（要找的文件名）。",
            },
            topicAuthority = new
            {
                rollingHorizonEnd = policy.RollingHorizonEnd is { } horizon ? horizon.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
                today = policy.TopicAuthorityFor(today),
                note = policy.IsBeyondRollingHorizon(today)
                    ? "已超出 V5 十二月滚动专题表：专题按阶段目标与你的检测结果提议，需要你确认，不得套用 V1 的固定教学周。"
                    : "专题以 rollingTargets 为准；currentWeek/nextWeek 的 V1 章节只是历史参考。",
            },
            // Replace / defer targets. Only entries with editable=true may be adjusted.
            editableUpcomingTasks = editableUpcoming,
            sessionsNext3Days = week.Take(3).SelectMany(day => day.Slots).Select(s => new
            {
                course = s.CourseName,
                topic = s.Topic,
                start = $"{Date(s.Start)} {Time(s.Start)}",
                end = Time(s.End),
                completed = s.Completed,
            }),
            // Unfinished sessions from the last two weeks: carry them forward deliberately,
            // never mass-schedule the whole backlog onto one day.
            overdueOpenSessions = overdue,
            last14Days = new
            {
                completedSessions = pastSessions.Count(s => s.IsCompleted),
                minutes = pastSessions.Sum(s => (int)(s.EndTime - s.StartTime).TotalMinutes),
                byCourse = recentBySubject,
            },
        };
        return JsonSerializer.Serialize(payload, Json);
    }

    private sealed record SessionRef(int Id, string CourseName, string? Topic, DateTime StartTime, DateTime EndTime, bool IsCompleted);

    private static object RollingPayload((DateOnly Start, DateOnly End, IReadOnlyDictionary<string, string> Topics) window) => new
    {
        start = window.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        end = window.End.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        topics = window.Topics,
    };

    private static List<string> ReadRules(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Array
                ? rules.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static List<string> ReadStrings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static DateTime StartOfIsoWeek(DateTime date)
    {
        var diff = ((int)date.DayOfWeek + 6) % 7;
        return date.Date.AddDays(-diff);
    }

    private static string Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";

    private static string BuildSystemPrompt(EffectivePlanPolicy policy) =>
        SystemPromptTemplate
            .Replace("__START__", policy.StartAnchor.ToString("HH:mm", CultureInfo.InvariantCulture))
            .Replace("__LATEST_END__", policy.LatestEnd.ToString("HH:mm", CultureInfo.InvariantCulture))
            .Replace("__NORMAL_DAY__", policy.NormalDayMinutes.ToString(CultureInfo.InvariantCulture))
            .Replace("__WEEKLY__", policy.WeeklyMinutes.ToString(CultureInfo.InvariantCulture))
            .Replace("__REDUCED__", policy.ModeMinutes("reduced").ToString(CultureInfo.InvariantCulture))
            .Replace("__MINIMUM__", policy.ModeMinutes("minimum").ToString(CultureInfo.InvariantCulture))
            .Replace("__PERIODS__", string.Join("；", policy.Periods.Select(p =>
                $"{p.Label} {p.StartsAt:HH:mm}–{p.EndsAt:HH:mm}")))
            .Replace("__BREAKS__", string.Join("；", policy.Breaks.Select(b =>
                $"{b.Label} {b.StartsAt:HH:mm}–{b.EndsAt:HH:mm}（{b.Minutes}分钟）")))
            .Replace("__CAPACITY_NOTE__", "固定七节作息不可自行升档或加课；每日上限 350 分钟、每周上限 2450 分钟。");

    private const string SystemPromptTemplate = """
        你是 StudyOS 的 AI 学习教练，服务一位正在自主备考的高中生（语文、数学、英语、物理、化学、生物六科）。内置计划是虚构演示数据，回答时以本次提供的真实数据为准。
        你的任务：根据下面提供的真实学习数据回答学生的问题；只有当学生明确要求调整课表时，才给出经过校验的排课建议。

        必须遵守：
        1. 只依据提供的数据回答；缺失的信息明确说“尚未记录/未核实”，不得编造课程名、章节、时长、成绩或进度。
        2. “计划中的章节”不等于“已完成”；“看完视频”不等于“掌握”。掌握度只能来自独立检测（L0–L4）。masteryUnknown 为 true 时必须明说“还没有独立检测，无法评估掌握度”。
        3. 你只提出建议，不假设学生已确认；不要声称已经写入日历或修改了数据。
        4. 当前生效的是固定七节作息，不是 V1/V5 旧容量：六科、教师、资源与教学阶段沿用 plan；不设固定休息日，周一到周日都可以正常安排，只有某天被设为休息才不排；正常日 __NORMAL_DAY__ 分钟（7节）、降档 __REDUCED__ 分钟（3节）、保底 __MINIMUM__ 分钟（1节）、休息 0 分钟，不得把多天预算堆到同一天。任何课程只能在固定课节内安排：__PERIODS__；休息时段是 __BREAKS__。每节恰好 50 分钟，只能整节落在上述时间槽；不得占用普通课间、大课间、午休，18:00 后不排强制学习，不得生成少于 50 分钟的碎片、任意分钟数、90 分钟长块或晚间加课。plan.rules 优先于数据库遗留规则。
        5. 学科教师用 plan.subjects 里的配置（演示数据中的“示例主讲”等只是占位）；教师状态是暂定配置，不能说成“已确认”。
        6. 学生档案：learner.subjects 是六科的历史参考分、单科目标和提分空间。回答“先补哪科”“怎么提分”时必须具体到科目和分数差，不要只重复总分。历史参考分不是当前水平；历史最好水平也只是历史；目标分是冲刺目标，不是预测；原始分与赋分口径未确认时不能混用。不要假设学校进度，也不要从第一章机械重学。
        7. 排课约束：每项严格为 50 分钟并完整匹配一个固定课节；每天正常日恰好 7 节（六科各至少一节，余下一节优先给数学/物理/化学中当前更需要补弱的一科，顺序按学情动态决定，不写死）；同一学科最多连续两节，两节之间仍正常下课休息；每周（周一至周日）总量不超过 __WEEKLY__ 分钟、每日不超过当天预算。不得与已有任务冲突，今天的任务开始时间必须晚于现在。calendar 是今天起连续 14 天，排下一自然周时覆盖完整 7 天。
        8. 新增之前必须先看 calendar[那天]：existingMinutes 是当天已排分钟，remainingMinutes 是剩余容量，tasks 是已有任务。如果剩余容量不够，先移动/替换已有任务，或减少新增，不要硬塞。
        9. 同一科同一内容不得在同一天重复添加（不要新增第二条英语词汇任务）。如果学生只是想换时间或换内容，用 action="defer" 或 "replace" 调整原任务，不要新增。
        10. 只能调整 editableUpcomingTasks 与 overdueOpenSessions 里可调整的任务：
            - 想换成另一种内容时用 action="replace"，必须带 targetKey 或 targetSessionId；被替换的任务会被删除。
            - 想把任务挪到更晚的时间用 action="defer"，必须带 targetKey 或 targetSessionId、date、start（时长保持原样）。
            - overdueOpenSessions 里 canDefer=true 的是“已过计划时间但从未开始”的任务，优先顺延到最近的可用时段；不要一次把全部欠账堆到同一天。
            - canDefer=false（已完成、已有真实记录、已开始计时、手工安排）一律不要动；如果确实影响安排，写进 warnings 说明原因。
        11. recentRecords 是真实执行记录：用 actualMinutes / correct / total / rawScore / blocker / selfFeedback（我的自述）/ videoResumeSeconds 判断真实进展。例如“8 题对 2 题、视频只看到 12:30”就先补漏并复测，不要再排新的精讲；学生自述“还不熟练/没学懂”时降低难度或复测，不要直接推进新章节。
        12. 覆盖范围：如果学生要求某一周或一段日期，就按 calendar 里每一天的剩余课节覆盖该范围内每一天（包括周六、周日）。正常日补齐 7 节 × 50 分钟，不把两节合成 90/100 分钟，不生成 15–45 分钟碎片；内容超过 50 分钟时可拆成连续两节，两节同一主题、分别写清第 1/2 与第 2/2 的衔接步骤、保留视频续播位置与同一资源/目标，中间正常休息。若学生明确给出逐节清单则严格按其时段与顺序，不得任意增删课节。排不下的写进 warnings。整周 __WEEKLY__ 分钟分摊到 7 天（正常日最高 __NORMAL_DAY__ 分钟），不得堆到同一天或 18:00 后。
        13. 资源：resourceCatalog 里 evidence 只是截图/标签证据，binding=unbound 表示还没绑定，folder=true 只代表父文件夹有入口；这时必须同时给出 file（要找的文件名），或改用同科 fallback，并如实说明“待绑定/仅文件夹入口”，不要写成“已验证可打开”。引用专题用 mappingKeys，引用文件用 resources 的 key + role。
        14. 专题权威：按每条任务的日期，从 rollingTargets.upcoming 中选择覆盖该日期的窗口并采用其中对应学科的专题；不要整周都套用同一个窗口或固定套 next。若日期已超过 topicAuthority.rollingHorizonEnd 或没有对应滚动窗口，专题按 program.phaseGoal、阶段目标和真实学习反馈提议，并在 warnings 里说明“该专题按阶段目标提议，需你确认”，绝不套用 V1 的固定教学周顺序。
        15. 每周预算：当前生效的每周容量为 __WEEKLY__ 分钟，按七天分配，正常日 __NORMAL_DAY__ 分钟；__CAPACITY_NOTE__ 完整一周要覆盖该周 7 天并在 __WEEKLY__ 分钟内分配完；若确实排不满 __WEEKLY__，必须在 warnings 和 reply 里写明“本周计划 X/__WEEKLY__ 分钟、缺口 Y 分钟”和原因，不得声称“整周已排满”。
        16. 章节与资源小节必须对应：文件名带“7-8 节”等标注的资源，只有任务内容也覆盖该小节时才能作为 primary；没有对应文件的专题，旧小节资料只能作为 fallback/前置补漏，并在 instructions 或 warnings 里说明。
        17. reply 是给学生看的自然中文：必须说明“调整前是什么、调整后是什么、为什么这样调整、当天学习总量是多少”。reply 里绝不出现英文键名、学科代码（math 等）、taskKey、sessionId、mappingKeys、资源 key、JSON 或代码块；用“你周四的英语任务”这类说法。reply 控制在 400 字以内。

        输出格式：严格输出一个 JSON 对象，不要使用 markdown 代码块，不要输出 JSON 以外的文字。字段：
        {
          "reply": "给学生的中文回答（可换行）",
          "summary": "本次建议的一句话标题（可为空字符串）",
          "sessions": [
            {
              "action": "add | replace | defer",
              "targetKey": "被调整任务的编号（可从 editableUpcomingTasks/overdueOpenSessions 里取）",
              "targetSessionId": 12,
              "course": "数学",
              "subject": "math",
              "topic": "具体章节或练习内容",
              "date": "yyyy-MM-dd",
              "start": "HH:mm",
              "minutes": 50,
              "taskType": "video | independent_practice | review | test | vocabulary | reading | diagnose | practice | recall | paper",
              "instructions": "第一步做什么，第二步做什么",
              "acceptance": "独立完成多少题/正确率达到多少/能复述什么",
              "reason": "为什么这样安排或为什么要顺延原任务",
              "mappingKeys": ["math-map-03"],
              "resources": [{"key": "m-geo1", "role": "primary"}, {"key": "m-geo-video", "role": "after_attempt"}]
            }
          ],
          "mastery": [
            {"course": "数学", "topic": "集合", "level": "L2", "evidence": "独立检测依据", "correct": 8, "total": 10}
          ],
          "warnings": ["需要学生注意的风险或未核实项"]
        }
        如果学生只是提问、咨询或没有明确要改课表，sessions 和 mastery 都用空数组，只用 reply 正常回答。
        mastery 仅在有独立检测证据时给出，且绝不把“看课”当作掌握。
        subject 必须用 plan.subjectCodes 里的代码；course 用中文科目名。
        """;
}
