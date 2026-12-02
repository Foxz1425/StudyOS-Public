// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StudyLife.Server.Configuration;
using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Server.Services.Account;
using StudyLife.Shared;

namespace StudyLife.Server.Tests;

/// <summary>Valid relay.v1 values for the tests. Every one is random TEST data and opens nothing.</summary>
internal static class RelayTestValues
{
    public static string B64(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string NewTicket(int blobBytes = 180) => "t1.k1." + B64(RandomNumberGenerator.GetBytes(blobBytes));

    public static string NewKey() => B64(RandomNumberGenerator.GetBytes(32));

    public static long In(TimeSpan fromNow) => DateTimeOffset.UtcNow.Add(fromNow).ToUnixTimeSeconds();

    public static RelayRegistrationDto NewDto() => new()
    {
        Ticket = NewTicket(),
        TicketExpiresAt = In(TimeSpan.FromDays(30)),
        ContentKey = NewKey(),
        ContentKeyId = "key-1",
        DeviceRef = B64(RandomNumberGenerator.GetBytes(32)),
        DeviceName = "Test iPhone",
    };

    public static RelayRegistrationEntity NewRow(int userId, int sessionId, DateTime ticketExpiresAt) => new()
    {
        AuthUserId = userId,
        AuthSessionId = sessionId,
        Ticket = NewTicket(),
        TicketExpiresAt = ticketExpiresAt,
        ContentKey = RandomNumberGenerator.GetBytes(32),
        ContentKeyId = "key-1",
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };
}

/// <summary>
/// The hand-over of a device's push-relay registration: PUT/DELETE api/push/relay-registration
/// store and remove one row per device (sign-in session), and every way a session ends removes
/// that device's row. Real HTTP stack, one session per "device".
/// </summary>
public class RelayRegistrationTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private const string Path = "/api/push/relay-registration";
    private readonly CustomWebApplicationFactory _factory;

    public RelayRegistrationTests(CustomWebApplicationFactory factory) => _factory = factory;

    // The factory (and its database) is shared by the tests of this class and the per-user cap
    // counts every device of the user - each test starts without any registration.
    public Task InitializeAsync() =>
        _factory.WithDbAsync(db => db.RelayRegistrations.IgnoreQueryFilters().ExecuteDeleteAsync());

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>A fresh sign-in session of the default user = one more device.</summary>
    private async Task<(HttpClient Device, int SessionId)> NewDeviceAsync()
    {
        var token = await SessionTestHelpers.IssueSessionAsync(_factory);
        var sessionId = await _factory.WithDbAsync(db =>
        {
            var hash = AuthSessionService.HashToken(token);
            return db.AuthSessions.Where(s => s.TokenHash == hash).Select(s => s.Id).SingleAsync();
        });
        return (SessionTestHelpers.ClientWithSession(_factory, token), sessionId);
    }

    private static async Task<RelayRegistrationDto> RegisterAsync(HttpClient device, RelayRegistrationDto? dto = null)
    {
        dto ??= RelayTestValues.NewDto();
        Assert.Equal(HttpStatusCode.NoContent, (await device.PutAsJsonAsync(Path, dto)).StatusCode);
        return dto;
    }

