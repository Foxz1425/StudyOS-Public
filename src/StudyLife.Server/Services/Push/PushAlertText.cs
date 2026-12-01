// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Services.Push;

/// <summary>
/// The product rule for the visible text of an alert on a native device, shared by every way an
/// alert reaches one: title and body are user-influenced (course name, topic) and a lock screen
/// banner shows a few lines at most, so both are capped in UTF-16 code units. Each transport adds
/// its own wire limit on top (the direct Apple payload, the relay's encrypted content).
/// </summary>
public static class PushAlertText
{
    public const int MaxTitleLength = 100;
    public const int MaxBodyLength = 500;

    /// <summary>Cuts <paramref name="value"/> to at most <paramref name="maxLength"/> UTF-16 code
    /// units without splitting a surrogate pair (half an emoji is invalid UTF-8).</summary>
    public static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength) return value;
        var cut = maxLength - 1; // room for the ellipsis
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1])) cut--;
        return string.Concat(value.AsSpan(0, cut), "…");
    }
}
