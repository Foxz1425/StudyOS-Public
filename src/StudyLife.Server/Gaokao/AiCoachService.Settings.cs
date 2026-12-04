// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Gaokao;

/// <summary>
/// Per-user AI provider settings and connection test. Split from
/// <see cref="AiCoachService"/> (the same partial class) so the settings card and the chat can be
/// read separately; both share the same row and the same encryption.
/// </summary>
public sealed partial class AiCoachService
{
    public async Task<AiSettingsDto> GetSettingsAsync(int userId)
    {
        var endpoint = await db.AiEndpoints.AsNoTracking().FirstOrDefaultAsync(e => e.AuthUserId == userId);
        var hasPlan = await db.PlanProfiles.AsNoTracking().AnyAsync(p => p.AuthUserId == userId && p.Status == "active");
        return new AiSettingsDto
        {
            Enabled = endpoint?.Enabled ?? false,
            BaseUrl = endpoint?.BaseUrl ?? DefaultBaseUrl,
            Model = endpoint?.Model ?? DefaultModel,
            HasApiKey = !string.IsNullOrEmpty(endpoint?.ProtectedApiKey),
            ApiKeyHint = endpoint?.ApiKeyHint ?? "",
            TimeoutSeconds = endpoint?.TimeoutSeconds ?? 90,
            ConsentGivenAt = endpoint?.ConsentGivenAt,
            LastTestAt = endpoint?.LastTestAt,
            LastTestStatus = endpoint?.LastTestStatus,
            LastTestMessage = endpoint?.LastTestMessage,
            TotalPromptTokens = endpoint?.TotalPromptTokens ?? 0,
            TotalCompletionTokens = endpoint?.TotalCompletionTokens ?? 0,
            HasPlan = hasPlan,
            DataScopes =
            [
                "学习计划：六科、教师、阶段、教学周、章节目标、分数目标",
                "学习现状：已完成任务、掌握度记录、最近考试成绩、视频进度",
                "时间条件：学习窗口、学习日、固定课表、今日与明日已有任务",
                "待核实事项与计划规则（不会发送笔记正文或登录凭据）",
            ],
        };
    }

    public async Task<ServiceResult<AiSettingsDto>> SaveSettingsAsync(int userId, AiSettingsUpdateDto dto)
    {
        var baseUrl = (dto.BaseUrl ?? "").Trim().TrimEnd('/');
        if (!AiProviderClient.IsValidBaseUrl(baseUrl, out var urlError))
            return ServiceResult<AiSettingsDto>.Invalid(urlError!);
        var model = (dto.Model ?? "").Trim();
        if (model.Length is 0 or > 200)
            return ServiceResult<AiSettingsDto>.Invalid("模型名不能为空且不超过 200 字符。");
        if (dto.TimeoutSeconds is < 5 or > 300)
            return ServiceResult<AiSettingsDto>.Invalid("超时时间应在 5–300 秒之间。");
        if (dto.ApiKey is { Length: > 500 })
            return ServiceResult<AiSettingsDto>.Invalid("API Key 过长。");

        var endpoint = await db.AiEndpoints.FirstOrDefaultAsync(e => e.AuthUserId == userId);
        if (endpoint is null)
        {
            endpoint = new AiEndpointEntity { AuthUserId = userId, CreatedAt = DateTime.Now };
            db.AiEndpoints.Add(endpoint);
        }

        endpoint.BaseUrl = baseUrl;
        endpoint.Model = model;
        endpoint.TimeoutSeconds = dto.TimeoutSeconds;
        endpoint.UpdatedAt = DateTime.Now;

        // Consent is sticky in one direction: withdrawing it also switches the coach off, so a
        // later toggle cannot silently start sending data again without a new consent click.
        if (dto.ConsentGiven)
        {
            endpoint.ConsentGivenAt ??= DateTime.Now;
        }
        else if (endpoint.ConsentGivenAt is not null)
        {
            endpoint.ConsentGivenAt = null;
            endpoint.Enabled = false;
        }

        if (dto.ApiKey is not null)
        {
            var key = dto.ApiKey.Trim();
            if (key.Length == 0)
            {
                endpoint.ProtectedApiKey = "";
                endpoint.ApiKeyHint = "";
            }
            else
            {
                endpoint.ProtectedApiKey = await secrets.ProtectAsync(key);
                endpoint.ApiKeyHint = key.Length <= 4 ? "****" : "…" + key[^4..];
            }
        }

        var hasKey = !string.IsNullOrEmpty(endpoint.ProtectedApiKey);
        if (dto.Enabled && !hasKey)
            return ServiceResult<AiSettingsDto>.Invalid("启用前请先保存 API Key。");
        if (dto.Enabled && endpoint.ConsentGivenAt is null)
            return ServiceResult<AiSettingsDto>.Invalid("启用前需要先阅读并同意数据范围。");
        endpoint.Enabled = dto.Enabled;

        await db.SaveChangesAsync();
        return ServiceResult<AiSettingsDto>.Success(await GetSettingsAsync(userId));
    }

    public async Task<AiTestResultDto> TestAsync(int userId)
    {
        var endpoint = await db.AiEndpoints.AsNoTracking().FirstOrDefaultAsync(e => e.AuthUserId == userId);
        if (endpoint is null || string.IsNullOrEmpty(endpoint.ProtectedApiKey))
            return new AiTestResultDto { Ok = false, Message = "尚未保存 API Key。" };
        var apiKey = await secrets.UnprotectAsync(endpoint.ProtectedApiKey);
        if (string.IsNullOrEmpty(apiKey))
            return new AiTestResultDto { Ok = false, Message = "无法解密已保存的 API Key，请重新填写。" };

        var result = await client.CompleteAsync(
            endpoint.BaseUrl, apiKey, endpoint.Model, Math.Min(endpoint.TimeoutSeconds, 30),
            [new AiChatMessage("user", "只回复：连接成功")],
            maxTokens: 16, temperature: 0, CancellationToken.None);

        var dto = new AiTestResultDto
        {
            Ok = result.Ok,
            Message = result.Ok ? $"连接成功：{result.Content?.Trim()}" : result.Error ?? "连接失败。",
            LatencyMs = result.LatencyMs,
            Model = result.Model,
            PromptTokens = result.PromptTokens,
            CompletionTokens = result.CompletionTokens,
        };

        if (endpoint is not null)
        {
            var tracked = await db.AiEndpoints.FirstOrDefaultAsync(e => e.AuthUserId == userId);
            if (tracked is not null)
            {
                tracked.LastTestAt = DateTime.Now;
                tracked.LastTestStatus = result.Ok ? "ok" : "failed";
                tracked.LastTestMessage = Truncate(dto.Message, 500);
                await db.SaveChangesAsync();
            }
        }
        return dto;
    }
}
