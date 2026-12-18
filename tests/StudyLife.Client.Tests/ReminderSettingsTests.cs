// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text.Json;
using Bunit;
using StudyLife.Client.Components.Reminders;

namespace StudyLife.Client.Tests;

/// <summary>
/// Android redesign smoke tests for /reminders: one page top bar with the stable native app-info
/// entry marker, real-data hero, three status rows, delayed-test card and graceful handling of a
/// native status without the optional `test` object or without any native bridge at all.
/// </summary>
public class ReminderSettingsTests : IDisposable
{
    private readonly BunitContext _ctx = new();

    public void Dispose() => _ctx.Dispose();

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    private static string BeijingTime(long epochMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(epochMs).ToOffset(TimeSpan.FromHours(8))
            .ToString("HH:mm", CultureInfo.InvariantCulture);

    private void SetupDevices()
    {
        _ctx.JSInterop.Setup<JsonElement?>("StudyOSReminderSync.listReminderDevices")
            .SetResult(Json(new { ok = true, status = 200, devices = Array.Empty<object>() }));
        _ctx.JSInterop.Setup<string?>("StudyOSReminderSync.getNativeDeviceKey").SetResult(null);
    }

    [Fact]
    public void Native_reminders_page_shows_single_topbar_real_next_ring_status_rows_and_test_record()
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var nextMs = nowMs + 60 * 60 * 1000;
        var planMs = nowMs - 30_000;
        var triggerMs = nowMs - 29_900;
        var postedMs = nowMs - 29_800;
        var activeMs = nowMs - 29_700;
        var status = Json(new
        {
            native = new
            {
                postNotificationsGranted = true,
                notificationsEnabled = true,
                exactAlarmsAllowed = true,
                pendingCount = 1,
                pending = new[]
                {
                    new
                    {
                        type = "class_start", triggerAtEpochMs = nextMs, subject = "英语",
                        actionText = "词汇与应用文", title = "", body = "", sessionEndEpochMs = 0L
                    }
                },
                gaps = Array.Empty<string>(),
                channelUpgradeAvailable = false
            },
            sync = new
            {
                active = true, expired = false, coverageEnd = nowMs + 6 * 3600 * 1000,
                syncedAt = nowMs - 60_000, lastFailure = (string?)null
            },
            background = new
            {
                scheduled = true, credentialPresent = true, disabledByUser = false,
                lastOutcome = (string?)null, lastFailure = (string?)null
            },
            test = new
            {
                pending = false, delayedAtEpochMs = planMs, delaySeconds = 30,
                lastKind = "delayed", planAtEpochMs = planMs, triggerAtEpochMs = triggerMs,
                postedAtEpochMs = postedMs, systemActiveAtEpochMs = activeMs,
                userSawAtEpochMs = (long?)null, userHeardAtEpochMs = (long?)null,
                clickAtEpochMs = (long?)null, clickTarget = (string?)null,
                outcome = "POSTED", notificationId = 7303, tag = "studyos-test-delayed"
            }
        });

        _ctx.JSInterop.Setup<JsonElement?>("StudyOSReminderSync.requestNativeStatus").SetResult(status);
        SetupDevices();
        _ctx.JSInterop.Setup<string>("StudyOSReminderSync.openNative", "app_info").SetResult("opened");
        _ctx.JSInterop.Setup<string>("StudyOSReminderSync.openNative", "startup_background").SetResult("opened");
        _ctx.JSInterop.Setup<string>("StudyOSReminderSync.openNativeReminderSettings", "notifications")
            .SetResult("opened");

        var cut = _ctx.Render<ReminderSettings>();
        cut.WaitForAssertion(() => Assert.Contains("下次响铃", cut.Markup));

        // Single page top bar: back -> /, centred StudyOS wordmark, native marker on info button.
        var back = cut.Find("a.rs-topbar-btn");
        Assert.Equal("/", back.GetAttribute("href"));
        Assert.Equal("返回今日", back.GetAttribute("aria-label"));
        Assert.Equal("StudyOS", cut.Find(".rs-topbar-brand").TextContent.Trim());
        var info = cut.Find("button[data-studyos-native-entry]");
        Assert.Equal("info", info.GetAttribute("data-studyos-native-entry"));
        Assert.Equal("应用信息", info.GetAttribute("aria-label"));
        Assert.Equal("button", info.GetAttribute("role"));

        // Heading + computed Beijing date (never hard-coded to the design's 12.18).
        Assert.Equal("课程提醒", cut.Find("#rs-title").TextContent.Trim());
        Assert.Matches(@"^\d{1,2}\.\d{1,2} 周[日一二三四五六]$",
            cut.Find(".rs-headline-date").TextContent.Trim());

        // Hero comes from the real pending item, not a hard-coded 10:55.
        Assert.Equal(BeijingTime(nextMs), cut.Find(".rs-hero-time").TextContent.Trim());
        Assert.Equal("英语 · 词汇与应用文", cut.Find(".rs-hero-subject").TextContent.Trim());

        // Three status rows with the redesign wording and touch-friendly buttons.
        var rows = cut.FindAll(".rs-status-row");
        Assert.Equal(3, rows.Count);
        Assert.Contains("消息通知", rows[0].TextContent);
        Assert.Contains("已允许", rows[0].TextContent);
        Assert.Contains("准时提醒", rows[1].TextContent);
        Assert.Contains("已开启", rows[1].TextContent);
        Assert.Contains("启动与后台", rows[2].TextContent);
        Assert.Contains("待验证", rows[2].TextContent);
        var refresh = cut.Find(".rs-refresh-btn");
        Assert.Equal("刷新状态", refresh.TextContent.Trim());

        // Primary pill enabled with notifications on; delayed 15/30/60 buttons present.
        Assert.False(cut.Find(".rs-mainbtn").HasAttribute("disabled"));
        Assert.Contains("发送测试提醒", cut.Find(".rs-mainbtn").TextContent);
        Assert.Contains("可在锁屏和通知栏检查消息与当前模式的提醒效果", cut.Markup);
        var delays = cut.FindAll(".rs-delayed-btn");
        Assert.Equal(3, delays.Count);
        Assert.Contains("15 秒", delays[0].TextContent);
        Assert.Contains("30 秒", delays[1].TextContent);
        Assert.Contains("60 秒", delays[2].TextContent);

        // Nested test record: kind, times, outcome, id/tag and explicit self-report buttons.
        Assert.Contains("延时测试（30 秒）", cut.Markup);
        Assert.Contains("已提交系统通知", cut.Markup);
        Assert.Contains("7303", cut.Markup);
        Assert.Contains("studyos-test-delayed", cut.Markup);
        Assert.Contains("程序无法自动判断你是否看到或听到", cut.Markup);
        var confirmButtons = cut.FindAll(".rs-test-confirm button");
        Assert.Equal(2, confirmButtons.Count);
        Assert.Equal("我看到了", confirmButtons[0].TextContent.Trim());
        Assert.Equal("我听到了", confirmButtons[1].TextContent.Trim());

        // Top-bar info button -> openNative('app_info').
        info.Click();
        Assert.Single(_ctx.JSInterop.Invocations, i =>
            i.Identifier == "StudyOSReminderSync.openNative" &&
            i.Arguments.Count == 1 && (string?)i.Arguments[0] == "app_info");

        // Status rows reuse the existing settings handler and open the native startup page.
        cut.FindAll(".rs-status-row")[0].Click();
        Assert.Contains(_ctx.JSInterop.Invocations, i =>
            i.Identifier == "StudyOSReminderSync.openNativeReminderSettings" &&
            i.Arguments.Count == 1 && (string?)i.Arguments[0] == "notifications");
        cut.FindAll(".rs-status-row")[2].Click();
        Assert.Contains(_ctx.JSInterop.Invocations, i =>
            i.Identifier == "StudyOSReminderSync.openNative" &&
            i.Arguments.Count == 1 && (string?)i.Arguments[0] == "startup_background");

        // The original manual refresh behaviour stays bound to the new status card footer.
        refresh.Click();
        Assert.True(_ctx.JSInterop.Invocations.Count(i =>
            i.Identifier == "StudyOSReminderSync.requestNativeStatus") >= 2);
    }

