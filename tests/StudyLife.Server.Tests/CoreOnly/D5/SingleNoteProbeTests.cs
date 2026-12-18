// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao.CoreOnly.Feedback;

namespace StudyLife.Server.Tests.CoreOnly.D5;

public class SingleNoteProbeTests
{
    [Fact]
    public async Task It_checks_one_note_by_account_and_never_returns_note_content()
    {
        using var factory = new CustomWebApplicationFactory();
        const string content = "D5-SECRET-NOTE-CONTENT-7741";
        var noteId = 0;
        await factory.WithDbAsync(async db =>
        {
            var note = new NoteEntity
            {
                AuthUserId = 1,
                Title = "私有笔记",
                Content = content,
                IsMarkdown = true,
                CourseId = null,
                SessionId = null,
                CreatedAt = new DateTime(2026, 12, 18, 9, 0, 0),
                UpdatedAt = new DateTime(2026, 12, 18, 9, 30, 0),
            };
            db.Notes.Add(note);
            await db.SaveChangesAsync();
            noteId = note.Id;
        });

        var result = await factory.WithDbAsync(db => new SingleNoteProbe(db).CheckAsync(1, noteId));
        var json = JsonSerializer.Serialize(result);

        Assert.True(result.Exists);
        Assert.True(result.HasContent);
        Assert.Equal(content.Length, result.ContentLength);
        Assert.True(result.IsMarkdown);
        Assert.False(result.CoachContextSupported);
        Assert.Equal(SingleNoteProbe.CoachContextUnavailableReason, result.ReasonCode);
        Assert.DoesNotContain(content, json);
        Assert.DoesNotContain("私有笔记", json);
    }

    [Fact]
    public async Task Another_account_or_a_missing_id_is_indistinguishable_from_not_found()
    {
        using var factory = new CustomWebApplicationFactory();
        var noteId = 0;
        await factory.WithDbAsync(async db =>
        {
            var note = new NoteEntity
            {
                AuthUserId = 2,
                Title = "另一个账号的笔记",
                Content = "OTHER-ACCOUNT-NOTE",
                CreatedAt = new DateTime(2026, 12, 18, 9, 0, 0),
                UpdatedAt = new DateTime(2026, 12, 18, 9, 0, 0),
            };
            db.Notes.Add(note);
            await db.SaveChangesAsync();
            noteId = note.Id;
        });

        var fromAccount1 = await factory.WithDbAsync(db => new SingleNoteProbe(db).CheckAsync(1, noteId));
        var missing = await factory.WithDbAsync(db => new SingleNoteProbe(db).CheckAsync(1, noteId + 100_000));
        var owner = await factory.WithDbAsync(db => new SingleNoteProbe(db).CheckAsync(2, noteId));

        Assert.False(fromAccount1.Exists);
        Assert.Equal(SingleNoteProbe.NotFoundReasonCode, fromAccount1.ReasonCode);
        Assert.False(missing.Exists);
        Assert.Equal(SingleNoteProbe.NotFoundReasonCode, missing.ReasonCode);
        Assert.True(owner.Exists);
        Assert.Equal(SingleNoteProbe.CoachContextUnavailableReason, owner.ReasonCode);
    }
}
