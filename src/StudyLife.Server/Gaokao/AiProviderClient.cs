// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace StudyLife.Server.Gaokao;

public sealed record AiChatMessage(string Role, string Content);

public sealed record AiCompletionResult
{
    public bool Ok { get; init; }
    public string? Content { get; init; }
    public string? Error { get; init; }
    public int? PromptTokens { get; init; }
    public int? CompletionTokens { get; init; }
    public long LatencyMs { get; init; }
    public int StatusCode { get; init; }
    public string Model { get; init; } = "";
    /// <summary>"stop" | "length" | ... : "length" means the answer was cut off at max_tokens, so a
    /// JSON-only reply is incomplete and must not be silently treated as a plain-text answer.</summary>
    public string? FinishReason { get; init; }
}

/// <summary>
/// Minimal OpenAI-compatible chat-completions client (OpenAI, DeepSeek, Moonshot, local
/// llama.cpp/Ollama/vLLM gateways, ...). Deliberately no SDK dependency: one POST with
/// {model, messages, temperature} and the documented usage/choices fields.
///
/// The API key is passed in explicitly by the caller (decrypted in memory only), never stored in
/// this class, never logged, and never echoed back in an error message.
/// </summary>
public sealed class AiProviderClient(IHttpClientFactory httpClientFactory, ILogger<AiProviderClient> logger)
{
    public const string HttpClientName = "studyos-ai-provider";

    public async Task<AiCompletionResult> CompleteAsync(
        string baseUrl,
        string apiKey,
        string model,
        int timeoutSeconds,
        IReadOnlyList<AiChatMessage> messages,
        int? maxTokens,
        double temperature,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var url = BuildEndpoint(baseUrl);
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = messages.Select(m => new { role = m.Role, content = m.Content }).ToArray(),
            ["temperature"] = temperature,
            ["stream"] = false,
        };
        if (maxTokens is int max) payload["max_tokens"] = max;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 300)));

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(payload),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("StudyOS/1.0 (OpenAI-compatible client)");

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            stopwatch.Stop();

            if (!response.IsSuccessStatusCode)
            {
                logger.LogInformation("AI provider returned HTTP {Status}", (int)response.StatusCode);
                return new AiCompletionResult
                {
                    Ok = false,
                    StatusCode = (int)response.StatusCode,
                    Error = $"服务商返回 HTTP {(int)response.StatusCode}：{ExtractError(body)}",
                    LatencyMs = stopwatch.ElapsedMilliseconds,
                    Model = model,
                };
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var content = root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array
                          && choices.GetArrayLength() > 0
                          && choices[0].TryGetProperty("message", out var message)
                          && message.TryGetProperty("content", out var messageContent)
                ? messageContent.GetString()
                : null;
            var returnedModel = root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            var finishReason = root.TryGetProperty("choices", out var finishChoices) && finishChoices.ValueKind == JsonValueKind.Array
                               && finishChoices.GetArrayLength() > 0
                               && finishChoices[0].TryGetProperty("finish_reason", out var finish)
                               && finish.ValueKind == JsonValueKind.String
                ? finish.GetString()
                : null;
            int? promptTokens = null, completionTokens = null;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("prompt_tokens", out var p) && p.TryGetInt32(out var prompt)) promptTokens = prompt;
                if (usage.TryGetProperty("completion_tokens", out var c) && c.TryGetInt32(out var completion)) completionTokens = completion;
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                return new AiCompletionResult
                {
                    Ok = false,
                    StatusCode = (int)response.StatusCode,
                    Error = "服务商返回了空内容。",
                    LatencyMs = stopwatch.ElapsedMilliseconds,
                    Model = returnedModel ?? model,
                    PromptTokens = promptTokens,
                    CompletionTokens = completionTokens,
                };
            }

            return new AiCompletionResult
            {
                Ok = true,
                Content = content,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                StatusCode = (int)response.StatusCode,
                Model = returnedModel ?? model,
                PromptTokens = promptTokens,
                CompletionTokens = completionTokens,
                FinishReason = finishReason,
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            return new AiCompletionResult
            {
                Ok = false,
                Error = $"请求超时（{Math.Clamp(timeoutSeconds, 5, 300)} 秒）。请检查 Base URL、网络或代理。",
                LatencyMs = stopwatch.ElapsedMilliseconds,
                Model = model,
            };
        }
        catch (HttpRequestException ex)
        {
            stopwatch.Stop();
            return new AiCompletionResult
            {
                Ok = false,
                Error = $"无法连接到服务商：{ex.Message}",
                LatencyMs = stopwatch.ElapsedMilliseconds,
                Model = model,
            };
        }
        catch (JsonException)
        {
            stopwatch.Stop();
            return new AiCompletionResult
            {
                Ok = false,
                Error = "服务商返回的内容不是合法 JSON。",
                LatencyMs = stopwatch.ElapsedMilliseconds,
                Model = model,
            };
        }
    }

    /// <summary>"https://api.deepseek.com/v1" or ".../v1/" or a full ".../chat/completions".</summary>
    public static Uri BuildEndpoint(string baseUrl)
    {
        var trimmed = (baseUrl ?? "").Trim().TrimEnd('/');
        var full = trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed + "/chat/completions";
        return new Uri(full, UriKind.Absolute);
    }

    /// <summary>Validated at save time; this is the last line of defence against a bad stored value.</summary>
    public static bool IsValidBaseUrl(string? baseUrl, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            error = "Base URL 不能为空。";
            return false;
        }
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri))
        {
            error = "Base URL 必须是完整的 http(s) 地址。";
            return false;
        }
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        {
            error = "Base URL 只支持 http 或 https。";
            return false;
        }
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "Base URL 不能包含用户名或密码。";
            return false;
        }
        if (string.IsNullOrEmpty(uri.Host))
        {
            error = "Base URL 缺少主机名。";
            return false;
        }
        return true;
    }

    private static string ExtractError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message))
                    return Truncate(message.GetString());
                if (error.ValueKind == JsonValueKind.String)
                    return Truncate(error.GetString());
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw body.
        }
        return Truncate(body);
    }

    private static string Truncate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "（无错误详情）";
        var clean = text.Trim().ReplaceLineEndings(" ");
        return clean.Length <= 300 ? clean : clean[..300] + "…";
    }
}
