// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.JSInterop;
using StudyLife.Client.Services;

namespace StudyLife.Client.Tests;

public class UiLanguageStartupTests
{
    /// <summary>A web view with a fixed localStorage entry and navigator.languages.</summary>
    private sealed class FakeWebView(string? stored, string? languages, bool languagesThrow = false) : IJSRuntime
    {
        /// <summary>What the startup wrote to localStorage itself (not through the library).</summary>
        public List<string> Written { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            if (identifier == "localStorage.setItem" && args is [UiLanguageStartup.StorageKey, string value])
            {
                Written.Add(value);
                return ValueTask.FromResult(default(TValue)!);
            }
            object? answer = identifier switch
            {
                "localStorage.getItem" when args is [UiLanguageStartup.StorageKey] => stored,
                "navigator.languages.join" when languagesThrow => throw new JSException("not available"),
                "navigator.languages.join" when args is [","] => languages,
                _ => throw new InvalidOperationException("unexpected JS call " + identifier),
            };
            return ValueTask.FromResult((TValue)answer!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => InvokeAsync<TValue>(identifier, args);
    }

    private static async Task<(string Language, List<string> Stored)> RunAsync(FakeWebView js, bool hasPriorUse = false, string? prescribed = null)
    {
        var stored = new List<string>();
        var language = await UiLanguageStartup.ApplyAsync(js, l => { stored.Add(l); return Task.CompletedTask; }, hasPriorUse, prescribed);
        return (language, stored);
    }

    [Fact]
    public async Task First_start_in_an_english_browser_is_stored_as_english()
    {
        var (language, stored) = await RunAsync(new(null, "en-US,en"));
        Assert.Equal("en", language);
        Assert.Equal(new[] { "en" }, stored);
    }

    [Fact]
    public async Task First_start_in_a_german_browser_is_german()
    {
        var (language, stored) = await RunAsync(new(null, "de-DE,de,en"));
        Assert.Equal("de", language);
        Assert.Equal(new[] { "de" }, stored);
    }

    [Fact]
    public async Task First_start_in_an_unsupported_language_falls_back_to_english()
    {
        // Neither Japanese nor Korean is supported; Chinese (zh-CN) would now be a match, so it
        // must not appear here - this test is about the fallback when nothing matches.
        var (language, stored) = await RunAsync(new(null, "ja-JP,ko-KR"));
        Assert.Equal("en", language);
        Assert.Equal(new[] { "en" }, stored);
    }

    [Fact]
    public async Task Stored_choice_is_kept_and_told_to_the_library_without_rewriting_storage()
    {
        var js = new FakeWebView("fr", "en-US");
        var (language, told) = await RunAsync(js);
        Assert.Equal("fr", language);
        Assert.Equal(new[] { "fr" }, told);
        Assert.Empty(js.Written);
    }

    [Fact]
    public async Task Region_tag_left_by_an_older_version_is_normalised_once()
    {
        var (language, stored) = await RunAsync(new("en-GB", "de"));
        Assert.Equal("en", language);
        Assert.Equal(new[] { "en" }, stored);
    }

    [Fact]
    public async Task Existing_session_without_a_stored_choice_keeps_german_and_stores_it()
    {
        var (language, stored) = await RunAsync(new(null, "en-US"), hasPriorUse: true);
        Assert.Equal("de", language);
        Assert.Equal(new[] { "de" }, stored);
    }

    [Fact]
    public async Task Web_view_without_navigator_languages_gives_english()
    {
        var (language, _) = await RunAsync(new(null, null, languagesThrow: true));
        Assert.Equal("en", language);
    }

    [Fact]
    public async Task The_decided_language_is_written_even_when_the_library_skips_its_own_persistence()
    {
        // The library's SetCurrentLanguageAsync returns early when it already shows the language it
        // detected from navigator.languages; the start must still leave a stored choice behind.
        var js = new FakeWebView(null, "en");
        await RunAsync(js);
        Assert.Equal(new[] { "en" }, js.Written);
    }

    [Fact]
    public async Task A_stored_choice_equal_to_the_decision_is_still_told_to_the_library()
    {
        // The native app shell had a stored "en" and the library's own current language stayed empty,
        // so read aloud sent ?lang= (empty). The library must be told every start; it returns early
        // itself when it already shows that language.
        var (language, set) = await RunAsync(new("en", "en"));
        Assert.Equal("en", language);
        Assert.Equal(new[] { "en" }, set);
    }

    [Theory]
    [InlineData("fr", "fr", null)]
    [InlineData("pt-BR", "pt", null)]
    [InlineData("", "de", "de-DE,en")]
    [InlineData(null, "en", "xx")]
    public async Task The_current_code_is_never_empty(string? library, string expected, string? device)
    {
        var js = new FakeWebView(null, device);
        var code = await UiLanguageStartup.GetCurrentCodeAsync(js, () => Task.FromResult(library!));
        Assert.Equal(expected, code);
    }

    [Fact]
    public async Task The_current_code_falls_back_to_the_stored_choice_when_the_library_is_empty()
    {
        var code = await UiLanguageStartup.GetCurrentCodeAsync(new FakeWebView("sv", "en"), () => Task.FromResult(""));
        Assert.Equal("sv", code);
    }

    [Fact]
    public async Task A_stored_choice_is_not_written_again()
    {
        var js = new FakeWebView("fr", "en");
        await RunAsync(js);
        Assert.Empty(js.Written);
    }

    [Fact]
    public async Task A_prescribed_language_wins_over_the_stored_choice_and_the_device()
    {
        var js = new FakeWebView("de", "de-DE");
        var (language, stored) = await RunAsync(js, hasPriorUse: true, prescribed: "en");
        Assert.Equal("en", language);
        Assert.Equal(new[] { "en" }, stored);
        Assert.Equal(new[] { "en" }, js.Written);
    }

    [Fact]
    public async Task An_unsupported_prescribed_language_falls_through_to_the_normal_rule()
    {
        var (language, _) = await RunAsync(new("fr", "en"), prescribed: "ja");
        Assert.Equal("fr", language);
    }
}
