// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Services.Push;

/// <summary>
/// What a caller does with the stored row after one delivery attempt, and whether the push can
/// still be on its way. The direct Apple way and Web Push only ever produce the first three; the
/// last three exist for the push relay, where "certainly not delivered" and "nobody knows" are
/// different answers and only the first allows sending the same alert another way.
/// </summary>
public enum DeliveryOutcome
{
    /// <summary>The push was accepted for delivery.</summary>
    Delivered,

    /// <summary>The device no longer exists for this way (app uninstalled, token revoked or
    /// malformed): delete the stored row, it will never work again. The push was not delivered,
    /// and sending it to the same device another way is pointless.</summary>
    TargetGone,

    /// <summary>The attempt failed or was not possible, and the push MAY have been delivered or
    /// be on its way (a transient error, no answer, a used-up time budget; also a channel that is
    /// not set up): keep the row, do not retry this push and never send it another way - it
    /// could arrive twice.</summary>
    Failed,

    /// <summary>The registration is known but its credential has run out (a push relay ticket past
    /// its lifetime): keep the row and send nothing more to it until the device has renewed it.
    /// The push was certainly NOT delivered; the device itself may be reachable another way.</summary>
    TargetExpired,

    /// <summary>The registration will never work again although the device may well exist (a
    /// push relay ticket that is not, or no longer, this server's; a stored row that is damaged):
    /// delete the stored row. The push was certainly NOT delivered; the device itself may be
    /// reachable another way.</summary>
    RegistrationInvalid,

    /// <summary>The push was certainly NOT delivered and nothing is wrong with the stored row
    /// (the request was refused before anything was handed on, a limit was reached, the service
    /// could not take it): keep the row and do not retry this push on this way. The device may be
    /// reachable another way.</summary>
    NotDelivered,

    /// <summary>Nothing was sent because what the caller asked to send can never be carried: a
    /// Live Activity state outside the bounds of the app's relay profile (in practice a timer row
    /// from before the input clamp, with a phase end before 1970). Keep the row; sending the same
    /// push again, on this way or another, is pointless - the caller has to send something else
    /// (the worker ends the activity with a valid state and stops the timer).</summary>
    ContentRefused,
}

/// <summary>What an outcome says about the push itself, for the one decision that needs it.</summary>
public static class DeliveryOutcomeExtensions
{
    /// <summary>True when the push certainly did not reach the device on this way AND the device
    /// may still exist: only then may the same alert be sent once on another way without any
    /// risk of showing twice. False for <see cref="DeliveryOutcome.Failed"/> (unknown), for
    /// <see cref="DeliveryOutcome.TargetGone"/> (the device is gone) and for
    /// <see cref="DeliveryOutcome.ContentRefused"/> (the push itself is unusable).</summary>
    public static bool AllowsAnotherWay(this DeliveryOutcome outcome) => outcome
        is DeliveryOutcome.TargetExpired or DeliveryOutcome.RegistrationInvalid or DeliveryOutcome.NotDelivered;

    /// <summary>True when the stored row will never work again and is deleted.</summary>
    public static bool RemovesRegistration(this DeliveryOutcome outcome) => outcome
        is DeliveryOutcome.TargetGone or DeliveryOutcome.RegistrationInvalid;
}
