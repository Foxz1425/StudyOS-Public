// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Server.Data;

namespace StudyLife.Server.Services;

/// <summary>
/// What ending a sign-in session removes besides the session itself: everything the server keeps
/// per device under that session's key - its push registrations and Live Activity token
/// (<see cref="PushService.DeleteBoundToSessionsAsync"/>), its push-relay registration
/// (<see cref="RelayRegistrationService.DeleteBoundToSessionsAsync"/>) and its focus timer
/// (<see cref="DeviceTimers.DeleteBoundToSessionsAsync"/>). The single call every session-ending
/// operation makes (logout, "sign out everywhere else", passkey removal, recovery login), so a new
/// kind of per-device data is added here once instead of at each of them. Expired sessions are
/// covered by the orphan backstops in <see cref="DataRetentionCleaner"/>.
/// </summary>
public static class SessionBoundDeviceData
{
    public static async Task DeleteAsync(StudyLifeDb db, IReadOnlyCollection<int> sessionIds, CancellationToken ct = default)
    {
        if (sessionIds.Count == 0) return;
        await PushService.DeleteBoundToSessionsAsync(db, sessionIds, ct);
        await RelayRegistrationService.DeleteBoundToSessionsAsync(db, sessionIds, ct);
        await DeviceTimers.DeleteBoundToSessionsAsync(db, sessionIds, ct);
    }
}