    [Fact]
    public void Native_status_without_a_test_object_still_renders_and_schedules_without_faking_confirmation()
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var status = Json(new
        {
            native = new
            {
                postNotificationsGranted = true,
                notificationsEnabled = true,
                exactAlarmsAllowed = true,
                pendingCount = 0,
                pending = Array.Empty<object>(),
                gaps = Array.Empty<string>(),
                channelUpgradeAvailable = false
            },
            sync = new { active = true, expired = false, coverageEnd = nowMs + 3600_000 },
            background = new { scheduled = false, credentialPresent = false, disabledByUser = false }
        });

        _ctx.JSInterop.Setup<JsonElement?>("StudyOSReminderSync.requestNativeStatus").SetResult(status);
        SetupDevices();
        _ctx.JSInterop.Setup<string>("StudyOSReminderSync.scheduleDelayedTest", 15)
            .SetResult("exact_alarm_denied");

        var cut = _ctx.Render<ReminderSettings>();
        cut.WaitForAssertion(() => Assert.Contains("尚未测试", cut.Markup));

        // No test object: empty record, no self-report buttons, buttons still available.
        Assert.Contains("尚无测试记录", cut.Markup);
        Assert.Empty(cut.FindAll(".rs-test-confirm"));
        Assert.Contains("待核对", cut.FindAll(".rs-status-row")[2].TextContent);

