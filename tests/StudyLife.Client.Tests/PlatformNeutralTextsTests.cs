// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;

namespace StudyLife.Client.Tests;

/// <summary>
/// Texts that used to assume a platform: "allow them in Safari's settings" (also shown in Chrome)
/// and "open /link in a browser" (the sign-in screen of every platform, the iOS app included, offers
/// "Link a device with a code"). Read from the shipped tables, in all 26 languages.
/// </summary>
public class PlatformNeutralTextsTests
{
    private static IEnumerable<(string Lang, Dictionary<string, string> Table)> Tables(string table)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "StudyLife.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var files = Directory.GetFiles(Path.Combine(dir!.FullName, "src", "StudyLife.Client", "i18ntext"), $"{table}.*.json");
        Assert.Equal(26, files.Length);
        foreach (var file in files)
        {
            var lang = Path.GetFileNameWithoutExtension(file).Split('.')[1];
            yield return (lang, JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file))!);
        }
    }

    [Fact]
    public void The_notification_blocked_hint_does_not_name_a_browser()
    {
        foreach (var (lang, table) in Tables("SetupText"))
            Assert.DoesNotContain("Safari", table["NotifBlockedMessage"]);
    }

    [Fact]
    public void The_link_a_device_instructions_name_the_sign_in_option_in_every_language()
    {
        foreach (var (lang, table) in Tables("AuthText"))
        {
            var text = table["LinkNewDeviceInstructions"];
            Assert.True(text.Contains("{0}"), $"{lang}: the option's label ({{0}}) is missing");
            Assert.True(text.Contains("/link"), $"{lang}: the browser address is missing");
        }
    }
}
