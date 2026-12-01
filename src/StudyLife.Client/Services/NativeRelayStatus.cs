// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Client.Services;

/// <summary>
/// Where this device stands with the push relay, as a native shell reports it
/// (<see cref="INativePush.GetRelayStatusAsync"/>). Deliberately coarse: it is what a user can act
/// on or needs to know, not the shell's internal run results. The app maps each of its
/// RelayEnrollmentResult values onto exactly one of these (see docs/ARCHITECTURE.md, "Connected
/// services"). New values may only be appended: the app compiles the client in at a pinned tag.
/// </summary>
public enum NativeRelayState
{
    /// <summary>No native shell, or a shell that does not report it (the browser default).</summary>
    NotApplicable = 0,

    /// <summary>The server offers no relay this app takes (none, switched off, another relay instance
    /// or contract). Pushes reach the device on the direct Apple way, if the server has one.</summary>
    NotOffered = 1,

    /// <summary>This device cannot register with the relay (no device attestation, a simulator, a build
    /// without push).</summary>
    DeviceNotSupported = 2,

    /// <summary>Not registered yet, or the server does not hold the registration yet; the app keeps
    /// trying on its own (no push token yet, a run in progress or cut short, a hand-over to repeat).</summary>
    Pending = 3,

    /// <summary>The server holds this device's relay registration.</summary>
    Registered = 4,

    /// <summary>The relay did not register this device (refused, rate limited, unreachable); the app
    /// tries again later, at the latest at its next start.</summary>
    Failed = 5,
}

/// <summary>
/// This device's relay state, and since when it holds (<see cref="Since"/>, when the shell knows it;
/// for <see cref="NativeRelayState.Registered"/> the time of the hand-over the server confirmed).
/// </summary>
public sealed record NativeRelayStatus(NativeRelayState State, DateTimeOffset? Since = null)
{
    /// <summary>The browser's answer, and the default of <see cref="INativePush.GetRelayStatusAsync"/>.</summary>
    public static NativeRelayStatus NotApplicable { get; } = new(NativeRelayState.NotApplicable);
}
