// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Services.Outbound;

/// <summary>
/// The handler for a client that talks to exactly ONE host the OPERATOR configured and that is
/// meant to be a public service (today: the push relay, <c>PushRelay:BaseUrl</c>). The counterpart
/// of <see cref="UserSuppliedUrlHttp"/> for trusted configuration: the address is not vetted
/// (an operator may point it wherever the service runs), but the client is as narrow as a
/// client for one fixed endpoint can be.
/// <list type="bullet">
/// <item>No redirects: an answer that points elsewhere is an error of the service, never a reason
/// to send a signed request to another host.</item>
/// <item>No cookies and no credentials: the request authenticates itself (a signature), nothing
/// ambient is attached and nothing a service sets is kept.</item>
/// <item>No proxy: an HTTPS_PROXY/ALL_PROXY variable of the environment does not silently reroute
/// the call. An installation that needs an egress proxy for this host needs a code change, on
/// purpose.</item>
/// <item>A short connect timeout; the request timeout is the consumer's.</item>
/// </list>
/// TLS is the platform's: no certificate callback, so the host's certificate is validated against
/// the system trust store. The add-on clients (<c>AddonTlsTrust</c>) are a different case - they
/// point into the cluster - and keep their own construction.
/// </summary>
public static class OperatorHostHttp
{
    public static SocketsHttpHandler CreateHandler(TimeSpan connectTimeout) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = connectTimeout,
        // Re-resolve the name now and then, like the user-URL handler does.
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };
}
