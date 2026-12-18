// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using StudyLife.Client.Services;
using StudyLife.Client.Shared;
using StudyLife.Shared;

namespace StudyLife.Client.Pages;

/// <summary>
/// One coach conversation. Messages live on the server (per user), so the same session is
/// available after a reload, an app restart or on the desktop. A question is stored before the
/// provider is called: if the model is unreachable the student's text is kept as a failed message
/// and can be retried with the same client id (also after a reload) without creating a duplicate.
/// The head coach's schedule proposal is rendered inline and applied only after an explicit
/// confirmation; ending the conversation can record the three-level feedback and one summary.
/// </summary>
public partial class CoachChat : LocalizedComponentBase<I18nText.CoachText>
{
    [Parameter]
    public string CoachKey { get; set; } = "";

    [Parameter]
    public int ThreadId { get; set; }

    [Inject]
    private HttpClient Http { get; set; } = default!;

    [Inject]
    private NavigationManager Nav { get; set; } = default!;

    [Inject]
    private IJSRuntime JS { get; set; } = default!;

    private AiCoachSessionDto? _session;
    private List<AiCoachMessageDto> _messages = [];
    private string _coachName = "";
    private string _draft = "";
    private bool _loaded;
    private bool _error;
    private bool _sending;
    private bool _loadingOlder;
    private bool _finishing;
    private bool _requestSchedule;
    private bool _hasMore;
    private int? _nextBeforeSequence;
    private string? _notice;
    private bool _noticeIsError;
    private bool _contextTruncated;
    private ScheduleProposalDto? _proposal;
    private bool _showFinish;
    private string _feedbackNote = "";
    private AiTeachingSummaryDto? _summary;

    private string ThreadsUrl => $"/coach/{CoachKey}";
    private bool IsHead => _session?.RoleId == "head_coach";
    private bool CanSend => _session is { Archived: false };

    protected override async Task OnTextLoadedAsync()
    {
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        _loaded = false;
        _error = false;
        try
        {
            var detail = await Http.GetFromJsonAsync<AiCoachSessionDetailDto>(
                $"api/ai/sessions/{ThreadId}", StudyLifeJson.Options);
            if (detail is null || !string.Equals(detail.Session.RoleId, CoachKey, StringComparison.Ordinal))
            {
                _error = true;
            }
            else
            {
                _session = detail.Session;
                _coachName = detail.Session.RoleName;
                _messages = detail.Messages;
                _hasMore = detail.HasMore;
                _nextBeforeSequence = detail.NextBeforeSequence;
            }
        }
        catch (HttpRequestException)
        {
            _error = true;
        }

        _loaded = true;
    }

    private async Task RefreshAsync()
    {
        try
        {
            var detail = await Http.GetFromJsonAsync<AiCoachSessionDetailDto>(
                $"api/ai/sessions/{ThreadId}", StudyLifeJson.Options);
            if (detail is null) return;
            _session = detail.Session;
            _messages = detail.Messages;
            _hasMore = detail.HasMore;
            _nextBeforeSequence = detail.NextBeforeSequence;
        }
        catch (HttpRequestException)
        {
            // keep the already rendered transcript; the notice from the failed call stays visible
        }
    }

    private async Task SendAsync()
    {
        var text = _draft.Trim();
        if (text.Length == 0 || _sending || !CanSend) return;
        _draft = "";
        // The schedule request is per message: a switch that stays on would turn every later
        // question into a proposal. Reset it as soon as the message is sent.
        var scheduleForThisMessage = IsHead && _requestSchedule;
        _requestSchedule = false;
        await SubmitAsync(text, Guid.NewGuid().ToString("N"), scheduleForThisMessage);
    }

