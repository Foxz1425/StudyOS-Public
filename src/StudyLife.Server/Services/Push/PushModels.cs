// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;

namespace StudyLife.Server.Services.Push;

/// <summary>A registered device of the native app, built by the caller from the stored row.</summary>
public readonly record struct AppleDeviceTarget(string Token);

/// <summary>The Live Activity of one device, built by the caller from the stored row.</summary>
public readonly record struct LiveActivityTarget(string Token);

/// <summary>Visible text of a push: a lock-screen alert, or the audible part of a Live Activity
/// update (without it an update changes the card silently, which is easy to miss while the app
/// is closed).</summary>
public sealed record PushAlert(string Title, string Body)
{
    /// <summary>Reads the alert from the payload JSON the worker builds for Web Push
    /// ({"title":...,"body":...}), so both channels share the payload construction. A missing
    /// title falls back to the app name; a payload that is not JSON is shown raw as the body
    /// instead of being discarded.</summary>
    public static PushAlert FromPayloadJson(string payloadJson)
    {
        var title = "StudyAtrium";
        var body = "";
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.TryGetProperty("title", out var t)) title = t.GetString() ?? title;
            if (doc.RootElement.TryGetProperty("body", out var b)) body = b.GetString() ?? "";
        }
        catch (JsonException)
        {
            body = payloadJson;
        }
        return new PushAlert(title, body);
    }
}

/// <summary>The state a Live Activity card shows. Field set and meaning are fixed by the app's
/// TimerActivityAttributes.ContentState.</summary>
public sealed record LiveActivityState(
    DateTimeOffset EndsAt, bool IsBreak, int SecondsLeft, int PhaseTotalSeconds, int Round, int TotalRounds);

/// <summary>Timing rules of the Live Activity card.</summary>
public static class LiveActivityTiming
{
    /// <summary>Same grace period the app gives its own cards (staleDate = endsAt + 12s): a
    /// remotely updated card must go stale exactly like a locally updated one if the next
    /// transition push does not arrive.</summary>
    public static readonly TimeSpan StaleGrace = TimeSpan.FromSeconds(12);

    public static DateTimeOffset StaleAt(DateTimeOffset endsAt) => endsAt + StaleGrace;
}
