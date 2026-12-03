// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Client.Services;

/// <summary>One thing to say: the text and how urgent it is.</summary>
public readonly record struct Announcement(string Text, bool Assertive);

/// <summary>
/// The one place anything is spoken to a screen reader without moving focus (WCAG 4.1.3). A caller
/// says <see cref="Polite"/> ("the timer entered a break", "3 results") or, only for what must not
/// wait, <see cref="Assertive"/>; the persistent live regions of
/// <see cref="Shared.LiveAnnouncerRegions"/> (one per layout) turn it into speech. Texts are
/// localised by the caller from the i18n tables; this service only carries them.
/// </summary>
public sealed class LiveAnnouncer
{
    /// <summary>Raised for every announcement; the regions component is the one listener.</summary>
    public event Action<Announcement>? Announced;

    /// <summary>Spoken when the screen reader is idle. The default for status changes.</summary>
    public void Polite(string? text) => Say(text, assertive: false);

    /// <summary>Spoken at once, interrupting. Only for something that cannot wait.</summary>
    public void Assertive(string? text) => Say(text, assertive: true);

    private void Say(string? text, bool assertive)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        Announced?.Invoke(new Announcement(text.Trim(), assertive));
    }
}
