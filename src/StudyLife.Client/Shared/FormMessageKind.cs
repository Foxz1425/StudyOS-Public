// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Client.Shared;

/// <summary>What a <see cref="FormMessage"/> says: an error is spoken at once, the others when the
/// screen reader is idle.</summary>
public enum FormMessageKind
{
    Error,
    Success,
    Info,
}
