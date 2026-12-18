// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;

namespace StudyLife.Client.Components.Reminders;

/// <summary>
/// Presentation-only view of the native effective reminder mode. The native SharedPreferences
/// file remains the single source of truth; this type never invents or persists a selection.
/// </summary>
public sealed record ReminderModeUi(
    string Mode,
    string Scope,
    long ExpiresAtEpochMs,
    bool ExpiredOverride)
{
    public static ReminderModeUi? FromStatus(JsonElement? status)
    {
        if (status is not JsonElement root || root.ValueKind != JsonValueKind.Object) return null;
        if (!root.TryGetProperty("native", out var native) || native.ValueKind != JsonValueKind.Object)
            return null;
        if (!native.TryGetProperty("reminderMode", out var mode) || mode.ValueKind != JsonValueKind.Object)
            return null;
        return FromElement(mode);
    }

    public static ReminderModeUi? FromElement(JsonElement mode)
    {
        if (mode.ValueKind != JsonValueKind.Object) return null;
        var value = Text(mode, "mode");
        if (value is not ("home" or "library" or "silent")) return null;
        var scope = Text(mode, "scope") == "today" ? "today" : "always";
        long expires = 0;
        if (mode.TryGetProperty("expiresAtEpochMs", out var expiresElement)
            && expiresElement.ValueKind == JsonValueKind.Number
            && expiresElement.TryGetInt64(out var parsedExpires))
            expires = parsedExpires;
        bool expired = mode.TryGetProperty("expiredOverride", out var expiredElement)
            && expiredElement.ValueKind == JsonValueKind.True;
        return new ReminderModeUi(value, scope, expires, expired);
    }

    public static string Label(string? mode) => mode switch
    {
        "library" => "图书馆",
        "silent" => "静默",
        _ => "居家",
    };

    public static string Description(string mode) => mode switch
    {
        "library" => "全程无声，短震两次或轻震一次",
        "silent" => "只用通知栏与锁屏消息，不发声、不震动",
        _ => "自然铃声，给课堂清晰的开始与结束",
    };

    public string ModeLabel => Label(Mode);
    public string ScopeLabel => Scope == "today" ? "仅今天" : "长期保持";

    /// <summary>Beijing-time expiry rendered as HH:mm; used only for today-scoped choices.</summary>
    public string ExpiryTimeLabel
    {
        get
        {
            if (ExpiresAtEpochMs <= 0) return "今晚 24:00";
            return StudyLife.Client.Services.LocalDate.Time(
                DateTimeOffset.FromUnixTimeMilliseconds(ExpiresAtEpochMs)
                    .ToOffset(TimeSpan.FromHours(8)).DateTime);
        }
    }

    public string ScopeNote
    {
        get
        {
            if (ExpiredOverride) return "今天的临时选择已到期，已回到居家模式。";
            return Scope == "today"
                ? $"仅今天生效，今晚 24:00 后自动回到居家模式。"
                : "长期保持，重启应用或手机后仍生效。";
        }
    }

    public string CurrentLine => Scope == "today"
        ? $"当前：{ModeLabel} · 仅今天（今晚 24:00 后回到居家）"
        : $"当前：{ModeLabel} · 长期保持";

    public string AckLine => Scope == "today"
        ? $"已切换为{ModeLabel} · 仅今天，立即生效"
        : $"已切换为{ModeLabel} · 长期保持，立即生效";

    private static string Text(JsonElement obj, string name)
    {
        return obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? ""
            : "";
    }
}
