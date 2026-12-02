// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Bunit;
using Microsoft.Extensions.DependencyInjection;
using StudyLife.Client.Components.Setup;
using StudyLife.Client.Services;
using StudyLife.Shared;

namespace StudyLife.Client.Tests;

/// <summary>
/// The "Connected services" area of Setup: ConnectedServicesView decides every state, the cards only
/// render it. Texts render as their keys here (see AiConsentFixtures.Register), so the assertions name
/// the key a state must show.
/// </summary>
public class ConnectedServicesTests : ConsentBunitTest
{
    private sealed class FakeNativeAuth(string? host) : INativeAppAuth
    {
        public bool IsAvailable => host is not null;
        public Task<string?> AuthenticateAsync(string startPage) => Task.FromResult<string?>(null);
        public string? ServerHost => host;
        public Task ChangeServerAsync() => Task.CompletedTask;
    }

    /// <summary>An app shell's INativePush as it is written today: without the relay status member.
    /// It must keep compiling, and answer "not applicable" through the interface's default.</summary>
    private sealed class ShellWithoutRelayStatus : INativePush
    {
        public bool IsAvailable => true;
        public Task<bool> RegisterAsync() => Task.FromResult(true);
        public Task<string?> GetEndpointHashAsync() => Task.FromResult<string?>(null);
    }

    private sealed class ShellWithRelayStatus(NativeRelayStatus status, bool pushAvailable = true) : INativePush
    {
        public bool IsAvailable => pushAvailable;
        public Task<bool> RegisterAsync() => Task.FromResult(true);
        public Task<string?> GetEndpointHashAsync() => Task.FromResult<string?>(null);
        public Task<NativeRelayStatus> GetRelayStatusAsync() => Task.FromResult(status);
    }

    private sealed class ThrowingShell : INativePush
    {
        public bool IsAvailable => true;
        public Task<bool> RegisterAsync() => Task.FromResult(true);
        public Task<string?> GetEndpointHashAsync() => Task.FromResult<string?>(null);
        public Task<NativeRelayStatus> GetRelayStatusAsync() => throw new InvalidOperationException("shell");
    }

    private const string ServerId = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    private static SystemCapabilitiesResponseDto Capabilities(
        bool relay, List<string>? types = null, bool ai = false, AiProviderInfoDto? provider = null) => new()
        {
            AiAvailable = ai,
            AiProvider = provider,
            PushRelay = relay
                ? new PushRelayCapabilityDto
                {
                    Enabled = true,
                    AppId = "studyatrium",
                    Contract = "relay.v1",
                    ServerId = ServerId,
                    Types = types ?? [ConnectedServicesView.AlertType, ConnectedServicesView.LiveActivityType],
                }
                : null,
        };

    private IRenderedComponent<SetupConnectedServices> RenderArea(
        SystemCapabilitiesResponseDto? capabilities, INativePush push, string? host = null)
    {
        var server = new ScriptedServer();
        if (capabilities is not null) server.OnJson("GET api/system/capabilities", capabilities);
        AiConsentFixtures.Register(Ctx, server);
        Services.AddSingleton<INativeAppAuth>(new FakeNativeAuth(host));
        Services.AddSingleton(push);
        return Render<SetupConnectedServices>();
    }

    // ── ConnectedServicesView: the decisions ─────────────────────────────────────────────────

    [Fact]
    public void View_ServerWithoutRelayBlock_IsOff()
    {
        var view = ConnectedServicesView.From(Capabilities(relay: false), nativeApp: false, false, NativeRelayStatus.NotApplicable);

        Assert.False(view.Relay.ServerUsesRelay);
        Assert.False(view.Relay.Alerts);
        Assert.Null(view.Relay.ServerId);
        Assert.Equal(RelayDeviceLine.Browser, view.Relay.Device);
        Assert.Equal(PushChannel.WebPush, view.Push);
    }

    [Fact]
    public void View_RelayDisabledOrWithoutTypes_CountsAsOff()
    {
        var disabled = Capabilities(relay: true);
        disabled.PushRelay!.Enabled = false;
        var noTypes = Capabilities(relay: true, types: []);

        Assert.False(ConnectedServicesView.From(disabled, false, false, NativeRelayStatus.NotApplicable).Relay.ServerUsesRelay);
        Assert.False(ConnectedServicesView.From(noTypes, false, false, NativeRelayStatus.NotApplicable).Relay.ServerUsesRelay);
    }