    private Task<List<RelayRegistrationEntity>> RowsOfSessionAsync(int sessionId) =>
        _factory.WithDbAsync(db => db.RelayRegistrations.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.AuthSessionId == sessionId).ToListAsync());

    [Fact]
    public async Task Put_StoresTheRegistrationForTheCallingDevice_AndReturnsNothing()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        var dto = RelayTestValues.NewDto();

        var response = await phone.PutAsJsonAsync(Path, dto);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        var row = Assert.Single(await RowsOfSessionAsync(phoneSession));
        Assert.Equal(1, row.AuthUserId);
        Assert.Equal(dto.Ticket, row.Ticket);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(dto.TicketExpiresAt).UtcDateTime, row.TicketExpiresAt);
        Assert.Equal(dto.ContentKey, RelayTestValues.B64(row.ContentKey));
        Assert.Equal(32, row.ContentKey.Length);
        Assert.Equal(dto.ContentKeyId, row.ContentKeyId);
        Assert.Equal(dto.DeviceRef, row.DeviceRef);
        Assert.Equal("Test iPhone", row.DeviceName);
        Assert.Equal(row.CreatedAt, row.UpdatedAt);
    }

    [Fact]
    public async Task Renewal_ReplacesTicketAndExpiry_InTheSameRow()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        var first = await RegisterAsync(phone);
        var before = Assert.Single(await RowsOfSessionAsync(phoneSession));

        var renewed = new RelayRegistrationDto
        {
            Ticket = RelayTestValues.NewTicket(),
            TicketExpiresAt = first.TicketExpiresAt - 3600,
            ContentKey = first.ContentKey,
            ContentKeyId = first.ContentKeyId,
            // The relay may hand out another reference at a renewal, or the app may send none.
            DeviceRef = null,
        };
        await RegisterAsync(phone, renewed);

        var row = Assert.Single(await RowsOfSessionAsync(phoneSession));
        Assert.Equal(before.Id, row.Id);
        Assert.Equal(before.CreatedAt, row.CreatedAt);
        Assert.Equal(renewed.Ticket, row.Ticket);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(renewed.TicketExpiresAt).UtcDateTime, row.TicketExpiresAt);
        Assert.Equal(first.ContentKey, RelayTestValues.B64(row.ContentKey));
        Assert.Null(row.DeviceRef);
        Assert.Null(row.DeviceName);
    }

    [Fact]
    public async Task ANewContentKey_ReplacesKeyAndKeyIdTogether()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        var first = await RegisterAsync(phone);

        var rekeyed = RelayTestValues.NewDto();
        rekeyed.ContentKeyId = "key-2";
        await RegisterAsync(phone, rekeyed);

        var row = Assert.Single(await RowsOfSessionAsync(phoneSession));
        Assert.Equal("key-2", row.ContentKeyId);
        Assert.Equal(rekeyed.ContentKey, RelayTestValues.B64(row.ContentKey));
        Assert.NotEqual(first.ContentKey, RelayTestValues.B64(row.ContentKey));
    }

    [Fact]
    public async Task TwoDevices_EachKeepTheirOwnRegistration()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        var (tablet, tabletSession) = await NewDeviceAsync();

        var phoneDto = await RegisterAsync(phone);
        var tabletDto = await RegisterAsync(tablet);

        Assert.Equal(phoneDto.Ticket, Assert.Single(await RowsOfSessionAsync(phoneSession)).Ticket);
        Assert.Equal(tabletDto.Ticket, Assert.Single(await RowsOfSessionAsync(tabletSession)).Ticket);
    }

    [Fact]
    public async Task Delete_RemovesOnlyTheCallingDevicesRegistration_AndIsIdempotent()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        var (tablet, tabletSession) = await NewDeviceAsync();
        await RegisterAsync(phone);
        await RegisterAsync(tablet);

        Assert.Equal(HttpStatusCode.NoContent, (await tablet.DeleteAsync(Path)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await tablet.DeleteAsync(Path)).StatusCode);

        Assert.Empty(await RowsOfSessionAsync(tabletSession));
        Assert.Single(await RowsOfSessionAsync(phoneSession));
    }

    [Fact]
    public async Task BothEndpoints_RefuseAnApiKey_AndAnAnonymousCaller()
    {
        const string apiKey = "relay-registration-test-api-key";
        await _factory.WithDbAsync(async db =>
        {
            var user = await db.AuthUsers.SingleAsync(u => u.Id == 1);
            user.ApiKeyHash = AuthSessionService.HashToken(apiKey);
            await db.SaveChangesAsync();
        });
        using var keyClient = ApiKeyTestHelpers.CreateClientWithKey(_factory, apiKey);
        using var anonymous = ApiKeyTestHelpers.CreateClientWithKey(_factory, null);

        foreach (var client in new[] { keyClient, anonymous })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync(Path, RelayTestValues.NewDto())).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.DeleteAsync(Path)).StatusCode);
        }

        Assert.Empty(await _factory.WithDbAsync(db => db.RelayRegistrations.IgnoreQueryFilters().ToListAsync()));
    }

    [Fact]
    public async Task AnInvalidHandOver_Is400_NamesTheRuleNotTheInput_AndLeavesTheStoredRegistrationAlone()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        var stored = await RegisterAsync(phone);
        var bad = RelayTestValues.NewDto();
        bad.Ticket = "t2.k1." + RelayTestValues.B64(RandomNumberGenerator.GetBytes(60));

        var response = await phone.PutAsJsonAsync(Path, bad);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Ticket", body, StringComparison.Ordinal);
        Assert.DoesNotContain(bad.Ticket, body, StringComparison.Ordinal);
        Assert.DoesNotContain(bad.ContentKey, body, StringComparison.Ordinal);
        Assert.Equal(stored.Ticket, Assert.Single(await RowsOfSessionAsync(phoneSession)).Ticket);
    }

    [Fact]
    public async Task AnOverlongValue_IsRefusedAtTheRequestBoundary_NotShortened()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        var bad = RelayTestValues.NewDto();
        bad.Ticket = RelayTestValues.NewTicket(blobBytes: 1800); // 2406 characters

        Assert.Equal(HttpStatusCode.BadRequest, (await phone.PutAsJsonAsync(Path, bad)).StatusCode);
        Assert.Empty(await RowsOfSessionAsync(phoneSession));
    }

    [Fact]
    public async Task SignOut_RemovesOnlyThatDevicesRegistration()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        var (tablet, tabletSession) = await NewDeviceAsync();
        await RegisterAsync(phone);
        await RegisterAsync(tablet);

        Assert.Equal(HttpStatusCode.NoContent, (await tablet.PostAsync("/api/auth/logout", null)).StatusCode);

        Assert.Empty(await RowsOfSessionAsync(tabletSession));
        Assert.Single(await RowsOfSessionAsync(phoneSession));
    }

    [Fact]
    public async Task SignOutEverywhereElse_RemovesTheOtherDevicesRegistrations_ButNotTheCallers()
    {
        var (current, currentSession) = await NewDeviceAsync();
        var (other, otherSession) = await NewDeviceAsync();
        await RegisterAsync(current);
        await RegisterAsync(other);

        Assert.Equal(HttpStatusCode.NoContent, (await current.PostAsync("/api/auth/sessions/revoke-others", null)).StatusCode);

        Assert.Empty(await RowsOfSessionAsync(otherSession));
        Assert.Single(await RowsOfSessionAsync(currentSession));
    }

    [Fact]
    public async Task TheDeviceList_ShowsRelayRegistrations_ByNameAndDate_NeverTheirCredentials()
    {
        var (phone, _) = await NewDeviceAsync();
        var dto = await RegisterAsync(phone);

        var json = await phone.GetStringAsync("/api/push/subscriptions");

        foreach (var secret in new[] { dto.Ticket, dto.ContentKey, dto.DeviceRef! })
            Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        var device = Assert.Single((await phone.GetFromJsonAsync<List<PushSubscriptionListItemDto>>("/api/push/subscriptions"))!,
            d => d.Channel == PushSubscriptionListItemDto.ChannelRelay);
        Assert.Equal("Test iPhone", device.UserAgent);
        Assert.NotNull(device.CreatedAt);
        Assert.Equal("", device.EndpointHash); // no endpoint: the device is recognised by its session
        Assert.True(device.Id < 0); // never meets the id space of the Web Push rows
    }

    [Fact]
    public async Task TheDeviceList_MarksTheCallersDeviceBySession_NotTheOtherOnes()
    {
        var (phone, _) = await NewDeviceAsync();
        var (tablet, _) = await NewDeviceAsync();
        await RegisterAsync(phone, NamedDto("Phone"));
        await RegisterAsync(tablet, NamedDto("Tablet"));

        var seenByPhone = await phone.GetFromJsonAsync<List<PushSubscriptionListItemDto>>("/api/push/subscriptions");
        var seenByTablet = await tablet.GetFromJsonAsync<List<PushSubscriptionListItemDto>>("/api/push/subscriptions");

        Assert.Equal(["Phone"], seenByPhone!.Where(d => d.IsCurrentDevice).Select(d => d.UserAgent));
        Assert.Equal(["Tablet"], seenByTablet!.Where(d => d.IsCurrentDevice).Select(d => d.UserAgent));
        Assert.Equal(2, seenByPhone!.Count(d => d.Channel == PushSubscriptionListItemDto.ChannelRelay));
    }

    [Fact]
    public async Task ADeviceWithoutAName_IsListedAsTheApp()
    {
        var (phone, _) = await NewDeviceAsync();
        var dto = RelayTestValues.NewDto();
        dto.DeviceName = null;
        await RegisterAsync(phone, dto);

        var device = Assert.Single((await phone.GetFromJsonAsync<List<PushSubscriptionListItemDto>>("/api/push/subscriptions"))!,
            d => d.Channel == PushSubscriptionListItemDto.ChannelRelay);

        Assert.Equal("StudyAtrium App", device.UserAgent);
    }

    [Fact]
    public async Task TheDeviceList_ListsBrowsersAndAppsTogether_NewestFirst_BrowsersNeverCurrent()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        await phone.PostAsJsonAsync("/api/push/subscribe", new PushSubscribeRequest("https://push.example.com/" + Guid.NewGuid().ToString("N"), "p", "a"));
        await RegisterAsync(phone);

        var list = (await phone.GetFromJsonAsync<List<PushSubscriptionListItemDto>>("/api/push/subscriptions"))!;

        Assert.Contains(list, d => d.Channel == PushSubscriptionListItemDto.ChannelWebPush && d.Id > 0);
        Assert.Contains(list, d => d.Channel == PushSubscriptionListItemDto.ChannelRelay && d.IsCurrentDevice);
        Assert.All(list.Where(d => d.Channel == PushSubscriptionListItemDto.ChannelWebPush), d => Assert.False(d.IsCurrentDevice));
        Assert.Equal(list.OrderByDescending(d => d.CreatedAt).Select(d => d.Id), list.Select(d => d.Id));
        _ = phoneSession;
    }

    [Fact]
    public async Task RemovingAnAppFromTheList_DeletesItsRelayRegistration_AndNoWebPushRow()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        var (tablet, tabletSession) = await NewDeviceAsync();
        await RegisterAsync(phone);
        await RegisterAsync(tablet);
        var web = "https://push.example.com/" + Guid.NewGuid().ToString("N");
        await phone.PostAsJsonAsync("/api/push/subscribe", new PushSubscribeRequest(web, "p", "a"));
        var listed = (await phone.GetFromJsonAsync<List<PushSubscriptionListItemDto>>("/api/push/subscriptions"))!;
        var tabletEntry = listed.Single(d => d.Channel == PushSubscriptionListItemDto.ChannelRelay && !d.IsCurrentDevice);

        var response = await phone.DeleteAsync($"/api/push/subscriptions/{tabletEntry.Id}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await RowsOfSessionAsync(tabletSession));
        Assert.Single(await RowsOfSessionAsync(phoneSession));
        Assert.Single(await _factory.WithDbAsync(db => db.PushSubscriptions.IgnoreQueryFilters().AsNoTracking().Where(p => p.Endpoint == web).ToListAsync()));
    }

    [Fact]
    public async Task RemovingAnUnknownAppFromTheList_IsNotFound()
    {
        var (phone, _) = await NewDeviceAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await phone.DeleteAsync("/api/push/subscriptions/-999999")).StatusCode);
    }

    /// <summary>The relay row's id space is negative, so a client that does not know about it and
    /// deletes by a positive id can only ever hit a Web Push row - never an app's registration.</summary>
    [Fact]
    public async Task ADeleteByAPositiveId_NeverTouchesARelayRegistration()
    {
        var (phone, phoneSession) = await NewDeviceAsync();
        await RegisterAsync(phone);
        var relayRowId = Assert.Single(await RowsOfSessionAsync(phoneSession)).Id;

        await phone.DeleteAsync($"/api/push/subscriptions/{relayRowId}"); // 204 or 404, depending on a Web Push row of that id

        Assert.Single(await RowsOfSessionAsync(phoneSession));
    }

    private static RelayRegistrationDto NamedDto(string name)
    {
        var dto = RelayTestValues.NewDto();
        dto.DeviceName = name;
        return dto;
    }
    [Fact]
    public async Task OneUsersRegistration_IsInvisibleToAnotherUsersDelete()
    {
        var http = new AccountHttp(_factory);
        var (aliceToken, _, aliceId) = await http.NewUserAsync("RelayAlice");
        var (bobToken, _, bobId) = await http.NewUserAsync("RelayBob");
        foreach (var session in new[] { aliceToken, bobToken })
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, Path) { Content = JsonContent.Create(RelayTestValues.NewDto()) };
            request.Headers.Add(AuthSessionService.TokenHeaderName, session);
            Assert.Equal(HttpStatusCode.NoContent, (await http.Client.SendAsync(request)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await http.SendAsync(HttpMethod.Delete, Path, aliceToken)).StatusCode);

        var rows = await _factory.WithDbAsync(db => db.RelayRegistrations.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.AuthUserId == aliceId || r.AuthUserId == bobId).ToListAsync());
        Assert.Equal(bobId, Assert.Single(rows).AuthUserId);
    }

    [Fact]
    public async Task RegistrationsPerUser_AreCapped_TheLongestUnrenewedIsReplaced()
    {
        const int userId = 1; // the user the factory's query filter resolves to
        var count = RelayRegistrationService.MaxRegistrationsPerUser + 3;

        await _factory.WithDbAsync(async db =>
        {
            var service = new RelayRegistrationService(db, new TestCurrentUserAccessor { AuthUserId = userId });
            for (var i = 0; i < count; i++)
            {
                Assert.Equal(ServiceOutcome.Success, (await service.SetAsync(RelayTestValues.NewDto(), 5000 + i)).Outcome);
                // Distinct, increasing UpdatedAt so "longest unrenewed" is well defined.
                await db.RelayRegistrations.IgnoreQueryFilters()
                    .Where(r => r.AuthSessionId == 5000 + i)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.UpdatedAt, DateTime.UtcNow.AddMinutes(i)));
            }
        });

        var sessions = await _factory.WithDbAsync(db => db.RelayRegistrations.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.AuthUserId == userId).Select(r => r.AuthSessionId).ToListAsync());
        Assert.Equal(RelayRegistrationService.MaxRegistrationsPerUser, sessions.Count);
        Assert.DoesNotContain(5000, sessions);
        Assert.Contains(5000 + count - 1, sessions);
    }

    [Fact]
    public async Task GetUsable_ReturnsOnlyRegistrationsWithALiveTicketAndALiveSession_OfTheCaller()
    {
        var now = DateTime.UtcNow;
        var (_, liveSession) = await NewDeviceAsync();
        var (_, expiredTicketSession) = await NewDeviceAsync();
        var otherUsersSession = 0;
        var expiredSession = 0;
        await _factory.WithDbAsync(async db =>
        {
            var other = new AuthUserEntity { DisplayName = "RelayUsableOther", CreatedAt = now };
            db.AuthUsers.Add(other);
            var gone = new AuthSessionEntity { AuthUserId = 1, TokenHash = $"relay-exp-{Guid.NewGuid():N}", IssuedAt = now.AddDays(-100), ExpiresAt = now.AddDays(-1), HardExpiresAt = now.AddDays(80), LastUsedAt = now.AddDays(-91) };
            db.AuthSessions.Add(gone);
            await db.SaveChangesAsync();
            var theirs = new AuthSessionEntity { AuthUserId = other.Id, TokenHash = $"relay-other-{Guid.NewGuid():N}", IssuedAt = now, ExpiresAt = now.AddDays(80), HardExpiresAt = now.AddDays(170), LastUsedAt = now };
            db.AuthSessions.Add(theirs);
            await db.SaveChangesAsync();
            expiredSession = gone.Id;
            otherUsersSession = theirs.Id;
            db.RelayRegistrations.AddRange(
                RelayTestValues.NewRow(1, liveSession, now.AddDays(10)),
                RelayTestValues.NewRow(1, expiredTicketSession, now.AddMinutes(-1)),
                RelayTestValues.NewRow(1, expiredSession, now.AddDays(10)),
                RelayTestValues.NewRow(1, 987654, now.AddDays(10)), // no such session
                RelayTestValues.NewRow(other.Id, otherUsersSession, now.AddDays(10)));
            await db.SaveChangesAsync();
        });

        var usable = await _factory.WithDbAsync(db =>
            new RelayRegistrationService(db, new TestCurrentUserAccessor { AuthUserId = 1 }).GetUsableAsync());

        Assert.Equal(liveSession, Assert.Single(usable).AuthSessionId);
    }

    [Fact]
    public async Task Retention_RemovesOrphanedAndNoLongerRenewableRows_ButKeepsRenewableOnes()
    {
        var now = DateTime.UtcNow;
        var sessions = new List<int>();
        for (var i = 0; i < 3; i++) sessions.Add((await NewDeviceAsync()).SessionId);
        var (live, renewable, dead) = (sessions[0], sessions[1], sessions[2]);
        const int orphan = 987655;
        await _factory.WithDbAsync(async db =>
        {
            db.RelayRegistrations.AddRange(
                RelayTestValues.NewRow(1, live, now.AddDays(20)),
                // Expired 59 days ago: the relay still renews it, the app only has to start once.
                RelayTestValues.NewRow(1, renewable, now.AddDays(-59)),
                // Expired 61 days ago: past the relay's renewal window for good.
                RelayTestValues.NewRow(1, dead, now.AddDays(-61)),
                RelayTestValues.NewRow(1, orphan, now.AddDays(20)));
            await db.SaveChangesAsync();
        });

        var result = await _factory.WithDbAsync(db => new DataRetentionCleaner(new RetentionOptions()).RunAsync(db, now));

        Assert.Single(await RowsOfSessionAsync(live));
        Assert.Single(await RowsOfSessionAsync(renewable));
        Assert.Empty(await RowsOfSessionAsync(dead));
        Assert.Empty(await RowsOfSessionAsync(orphan));
        Assert.True(result.PushSubscriptions >= 2);
    }

    [Fact]
    public async Task Retention_FollowsTheConfiguredDays()
    {
        var now = DateTime.UtcNow;
        var (_, session) = await NewDeviceAsync();
        await _factory.WithDbAsync(async db =>
        {
            db.RelayRegistrations.Add(RelayTestValues.NewRow(1, session, now.AddDays(-10)));
            await db.SaveChangesAsync();
        });

        await _factory.WithDbAsync(db =>
            new DataRetentionCleaner(new RetentionOptions { ExpiredRelayTicketDays = 7 }).RunAsync(db, now));

        Assert.Empty(await RowsOfSessionAsync(session));
        Assert.Equal(60, new RetentionOptions().ExpiredRelayTicketDays);
    }

    [Fact]
    public async Task AccountDeletion_RemovesTheUsersRegistrations_AndNobodyElses()
    {
        int leaving = 0, staying = 0;
        await _factory.WithDbAsync(async db =>
        {
            // The seeder puts a row into every per-user table, this one included.
            leaving = await UserDataSeeder.SeedUserAsync(db, "RelayLeaving");
            staying = await UserDataSeeder.SeedUserAsync(db, "RelayStaying");
            Assert.Contains(UserDataCatalog.PerUserTables(db.Model), t => t.ClrType == typeof(RelayRegistrationEntity));
        });
        Task<int> CountAsync(int userId) => _factory.WithDbAsync(db =>
            db.RelayRegistrations.IgnoreQueryFilters().CountAsync(r => r.AuthUserId == userId));
        Assert.Equal(1, await CountAsync(leaving));

        using (var scope = _factory.Services.CreateScope())
        {
            var deletion = ActivatorUtilities.CreateInstance<AccountDeletionService>(scope.ServiceProvider);
            var result = await deletion.DeleteAsync(leaving, initiatedByUserId: leaving, CancellationToken.None);
            Assert.Equal(AccountDeletionOutcome.Deleted, result.Outcome);
        }

        Assert.Equal(0, await CountAsync(leaving));
        Assert.Equal(1, await CountAsync(staying));
    }

    [Fact]
    public async Task ThePersonalDataExport_ListsTheRegistrationAsADevice_WithoutItsCredentials()
    {
        Assert.Equal("account.pushDevices", PersonalDataExportCatalog.Exported[typeof(RelayRegistrationEntity)]);
        Assert.DoesNotContain(typeof(RelayRegistrationEntity), PersonalDataExportCatalog.NotExported.Keys);

        var (phone, _) = await NewDeviceAsync();
        var dto = await RegisterAsync(phone);

        var export = await phone.GetStringAsync("/api/backup/export");

        var keyBytes = await _factory.WithDbAsync(db => db.RelayRegistrations.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.Ticket == dto.Ticket).Select(r => r.ContentKey).SingleAsync());
        foreach (var secret in new[] { dto.Ticket, dto.ContentKey, Convert.ToBase64String(keyBytes) })
            Assert.DoesNotContain(secret, export, StringComparison.Ordinal);
        Assert.DoesNotContain("relayRegistration", export, StringComparison.OrdinalIgnoreCase);
        // ... but the device is in the account's device list, by name, with the channel that says how it is reached.
        var devices = System.Text.Json.Nodes.JsonNode.Parse(export)!["account"]!["pushDevices"]!.AsArray();
        Assert.Contains(devices, d => (string?)d!["channel"] == PushDeviceExportDto.ChannelRelay && (string?)d["device"] == "Test iPhone");
    }

    [Fact]
    public async Task ThePersonalDataExport_ListsTheRelayDeviceDetails_ButNeitherTicketNorContentKey()
    {
        var (phone, _) = await NewDeviceAsync();
        var dto = await RegisterAsync(phone);

        var export = await phone.GetStringAsync("/api/backup/export");

        var devices = System.Text.Json.Nodes.JsonNode.Parse(export)!["account"]!["pushDevices"]!.AsArray();
        var device = Assert.Single(devices, d => (string?)d!["channel"] == PushDeviceExportDto.ChannelRelay)!;
        Assert.Equal("Test iPhone", (string?)device["device"]);
        Assert.Equal(dto.ContentKeyId, (string?)device["keyId"]);
        Assert.Equal(dto.DeviceRef, (string?)device["deviceRef"]);
        Assert.NotNull(device["createdAt"]);
        Assert.NotNull(device["updatedAt"]);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(dto.TicketExpiresAt).UtcDateTime,
            DateTime.SpecifyKind(device["ticketExpiresAt"]!.GetValue<DateTime>(), DateTimeKind.Utc));
        // The credentials stay out of the file: the entry has no field that could hold them.
        Assert.Null(device["ticket"]);
        Assert.Null(device["contentKey"]);
    }
}

