// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace StudyLife.Server.Tests;

/// <summary>
/// Minimal local OpenAI-compatible chat-completions server for the AI coach tests. Answers every
/// POST with a fixed assistant message and records the request bodies, so the test can assert
/// what data the coach sent (e.g. the overdue carry-over list) without any external network or a
/// mocking library. The reply body is the strict JSON the real system prompt asks for.
/// </summary>
internal sealed class FakeOpenAiProvider : IDisposable
{
    private readonly HttpListener _listener;
    private readonly List<string> _requests = [];
    public string BaseUrl { get; }

    /// <summary>The assistant message (a JSON string for schedule tests, plain prose otherwise).</summary>
    public string ReplyContent { get; set; }

    /// <summary>"stop" normally; "length" simulates an answer cut off at max_tokens.</summary>
    public string FinishReason { get; set; } = "stop";

    /// <summary>When set, answers with that HTTP status and an error body instead of a completion.</summary>
    public int? FailStatusCode { get; set; }

    public FakeOpenAiProvider(string replyContent)
    {
        ReplyContent = replyContent;
        // Port allocation and binding happen under one lock (see LoopbackHttp): the ephemeral-port
        // probe is inherently racy when many test classes start providers in parallel.
        _listener = LoopbackHttp.Bind(out var prefix);
        BaseUrl = prefix.TrimEnd('/') + "/v1";
        _ = ServeLoopAsync();
    }

    public IReadOnlyList<string> Requests
    {
        get { lock (_requests) return _requests.ToList(); }
    }

    private async Task ServeLoopAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception)
            {
                break;
            }

            try
            {
                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                lock (_requests) _requests.Add(body);

                if (FailStatusCode is int failStatus)
                {
                    var error = Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"mock provider failure\"}}");
                    context.Response.StatusCode = failStatus;
                    context.Response.ContentType = "application/json";
                    context.Response.ContentLength64 = error.Length;
                    await context.Response.OutputStream.WriteAsync(error);
                    context.Response.Close();
                    continue;
                }

                var payload = JsonSerializer.Serialize(new
                {
                    id = "chatcmpl-test",
                    @object = "chat.completion",
                    model = "mock",
                    choices = new[]
                    {
                        new
                        {
                            index = 0,
                            message = new { role = "assistant", content = ReplyContent },
                            finish_reason = FinishReason,
                        },
                    },
                    usage = new { prompt_tokens = 10, completion_tokens = 20, total_tokens = 30 },
                });
                var bytes = Encoding.UTF8.GetBytes(payload);
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
            catch (Exception)
            {
                try { context.Response.Abort(); } catch (Exception) { /* best effort */ }
            }
        }
    }

    public void Dispose()
    {
        try { _listener.Stop(); } catch (Exception) { /* best effort */ }
        try { _listener.Close(); } catch (Exception) { /* best effort */ }
    }
}
