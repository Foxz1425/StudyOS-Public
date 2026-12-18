// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;
using StudyLife.Server.Services;

namespace StudyLife.Server.Gaokao;

/// <summary>
/// V5.3.4 daily rolling check. Runs once on startup (catching up after a restart) and then at
/// 05:00 local every day, before the 08:00 study window. Each user is processed in its own DI
/// scope under CurrentUserAccessor.BeginBackgroundScope, the same pattern as the existing
/// background reminder service. No network/AI call is made: the deterministic planner keeps the
/// timetable usable even when an AI provider is unavailable.
/// </summary>
public sealed class PlanAutoScheduleHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<PlanAutoScheduleHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await SweepAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var next = PlanAutoScheduleService.NextDailyCheck(DateTime.Now);
                var delay = next - DateTime.Now;
                if (delay > TimeSpan.Zero) await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            await SweepAsync(stoppingToken);
        }
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        List<int> userIds;
        try
        {
            using var listScope = scopeFactory.CreateScope();
            var db = listScope.ServiceProvider.GetRequiredService<StudyLifeDb>();
            userIds = await db.PlanAutoScheduleStates.IgnoreQueryFilters()
                .Where(s => s.Enabled).Select(s => s.AuthUserId).ToListAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Auto schedule sweep could not list enabled users");
            return;
        }

        foreach (var userId in userIds)
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                using var scope = scopeFactory.CreateScope();
                using var userScope = CurrentUserAccessor.BeginBackgroundScope(userId);
                var scheduler = scope.ServiceProvider.GetRequiredService<IPlanAutoScheduleService>();
                var result = await scheduler.RunAsync(userId, null, ct);
                if (result.Status == "error")
                    logger.LogWarning("Auto schedule check for user {UserId}: {Message}", userId, result.Message);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Auto schedule check failed for user {UserId}", userId);
            }
        }
    }
}
