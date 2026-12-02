// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Client.Services;

/// <summary>
/// Additive push-channel hook for native app shells (same pattern as INativeAppAuth):
/// if a native implementation is available (iOS app with the aps-environment entitlement, i.e.
/// paid signing - see the studylife-app repo), NotificationService hands push registration to the
/// shell instead of creating a web push subscription; the shell registers the device with the push
/// relay (api/push/relay-registration). In the browser (NoNativePush) IsAvailable is always false and the existing
/// VAPID web push flow runs exactly as before.
/// </summary>
public interface INativePush
{
    bool IsAvailable { get; }

    /// <summary>Registers this device so the server can push to it. Idempotent - repeated calls only
    /// refresh the registration. False on failure (e.g. no permission, no network). Older shells
    /// still call the retired api/push/subscribe-apns, which the server accepts and ignores.</summary>
    Task<bool> RegisterAsync();

    /// <summary>Hash of a push endpoint that identifies this device in the device list. A shell
    /// that is reached through the push relay has no endpoint and returns null: the server marks
    /// its device by the sign-in session instead (PushSubscriptionListItemDto.IsCurrentDevice).</summary>
    Task<string?> GetEndpointHashAsync();

    /// <summary>
    /// Whether THIS device is registered with the push relay for the current server, for the
    /// "Connected services" card. Read-only: it reports what the shell last saw and never starts a
    /// registration. Only a native shell can know it; the default says
    /// <see cref="NativeRelayState.NotApplicable"/>, so the browser and an app shell from before
    /// this member keep compiling and working unchanged (same reason as IClientPlatform's defaults).
    /// </summary>
    Task<NativeRelayStatus> GetRelayStatusAsync() => Task.FromResult(NativeRelayStatus.NotApplicable);
}

/// <summary>Default registration in the browser client: no native channel exists there.</summary>
public sealed class NoNativePush : INativePush
{
    public bool IsAvailable => false;
    public Task<bool> RegisterAsync() => Task.FromResult(false);
    public Task<string?> GetEndpointHashAsync() => Task.FromResult<string?>(null);
    public Task<NativeRelayStatus> GetRelayStatusAsync() => Task.FromResult(NativeRelayStatus.NotApplicable);
}
