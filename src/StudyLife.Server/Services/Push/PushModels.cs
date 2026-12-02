// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;

namespace StudyLife.Server.Services.Push;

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

/// <summary>The phase a Live Activity update announces.</summary>
public enum TimerPhase
{
    Focus,
    Break,
}

/// <summary>
/// The phase change a Live Activity update announces, as numbers only: no timer mode name and no
/// text. It is sent as a fixed alert key with these numbers as arguments, and the app holds the
/// strings.
/// </summary>
/// <param name="Phase">The phase that begins.</param>
/// <param name="Round">For a focus phase the round that begins; for a break the round just finished
/// (the round a break belongs to).</param>
/// <param name="TotalRounds">The rounds of the timer mode.</param>
/// <param name="Minutes">The length of the phase that begins.</param>
public sealed record PhaseAnnouncement(TimerPhase Phase, int Round, int TotalRounds, int Minutes);

/// <summary>One Live Activity update as the caller hands it to the push layer.</summary>
/// <param name="State">The state the card shows.</param>
/// <param name="StaleAt">The instant after which the update is worthless (see <see cref="LiveActivityTiming"/>).</param>
/// <param name="Announcement">The phase change (by key and numbers); null for a silent update.</param>
public sealed record LiveActivityUpdate(LiveActivityState State, DateTimeOffset StaleAt, PhaseAnnouncement? Announcement);

/// <summary>Timing rules of the Live Activity card.</summary>
public static class LiveActivityTiming
{
    /// <summary>Same grace period the app gives its own cards (staleDate = endsAt + 12s): a
    /// remotely updated card must go stale exactly like a locally updated one if the next
    /// transition push does not arrive.</summary>
    public static readonly TimeSpan StaleGrace = TimeSpan.FromSeconds(12);

    public static DateTimeOffset StaleAt(DateTimeOffset endsAt) => endsAt + StaleGrace;
}
