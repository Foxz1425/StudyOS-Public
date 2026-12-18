// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using StudyLife.Server.Controllers;
using StudyLife.Server.Data;
using StudyLife.Server.Gaokao.CoreOnly.ReminderDevices;
using StudyLife.Server.Services;
using StudyLife.Shared;

namespace StudyLife.Server.Tests.CoreOnly.D7;

/// <summary>
/// D7 background-refresh credential: issued only from a real session, stored only as a hash,
/// readable only on the reminder snapshot (and its own revoke), revocable immediately and
/// isolated per account. No passkey session token is ever involved on the device path.
/// </summary>
public class ReminderDeviceAuthorizationTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static HttpClient DeviceClient(CustomWebApplicationFactory factory, string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Remove(AuthSessionService.TokenHeaderName);
        client.DefaultRequestHeaders.Add(ReminderDeviceContract.TokenHeaderName, token);
        return client;
    }

    private static async Task<ReminderDeviceRegistration> RegisterAsync(
        HttpClient sessionClient, string deviceKey, string label = "隔离测试机")
    {
        var response = await sessionClient.PostAsJsonAsync(
            ReminderDeviceController.RoutePrefix, new { deviceKey, label, platform = "android" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var registration = await response.Content.ReadFromJsonAsync<ReminderDeviceRegistration>(Json);
        Assert.NotNull(registration);
        return registration!;
    }

    [Fact]
    public async Task Device_token_is_scoped_to_one_account_and_only_the_snapshot_path()
    {
        using var factory = new CustomWebApplicationFactory();
        var session = factory.CreateClient();
        const string deviceKey = "d7-device-0000000000000001";
        var registration = await RegisterAsync(session, deviceKey);

        Assert.Equal(ReminderDeviceContract.Scope, registration.Scope);
        Assert.StartsWith("srd_", registration.Token);
        Assert.True(ReminderDeviceContract.IsValidTokenFormat(registration.Token));
        Assert.True(registration.ExpiresAtUtc > DateTimeOffset.UtcNow.AddDays(29));
        Assert.Null(registration.LastUsedAtUtc);

        // Only a hash is stored - never the plaintext bearer token.
        await factory.WithDbAsync(async db =>
        {
            var row = await db.ReminderDeviceAuthorizations.IgnoreQueryFilters()
                .SingleAsync(x => x.Id == registration.Id);
            Assert.NotEqual(registration.Token, row.TokenHash);
            Assert.Equal(ReminderDeviceContract.HashToken(registration.Token), row.TokenHash);
            Assert.Equal(64, row.TokenHash.Length);
            Assert.Equal(1, row.AuthUserId);
        });

        // Listing never leaks the token/verifier.
        var listResponse = await session.GetAsync(ReminderDeviceController.RoutePrefix);
        var listRaw = await listResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain(registration.Token, listRaw);
        Assert.DoesNotContain("tokenHash", listRaw, StringComparison.OrdinalIgnoreCase);
        var list = JsonSerializer.Deserialize<List<ReminderDeviceInfo>>(listRaw, Json)!;
        var listed = Assert.Single(list);
        Assert.Equal(registration.Id, listed.Id);
        Assert.True(listed.Active);
        Assert.Equal(ReminderDeviceContract.Scope, listed.Scope);

        // The device credential reads the reminder snapshot.
        var device = DeviceClient(factory, registration.Token);
        var snapshotResponse = await device.GetAsync(ReminderSyncController.SnapshotPath);
        Assert.Equal(HttpStatusCode.OK, snapshotResponse.StatusCode);
        var snapshot = await snapshotResponse.Content.ReadFromJsonAsync<ReminderScheduleSnapshotDto>(Json);
        Assert.Equal("account:1", snapshot!.AccountScope);
        Assert.True(snapshotResponse.Headers.TryGetValues(ReminderDeviceContract.ExpiresAtHeaderName, out var values));
        Assert.True(long.TryParse(values!.Single(), out var expiresMs));
        Assert.True(expiresMs > DateTimeOffset.UtcNow.AddDays(29).ToUnixTimeMilliseconds());

        // Every other credential-visible endpoint rejects this credential. (The auth handler
        // refuses the token on any path/method outside the two-item whitelist, so even endpoints
        // that accept API keys never see it.)
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await device.GetAsync("/api/class-clock/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await device.GetAsync(ReminderDeviceController.RoutePrefix)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await device.PostAsync(ReminderSyncController.SnapshotPath, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await device.GetAsync("/api/backup/export")).StatusCode);

        // Anonymous requests stay anonymous.
        var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Remove(AuthSessionService.TokenHeaderName);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync(ReminderSyncController.SnapshotPath)).StatusCode);

        // Last use and the sliding expiry are persisted.
        await factory.WithDbAsync(async db =>
        {
            var row = await db.ReminderDeviceAuthorizations.IgnoreQueryFilters()
                .SingleAsync(x => x.Id == registration.Id);
            Assert.NotNull(row.LastUsedAtUtc);
            Assert.True(row.ExpiresAtUtc > DateTime.UtcNow.AddSeconds(1));
        });
    }

    [Fact]
    public async Task Registration_rotates_the_token_and_session_revocation_takes_effect_immediately()
    {
        using var factory = new CustomWebApplicationFactory();
        var session = factory.CreateClient();
        const string deviceKey = "d7-device-0000000000000002";
        var first = await RegisterAsync(session, deviceKey);
        var firstClient = DeviceClient(factory, first.Token);
        Assert.Equal(HttpStatusCode.OK, (await firstClient.GetAsync(ReminderSyncController.SnapshotPath)).StatusCode);

        var second = await RegisterAsync(session, deviceKey);
        Assert.NotEqual(first.Token, second.Token);
        Assert.Equal(first.Id, second.Id); // same account+deviceKey rotates the one authorization
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await firstClient.GetAsync(ReminderSyncController.SnapshotPath)).StatusCode);
        var secondClient = DeviceClient(factory, second.Token);
        Assert.Equal(HttpStatusCode.OK, (await secondClient.GetAsync(ReminderSyncController.SnapshotPath)).StatusCode);

        // A short expiry is extended by a successful use; a past expiry is rejected.
        await factory.WithDbAsync(async db =>
        {
            var row = await db.ReminderDeviceAuthorizations.IgnoreQueryFilters().SingleAsync(x => x.Id == second.Id);
            row.ExpiresAtUtc = DateTime.UtcNow.AddHours(1);
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.OK, (await secondClient.GetAsync(ReminderSyncController.SnapshotPath)).StatusCode);
        await factory.WithDbAsync(async db =>
        {
            var row = await db.ReminderDeviceAuthorizations.IgnoreQueryFilters().SingleAsync(x => x.Id == second.Id);
            Assert.True(row.ExpiresAtUtc > DateTime.UtcNow.AddDays(29));
            row.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await secondClient.GetAsync(ReminderSyncController.SnapshotPath)).StatusCode);

        var third = await RegisterAsync(session, deviceKey);
        var thirdClient = DeviceClient(factory, third.Token);
        Assert.Equal(HttpStatusCode.OK, (await thirdClient.GetAsync(ReminderSyncController.SnapshotPath)).StatusCode);
        var revokeResponse = await session.DeleteAsync($"{ReminderDeviceController.RoutePrefix}/{third.Id}");
        Assert.Equal(HttpStatusCode.NoContent, revokeResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await thirdClient.GetAsync(ReminderSyncController.SnapshotPath)).StatusCode);
        // Revocation is idempotent and the row is retained for the audit list.
        Assert.Equal(HttpStatusCode.NoContent,
            (await session.DeleteAsync($"{ReminderDeviceController.RoutePrefix}/{third.Id}")).StatusCode);
        var list = (await session.GetFromJsonAsync<List<ReminderDeviceInfo>>(
            ReminderDeviceController.RoutePrefix, Json))!;
        var listed = Assert.Single(list);
        Assert.False(listed.Active);
        Assert.NotNull(listed.RevokedAtUtc);
        Assert.Equal(ReminderDeviceContract.UserRevokeReason, listed.RevokedReason);
    }

    [Fact]
    public async Task Device_can_only_self_revoke_and_other_accounts_cannot_manage_it()
    {
        using var factory = new CustomWebApplicationFactory();
        var firstSession = factory.CreateClient();
        const string deviceKey = "d7-device-0000000000000003";
        var first = await RegisterAsync(firstSession, deviceKey);

        var secondUserId = await factory.WithDbAsync(async db =>
        {
            var user = new AuthUserEntity { DisplayName = "D7 second user", CreatedAt = DateTime.UtcNow };
            db.AuthUsers.Add(user);
            await db.SaveChangesAsync();
            return user.Id;
        });
        var secondToken = await factory.WithDbAsync(async db =>
        {
            var issued = AuthSessionService.IssueSession(db, secondUserId, DateTime.UtcNow);
            await db.SaveChangesAsync();
            return issued;
        });
        var secondSession = factory.CreateClient();
        secondSession.DefaultRequestHeaders.Remove(AuthSessionService.TokenHeaderName);
        secondSession.DefaultRequestHeaders.Add(AuthSessionService.TokenHeaderName, secondToken);

        // Same client-generated device key under another account is a separate authorization.
        var secondRegistration = await RegisterAsync(secondSession, deviceKey);
        Assert.NotEqual(first.Id, secondRegistration.Id);
        var firstDevice = DeviceClient(factory, first.Token);
        var secondDevice = DeviceClient(factory, secondRegistration.Token);
        var firstSnap = await firstDevice.GetFromJsonAsync<ReminderScheduleSnapshotDto>(
            ReminderSyncController.SnapshotPath, Json);
        var secondSnap = await secondDevice.GetFromJsonAsync<ReminderScheduleSnapshotDto>(
            ReminderSyncController.SnapshotPath, Json);
        Assert.Equal("account:1", firstSnap!.AccountScope);
        Assert.Equal("account:" + secondUserId, secondSnap!.AccountScope);

        // Another account cannot delete or list the first account's authorization (the query
        // filter would hide it anyway; the HTTP result must not disclose it).
        Assert.Equal(HttpStatusCode.NotFound,
            (await secondSession.DeleteAsync($"{ReminderDeviceController.RoutePrefix}/{first.Id}")).StatusCode);
        var secondList = (await secondSession.GetFromJsonAsync<List<ReminderDeviceInfo>>(
            ReminderDeviceController.RoutePrefix, Json))!;
        Assert.Equal(secondRegistration.Id, Assert.Single(secondList).Id);
        Assert.Equal(HttpStatusCode.OK,
            (await firstDevice.GetAsync(ReminderSyncController.SnapshotPath)).StatusCode);

        // Device self-revocation is allowed; its token dies immediately.
        var self = await firstDevice.PostAsync("/api/reminder-sync/devices/current/revoke", null);
        Assert.Equal(HttpStatusCode.NoContent, self.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await firstDevice.GetAsync(ReminderSyncController.SnapshotPath)).StatusCode);
        // Self-revoke with a session credential is not the device branch.
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await firstSession.PostAsync("/api/reminder-sync/devices/current/revoke", null)).StatusCode);
        // The other account's authorization is unaffected.
        Assert.Equal(HttpStatusCode.OK,
            (await secondDevice.GetAsync(ReminderSyncController.SnapshotPath)).StatusCode);
    }

    [Fact]
    public async Task Registration_requires_a_session_and_valid_device_key()
    {
        using var factory = new CustomWebApplicationFactory();
        var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Remove(AuthSessionService.TokenHeaderName);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.PostAsJsonAsync(ReminderDeviceController.RoutePrefix,
                new { deviceKey = "d7-device-0000000000000004" })).StatusCode);

        var session = factory.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest,
            (await session.PostAsJsonAsync(ReminderDeviceController.RoutePrefix,
                new { deviceKey = "short" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await session.PostAsJsonAsync(ReminderDeviceController.RoutePrefix,
                new { deviceKey = new string('x', 101) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await session.PostAsJsonAsync(ReminderDeviceController.RoutePrefix,
                new { deviceKey = "contains spaces and $ymbols" })).StatusCode);
    }
}
