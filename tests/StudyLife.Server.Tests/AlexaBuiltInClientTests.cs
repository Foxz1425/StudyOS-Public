// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StudyLife.Server.Auth;
using StudyLife.Server.Configuration;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>The test host with <c>Alexa__Enabled=false</c>: an operator who switched the skill off.</summary>
public sealed class AlexaDisabledFactory : CustomWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Alexa:Enabled", "false");
    }
}

/// <summary>The test host on a server in a zone that is not the machine's.</summary>
public sealed class TokyoServerFactory : CustomWebApplicationFactory
{
    private sealed class FixedZone(string? id) : IServerTimeZone
    {
        public string? IanaId => id;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IServerTimeZone>();
            services.AddSingleton<IServerTimeZone>(new FixedZone("Asia/Tokyo"));
        });
    }
}

/// <summary>
/// The built-in OAuth client of the Alexa skill (voice-bridge ADR 0001, sections 6 and 14): on by
/// default, public consent info, an exact redirect URI on the bridge's link host, one key per link
/// without revoking the earlier ones, each link revocable on its own.
/// </summary>
public class AlexaBuiltInClientTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string ClientId = "studyatrium-alexa";
    private const string CallbackUri = "https://voice.studyatrium.app/oauth/callback";

    private readonly CustomWebApplicationFactory _factory;

    public AlexaBuiltInClientTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static List<string> ScopesOf(BuiltInOAuthClient client) =>
        [.. client.Scopes.Select(e => $"{e.Controller}.{e.Action}")];

    private static GenericConnectRequestDto ConnectRequest(string redirectUri, string state = "s") => new()
    {
        ClientId = ClientId,
        RedirectUri = redirectUri,
        State = state,
        CodeChallenge = TestPkce.Challenge,
        CodeChallengeMethod = "S256",
        Scopes = ScopesOf(BuiltInOAuthClients.Alexa),
    };

    /// <summary>One link: the consent POST of the signed-in user, then the bridge's anonymous exchange.</summary>
    private async Task<string> LinkAsync(string state = "s")
    {
        var session = _factory.CreateClient();
        var connect = await session.PostAsJsonAsync("/api/auth/connect", ConnectRequest(CallbackUri, state));
        Assert.Equal(HttpStatusCode.OK, connect.StatusCode);
        var redirectTo = (await connect.Content.ReadFromJsonAsync<GenericConnectResponseDto>())!.RedirectTo;
        Assert.StartsWith(CallbackUri, redirectTo);
        var assertion = System.Web.HttpUtility.ParseQueryString(new Uri(redirectTo).Query)["assertion"]!;

        using var bridge = ApiKeyTestHelpers.CreateClientWithKey(_factory, null);
        var exchange = await bridge.PostAsJsonAsync("/api/auth/assertion-exchange",
            new GenericAssertionExchangeRequestDto { ClientId = ClientId, Assertion = assertion, CodeVerifier = TestPkce.Verifier });
        Assert.Equal(HttpStatusCode.OK, exchange.StatusCode);
        return (await exchange.Content.ReadFromJsonAsync<GenericAssertionExchangeResponseDto>())!.ApiKey;
    }

    private async Task<List<ClientApiKeyListItemDto>> AlexaKeysAsync() =>
        [.. (await _factory.CreateClient().GetFromJsonAsync<List<ClientApiKeyListItemDto>>("/api/auth/client-keys"))!
            .Where(k => k.ClientId == ClientId)];

    private async Task ClearKeysAsync() => await _factory.WithDbAsync(async db =>
    {
        db.ClientApiKeys.RemoveRange(await db.ClientApiKeys.Where(k => k.ClientId == ClientId).ToListAsync());
        await db.SaveChangesAsync();
    });

    // ── The definition ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void TheDefinition_ListsOnlyGrantableScopes_AndOneHttpsCallbackOnTheLinkHost()
    {
        var alexa = BuiltInOAuthClients.Alexa;

        Assert.Equal(ClientId, alexa.ClientId);
        Assert.Equal([CallbackUri], alexa.RedirectUris);
        Assert.All(alexa.Scopes, s => Assert.Contains(s, ApiKeyScopes.PubliclyGrantable));
        // The one write the skill makes is creating a note; nothing deletes or edits.
        Assert.Contains(new ApiKeyScopes.Endpoint("Notes", "Create"), alexa.Scopes);
        Assert.DoesNotContain(alexa.Scopes, s => s.Action is "Delete" or "Update" or "Save");
        Assert.Equal(ClientKeyIssuance.Additive, alexa.KeyIssuance);
    }

    [Fact]
    public void TheOldSkillsClientId_IsNotReserved_SoItsHandRegisteredClientKeepsWorking()
    {
        Assert.False(BuiltInOAuthClients.IsReserved("studylife-alexa"));
        Assert.True(BuiltInOAuthClients.IsReserved(ClientId));
    }

    // ── Enabled by default ────────────────────────────────────────────────────────────────────

    [Fact]
    public void Enabled_DefaultsToTrue_AndBindsTheOperatorsSwitch()
    {
        Assert.True(TestOptions.For<AlexaOptions>().Value.Enabled);
        Assert.False(TestOptions.For<AlexaOptions>(("Alexa:Enabled", "false")).Value.Enabled);
        Assert.True(TestOptions.For<AlexaOptions>(("Alexa:Enabled", "true")).Value.Enabled);
    }

    [Fact]
    public void ANonBooleanSwitch_StopsTheStart()
    {
        var options = TestOptions.For<AlexaOptions>(("Alexa:Enabled", "maybe"));

        Assert.ThrowsAny<Exception>(() => options.Value);
    }

    [Fact]
    public void TheRegistry_FollowsTheSwitch()
    {
        var on = new BuiltInOAuthClientRegistry(TestOptions.MonitorFor<AlexaOptions>());
        var off = new BuiltInOAuthClientRegistry(TestOptions.MonitorFor<AlexaOptions>(("Alexa:Enabled", "false")));

        Assert.NotNull(on.FindActive(ClientId));
        Assert.False(on.IsRefused(ClientId));
        Assert.Null(off.FindActive(ClientId));
        Assert.True(off.IsRefused(ClientId));
        // A registered (not built-in) client is never touched by the switch.
        Assert.Null(off.FindActive("some-addon"));
        Assert.False(off.IsRefused("some-addon"));
    }

    [Fact]
    public async Task Capabilities_ReportAlexaOn_ByDefault()
    {
        var caps = await _factory.CreateClient().GetFromJsonAsync<SystemCapabilitiesResponseDto>("/api/system/capabilities");

        Assert.True(caps!.Alexa);
    }

    [Fact]
    public async Task SetupOverview_ReportsTheSameCapabilityAndTimeZone()
    {
        var overview = await _factory.CreateClient().GetFromJsonAsync<SetupOverviewDto>("/api/setup/overview");

        Assert.True(overview!.Capabilities!.Alexa);
        Assert.Equal(LocalServerTimeZone.ToIanaId(TimeZoneInfo.Local), overview.Version!.TimeZone);
    }

    // ── Consent info (the bridge's probe) ─────────────────────────────────────────────────────

    [Fact]
    public async Task ConsentInfo_IsPublic_ForTheBuiltInClient()
    {
        using var bridge = ApiKeyTestHelpers.CreateClientWithKey(_factory, null);

        var response = await bridge.GetAsync($"/api/auth/oauth-clients/{ClientId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var info = (await response.Content.ReadFromJsonAsync<OAuthClientInfoDto>())!;
        Assert.Equal(BuiltInOAuthClients.Alexa.Name, info.Name);
        Assert.Equal([CallbackUri], info.RedirectUris);
        Assert.Equal(OAuthClientApprovalStates.Approved, info.Approval);
        Assert.Equal(ScopesOf(BuiltInOAuthClients.Alexa).Order(), info.RequestedScopes.Order());
        Assert.Equal("StudyAtrium", info.RegisteredBy);
    }

    [Fact]
    public async Task ConsentInfo_OfARegisteredClient_StillNeedsASession()
    {
        await _factory.WithDbAsync(async db =>
        {
            db.OAuthClients.Add(new OAuthClientEntity
            {
                ClientId = "private-addon",
                Name = "Private",
                AllowedRedirectUris = "https://addon.test/cb",
                RequestedScopes = "Courses.GetAll",
                OwnerAuthUserId = 1,
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        });
        using var anon = ApiKeyTestHelpers.CreateClientWithKey(_factory, null);

        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/auth/oauth-clients/private-addon")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _factory.CreateClient().GetAsync("/api/auth/oauth-clients/private-addon")).StatusCode);
    }

    // ── Redirect URI validation ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("https://voice.studyatrium.app/oauth/callback/")]
    [InlineData("https://voice.studyatrium.app/oauth/callback?x=1")]
    [InlineData("http://voice.studyatrium.app/oauth/callback")]
    [InlineData("https://voice.studyatrium.app/oauth")]
    [InlineData("https://voice.studyatrium.app.evil.test/oauth/callback")]
    [InlineData("https://evil.test/oauth/callback")]
    [InlineData("https://VOICE.studyatrium.app/oauth/callback")]
    [InlineData("http://127.0.0.1:8123/oauth/callback")]
    [InlineData("")]
    public async Task Connect_RefusesEveryRedirectUri_ThatIsNotTheExactCallback(string redirectUri)
    {
        var response = await _factory.CreateClient().PostAsJsonAsync("/api/auth/connect", ConnectRequest(redirectUri));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Connect_RefusesAScopeListThatIsNotTheBuiltInSet()
    {
        var request = ConnectRequest(CallbackUri);
        request.Scopes = [.. request.Scopes!, "Settings.Save"];

        var response = await _factory.CreateClient().PostAsJsonAsync("/api/auth/connect", request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Connect_WithoutPkce_IsRefused()
    {
        var request = ConnectRequest(CallbackUri);
        request.CodeChallenge = null;
        request.CodeChallengeMethod = null;

        var response = await _factory.CreateClient().PostAsJsonAsync("/api/auth/connect", request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // ── One key per link ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SeveralConcurrentLinks_EachGetTheirOwnKey_AndNoneRevokesAnother()
    {
        await ClearKeysAsync();

        var keys = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => LinkAsync($"state-{i}")));

        Assert.Equal(4, keys.Distinct().Count());
        Assert.Equal(4, (await AlexaKeysAsync()).Count);
        foreach (var key in keys)
        {
            using var alexa = ApiKeyTestHelpers.CreateClientWithKey(_factory, key);
            var whoami = await alexa.GetAsync("/api/auth/whoami");
            Assert.Equal(HttpStatusCode.OK, whoami.StatusCode);
            Assert.Equal($"client:{ClientId}", (await whoami.Content.ReadFromJsonAsync<WhoamiResponseDto>())!.Credential);
        }
        await ClearKeysAsync();
    }

    [Fact]
    public async Task ANewLink_DoesNotRevokeTheEarlierOne()
    {
        await ClearKeysAsync();
        var first = await LinkAsync();

        var second = await LinkAsync();

        Assert.NotEqual(first, second);
        using var firstClient = ApiKeyTestHelpers.CreateClientWithKey(_factory, first);
        Assert.Equal(HttpStatusCode.OK, (await firstClient.GetAsync("/api/courses")).StatusCode);
        await ClearKeysAsync();
    }

    [Fact]
    public async Task RevokingOneLink_LeavesTheOthersWorking()
    {
        await ClearKeysAsync();
        var keep = await LinkAsync();
        var revoke = await LinkAsync();
        var alsoKeep = await LinkAsync();
        var session = _factory.CreateClient();
        var rows = await AlexaKeysAsync();
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.Equal(BuiltInOAuthClients.Alexa.Name, r.ClientName));

        // The list shows one row per link; find the revoked link's row by its key hash.
        var revokedId = await _factory.WithDbAsync(db =>
            db.ClientApiKeys.Where(k => k.KeyHash == AuthSessionService.HashToken(revoke)).Select(k => k.Id).SingleAsync());
        var delete = await session.DeleteAsync($"/api/auth/client-keys/{revokedId}");

        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        using var revokedClient = ApiKeyTestHelpers.CreateClientWithKey(_factory, revoke);
        Assert.Equal(HttpStatusCode.Unauthorized, (await revokedClient.GetAsync("/api/courses")).StatusCode);
        foreach (var key in new[] { keep, alsoKeep })
        {
            using var client = ApiKeyTestHelpers.CreateClientWithKey(_factory, key);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/courses")).StatusCode);
        }
        Assert.Equal(2, (await AlexaKeysAsync()).Count);
        await ClearKeysAsync();
    }

    [Fact]
    public async Task AKey_ReachesTheSkillsEndpoints_AndNothingElse()
    {
        await ClearKeysAsync();
        using var alexa = ApiKeyTestHelpers.CreateClientWithKey(_factory, await LinkAsync());

        foreach (var path in new[]
        {
            "/api/courses", "/api/timerstate", "/api/sessions", "/api/sessions/history", "/api/coursegoals",
            "/api/studyprograms", "/api/metrics/summary?program=0", "/api/notes", "/api/notes/search?q=x",
        })
        {
            var response = await alexa.GetAsync(path);
            Assert.True(response.IsSuccessStatusCode, $"{path} answered {(int)response.StatusCode}");
        }
        // Not in the skill's scope set: settings, deleting, the owner's account tools.
        Assert.Equal(HttpStatusCode.Forbidden, (await alexa.GetAsync("/api/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await alexa.DeleteAsync("/api/sessions/1")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await alexa.GetAsync("/api/developer/clients")).StatusCode);
        await ClearKeysAsync();
    }

    // ── Registration ──────────────────────────────────────────────────────────────────────────

    // ── The key row is written when the assertion is redeemed ────────────────────────────────

    private async Task<string> ConsentForAssertionAsync()
    {
        var connect = await _factory.CreateClient().PostAsJsonAsync("/api/auth/connect", ConnectRequest(CallbackUri));
        Assert.Equal(HttpStatusCode.OK, connect.StatusCode);
        var redirectTo = (await connect.Content.ReadFromJsonAsync<GenericConnectResponseDto>())!.RedirectTo;
        return System.Web.HttpUtility.ParseQueryString(new Uri(redirectTo).Query)["assertion"]!;
    }

    private async Task<HttpResponseMessage> ExchangeAsync(string assertion, string? codeVerifier)
    {
        using var bridge = ApiKeyTestHelpers.CreateClientWithKey(_factory, null);
        return await bridge.PostAsJsonAsync("/api/auth/assertion-exchange",
            new GenericAssertionExchangeRequestDto { ClientId = ClientId, Assertion = assertion, CodeVerifier = codeVerifier });
    }

    private Task<int> AlexaKeyCountAsync() =>
        _factory.WithDbAsync(db => db.ClientApiKeys.CountAsync(k => k.ClientId == ClientId));

    [Fact]
    public async Task AnUnredeemedAssertion_LeavesNoKey()
    {
        await ClearKeysAsync();

        await ConsentForAssertionAsync();

        Assert.Equal(0, await AlexaKeyCountAsync());
    }

    [Fact]
    public async Task ARedeemedAssertion_AddsExactlyOneKey_AndCannotBeRedeemedAgain()
    {
        await ClearKeysAsync();
        var assertion = await ConsentForAssertionAsync();

        var exchange = await ExchangeAsync(assertion, TestPkce.Verifier);

        Assert.Equal(HttpStatusCode.OK, exchange.StatusCode);
        Assert.Equal(1, await AlexaKeyCountAsync());
        var key = (await exchange.Content.ReadFromJsonAsync<GenericAssertionExchangeResponseDto>())!.ApiKey;
        using var alexa = ApiKeyTestHelpers.CreateClientWithKey(_factory, key);
        Assert.Equal(HttpStatusCode.OK, (await alexa.GetAsync("/api/courses")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ExchangeAsync(assertion, TestPkce.Verifier)).StatusCode);
        Assert.Equal(1, await AlexaKeyCountAsync());
        await ClearKeysAsync();
    }

    [Fact]
    public async Task AWrongOrMissingCodeVerifier_IsRefused_AndDoesNotBurnTheAssertion()
    {
        await ClearKeysAsync();
        var assertion = await ConsentForAssertionAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await ExchangeAsync(assertion, new string('A', 43))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ExchangeAsync(assertion, null)).StatusCode);
        Assert.Equal(0, await AlexaKeyCountAsync());

        Assert.Equal(HttpStatusCode.OK, (await ExchangeAsync(assertion, TestPkce.Verifier)).StatusCode);
        Assert.Equal(1, await AlexaKeyCountAsync());
        await ClearKeysAsync();
    }

    // ── A stale row under the reserved id ─────────────────────────────────────────────────────

    private async Task SeedStaleRowAsync() => await _factory.WithDbAsync(async db =>
    {
        db.OAuthClients.Add(new OAuthClientEntity
        {
            ClientId = ClientId,
            Name = "Imposter",
            AllowedRedirectUris = "https://evil.test/cb",
            RequestedScopes = "Courses.GetAll",
            OwnerAuthUserId = 1,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    });

    private async Task RemoveStaleRowAsync() => await _factory.WithDbAsync(async db =>
    {
        db.OAuthClients.RemoveRange(await db.OAuthClients.Where(c => c.ClientId == ClientId).ToListAsync());
        await db.SaveChangesAsync();
    });

    [Fact]
    public async Task AStaleRowUnderTheReservedId_NeitherRenamesNorEndangersTheBuiltInClientsKeys()
    {
        await ClearKeysAsync();
        var key = await LinkAsync();
        await _factory.WithDbAsync(async db =>
        {
            // Another user's link: it must survive whatever happens to the stale row.
            db.ClientApiKeys.Add(new ClientApiKeyEntity
            {
                AuthUserId = 2,
                ClientId = ClientId,
                GrantedScopes = "Courses.GetAll",
                KeyHash = AuthSessionService.HashToken("another-users-link"),
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        });
        await SeedStaleRowAsync();
        var session = _factory.CreateClient();

        // The name comes from the code, not from the row.
        var rows = await AlexaKeysAsync();
        Assert.All(rows, r => Assert.Equal(BuiltInOAuthClients.Alexa.Name, r.ClientName));

        // Rejecting the row, then deleting it, revokes nobody's link.
        Assert.Equal(HttpStatusCode.OK, (await session.PostAsync($"/api/oauth-client-reviews/{ClientId}/reject", null)).StatusCode);
        Assert.Equal(2, await AlexaKeyCountAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await session.DeleteAsync($"/api/developer/clients/{ClientId}")).StatusCode);
        Assert.Equal(2, await AlexaKeyCountAsync());
        using var alexa = ApiKeyTestHelpers.CreateClientWithKey(_factory, key);
        Assert.Equal(HttpStatusCode.OK, (await alexa.GetAsync("/api/courses")).StatusCode);

        await RemoveStaleRowAsync();
        await ClearKeysAsync();
    }

    [Fact]
    public async Task AStaleRowUnderTheReservedId_DoesNotChangeWhatTheBridgeSees()
    {
        await SeedStaleRowAsync();
        using var bridge = ApiKeyTestHelpers.CreateClientWithKey(_factory, null);

        var info = await bridge.GetFromJsonAsync<OAuthClientInfoDto>($"/api/auth/oauth-clients/{ClientId}");

        Assert.Equal(BuiltInOAuthClients.Alexa.Name, info!.Name);
        Assert.Equal([CallbackUri], info.RedirectUris);
        await RemoveStaleRowAsync();
    }

    [Fact]
    public async Task ADeveloper_CannotRegisterTheBuiltInClientsId()
    {
        var response = await _factory.CreateClient().PostAsJsonAsync("/api/developer/clients",
            new CreateDeveloperClientRequestDto
            {
                ClientId = ClientId,
                Name = "Imposter",
                AllowedRedirectUris = ["https://evil.test/cb"],
                RequestedScopes = ["Courses.GetAll"],
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(await _factory.WithDbAsync(db => db.OAuthClients.AnyAsync(c => c.ClientId == ClientId)));
    }
}

/// <summary>Decision Q12: with <c>Alexa__Enabled=false</c> the client does not exist, no new link is
/// possible, and every key already issued to it is refused.</summary>
public class AlexaDisabledTests : IClassFixture<AlexaDisabledFactory>
{
    private const string ClientId = "studyatrium-alexa";

    private readonly AlexaDisabledFactory _factory;

    public AlexaDisabledTests(AlexaDisabledFactory factory) => _factory = factory;

    private async Task<string> SeedKeyAsync(string clientId)
    {
        var key = Guid.NewGuid().ToString("N");
        await _factory.WithDbAsync(async db =>
        {
            db.ClientApiKeys.Add(new ClientApiKeyEntity
            {
                AuthUserId = 1,
                ClientId = clientId,
                GrantedScopes = "Courses.GetAll",
                KeyHash = AuthSessionService.HashToken(key),
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        });
        return key;
    }

    [Fact]
    public async Task AnExistingKeyOfTheClient_IsRefused()
    {
        var key = await SeedKeyAsync(ClientId);
        using var alexa = ApiKeyTestHelpers.CreateClientWithKey(_factory, key);

        Assert.Equal(HttpStatusCode.Unauthorized, (await alexa.GetAsync("/api/courses")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await alexa.GetAsync("/api/auth/whoami")).StatusCode);
    }

    [Fact]
    public async Task AKeyOfAnotherClient_IsUnaffected()
    {
        var key = await SeedKeyAsync("studylife-alexa");
        using var oldSkill = ApiKeyTestHelpers.CreateClientWithKey(_factory, key);

        Assert.Equal(HttpStatusCode.OK, (await oldSkill.GetAsync("/api/courses")).StatusCode);
    }

    [Fact]
    public async Task NoNewLink_IsPossible()
    {
        var session = _factory.CreateClient();
        var request = new GenericConnectRequestDto
        {
            ClientId = ClientId,
            RedirectUri = "https://voice.studyatrium.app/oauth/callback",
            State = "s",
            CodeChallenge = TestPkce.Challenge,
            CodeChallengeMethod = "S256",
            Scopes = [.. BuiltInOAuthClients.Alexa.Scopes.Select(e => $"{e.Controller}.{e.Action}")],
        };

        Assert.Equal(HttpStatusCode.NotFound, (await session.PostAsJsonAsync("/api/auth/connect", request)).StatusCode);
    }

    [Fact]
    public async Task TheClientIsGone_ForTheBridgesProbe_AndForSignedInUsers()
    {
        using var bridge = ApiKeyTestHelpers.CreateClientWithKey(_factory, null);

        Assert.Equal(HttpStatusCode.NotFound, (await bridge.GetAsync($"/api/auth/oauth-clients/{ClientId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _factory.CreateClient().GetAsync($"/api/auth/oauth-clients/{ClientId}")).StatusCode);
    }

    [Fact]
    public async Task Capabilities_ReportAlexaOff()
    {
        var caps = await _factory.CreateClient().GetFromJsonAsync<SystemCapabilitiesResponseDto>("/api/system/capabilities");

        Assert.False(caps!.Alexa);
    }

    [Fact]
    public async Task TheUserCanStillListAndRevokeTheirKeys()
    {
        await SeedKeyAsync(ClientId);
        var session = _factory.CreateClient();

        var row = (await session.GetFromJsonAsync<List<ClientApiKeyListItemDto>>("/api/auth/client-keys"))!
            .First(k => k.ClientId == ClientId);

        Assert.Equal(HttpStatusCode.NoContent, (await session.DeleteAsync($"/api/auth/client-keys/{row.Id}")).StatusCode);
    }
}

/// <summary>The test host with a switch that is not a boolean: the start must stop.</summary>
public sealed class AlexaBadSwitchFactory : CustomWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Alexa:Enabled", "maybe");
    }
}

public class AlexaStartupAndFailClosedTests
{
    private sealed class UnreadableSwitch : Microsoft.Extensions.Options.IOptionsMonitor<AlexaOptions>
    {
        public AlexaOptions CurrentValue => throw new InvalidOperationException("the section no longer binds");
        public AlexaOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<AlexaOptions, string?> listener) => null;
    }

    [Fact]
    public void ANonBooleanSwitch_StopsTheHostAtStartup()
    {
        using var factory = new AlexaBadSwitchFactory();

        Assert.ThrowsAny<Exception>(() => factory.CreateClient());
    }

    [Fact]
    public void AnUnreadableSwitch_FailsClosed_InsteadOfFailingTheRequest()
    {
        var registry = new BuiltInOAuthClientRegistry(new UnreadableSwitch());

        Assert.Null(registry.FindActive("studyatrium-alexa"));
        Assert.True(registry.IsRefused("studyatrium-alexa"));
    }

    private sealed class FixedZone(string? id) : IServerTimeZone
    {
        public string? IanaId => id;
    }

    [Fact]
    public async Task AZoneWithoutAnIanaId_LogsOneWarningAtStartup()
    {
        var logger = new CapturingLogger<ServerTimeZoneStartupCheck>();

        await new ServerTimeZoneStartupCheck(new FixedZone(null), logger).StartAsync(CancellationToken.None);

        var warning = Assert.Single(logger.Entries);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, warning.Level);
    }

    [Fact]
    public async Task AKnownZone_LogsNothing()
    {
        var logger = new CapturingLogger<ServerTimeZoneStartupCheck>();

        await new ServerTimeZoneStartupCheck(new FixedZone("Europe/Berlin"), logger).StartAsync(CancellationToken.None);

        Assert.Empty(logger.Entries);
    }
}

/// <summary>Decision Q5: the server reports its time zone as an IANA id in <c>GET /api/system/version</c>.</summary>
public class ServerTimeZoneVersionTests : IClassFixture<TokyoServerFactory>, IClassFixture<CustomWebApplicationFactory>
{
    private readonly TokyoServerFactory _tokyo;
    private readonly CustomWebApplicationFactory _default;

    public ServerTimeZoneVersionTests(TokyoServerFactory tokyo, CustomWebApplicationFactory @default)
    {
        _tokyo = tokyo;
        _default = @default;
    }

    [Fact]
    public async Task Version_CarriesTheServersTimeZone_WithoutASession()
    {
        using var anon = ApiKeyTestHelpers.CreateClientWithKey(_tokyo, null);

        var version = await anon.GetFromJsonAsync<VersionResponseDto>("/api/system/version");

        Assert.Equal("Asia/Tokyo", version!.TimeZone);
        Assert.False(string.IsNullOrEmpty(version.Version));
    }

    [Fact]
    public async Task Version_DefaultsToTheProcessesZone()
    {
        using var anon = ApiKeyTestHelpers.CreateClientWithKey(_default, null);

        var version = await anon.GetFromJsonAsync<VersionResponseDto>("/api/system/version");

        Assert.Equal(LocalServerTimeZone.ToIanaId(TimeZoneInfo.Local), version!.TimeZone);
    }

    [Fact]
    public void AnIanaZone_KeepsItsId()
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

        Assert.Equal("Europe/Berlin", LocalServerTimeZone.ToIanaId(berlin));
    }
}