    [Fact]
    public void View_ServerOn_ListsExactlyTheTypesItSends()
    {
        var view = ConnectedServicesView.From(
            Capabilities(relay: true, types: [ConnectedServicesView.AlertType, ConnectedServicesView.BackgroundType]),
            false, false, NativeRelayStatus.NotApplicable);

        Assert.True(view.Relay.ServerUsesRelay);
        Assert.True(view.Relay.Alerts);
        Assert.False(view.Relay.LiveActivities);
        Assert.True(view.Relay.Background);
        Assert.Equal(ServerId, view.Relay.ServerId);
    }

    [Theory]
    [InlineData(NativeRelayState.Registered, RelayDeviceLine.Registered, PushChannel.AppleViaRelay)]
    [InlineData(NativeRelayState.Pending, RelayDeviceLine.Pending, PushChannel.AppleViaRelay)]
    [InlineData(NativeRelayState.Failed, RelayDeviceLine.Failed, PushChannel.AppleViaRelay)]
    [InlineData(NativeRelayState.DeviceNotSupported, RelayDeviceLine.DeviceNotSupported, PushChannel.AppleViaRelay)]
    [InlineData(NativeRelayState.NotOffered, RelayDeviceLine.NotOffered, PushChannel.AppleViaRelay)]
    [InlineData(NativeRelayState.NotApplicable, RelayDeviceLine.Unknown, PushChannel.AppleViaRelay)]
    public void View_AppOnARelayServer_ShowsWhatTheDeviceReports(
        NativeRelayState state, RelayDeviceLine line, PushChannel channel)
    {
        var since = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

        var view = ConnectedServicesView.From(Capabilities(relay: true), nativeApp: true, true, new NativeRelayStatus(state, since));

        Assert.Equal(line, view.Relay.Device);
        Assert.Equal(channel, view.Push);
        // "Since" belongs to a registration only.
        Assert.Equal(state == NativeRelayState.Registered ? since : null, view.Relay.DeviceSince);
    }

    [Fact]
    public void View_AppOnAServerWithoutRelay_HidesTheDeviceLine()
    {
        var view = ConnectedServicesView.From(
            Capabilities(relay: false), nativeApp: true, true, new NativeRelayStatus(NativeRelayState.NotOffered));

        Assert.Equal(RelayDeviceLine.Hidden, view.Relay.Device);
        // No direct way any more: a server without the relay sends the app nothing.
        Assert.Equal(PushChannel.Unavailable, view.Push);
    }

    [Fact]
    public void View_AppWithoutPush_SaysUnavailable()
    {
        var view = ConnectedServicesView.From(
            Capabilities(relay: true), nativeApp: true, nativePushAvailable: false,
            new NativeRelayStatus(NativeRelayState.DeviceNotSupported));

        Assert.Equal(PushChannel.Unavailable, view.Push);
    }

    [Fact]
    public void View_AiAddon_EveryState()
    {
        AiAddonState Ai(SystemCapabilitiesResponseDto c) =>
            ConnectedServicesView.From(c, false, false, NativeRelayStatus.NotApplicable).Ai;

        Assert.Equal(AiAddonState.NotConfigured, Ai(Capabilities(relay: false)));
        Assert.Equal(AiAddonState.ProviderUnknown, Ai(Capabilities(relay: false, ai: true)));
        Assert.Equal(AiAddonState.ExternalProviders,
            Ai(Capabilities(relay: false, ai: true, provider: new AiProviderInfoDto { AnyExternal = true })));
        Assert.Equal(AiAddonState.LocalOnly,
            Ai(Capabilities(relay: false, ai: true, provider: new AiProviderInfoDto { AnyExternal = false })));
    }

    // ── INativePush: the browser default and the app's compatibility ─────────────────────────

    [Fact]
    public async Task Browser_ReportsNotApplicable()
    {
        var status = await new NoNativePush().GetRelayStatusAsync();

        Assert.Equal(NativeRelayState.NotApplicable, status.State);
        Assert.Null(status.Since);
    }

    [Fact]
    public async Task AShellWithoutTheNewMember_GetsTheDefault()
    {
        INativePush shell = new ShellWithoutRelayStatus();

        Assert.Same(NativeRelayStatus.NotApplicable, await shell.GetRelayStatusAsync());
    }

