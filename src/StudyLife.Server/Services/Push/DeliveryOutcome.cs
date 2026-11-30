// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Services.Push;

/// <summary>What a caller does with the stored row after one delivery attempt.</summary>
public enum DeliveryOutcome
{
    /// <summary>The push was accepted for delivery.</summary>
    Delivered,

    /// <summary>The device or registration no longer exists (app uninstalled, token revoked or
    /// malformed): delete the stored row, it will never work again.</summary>
    TargetGone,

    /// <summary>The attempt failed or was not possible (transient error, channel not set up): keep
    /// the row and do not retry this push.</summary>
    Failed,
}
