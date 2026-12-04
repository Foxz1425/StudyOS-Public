// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using StudyLife.Client.Services;
using StudyLife.Client.Shared;
using StudyLife.Shared;

namespace StudyLife.Client.Pages;

/// <summary>
/// "/prepare" - the two-day material preparation page. It reads real launch tasks (today + the
/// next study day), merges them by resource, and offers the folder-level binding entrance the V5
/// UI lacked. A folder binding is inheritance, not verification: the page keeps saying "folder
/// entry only" and shows the exact file name to look for. Answer resources keep the server-side
/// attempt gate: no URL is requested for a locked entry, and binding never unlocks it.
///
/// It never downloads, proxies or scans anything; the browser opens the user's own Netdisk link.
/// </summary>
public partial class Prepare : LocalizedComponentBase<I18nText.PrepareText>
{
    [Inject] private HttpClient Http { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    private StudyResourcePrepDto? _prep;
    private List<StudyResourceRootDto> _allRoots = [];
    private HashSet<string> _usedRootKeys = new(StringComparer.Ordinal);
    private bool _loaded;
    private bool _busy;
    private string? _message;
    private bool _messageIsError;

    private string? _bindingKey;
    private string _bindUrl = "";
    private string _bindKind = "file";
    private string _bindFile = "";

    private string? _rootBindKey;
    private string _rootUrl = "";

    private IEnumerable<StudyPrepEntryDto> PrimaryEntries =>
        _prep?.Entries.Where(e => !e.Locked && e.Roles.Contains("primary")) ?? [];

    private IEnumerable<StudyPrepEntryDto> LockedEntries =>
        _prep?.Entries.Where(e => e.Locked) ?? [];

    private IEnumerable<StudyPrepEntryDto> ExtraEntries =>
        _prep?.Entries.Where(e => !e.Locked && !e.Roles.Contains("primary")) ?? [];

    protected override async Task OnTextLoadedAsync() => await LoadAsync();

    private async Task LoadAsync()
    {
        _loaded = false;
        try
        {
            _prep = await Http.GetFromJsonAsync<StudyResourcePrepDto>(
                "api/studyplan/resources/prep?days=2", StudyLifeJson.Options);
            _allRoots = await Http.GetFromJsonAsync<List<StudyResourceRootDto>>(
                "api/studyplan/asset-roots", StudyLifeJson.Options) ?? [];
            _usedRootKeys = _prep?.Roots.Select(r => r.Key).ToHashSet(StringComparer.Ordinal) ?? [];
            if (_prep is null) SetMessage(T.LoadError, true);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or TaskCanceledException)
        {
            _prep = null;
            SetMessage(T.LoadError, true);
        }
        finally
        {
            _loaded = true;
        }
    }

    // ── Actions ─────────────────────────────────────────────────────────────

    private async Task OpenAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            await JS.InvokeVoidAsync("studylifeOpenUrl", url);
        }
        catch (JSException)
        {
            SetMessage(url, true);
        }
    }

    private async Task CopyAsync(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        await JS.InvokeVoidAsync("studylifeCopyText", text);
        SetMessage(T.Copied, false);
    }

    private void BeginBind(string key, string? openUrl, string linkKind, string mediaKind, string fileName)
    {
        _bindingKey = key;
        // A locked entry has no server-side URL at all; the field stays empty so binding a new
        // link never reveals the gated one.
        _bindUrl = openUrl ?? "";
        _bindKind = linkKind == "file" ? "file"
            : linkKind is "folder" or "root_folder" ? "folder"
            : mediaKind is "pdf" or "video" or "paper" or "answer" or "practice" ? "file"
            : "folder";
        _bindFile = fileName;
        _rootBindKey = null;
    }

    private void BeginRootBind(StudyResourceRootDto root)
    {
        _rootBindKey = root.Key;
        _rootUrl = root.FolderUrl ?? "";
        _bindingKey = null;
    }

    private async Task SaveBindingAsync(string key)
    {
        _busy = true;
        try
        {
            var response = await Http.PostAsJsonAsync($"api/studyplan/assets/{key}/bind", new BindLaunchAssetRequestDto
            {
                Url = _bindUrl,
                LinkKind = _bindKind,
                FileName = string.IsNullOrWhiteSpace(_bindFile) ? null : _bindFile,
            });
            if (response.IsSuccessStatusCode)
            {
                _bindingKey = null;
                await LoadAsync();
                SetMessage(T.BindingSaved, false);
            }
            else
            {
                SetMessage(await ReadErrorAsync(response), true);
            }
        }
        catch (HttpRequestException)
        {
            SetMessage(T.BindingError, true);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task UnbindAssetAsync(string key)
    {
        _busy = true;
        try
        {
            var response = await Http.PostAsJsonAsync($"api/studyplan/assets/{key}/unbind", new { });
            if (response.IsSuccessStatusCode) await LoadAsync();
            else SetMessage(await ReadErrorAsync(response), true);
        }
        catch (HttpRequestException)
        {
            SetMessage(T.BindingError, true);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task MarkStateAsync(string key, string state)
    {
        _busy = true;
        try
        {
            var response = await Http.PostAsJsonAsync($"api/studyplan/assets/{key}/state",
                new MarkStudyAssetStateRequestDto { State = state });
            if (response.IsSuccessStatusCode)
            {
                await LoadAsync();
                SetMessage(T.StateSaved, false);
            }
            else
            {
                SetMessage(await ReadErrorAsync(response), true);
            }
        }
        catch (HttpRequestException)
        {
            SetMessage(T.StateError, true);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task SaveRootAsync()
    {
        if (_rootBindKey is null) return;
        _busy = true;
        try
        {
            var response = await Http.PostAsJsonAsync($"api/studyplan/asset-roots/{_rootBindKey}/bind",
                new BindLaunchRootRequestDto { FolderUrl = _rootUrl });
            if (response.IsSuccessStatusCode)
            {
                _rootBindKey = null;
                await LoadAsync();
                SetMessage(T.RootSaved, false);
            }
            else
            {
                SetMessage(await ReadErrorAsync(response), true);
            }
        }
        catch (HttpRequestException)
        {
            SetMessage(T.RootError, true);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task UnbindRootAsync(string key)
    {
        _busy = true;
        try
        {
            var response = await Http.PostAsJsonAsync($"api/studyplan/asset-roots/{key}/bind",
                new BindLaunchRootRequestDto { FolderUrl = "" });
            if (response.IsSuccessStatusCode) await LoadAsync();
            else SetMessage(await ReadErrorAsync(response), true);
        }
        catch (HttpRequestException)
        {
            SetMessage(T.RootError, true);
        }
        finally
        {
            _busy = false;
        }
    }

    // ── Presentation helpers ────────────────────────────────────────────────

    private string RootChain(StudyPrepEntryDto entry) =>
        entry.Breadcrumb.Count > 0 ? string.Join(" / ", entry.Breadcrumb) : entry.RootDisplayName;

    private string StateText(StudyPrepEntryDto entry)
    {
        if (entry.Locked) return T.StateLocked;
        return entry.BindingState switch
        {
            "missing" => T.StateMissing,
            "ambiguous" => T.StateAmbiguous,
            "verified" when entry.LinkKind is "folder" or "root_folder" => T.StateFolderOnly,
            "verified" => T.StateReady,
            _ when entry.OpenUrl is not null && entry.InheritsRootFolder => T.StateFolderOnly,
            _ => T.StateUnbound,
        };
    }

    private string StateClass(StudyPrepEntryDto entry)
    {
        if (entry.Locked) return "is-brand";
        if (entry.BindingState == "missing" || entry.BindingState == "ambiguous") return "is-warn";
        if (entry.OpenUrl is not null && entry.LinkKind is ("file" or "folder")) return "is-ok";
        if (entry.OpenUrl is not null) return "is-brand";
        return "is-warn";
    }

    private string MediaLabel(string mediaKind) => mediaKind switch
    {
        "pdf" => T.MediaPdf,
        "video" => T.MediaVideo,
        "paper" => T.MediaPaper,
        "answer" => T.MediaAnswer,
        "practice" => T.MediaPractice,
        "study_material" => T.MediaStudyMaterial,
        "folder" => T.MediaFolder,
        _ => T.MediaStudyMaterial,
    };

    private static string MediaIcon(string mediaKind) => mediaKind switch
    {
        "pdf" or "paper" => "▤",
        "video" => "▶",
        "answer" => "✓",
        "practice" => "✎",
        "study_material" => "◫",
        "folder" => "▣",
        _ => "◻",
    };

    private void SetMessage(string? text, bool isError)
    {
        _message = text;
        _messageIsError = isError;
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response)
    {
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<ClientProblemDetails>(StudyLifeJson.Options);
            return problem?.Detail ?? problem?.Title ?? response.ReasonPhrase ?? "";
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException)
        {
            return response.ReasonPhrase ?? "";
        }
    }

    private sealed class ClientProblemDetails
    {
        public string? Title { get; set; }
        public string? Detail { get; set; }
    }
}
