// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Bunit;
using StudyLife.Client.Components.Reminders;

namespace StudyLife.Client.Tests;

/// <summary>
/// Presentation tests for the shared mode selector, the Today island sheet and the native status
/// parser. Native persistence/expiry is covered by JVM + Android instrumented tests.
/// </summary>
public class ReminderModeTests : IDisposable
{
    private readonly BunitContext _ctx = new();
    public ReminderModeTests() => _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
    public void Dispose() => _ctx.Dispose();

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    [Fact]
    public void ModeUi_parses_only_valid_effective_native_status_and_uses_beijing_labels()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var status = Json(new
        {
            native = new
            {
                reminderMode = new
                {
                    mode = "library", scope = "today",
                    expiresAtEpochMs = now + 3600_000L, expiredOverride = false
                }
            }
        });
        var ui = ReminderModeUi.FromStatus(status);
        Assert.NotNull(ui);
        Assert.Equal("library", ui!.Mode);
        Assert.Equal("today", ui.Scope);
        Assert.Equal("图书馆", ui.ModeLabel);
        Assert.Equal("仅今天", ui.ScopeLabel);
        Assert.Contains("仅今天生效", ui.ScopeNote);
        Assert.Contains("今晚 24:00", ui.CurrentLine);

        var expired = ReminderModeUi.FromElement(Json(new
        {
            mode = "silent", scope = "always", expiresAtEpochMs = 0L, expiredOverride = true
        }));
        Assert.NotNull(expired);
        Assert.Contains("已到期", expired!.ScopeNote);