/// <summary>Recovery login ends every earlier session of the account, so it has its own factory.</summary>
public class RelayRegistrationRecoveryLoginTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public RelayRegistrationRecoveryLoginTests(CustomWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task RecoveryLogin_RemovesTheRegistrationsOfEveryEarlierSession()
    {
        const int userId = 1;
        var codes = await _factory.WithServiceAsync<IAuthRecoveryService, RecoveryCodesResponseDto>(
            (recovery, _) => recovery.GenerateAsync(userId, sessionId: 1));
        var lostDevice = SessionTestHelpers.ClientWithSession(_factory, await SessionTestHelpers.IssueSessionAsync(_factory));
        Assert.Equal(HttpStatusCode.NoContent,
            (await lostDevice.PutAsJsonAsync("/api/push/relay-registration", RelayTestValues.NewDto())).StatusCode);
        Assert.Single(await _factory.WithDbAsync(db => db.RelayRegistrations.IgnoreQueryFilters().ToListAsync()));

        var login = await _factory.WithServiceAsync<IAuthRecoveryService, PasskeyCompleteResponseDto?>(
            (recovery, _) => recovery.RecoveryLoginAsync(codes.Codes[0]));

        Assert.NotNull(login);
        Assert.Empty(await _factory.WithDbAsync(db => db.RelayRegistrations.IgnoreQueryFilters().ToListAsync()));
    }
}

