// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers;
using System.Text;
using System.Text.Json;

namespace StudyLife.Server.Services.Push;

/// <summary>
/// What a Live Activity push through the relay carries, in the shape the app's relay profile
/// (<c>profiles/studyatrium.json</c> of the relay repository) accepts: the content state of the
/// card and the alert key with its numeric arguments. Pure functions, no I/O; the one place that
/// knows the profile's field list, its bounds and its alert keys.
/// </summary>
internal static class RelayLiveActivityContent
{
    /// <summary>The profile's alert key for a focus phase that begins: "Round %1 of %2 – %3 min focus."</summary>
    public const string FocusKey = "phase.focus";

    /// <summary>The profile's alert key for a break that begins: "Round %1 of %2 done – %3 min break."</summary>
    public const string BreakKey = "phase.break";

    /// <summary>The profile's upper bound of <c>secondsLeft</c> and <c>phaseTotalSeconds</c>.</summary>
    public const int MaxSeconds = 86400;

    /// <summary>The profile's upper bound of <c>round</c> and <c>totalRounds</c>.</summary>
    public const int MaxRounds = 1000;

    /// <summary>relay.v1, section 6.3: a Live Activity token is hex, 32 to 256 characters.</summary>
    private const int MinTokenLength = 32;
    private const int MaxTokenLength = 256;

    /// <summary>
    /// The content state as JSON, with exactly the members, order and JSON types the direct way
    /// sends (<c>ApnsSender.BuildContentState</c>) and the profile demands: <c>endsAt</c> in Unix
    /// seconds, integers written as integers, <c>isPaused</c> always false (only a running timer is
    /// pushed). False, and no JSON, when a value lies outside the profile's bounds: the relay would
    /// refuse it with <c>bad_state</c>, so it is never built; the adapter reports it as
    /// <see cref="DeliveryOutcome.ContentRefused"/> and the worker ends the timer (owner decision
    /// 2026-12-01, see docs/ARCHITECTURE.md).
    /// </summary>
    public static bool TryWriteState(LiveActivityState state, out string json)
    {
        ArgumentNullException.ThrowIfNull(state);
        json = "";
        var endsAt = state.EndsAt.ToUnixTimeSeconds();
        if (endsAt < 0
            || state.SecondsLeft is < 0 or > MaxSeconds
            || state.PhaseTotalSeconds is < 0 or > MaxSeconds
            || state.Round is < 0 or > MaxRounds
            || state.TotalRounds is < 0 or > MaxRounds)
            return false;

        var buffer = new ArrayBufferWriter<byte>(160);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("endsAt", endsAt);
            writer.WriteBoolean("isBreak", state.IsBreak);
            writer.WriteBoolean("isPaused", false);
            writer.WriteNumber("secondsLeft", state.SecondsLeft);
            writer.WriteNumber("phaseTotalSeconds", state.PhaseTotalSeconds);
            writer.WriteNumber("round", state.Round);
            writer.WriteNumber("totalRounds", state.TotalRounds);
            writer.WriteEndObject();
        }
        json = Encoding.UTF8.GetString(buffer.WrittenSpan);
        return true;
    }

    /// <summary>The announcement as the profile's alert key and its three arguments, in this order:
    /// round, total rounds, minutes of the phase that begins (owner decision 2026-11-30). For a
    /// break the round is the one just finished, the same number the direct text names.</summary>
    public static (string Key, IReadOnlyList<double> Args) Alert(PhaseAnnouncement announcement)
    {
        ArgumentNullException.ThrowIfNull(announcement);
        return (announcement.Phase == TimerPhase.Break ? BreakKey : FocusKey,
            [announcement.Round, announcement.TotalRounds, announcement.Minutes]);
    }

    /// <summary>True when <paramref name="token"/> has the shape relay.v1 allows for a Live
    /// Activity token. The direct way accepts a wider alphabet, so a stored token can be usable
    /// there and still not here.</summary>
    public static bool IsActivityToken(string? token) =>
        token is { Length: >= MinTokenLength and <= MaxTokenLength } && token.Length % 2 == 0 && token.All(char.IsAsciiHexDigit);
}
