// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Services.Push;

/// <summary>Delivers to Apple devices through <see cref="ApnsSender"/>, which owns payloads,
/// headers, JWT and outcome handling of the Apple push service.</summary>
public sealed class ApnsAppleDevicePush(ApnsSender sender) : IAppleDevicePush
{
    public bool IsAvailable => sender.Enabled;

    public async Task<DeliveryOutcome> SendAlertAsync(AppleDeviceTarget target, PushAlert alert)
        => Map(await sender.SendAlertAsync(target.Token, alert));

    public async Task<DeliveryOutcome> UpdateLiveActivityAsync(LiveActivityTarget target, LiveActivityState state,
        DateTimeOffset staleAt, PushAlert? alert = null)
        => Map(await sender.SendLiveActivityUpdateAsync(target.Token, state.EndsAt, staleAt, state.IsBreak,
            state.SecondsLeft, state.PhaseTotalSeconds, state.Round, state.TotalRounds, alert));

    public async Task<DeliveryOutcome> EndLiveActivityAsync(LiveActivityTarget target, LiveActivityState state)
        => Map(await sender.SendLiveActivityEndAsync(target.Token, state.EndsAt, state.IsBreak,
            state.SecondsLeft, state.PhaseTotalSeconds, state.Round, state.TotalRounds));

    private static DeliveryOutcome Map(ApnsSendOutcome outcome) => outcome switch
    {
        ApnsSendOutcome.Delivered => DeliveryOutcome.Delivered,
        ApnsSendOutcome.ExpiredToken => DeliveryOutcome.TargetGone,
        _ => DeliveryOutcome.Failed,
    };
}
