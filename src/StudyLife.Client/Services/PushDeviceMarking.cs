// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Shared;

namespace StudyLife.Client.Services;

/// <summary>
/// Which entry of the push device list is "this device". Pure: no I/O, so the rule is decided (and
/// tested) here and <c>PushDeviceManager</c> only renders. A browser subscription is recognised by
/// the hash of its own endpoint, computed identically on both sides; a native device that is reached
/// through the push relay has no endpoint (its shell reports no hash), and the server marks it by the
/// sign-in session of the request (<see cref="PushSubscriptionListItemDto.IsCurrentDevice"/>).
/// </summary>
public static class PushDeviceMarking
{
    /// <summary>The entry is the Web Push subscription of this browser. A relay entry has an empty
    /// hash and never matches, and without a local hash (no permission, no push, the app) nothing does.</summary>
    public static bool IsThisBrowserSubscription(PushSubscriptionListItemDto device, string? currentEndpointHash)
    {
        ArgumentNullException.ThrowIfNull(device);
        return !string.IsNullOrEmpty(currentEndpointHash)
            && device.EndpointHash.Length > 0
            && device.EndpointHash == currentEndpointHash;
    }

    /// <summary>The entry is this device, by either rule.</summary>
    public static bool IsThisDevice(PushSubscriptionListItemDto device, string? currentEndpointHash)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.IsCurrentDevice || IsThisBrowserSubscription(device, currentEndpointHash);
    }
}
