// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Client.Services;

/// <summary>The app publisher's accessibility statement on legal.lktec.org: the one place for its
/// addresses, next to <see cref="PrivacyPolicyLink"/>.</summary>
public static class AccessibilityStatementLink
{
    public const string German = "https://legal.lktec.org/studyatrium/accessibility/";

    public const string English = "https://legal.lktec.org/en/studyatrium/accessibility/";

    /// <summary>The German page for a German UI, the English page for every other language.</summary>
    public static string For(string? language) =>
        language is not null && language.StartsWith("de", StringComparison.OrdinalIgnoreCase) ? German : English;
}