        var delays = cut.FindAll(".rs-delayed-btn");
        Assert.Equal(3, delays.Count);
        Assert.All(delays, b => Assert.False(b.HasAttribute("disabled")));

        // Native rejection is surfaced instead of crashing or claiming success.
        delays[0].Click();
        cut.WaitForAssertion(() => Assert.Contains("系统未允许精确闹钟", cut.Markup));
        Assert.Contains(_ctx.JSInterop.Invocations, i =>
            i.Identifier == "StudyOSReminderSync.scheduleDelayedTest" &&
            i.Arguments.Count == 1 && Convert.ToInt32(i.Arguments[0]) == 15);
        Assert.Empty(cut.FindAll(".rs-test-confirm"));
    }

    [Fact]
    public void Browser_without_native_bridge_shows_fallback_and_disables_native_test_controls()
    {
        _ctx.JSInterop.Setup<JsonElement?>("StudyOSReminderSync.requestNativeStatus").SetResult(null);
        _ctx.JSInterop.Setup<JsonElement?>("StudyOSReminderSync.listReminderDevices").SetResult(null);
        _ctx.JSInterop.Setup<string>("StudyOSReminderSync.openNative", "app_info").SetResult("unavailable");

        var cut = _ctx.Render<ReminderSettings>();
        cut.WaitForAssertion(() => Assert.Contains("此环境没有原生提醒", cut.Markup));

        Assert.Contains("未连接安卓原生提醒", cut.Markup);
        Assert.All(cut.FindAll(".rs-status-row"), b => Assert.True(b.HasAttribute("disabled")));
        Assert.True(cut.Find(".rs-mainbtn").HasAttribute("disabled"));
        Assert.All(cut.FindAll(".rs-delayed-btn"), b => Assert.True(b.HasAttribute("disabled")));
        Assert.Contains("不可用", cut.FindAll(".rs-status-value")[0].TextContent);

        cut.Find("button[data-studyos-native-entry]").Click();
        cut.WaitForAssertion(() => Assert.Contains("当前不在 StudyOS Android 应用内", cut.Markup));
    }

    [Fact]
    public void Reminder_settings_keep_the_legacy_long_press_hint_and_gate_the_merged_native_note()
    {
        _ctx.JSInterop.Setup<JsonElement?>("StudyOSReminderSync.requestNativeStatus").SetResult(null);
        _ctx.JSInterop.Setup<JsonElement?>("StudyOSReminderSync.listReminderDevices").SetResult(null);
        _ctx.JSInterop.Setup<string>("StudyOSReminderSync.openNative", "app_info").SetResult("unavailable");

        var cut = _ctx.Render<ReminderSettings>();
        cut.WaitForAssertion(() => Assert.Contains("此环境没有原生提醒", cut.Markup));

        var legacyHint = cut.Find(".rs-mode-hint-legacy");
        Assert.Contains("长按今日页顶部灵动岛", legacyHint.TextContent);
        var mergedHint = cut.Find(".rs-mode-hint-merged");
        Assert.Contains("今日页右上角", mergedHint.TextContent);

        var note = cut.Find(".rs-native-merged-only");
        var text = note.TextContent;
        Assert.Contains("Android 16", text);
        Assert.Contains("ColorOS", text);
        Assert.Contains("Live Alerts", text);
        Assert.Contains("Show Live Updates", text);
        Assert.Contains("锁屏", text);
        Assert.Contains("息屏", text);
        Assert.Contains("AOD", text);
        Assert.Contains("不保证常驻", text);
        Assert.Contains("不再在应用内绘制顶部胶囊", text);
        Assert.Contains("应用正文仍会显示课堂进度与课程", text);
        Assert.Contains("已获允许的普通通知", text);
    }
}