/// <summary>
/// Every value of a hand-over is checked against the relay contract (relay.v1) and refused as a
/// whole - never trimmed to fit. The clock is pinned, so the expiry bounds are exact.
/// </summary>
public class RelayRegistrationValidationTests : IClassFixture<CustomWebApplicationFactory>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private const int Session = 6100;
    private readonly CustomWebApplicationFactory _factory;

    public RelayRegistrationValidationTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static RelayRegistrationDto Valid()
    {
        var dto = RelayTestValues.NewDto();
        dto.TicketExpiresAt = Now.AddDays(30).ToUnixTimeSeconds();
        return dto;
    }

    private async Task<(ServiceResult Result, int Rows)> SetAsync(RelayRegistrationDto dto, int? session = Session)
    {
        await _factory.WithDbAsync(db => db.RelayRegistrations.IgnoreQueryFilters().ExecuteDeleteAsync());
        return await _factory.WithDbAsync(async db =>
        {
            var service = new RelayRegistrationService(db, new TestCurrentUserAccessor(), new FixedTimeProvider(Now));
            var result = await service.SetAsync(dto, session);
            return (result, await db.RelayRegistrations.IgnoreQueryFilters().CountAsync());
        });
    }

    private async Task AssertRefusedAsync(RelayRegistrationDto dto, string field)
    {
        var (result, rows) = await SetAsync(dto);
        Assert.Equal(ServiceOutcome.Invalid, result.Outcome);
        Assert.StartsWith(field, result.Error, StringComparison.Ordinal);
        Assert.Equal(0, rows);
        // The message is the 400 body: it must not carry any part of what was sent.
        foreach (var input in new[] { dto.Ticket, dto.ContentKey, dto.DeviceRef })
            if (input is { Length: >= 8 }) Assert.DoesNotContain(input, result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AValidHandOver_IsStored()
    {
        var (result, rows) = await SetAsync(Valid());
        Assert.Equal(ServiceOutcome.Success, result.Outcome);
        Assert.Equal(1, rows);
    }

    [Fact]
    public async Task WithoutASession_NothingIsStored()
    {
        var (result, rows) = await SetAsync(Valid(), session: null);
        Assert.Equal(ServiceOutcome.Unauthorized, result.Outcome);
        Assert.Equal(0, rows);
    }

    public static TheoryData<string> BadTickets() => new()
    {
        "",
        "t1",
        "t1.k1",
        "t1.k1.",                                             // no blob
        "t1..AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", // empty kid
        "t2.k1." + new string('A', 40),                       // another format version
        "T1.k1." + new string('A', 40),
        "t1.k.1." + new string('A', 40),                      // a dot in the kid: four parts
        "t1.aaaaaaaaaaaaaaaaa." + new string('A', 40),        // kid of 17 characters
        "t1.k$." + new string('A', 40),
        "t1.k1." + new string('A', 36),                       // 27 bytes: shorter than nonce + tag
        "t1.k1." + new string('A', 41),                       // no byte sequence has this length
        "t1.k1." + new string('A', 39) + "=",                 // padding
        "t1.k1." + new string('A', 39) + "+",
        "t1.k1." + new string('A', 39) + "/",
        "t1.k1." + new string('A', 20) + " " + new string('A', 19),
        "t1.k1." + new string('A', 20) + "\n" + new string('A', 19),
        "t1.k1." + new string('A', 37) + "AB",                // trailing bits not zero
        " t1.k1." + new string('A', 40),
    };

    [Theory]
    [MemberData(nameof(BadTickets))]
    public async Task ATicketOfTheWrongShape_IsRefused(string ticket)
    {
        var dto = Valid();
        dto.Ticket = ticket;
        await AssertRefusedAsync(dto, "Ticket ");
    }

    [Fact]
    public async Task ATicketLongerThan2048Characters_IsRefused_AndTheLongestAllowedIsStored()
    {
        var prefix = "t1.k1.";
        var longest = Valid();
        longest.Ticket = prefix + new string('A', 2048 - prefix.Length);
        var tooLong = Valid();
        tooLong.Ticket = longest.Ticket + "AAAA";

        Assert.Equal(ServiceOutcome.Success, (await SetAsync(longest)).Result.Outcome);
        await AssertRefusedAsync(tooLong, "Ticket ");
    }

    [Theory]
    [InlineData(0)]                    // exactly now: already expired (section 5: "exp at or before now")
    [InlineData(-1)]
    [InlineData(-86400)]
    [InlineData(30 * 86400 + 301)]     // beyond a ticket's lifetime plus the clock tolerance
    [InlineData(365 * 86400)]
    public async Task AnExpiryOutsideWhatTheRelayIssues_IsRefused(long secondsFromNow)
    {
        var dto = Valid();
        dto.TicketExpiresAt = Now.ToUnixTimeSeconds() + secondsFromNow;
        await AssertRefusedAsync(dto, "TicketExpiresAt ");
    }

    [Theory]
    [InlineData(long.MinValue)]
    [InlineData(0L)]
    [InlineData(long.MaxValue)]
    [InlineData(1795467000000L)]       // milliseconds instead of seconds
    public async Task AnAbsurdExpiry_IsRefused_WithoutAnException(long expiresAt)
    {
        var dto = Valid();
        dto.TicketExpiresAt = expiresAt;
        await AssertRefusedAsync(dto, "TicketExpiresAt ");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(30 * 86400 + 300)]
    public async Task AnExpiryAtTheEdges_IsAccepted(long secondsFromNow)
    {
        var dto = Valid();
        dto.TicketExpiresAt = Now.ToUnixTimeSeconds() + secondsFromNow;
        Assert.Equal(ServiceOutcome.Success, (await SetAsync(dto)).Result.Outcome);
    }

    public static TheoryData<string> BadKeys() => new()
    {
        "",
        RelayTestValues.B64(new byte[31]),
        RelayTestValues.B64(new byte[33]),
        RelayTestValues.B64(new byte[16]),
        Convert.ToBase64String(new byte[32]),                 // padded standard base64
        new string('A', 42) + "+",
        new string('A', 42) + "/",
        new string('A', 42) + "B",                            // 43 characters, trailing bits not zero
        new string('A', 21) + " " + new string('A', 21),
        new string('0', 64),                                  // hex of 32 bytes
    };

    [Theory]
    [MemberData(nameof(BadKeys))]
    public async Task AContentKeyThatIsNot32BytesOfStrictBase64Url_IsRefused(string key)
    {
        var dto = Valid();
        dto.ContentKey = key;
        await AssertRefusedAsync(dto, "ContentKey ");
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("dot.ted")]
    [InlineData("umläut")]
    [InlineData("slash/")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")] // 33 characters
    public async Task AKeyIdOutsideTheContractsSyntax_IsRefused(string keyId)
    {
        var dto = Valid();
        dto.ContentKeyId = keyId;
        await AssertRefusedAsync(dto, "ContentKeyId ");
    }

    [Theory]
    [InlineData("a")]
    [InlineData("Key_2026-12")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]  // 32 characters, the contract's maximum
    public async Task AKeyIdInsideTheContractsSyntax_IsAccepted(string keyId)
    {
        var dto = Valid();
        dto.ContentKeyId = keyId;
        Assert.Equal(ServiceOutcome.Success, (await SetAsync(dto)).Result.Outcome);
    }

    public static TheoryData<string> BadDeviceRefs() => new()
    {
        "",
        RelayTestValues.B64(new byte[31]),
        RelayTestValues.B64(new byte[33]),
        Convert.ToBase64String(new byte[32]),
        new string('A', 42) + "B",
    };

    [Theory]
    [MemberData(nameof(BadDeviceRefs))]
    public async Task ADeviceRefThatIsNot32BytesOfStrictBase64Url_IsRefused(string deviceRef)
    {
        var dto = Valid();
        dto.DeviceRef = deviceRef;
        await AssertRefusedAsync(dto, "DeviceRef ");
    }

    [Fact]
    public async Task ADeviceNameThatIsTooLongOrCarriesControlCharacters_IsRefused()
    {
        var tooLong = Valid();
        tooLong.DeviceName = new string('n', 101);
        var control = Valid();
        control.DeviceName = "iPhone\u0007";

        await AssertRefusedAsync(tooLong, "DeviceName ");
        await AssertRefusedAsync(control, "DeviceName ");
    }

    [Fact]
    public async Task ABlankDeviceName_IsStoredAsNone()
    {
        var dto = Valid();
        dto.DeviceName = "   ";

        Assert.Equal(ServiceOutcome.Success, (await SetAsync(dto)).Result.Outcome);
        Assert.Null(await _factory.WithDbAsync(db =>
            db.RelayRegistrations.IgnoreQueryFilters().Select(r => r.DeviceName).SingleAsync()));
    }
}

/// <summary>The contract's syntax rules on their own (no database).</summary>
public class RelayContractSyntaxTests
{
    [Fact]
    public void TheDecoder_RoundTripsEveryLengthRemainder()
    {
        for (var length = 32; length <= 34; length++)
        {
            var bytes = RandomNumberGenerator.GetBytes(length);
            var ticket = "t1.kid_-9." + RelayTestValues.B64(bytes);
            Assert.True(RelayContractSyntax.IsTicket(ticket));
        }
        var key = RandomNumberGenerator.GetBytes(32);
        Assert.True(RelayContractSyntax.TryDecodeContentKey(RelayTestValues.B64(key), out var decoded));
        Assert.Equal(key, decoded);
    }

    [Fact]
    public void Null_IsNeverValid()
    {
        Assert.False(RelayContractSyntax.IsTicket(null));
        Assert.False(RelayContractSyntax.IsContentKeyId(null));
        Assert.False(RelayContractSyntax.IsDeviceRef(null));
        Assert.False(RelayContractSyntax.TryDecodeContentKey(null, out _));
    }

    [Fact]
    public void NeitherTheEntityNorTheDto_ShowsASecretInToString()
    {
        var dto = RelayTestValues.NewDto();
        var row = RelayTestValues.NewRow(1, 1, DateTime.UtcNow);

        Assert.DoesNotContain(dto.Ticket, dto.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(dto.ContentKey, dto.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(row.Ticket, row.ToString(), StringComparison.Ordinal);
        // A record would print its members: both types must stay plain classes.
        Assert.Null(typeof(RelayRegistrationDto).GetMethod("<Clone>$"));
        Assert.Null(typeof(RelayRegistrationEntity).GetMethod("<Clone>$"));
    }
}

/// <summary>
/// Ticket and content key never reach a log: every entry the server writes at ANY level while a
/// registration is set, refused and removed is captured and searched.
/// </summary>
public class RelayRegistrationLogTests : IClassFixture<RelayRegistrationLogTests.CapturingFactory>
{
    public sealed class CapturingFactory : CustomWebApplicationFactory
    {
        public LogCapture Capture { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureLogging(logging =>
            {
                // A rule for this provider alone: it sees every category at every level, whatever
                // the application's own filters hide from the console.
                logging.AddFilter<LogCapture>(null, LogLevel.Trace);
                logging.AddProvider(Capture);
            });
        }
    }

    public sealed class LogCapture : ILoggerProvider
    {
        private readonly List<string> _entries = [];

        public IReadOnlyList<string> Entries
        {
            get { lock (_entries) return _entries.ToList(); }
        }

        public ILogger CreateLogger(string categoryName) => new Sink(this);

        public void Dispose() { }

        private sealed class Sink(LogCapture owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var properties = state is IEnumerable<KeyValuePair<string, object?>> pairs
                    ? string.Join(" ", pairs.Select(p => $"{p.Key}={p.Value}"))
                    : "";
                lock (owner._entries) owner._entries.Add($"{formatter(state, exception)} {properties} {exception}");
            }
        }
    }

    private readonly CapturingFactory _factory;

    public RelayRegistrationLogTests(CapturingFactory factory) => _factory = factory;

    [Fact]
    public async Task SettingRefusingAndRemovingARegistration_LogsNoTicketAndNoKey()
    {
        const string path = "/api/push/relay-registration";
        var client = _factory.CreateClient();
        var good = RelayTestValues.NewDto();
        var refused = RelayTestValues.NewDto();
        refused.ContentKeyId = "not valid";
        var malformed = RelayTestValues.NewDto();
        malformed.Ticket = "t9.k1." + RelayTestValues.B64(RandomNumberGenerator.GetBytes(90));

        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(path, good)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(path, refused)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(path, malformed)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(path)).StatusCode);

        var entries = _factory.Capture.Entries;
        Assert.Contains(entries, e => e.Contains("relay-registration", StringComparison.Ordinal)); // the capture works
        var secrets = new[] { good, refused, malformed }
            .SelectMany(d => new[] { d.Ticket, d.ContentKey, Convert.ToBase64String(Decode(d.ContentKey)), Convert.ToHexString(Decode(d.ContentKey)) });
        foreach (var secret in secrets)
            Assert.DoesNotContain(entries, e => e.Contains(secret, StringComparison.OrdinalIgnoreCase));
    }

    private static byte[] Decode(string b64Url)
    {
        Assert.True(RelayContractSyntax.TryDecodeContentKey(b64Url, out var bytes));
        return bytes;
    }
}

/// <summary>The migration on a fresh SQLite file: the table exists with exactly the two indexes,
/// and none of them covers a credential.</summary>
public class RelayRegistrationMigrationTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"studylife-relaymig-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        using (var poolProbe = new SqliteConnection($"Data Source={_dbPath}"))
            SqliteConnection.ClearPool(poolProbe);
        foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { File.Delete(f); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task AFreshDatabase_GetsTheTable_UniquePerUserAndSession_WithNoIndexOnACredential()
    {
        var options = new DbContextOptionsBuilder<StudyLifeDb>().UseSqlite($"Data Source={_dbPath}").Options;
        using var db = new StudyLifeDb(options, new TestCurrentUserAccessor());
        await db.Database.MigrateAsync();

        var indexes = await db.Database
            .SqlQueryRaw<string>("SELECT sql AS \"Value\" FROM sqlite_master WHERE type = 'index' AND tbl_name = 'RelayRegistrations' AND sql IS NOT NULL")
            .ToListAsync();
        Assert.Equal(2, indexes.Count);
        Assert.Contains(indexes, sql => sql.Contains("UNIQUE", StringComparison.Ordinal)
            && sql.Contains("\"AuthUserId\", \"AuthSessionId\"", StringComparison.Ordinal));
        Assert.All(indexes, sql =>
        {
            foreach (var column in new[] { "Ticket", "ContentKey", "DeviceRef" })
                Assert.DoesNotContain(column, sql, StringComparison.Ordinal);
        });

        db.RelayRegistrations.Add(RelayTestValues.NewRow(1, 77, DateTime.UtcNow.AddDays(30)));
        await db.SaveChangesAsync();
        db.RelayRegistrations.Add(RelayTestValues.NewRow(1, 77, DateTime.UtcNow.AddDays(30)));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }
}