    private async Task SubmitAsync(string content, string clientMessageId, bool? requestSchedule = null)
    {
        if (_sending) return;
        _sending = true;
        _notice = null;
        _proposal = null;

        if (content.Length > 0)
        {
            _messages.Add(new AiCoachMessageDto
            {
                Author = "user",
                Content = content,
                CreatedAt = DateTime.Now,
                Status = "processing",
                ClientMessageId = clientMessageId,
            });
            await ScrollToBottomAsync();
        }

        var ok = false;
        try
        {
            var response = await Http.PostAsJsonAsync(
                $"api/ai/sessions/{ThreadId}/messages",
                new AiCoachTurnRequestDto
                {
                    Content = content,
                    ClientMessageId = clientMessageId,
                    RequestSchedule = requestSchedule ?? (IsHead && _requestSchedule),
                    EnforceFixedSlotPolicy = true,
                },
                StudyLifeJson.Options);

            if (response.IsSuccessStatusCode)
            {
                var result = await response.Content.ReadFromJsonAsync<AiCoachTurnResponseDto>(StudyLifeJson.Options);
                _proposal = result?.Proposal;
                if (result?.Context is { Truncated: true }) _contextTruncated = true;
                ok = true;
            }
            else
            {
                _notice = await ReadErrorAsync(response) + " " + T.MessageKept;
                _noticeIsError = true;
            }
        }
        catch (HttpRequestException)
        {
            _notice = T.SendError;
            _noticeIsError = true;
        }

        await RefreshAsync();
        if (!ok && content.Length > 0 && _messages.All(m => m.ClientMessageId != clientMessageId))
        {
            // The request never reached the server: give the text back instead of losing it.
            _draft = content;
        }

        _sending = false;
        await ScrollToBottomAsync();
    }

    private async Task RetryAsync(AiCoachMessageDto message)
    {
        if (message.ClientMessageId is null || _sending) return;
        await SubmitAsync("", message.ClientMessageId);
    }

    private async Task LoadOlderAsync()
    {
        if (_loadingOlder || _nextBeforeSequence is not int before) return;
        _loadingOlder = true;
        try
        {
            var older = await Http.GetFromJsonAsync<AiCoachSessionDetailDto>(
                $"api/ai/sessions/{ThreadId}?beforeSequence={before}&limit=50", StudyLifeJson.Options);
            if (older is not null)
            {
                _messages.InsertRange(0, older.Messages);
                _hasMore = older.HasMore;
                _nextBeforeSequence = older.NextBeforeSequence;
            }
        }
        catch (HttpRequestException)
        {
            _notice = T.ThreadLoadError;
            _noticeIsError = true;
        }
        finally
        {
            _loadingOlder = false;
        }
    }

    private async Task FinishAsync(string feedback)
    {
        if (_finishing) return;
        _finishing = true;
        _notice = null;
        try
        {
            var response = await Http.PostAsJsonAsync(
                $"api/ai/sessions/{ThreadId}/finish",
                new FinishAiCoachSessionRequestDto
                {
                    Feedback = feedback,
                    Note = string.IsNullOrWhiteSpace(_feedbackNote) ? null : _feedbackNote.Trim(),
                    IncludeAiInference = true,
                },
                StudyLifeJson.Options);
            if (response.IsSuccessStatusCode)
            {
                _summary = await response.Content.ReadFromJsonAsync<AiTeachingSummaryDto>(StudyLifeJson.Options);
                _showFinish = false;
                _notice = T.FinishSaved;
                _noticeIsError = false;
                await RefreshAsync();
            }
            else
            {
                _notice = await ReadErrorAsync(response);
                _noticeIsError = true;
            }
        }
        catch (HttpRequestException)
        {
            _notice = T.SendError;
            _noticeIsError = true;
        }
        finally
        {
            _finishing = false;
        }
    }

    private async Task ArchiveAsync()
    {
        try
        {
            var response = await Http.DeleteAsync($"api/ai/sessions/{ThreadId}");
            if (response.IsSuccessStatusCode)
            {
                Nav.NavigateTo(ThreadsUrl);
                return;
            }
            _notice = await ReadErrorAsync(response);
            _noticeIsError = true;
        }
        catch (HttpRequestException)
        {
            _notice = T.SendError;
            _noticeIsError = true;
        }
    }

    private string FeedbackText(string? value) => value switch
    {
        AiTeachingFeedback.Mastered => T.FeedbackMastered,
        AiTeachingFeedback.Shaky => T.FeedbackShaky,
        AiTeachingFeedback.NotUnderstood => T.FeedbackNotUnderstood,
        _ => "",
    };

    private async Task OnComposerKeyDown(KeyboardEventArgs args)
    {
        if (args.Key == "Enter" && !args.ShiftKey && !args.CtrlKey && !args.AltKey)
        {
            await SendAsync();
        }
    }

    private async Task ScrollToBottomAsync()
    {
        try
        {
            await JS.InvokeVoidAsync("eval",
                "var e=document.getElementById('qf-chat-scroll'); if(e){e.scrollTop=e.scrollHeight;}");
        }
        catch (JSException)
        {
            // scrolling is cosmetic - a browser without eval support still gets the message
        }
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync();
            if (string.IsNullOrWhiteSpace(body)) return $"HTTP {(int)response.StatusCode}";
            try
            {
                var text = JsonSerializer.Deserialize<string>(body);
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
            catch (JsonException)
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
