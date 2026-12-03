// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Services;

/// <summary>
/// The time zone this server runs in, as the IANA id clients and the voice bridge can use
/// (<c>GET /api/system/version</c>, <c>timeZone</c>). StudyAtrium has one zone per server (the
/// container's <c>TZ</c>, docs/ARCHITECTURE.md "Single-Timezone Invariant"); this only reports it.
/// </summary>
public interface IServerTimeZone
{
    /// <summary>The IANA id (e.g. "Europe/Berlin"), or null when the host's zone has none.</summary>
    string? IanaId { get; }
}

/// <summary>Logs one warning at startup when the server cannot name its zone in IANA terms: clients
/// (the Alexa skill among them) then fall back to their own default zone for "today".</summary>
public sealed class ServerTimeZoneStartupCheck(IServerTimeZone zone, ILogger<ServerTimeZoneStartupCheck> logger) : IHostedService
{
    internal const string Warning =
        "The server's time zone has no IANA id, so GET /api/system/version reports no timeZone and clients " +
        "(the Alexa skill) assume their default zone. Set TZ to an IANA zone such as Europe/Berlin.";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (zone.IanaId is null) logger.LogWarning("{ServerTimeZoneWarning}", Warning);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>The zone the process runs in (<see cref="TimeZoneInfo.Local"/>), mapped to an IANA id.</summary>
public sealed class LocalServerTimeZone : IServerTimeZone
{
    public string? IanaId => ToIanaId(TimeZoneInfo.Local);

    /// <summary>Linux and macOS name zones by IANA id already; a Windows host (development only) names
    /// them by Windows id, which is converted. A zone that cannot be named in IANA terms gives null:
    /// no answer is better than a wrong one.</summary>
    public static string? ToIanaId(TimeZoneInfo zone)
    {
        if (zone.HasIanaId) return zone.Id;
        return TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? iana : null;
    }
}
