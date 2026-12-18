// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Http.Json;
using Microsoft.AspNetCore.Components;
using StudyLife.Client.Services;
using StudyLife.Client.Shared;
using StudyLife.Shared;

namespace StudyLife.Client.Components.Coach;

/// <summary>
/// Inline schedule proposal of the head coach. Apply writes the still-valid sessions in one
/// server transaction; rollback only removes tasks nobody has studied yet. The card never
/// implies that anything was written before the user pressed the button.
/// </summary>
public partial class CoachProposalCard : LocalizedComponentBase<I18nText.CoachText>
{
    [Parameter]
    public ScheduleProposalDto? Proposal { get; set; }

    [Inject]
    private HttpClient Http { get; set; } = default!;

    [Inject]
    private AppStateService State { get; set; } = default!;

    private bool _confirmShortWeek;
    private bool _applying;
    private bool _rollingBack;
    private bool _proposalApplied;
    private bool _proposalRolledBack;
    private bool _isDraft;
    private bool _isSuperseded;
    private string? _actionMessage;
    private bool _actionIsError;
    private ScheduleProposalDto? _lastProposal;

    protected override void OnParametersSet()
    {
        // A new proposal starts a new review - never carry the previous apply state over.
        // Parent re-renders (typing, sending) pass the same instance again, so compare by
        // reference instead of resetting on every render.
        if (ReferenceEquals(Proposal, _lastProposal)) return;
        _lastProposal = Proposal;
        _confirmShortWeek = false;
        _proposalApplied = string.Equals(Proposal?.Status, "applied", StringComparison.Ordinal);
        _proposalRolledBack = string.Equals(Proposal?.Status, "rolled_back", StringComparison.Ordinal);
        _isDraft = string.Equals(Proposal?.Status, "draft", StringComparison.Ordinal);
        _isSuperseded = string.Equals(Proposal?.Status, "superseded", StringComparison.Ordinal);
        _actionMessage = null;
        _actionIsError = false;
    }

    private async Task ApplyAsync()
    {
        if (Proposal is null) return;
        _applying = true;
        _actionMessage = null;
        try
        {
            var response = await Http.PostAsJsonAsync("api/ai/schedule/apply",
                new ApplyScheduleRequestDto
                {
                    ChangeSetId = Proposal.ChangeSetId,
                    ConfirmShortWeek = _confirmShortWeek,
                });
            if (response.IsSuccessStatusCode)
            {
                var result = await response.Content.ReadFromJsonAsync<ScheduleApplyResultDto>();
                if (Proposal is not null) Proposal.Status = "applied";
                _isDraft = false;
                // Only show success once the shared sessions cache has actually refreshed, so a
                // tap on the calendar immediately afterwards can never open the pre-apply list.
                await State.RefreshSessionsFromServerAsync();
                _proposalApplied = true;
                _actionMessage = $"{T.ProposalApplied} ({result?.AppliedCount ?? 0})";
                _actionIsError = false;
            }
            else
            {
                _actionMessage = await ReadErrorAsync(response);
                _actionIsError = true;
            }
        }
        catch (HttpRequestException)
        {
            _actionMessage = T.ApplyError;
            _actionIsError = true;
        }
        finally
        {
            _applying = false;
        }
    }

    private async Task RollbackAsync()
    {
        if (Proposal is null) return;
        _rollingBack = true;
        _actionMessage = null;
        try
        {
            var response = await Http.PostAsJsonAsync(
                $"api/ai/schedule/{Proposal.ChangeSetId}/rollback", new { });
            if (response.IsSuccessStatusCode)
            {
                var result = await response.Content.ReadFromJsonAsync<ScheduleRollbackResultDto>();
                if (Proposal is not null) Proposal.Status = "rolled_back";
                _isDraft = false;
                await State.RefreshSessionsFromServerAsync();
                _proposalRolledBack = true;
                _actionMessage = $"{T.ProposalRolledBack} ({result?.RemovedCount ?? 0})"
                                 + (result is { KeptReasons.Count: > 0 }
                                     ? "\n" + T.ProposalKept + " " + string.Join("；", result.KeptReasons)
                                     : "");
                _actionIsError = false;
            }
            else
            {
                _actionMessage = await ReadErrorAsync(response);
                _actionIsError = true;
            }
        }
        catch (HttpRequestException)
        {
            _actionMessage = T.RollbackError;
            _actionIsError = true;
        }
        finally
        {
            _rollingBack = false;
        }
    }

    private void Discard()
    {
        Proposal = null;
        StateHasChanged();
    }

    private static string ItemTime(ScheduleProposalItemDto item) =>
        $"{LocalDate.Short(item.Start)} {LocalDate.Time(item.Start)}–{LocalDate.Time(item.End)}";

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync();
            if (string.IsNullOrWhiteSpace(body)) return $"HTTP {(int)response.StatusCode}";
            try
            {
                var text = System.Text.Json.JsonSerializer.Deserialize<string>(body);
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
            catch (System.Text.Json.JsonException)
            {
                // not a bare string body - fall through
            }

            return body.Length > 400 ? body[..400] : body;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return $"HTTP {(int)response.StatusCode}";
        }
    }
}
