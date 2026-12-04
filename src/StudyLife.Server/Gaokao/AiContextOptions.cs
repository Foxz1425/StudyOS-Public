// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Gaokao;

/// <summary>
/// Token budget of the V5.3 teaching context. Estimates are deterministic (characters divided by
/// <see cref="CharsPerToken"/>, conservative for Chinese) - they are a safety limit, not a claim
/// about the supplier's tokenizer or bill. The output budget is reserved separately and is never
/// part of the input budget.
/// </summary>
public sealed class AiContextOptions
{
    public const string SectionName = "AiContext";

    /// <summary>Hard cap for everything sent as input (system prompt + context + history + question).</summary>
    public int InputTokenBudget { get; set; } = 6000;

    /// <summary>Maximum slice of the input budget the transcript may use.</summary>
    public int HistoryTokenBudget { get; set; } = 2200;

    /// <summary>max_tokens sent to the provider for a teaching turn.</summary>
    public int OutputMaxTokens { get; set; } = 1200;

    /// <summary>Conservative character-per-token ratio for mixed Chinese/English text.</summary>
    public double CharsPerToken { get; set; } = 2.0;

    /// <summary>Most recent transcript messages considered (raw rows are always kept).</summary>
    public int MaxHistoryMessages { get; set; } = 12;

    /// <summary>Maximum teaching summaries injected into the head-coach context.</summary>
    public int MaxSummaries { get; set; } = 6;

    /// <summary>Independent input budget for the V5.2 scheduling context, which is larger than a
    /// teaching turn but still bounded; optional blocks are dropped until it fits.</summary>
    public int SchedulingInputTokenBudget { get; set; } = 16000;

    /// <summary>Input budget of the one explicit end-of-session summary call.</summary>
    public int SummaryInputTokenBudget { get; set; } = 4000;

    /// <summary>Last-line guard for the serialized request (all messages) before the HTTP call.</summary>
    public int MaxRequestChars { get; set; } = 60_000;

    /// <summary>Lease after which a 'processing' message/summary may be reclaimed (crashed request).</summary>
    public int ProcessingLeaseMinutes { get; set; } = 3;

    public static int EstimateTokens(string? text, double charsPerToken) =>
        string.IsNullOrEmpty(text) ? 0 : (int)Math.Ceiling(text.Length / Math.Max(1.0, charsPerToken));
}
