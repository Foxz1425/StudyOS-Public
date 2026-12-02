// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Services.Push;

/// <summary>
/// The push relay every StudyAtrium server sends through: its app id (relay.v1 section 1) and its
/// address. Built in, exactly as the app has them built in - they are not operator configuration.
/// The operator's only choice is whether the integration runs at all
/// (<see cref="Configuration.PushRelayOptions.Enabled"/>).
/// </summary>
public static class PushRelayApp
{
    /// <summary>The app id of the StudyAtrium app at the relay.</summary>
    public const string AppId = "studyatrium";

    /// <summary>The relay's address for this server's own calls: https, a host, nothing else
    /// (relay.v1 section 6.1).</summary>
    public static readonly Uri BaseAddress = new("https://push.studyatrium.app");
}