    [Fact]
    public void RelayStates_KeepTheirWireValues()
    {
        // The app compiles the client in at a pinned tag: values may only be appended, never renumbered.
        Assert.Equal(
            new[] { 0, 1, 2, 3, 4, 5 },
            Enum.GetValues<NativeRelayState>().Select(v => (int)v));
        Assert.Equal(
            new[] { "NotApplicable", "NotOffered", "DeviceNotSupported", "Pending", "Registered", "Failed" },
            Enum.GetNames<NativeRelayState>());
    }

    // ── The cards ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ServerOff_TheRelayCardSaysSoAndOffersNoToggle()
    {
        var cut = RenderArea(Capabilities(relay: false), new NoNativePush());

        var card = cut.WaitForElement("#push-relay");
        Assert.Contains("RelayOff", card.TextContent);
        Assert.Contains("RelayStateOff", card.QuerySelector(".relay-state")!.TextContent);
        Assert.Contains("relay-state-off", card.QuerySelector(".relay-state")!.ClassName);
        Assert.Null(card.QuerySelector(".relay-types"));
        Assert.Contains("RelayOperator", card.TextContent);
        Assert.Empty(card.QuerySelectorAll("input"));
        // The browser line (Web Push needs no relay) is there either way.
        Assert.Contains("RelayDeviceBrowser", card.QuerySelector(".relay-device")!.TextContent);
    }

    [Fact]
    public void ServerOn_InTheBrowser_ShowsTypesAndThatWebPushNeedsNoRelay()
    {
        var cut = RenderArea(Capabilities(relay: true), new NoNativePush());

        var card = cut.WaitForElement("#push-relay");
        Assert.Contains("RelayOn", card.QuerySelector(".relay-lead")!.TextContent);
        Assert.Contains("relay-state-on", card.QuerySelector(".relay-state")!.ClassName);
        var types = card.QuerySelectorAll(".relay-types li").Select(li => li.TextContent.Trim()).ToList();
        Assert.Equal(new[] { "RelayTypeAlert", "RelayTypeLiveActivity" }, types);
        Assert.Contains("RelayDeviceBrowser", card.QuerySelector(".relay-device")!.TextContent);
        Assert.Contains("PushWeb", cut.Find("#connected-services").TextContent);
    }

    [Theory]
    [InlineData(NativeRelayState.Registered, "RelayDeviceRegistered", "relay-dot-ok")]
    [InlineData(NativeRelayState.Pending, "RelayDevicePending", "relay-dot-wait")]
    [InlineData(NativeRelayState.Failed, "RelayDeviceFailed", "relay-dot-fail")]
    [InlineData(NativeRelayState.DeviceNotSupported, "RelayDeviceNotSupported", "relay-dot-neutral")]
    [InlineData(NativeRelayState.NotOffered, "RelayDeviceNotOffered", "relay-dot-neutral")]
    [InlineData(NativeRelayState.NotApplicable, "RelayDeviceUnknown", "relay-dot-neutral")]
    public void ServerOn_InTheApp_ShowsThisDevicesState(NativeRelayState state, string key, string tone)
    {
        var cut = RenderArea(Capabilities(relay: true), new ShellWithRelayStatus(new NativeRelayStatus(state)), "studylife.example.com");

        var device = cut.WaitForElement("#push-relay .relay-device");
        Assert.Equal(key, device.QuerySelector("dd span:not(.relay-dot)")!.TextContent.Trim());
        Assert.Contains(tone, device.QuerySelector(".relay-dot")!.ClassName);
        Assert.Equal("true", device.QuerySelector(".relay-dot")!.GetAttribute("aria-hidden"));
    }

    [Fact]
    public void ServerOn_InTheApp_ARegistrationWithATimeSaysSince()
    {
        var since = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var cut = RenderArea(Capabilities(relay: true),
            new ShellWithRelayStatus(new NativeRelayStatus(NativeRelayState.Registered, since)), "studylife.example.com");

        Assert.Contains("RelayDeviceRegisteredSince", cut.WaitForElement("#push-relay .relay-device").TextContent);
        Assert.Contains("PushAppleRelay", cut.Find("#connected-services").TextContent);
    }

