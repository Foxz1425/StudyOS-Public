// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Data;

namespace StudyLife.Server.Gaokao.CoreOnly.Feedback;

public sealed record NoteCapabilityResult(
    int AccountId,
    int NoteId,
    bool Exists,
    bool HasContent,
    int ContentLength,
    bool IsMarkdown,
    int? CourseId,
    int? SessionId,
    DateTimeOffset? UpdatedAt,
    bool CoachContextSupported,
    string ReasonCode);

/// <summary>
/// D5's single-note capability check: verifies that exactly one note belongs to the supplied
/// authenticated account and reports metadata only (never the title or content). It does not
/// call a model, a webhook or any network endpoint. The current coach context builder reads
/// SelfNote/self-feedback fields on study records, not NoteEntity rows, so
/// <see cref="CoachContextSupported"/> is false until D6 intentionally wires a user-selected
/// single-note input; a note must never be assumed to have reached the head coach.
/// </summary>
public sealed class SingleNoteProbe
{
    public const string NotFoundReasonCode = "not-found-or-not-owned";
    public const string CoachContextUnavailableReason = "coach-context-does-not-read-notes";

    private readonly StudyLifeDb _db;

    public SingleNoteProbe(StudyLifeDb db) => _db = db;

    public async Task<NoteCapabilityResult> CheckAsync(
        int authenticatedAccountId, int noteId, CancellationToken ct = default)
    {
        if (authenticatedAccountId <= 0 || noteId <= 0)
            return Missing(authenticatedAccountId, noteId);

        // Explicit account predicate on the unfiltered set so this works in background/test
        // scopes too; callers must pass the authenticated account, never a client-supplied id.
        var note = await _db.Notes.AsNoTracking().IgnoreQueryFilters()
            .Where(n => n.Id == noteId && n.AuthUserId == authenticatedAccountId)
            .Select(n => new { n.Content, n.IsMarkdown, n.CourseId, n.SessionId, n.UpdatedAt })
            .FirstOrDefaultAsync(ct);
        if (note is null)
            return Missing(authenticatedAccountId, noteId);

        return new NoteCapabilityResult(
            authenticatedAccountId,
            noteId,
            Exists: true,
            HasContent: !string.IsNullOrWhiteSpace(note.Content),
            ContentLength: note.Content.Length,
            IsMarkdown: note.IsMarkdown,
            CourseId: note.CourseId,
            SessionId: note.SessionId,
            UpdatedAt: StudyTime.FromBeijingWallClock(note.UpdatedAt),
            CoachContextSupported: false,
            ReasonCode: CoachContextUnavailableReason);
    }

    private static NoteCapabilityResult Missing(int accountId, int noteId) =>
        new(accountId, noteId, Exists: false, HasContent: false, ContentLength: 0,
            IsMarkdown: false, CourseId: null, SessionId: null, UpdatedAt: null,
            CoachContextSupported: false, ReasonCode: NotFoundReasonCode);
}