        Assert.Null(ReminderModeUi.FromStatus(Json(new { native = new { } })));
        Assert.Null(ReminderModeUi.FromStatus(null));
        Assert.Null(ReminderModeUi.FromElement(Json(new { mode = "loud", scope = "always" })));
        var home = ReminderModeUi.FromElement(Json(new { mode = "home", scope = "always" }));
        Assert.NotNull(home);
        Assert.Equal("长期保持", home!.ScopeLabel);
        Assert.Equal("静默", ReminderModeUi.Label("silent"));
        Assert.Equal("居家", ReminderModeUi.Label("unknown"));
    }

    [Fact]
    public void ModeSelector_renders_three_unified_modes_and_scope_and_emits_explicit_choices()
    {
        string? chosenMode = null;
        string? chosenScope = null;
        var state = new ReminderModeUi("home", "always", 0L, false);
        var cut = _ctx.Render<ReminderModeSelector>(p => p
            .Add(c => c.State, state)
            .Add(c => c.OnSelectMode, m => chosenMode = m)
            .Add(c => c.OnSelectScope, s => chosenScope = s));

        var modes = cut.FindAll("[data-reminder-mode]");
        Assert.Equal(3, modes.Count);
        Assert.Equal("home", modes[0].GetAttribute("data-reminder-mode"));
        Assert.Equal("library", modes[1].GetAttribute("data-reminder-mode"));
        Assert.Equal("silent", modes[2].GetAttribute("data-reminder-mode"));
        Assert.Equal("true", modes[0].GetAttribute("aria-pressed"));
        Assert.Equal("false", modes[1].GetAttribute("aria-pressed"));
        Assert.Contains("居家", modes[0].TextContent);
        Assert.Contains("图书馆", modes[1].TextContent);
        Assert.Contains("静默", modes[2].TextContent);
        Assert.Equal(3, cut.FindAll(".rm-mode-icon svg").Count);
        Assert.Equal(3, cut.FindAll(".rm-mode-check svg").Count);

        modes[1].Click();
        Assert.Equal("library", chosenMode);
        cut.Find("[data-reminder-scope=today]").Click();
        Assert.Equal("today", chosenScope);
        Assert.Contains("长期保持", cut.Markup);
        Assert.Contains("仅今天", cut.Markup);
        Assert.Contains("重启应用或手机后仍生效", cut.Markup);
    }

    [Fact]
    public void ModeSelector_disabled_while_saving_and_today_scope_explains_expiry()
    {
        var state = new ReminderModeUi("silent", "today", 1797604800000L, false);
        var cut = _ctx.Render<ReminderModeSelector>(p => p
            .Add(c => c.State, state).Add(c => c.Disabled, true));
        Assert.All(cut.FindAll("button"), b => Assert.True(b.HasAttribute("disabled")));
        Assert.Equal("true", cut.Find("[data-reminder-mode=silent]").GetAttribute("aria-pressed"));
        Assert.Equal("true", cut.Find("[data-reminder-scope=today]").GetAttribute("aria-pressed"));
        Assert.Contains("今晚 24:00 后自动回到居家模式", cut.Markup);
        Assert.Contains("当前：静默 · 仅今天", cut.Markup);
    }

    [Fact]
    public void CompactBar_is_closed_by_default_and_open_has_radio_semantics_and_only_three_modes()
    {
        var closed = _ctx.Render<ReminderModeSheet>();
        Assert.DoesNotContain("data-reminder-mode-sheet", closed.Markup);

        string? selected = null;
        bool closedCallback = false;
        var cut = _ctx.Render<ReminderModeSheet>(p => p
            .Add(c => c.Open, true)
            .Add(c => c.State, new ReminderModeUi("library", "today", 1797604800000L, false))
            .Add(c => c.OnSelectMode, m => selected = m)
            .Add(c => c.OnClose, () => closedCallback = true));

        var dialog = cut.Find("[role=dialog]");
        Assert.Equal("true", dialog.GetAttribute("aria-modal"));
        Assert.Equal("提醒模式", dialog.GetAttribute("aria-label"));
        Assert.Contains("居家", dialog.TextContent);
        Assert.Contains("图书馆", dialog.TextContent);
        Assert.Contains("静默", dialog.TextContent);

        // R3.1: only the compact three-mode bar. No scope controls, explanations, close button,
        // footer note or "完整提醒设置" link survive in this overlay.
        Assert.Equal(3, cut.FindAll("[data-reminder-mode]").Count);
        Assert.All(cut.FindAll("[data-reminder-mode]"), b =>
        {
            Assert.Equal("radio", b.GetAttribute("role"));
            Assert.Single(b.QuerySelectorAll(".sf-mode-item__icon"));
            Assert.Empty(b.QuerySelectorAll("small"));
        });
        Assert.Empty(cut.FindAll("[data-reminder-scope]"));
        Assert.Empty(cut.FindAll("a[href='/reminders']"));
        Assert.DoesNotContain("完整提醒设置", cut.Markup);
        Assert.DoesNotContain("立即生效", cut.Markup);
        Assert.DoesNotContain("系统流体云", cut.Markup);
        Assert.Equal("true", cut.Find("[data-reminder-mode=library]").GetAttribute("aria-checked"));
        Assert.Equal("false", cut.Find("[data-reminder-mode=home]").GetAttribute("aria-checked"));

        cut.Find("[data-reminder-mode=home]").Click();
        Assert.Equal("home", selected);
        cut.Find("[data-reminder-mode-sheet]").Click();
        Assert.True(closedCallback);
        // Sibling overlay, never injected into the island button/stage.
        Assert.Empty(cut.FindAll(".sf-island [data-reminder-mode-sheet]"));
    }

    [Fact]
    public void CompactBar_shows_loading_disabled_state_unavailable_and_inline_status_only_when_needed()
    {
        var loading = _ctx.Render<ReminderModeSheet>(p => p
            .Add(c => c.Open, true).Add(c => c.Loading, true)
            .Add(c => c.State, new ReminderModeUi("home", "always", 0L, false)));
        Assert.Equal(3, loading.FindAll("[data-reminder-mode]").Count);
        Assert.All(loading.FindAll("[data-reminder-mode]"), b => Assert.True(b.HasAttribute("disabled")));
        Assert.DoesNotContain("正在读取本机提醒模式", loading.Markup);

        var unavailable = _ctx.Render<ReminderModeSheet>(p => p
            .Add(c => c.Open, true).Add(c => c.Unavailable, true)
            .Add(c => c.State, new ReminderModeUi("home", "always", 0L, false)));
        Assert.Contains("当前环境无法切换提醒模式", unavailable.Markup);
        Assert.All(unavailable.FindAll("[data-reminder-mode]"), b => Assert.True(b.HasAttribute("disabled")));

        var error = _ctx.Render<ReminderModeSheet>(p => p
            .Add(c => c.Open, true)
            .Add(c => c.State, new ReminderModeUi("silent", "always", 0L, false))
            .Add(c => c.Message, "未收到原生提醒组件的响应，请关闭后重试核对。")
            .Add(c => c.MessageIsError, true));
        Assert.Contains("未收到原生提醒组件的响应", error.Markup);
        Assert.Contains("is-error", error.Markup);
        Assert.DoesNotContain("切换不会重排课程", error.Markup);
    }
}
