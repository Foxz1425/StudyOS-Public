// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Shared;

namespace StudyLife.Client.Services;

/// <summary>
/// V5.3 deep links from the study surfaces into the coach and the Netdisk. The subject key is
/// the server's coach key; the pan link is always a real user-visible URL (a bound Netdisk
/// folder/file when one exists, otherwise the Netdisk home) - never a fake "app launch".
/// </summary>
public static class CoachLinks
{
    public static string KeyForSubject(string? subjectName) => (subjectName ?? "").Trim() switch
    {
        "语文" => "chinese",
        "数学" => "math",
        "英语" => "english",
        "物理" => "physics",
        "化学" => "chem",
        "生物" => "bio",
        _ => "head_coach",
    };

    /// <summary>Starts a fresh subject conversation about one task
    /// (<c>ask=1</c> creates the thread, <c>taskKey</c> is sent as the first-turn context).</summary>
    public static string AskUrl(string? subjectName, string? taskKey)
    {
        var url = $"/coach/{KeyForSubject(subjectName)}?ask=1";
        if (!string.IsNullOrWhiteSpace(taskKey))
        {
            url += "&taskKey=" + Uri.EscapeDataString(taskKey);
        }

        return url;
    }

    /// <summary>The first bound Netdisk folder/file of the task, else the Netdisk home. Only
    /// https links are offered so the TWA never gets an intent:// URL (Chrome blocks those in a
    /// Trusted Web Activity - see the V5.3 delivery report).</summary>
    public static string? PanUrl(StudyDayTaskDto? task)
    {
        var assets = task?.Primary ?? [];
        var folder = assets.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.FolderUrl))?.FolderUrl;
        if (!string.IsNullOrWhiteSpace(folder)) return folder;
        var open = assets.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.OpenUrl))?.OpenUrl;
        if (!string.IsNullOrWhiteSpace(open)) return open;
        return "https://pan.baidu.com/";
    }

    public static bool HasBoundLocation(StudyDayTaskDto? task)
    {
        var assets = task?.Primary ?? [];
        return assets.Any(a => !string.IsNullOrWhiteSpace(a.FolderUrl))
               || assets.Any(a => !string.IsNullOrWhiteSpace(a.OpenUrl));
    }
}