    [Fact]
    public void ServerOff_InTheApp_ShowsNoDeviceLine()
    {
        var cut = RenderArea(Capabilities(relay: false),
            new ShellWithRelayStatus(new NativeRelayStatus(NativeRelayState.NotOffered)), "studylife.example.com");

        var card = cut.WaitForElement("#push-relay");
        Assert.Null(card.QuerySelector(".relay-device"));
        Assert.Contains("PushUnavailable", cut.Find("#connected-services").TextContent);
    }

    [Fact]
    public void AShellThatFails_StillShowsTheCards()
    {
        var cut = RenderArea(Capabilities(relay: true), new ThrowingShell(), "studylife.example.com");

        Assert.Contains("RelayDeviceUnknown", cut.WaitForElement("#push-relay .relay-device").TextContent);
    }

    [Fact]
    public void TheServerSwitchLivesInTheOverview_InTheAppOnly()
    {
        var app = RenderArea(Capabilities(relay: false), new NoNativePush(), "studylife.example.com");
        Assert.Contains("ServerConnectedTo", app.WaitForElement("#connected-services #native-server").TextContent);
    }

    [Fact]
    public void InTheBrowser_NoServerRow()
    {
        var cut = RenderArea(Capabilities(relay: false), new NoNativePush());

        cut.WaitForElement("#connected-services");
        Assert.Empty(cut.FindAll("#native-server"));
    }

    [Fact]
    public void CapabilitiesUnavailable_SaysSoAndShowsNoRelayClaim()
    {
        var cut = RenderArea(null, new NoNativePush());

        var status = cut.WaitForElement("#connected-services [role=status]");
        Assert.Contains("LoadFailed", status.TextContent);
        Assert.Empty(cut.FindAll("#push-relay"));
    }

    [Fact]
    public void Privacy_IsBehindARealButton_AndHoldsTheServerIdForSupport()
    {
        var cut = RenderArea(Capabilities(relay: true), new NoNativePush());
        var button = cut.WaitForElement("#push-relay button");
        var panel = cut.Find("#push-relay-privacy");

        Assert.Equal("false", button.GetAttribute("aria-expanded"));
        Assert.Equal("push-relay-privacy", button.GetAttribute("aria-controls"));
        Assert.True(panel.HasAttribute("hidden"));
        // The server id appears nowhere outside the details.
        Assert.DoesNotContain(ServerId, cut.Find(".relay-head").TextContent);

        button.Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("true", cut.Find("#push-relay button").GetAttribute("aria-expanded"));
            Assert.False(cut.Find("#push-relay-privacy").HasAttribute("hidden"));
        });
        var details = cut.Find("#push-relay-privacy");
        Assert.Equal(4, details.QuerySelectorAll("li").Length);
        Assert.Contains("RelayPrivacyLiveActivity", details.TextContent);
        Assert.Equal(ServerId, details.QuerySelector(".relay-server-id code")!.TextContent);
    }

    [Fact]
    public void BothCards_AreLabelledSectionsWithAHeading()
    {
        var cut = RenderArea(Capabilities(relay: true), new NoNativePush());
        cut.WaitForElement("#push-relay");

        foreach (var section in cut.FindAll("section.setup-section"))
        {
            var labelledBy = section.GetAttribute("aria-labelledby");
            Assert.False(string.IsNullOrEmpty(labelledBy));
            var heading = cut.Find($"#{labelledBy}");
            Assert.Equal("H2", heading.TagName);
            Assert.False(string.IsNullOrWhiteSpace(heading.TextContent));
        }
        Assert.Equal(2, cut.FindAll("section.setup-section").Count);
    }

    [Fact]
    public void ABundledOverview_IsUsedWithoutAnExtraRequest()
    {
        var server = new ScriptedServer();
        AiConsentFixtures.Register(Ctx, server);
        Services.AddSingleton<INativeAppAuth>(new FakeNativeAuth(null));
        Services.AddSingleton<INativePush>(new NoNativePush());
        var overview = new SetupOverviewDto { Capabilities = Capabilities(relay: true) };

        var cut = Render<SetupConnectedServices>(p => p
            .Add(c => c.Overview, overview)
            .Add(c => c.OverviewTask, Task.FromResult<SetupOverviewDto?>(overview)));

        Assert.Contains("RelayOn", cut.WaitForElement("#push-relay .relay-lead").TextContent);
        Assert.Equal(0, server.Count("GET api/system/capabilities"));
    }
}
