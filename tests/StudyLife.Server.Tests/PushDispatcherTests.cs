// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Server.Services.Outbound;
using StudyLife.Server.Services.Push;

namespace StudyLife.Server.Tests;

/// <summary>The dispatcher is the one place that picks the way for a stored subscription row.
/// The relay side is a fake port; the Web Push side is a real delivery without VAPID keys, which
/// always ends as a Web Push failure - so "ViaWebPush" proves a row reached Web Push, and a fake
/// that records nothing proves it never reached the relay.</summary>
public class PushDispatcherTests
{
    private const string Payload = "{\"title\":\"Hello\",\"body\":\"World\"}";

    private static WebPushDelivery KeylessWebPush()
        => new(new VapidKeysHolder(), new UserSuppliedUrlHttpClient());

    private static PushSubscriptionEntity LegacyApnsRow(string? token = "device-token-1") => new()
    {
        Id = 1,
        Channel = PushSubscriptionEntity.ChannelApns,
        ApnsToken = token,
    };

    private static PushSubscriptionEntity WebRow() => new()
    {
        Id = 2,
        Endpoint = "https://push.example.test/abc",
        P256dh = "p",
        Auth = "a",
    };

    /// <summary>The direct Apple way is gone: a row of it can never be served, whatever the relay
    /// is doing, so it is reported gone (the caller deletes it) and nothing is sent for it.</summary>
    [Theory]
    [InlineData("device-token-1", true)]
    [InlineData("device-token-1", false)]
    [InlineData(null, true)]
    [InlineData("", true)]
    public async Task LegacyApnsRow_IsReportedGone_AndNothingIsSent(string? token, bool relayAvailable)
    {
        var relay = new RecordingRelayPush(available: relayAvailable);
        using var web = KeylessWebPush();

        var result = await new PushDispatcher(relay).SendAsync(LegacyApnsRow(token), Payload, web, CancellationToken.None);

        Assert.Equal(DeliveryOutcome.TargetGone, result.Outcome);
        Assert.True(result.RemoveSubscription);
        Assert.False(result.ViaWebPush);
        Assert.Empty(relay.Alerts);
    }

    [Fact]
    public async Task WebRow_GoesToWebPushAndNeverToTheRelay()
    {
        var relay = new RecordingRelayPush();
        using var web = KeylessWebPush();

        var result = await new PushDispatcher(relay).SendAsync(WebRow(), Payload, web, CancellationToken.None);

        Assert.True(result.ViaWebPush);
        Assert.Equal(DeliveryOutcome.Failed, result.Outcome); // no VAPID keys: the delivery itself failed
        Assert.IsType<InvalidOperationException>(result.WebPushError);
        Assert.False(result.RemoveSubscription);
        Assert.Empty(relay.Alerts);
    }

    [Fact]
    public async Task SendToAll_ReturnsOnlyTheRowsWhoseTargetIsGone()
    {
        var relay = new RecordingRelayPush();
        using var web = KeylessWebPush();
        var strayRow = LegacyApnsRow();

        var gone = await new PushDispatcher(relay)
            .SendToAllAsync([strayRow, WebRow()], Payload, web, CancellationToken.None);

        Assert.Same(strayRow, Assert.Single(gone));
        Assert.Empty(relay.Alerts); // SendToAll serves rows only; relay registrations are the fan-out's
    }

    [Theory]
    [InlineData("{\"title\":\"T\",\"body\":\"B\"}", "T", "B")]
    [InlineData("{\"body\":\"B\"}", "StudyAtrium", "B")]
    [InlineData("not json", "StudyAtrium", "not json")]
    public void PushAlert_FromPayloadJson_KeepsTheWebPushPayloadSemantics(string json, string title, string body)
        => Assert.Equal(new PushAlert(title, body), PushAlert.FromPayloadJson(json));
}
