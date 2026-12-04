// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Sockets;

namespace StudyLife.Server.Tests;

/// <summary>
/// Binds a loopback <see cref="HttpListener"/> on an ephemeral port for the test doubles that need a
/// tiny local HTTP server (AI provider, push endpoint). Probing a free port with a
/// <see cref="TcpListener"/> and then binding it is inherently racy - especially when xUnit runs many
/// test classes in parallel: another test can take the port between the probe and the bind, and
/// Windows occasionally refuses a just-released loopback port. Allocation therefore runs under one
/// process-wide lock, and a failed bind is retried with a fresh port instead of failing the test.
/// </summary>
internal static class LoopbackHttp
{
    private static readonly object Gate = new();

    public static HttpListener Bind(out string baseUrl)
    {
        lock (Gate)
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                int port;
                using (var probe = new TcpListener(IPAddress.Loopback, 0))
                {
                    probe.Start();
                    port = ((IPEndPoint)probe.LocalEndpoint).Port;
                }

                var candidate = new HttpListener();
                var prefix = $"http://127.0.0.1:{port}/";
                candidate.Prefixes.Add(prefix);
                try
                {
                    candidate.Start();
                    baseUrl = prefix;
                    return candidate;
                }
                catch (HttpListenerException)
                {
                    try { candidate.Close(); } catch (Exception) { /* best effort */ }
                    Thread.Sleep(50);
                }
            }
        }

        throw new InvalidOperationException("Could not start a loopback HTTP listener on a free port.");
    }
}
