// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Server.Data;
using StudyLife.Server.Services;
using StudyLife.Server.Services.Outbound;
using StudyLife.Server.Services.Push;

namespace StudyLife.Server.Tests;

/// <summary>The dispatcher is the one place that picks the channel for a stored subscription row.
/// The Apple side is a fake port; the Web Push side is a real delivery without VAPID keys, which
/// always ends as a Web Push failure - so "ViaWebPush" proves a row reached Web Push, and a fake
/// that records nothing proves it never reached the Apple port.</summary>
public class PushDispatcherTests
{
    private const string Payload = "{\"title\":\"Hello\",\"body\":\"World\"}";

    private sealed class FakeApplePush(DeliveryOutcome outcome, bool available = true) : IAppleDevicePush
    {
        public List<(AppleDeviceTarget Target, PushAlert Alert)> Alerts { get; } = [];
        public bool IsAvailable => available;

        public Task<DeliveryOutcome> SendAlertAsync(AppleDeviceTarget target, PushAlert alert)
        {
            lock (Alerts) Alerts.Add((target, alert));
            return Task.FromResult(outcome);
        }

        public Task<DeliveryOutcome> UpdateLiveActivityAsync(LiveActivityTarget target, LiveActivityState state,
            DateTimeOffset staleAt, PushAlert? alert = null) => throw new NotSupportedException();

        public Task<DeliveryOutcome> EndLiveActivityAsync(LiveActivityTarget target, LiveActivityState state)
            => throw new NotSupportedException();
    }

    private static WebPushDelivery KeylessWebPush()
        => new(new VapidKeysHolder(), new UserSuppliedUrlHttpClient());

    private static PushSubscriptionEntity AppleRow(string? token = "device-token-1") => new()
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

    [Theory]
    [InlineData(DeliveryOutcome.Delivered, false)]
    [InlineData(DeliveryOutcome.TargetGone, true)]
    [InlineData(DeliveryOutcome.Failed, false)]
    public async Task AppleRow_OnlyAGoneTargetRemovesTheRow(DeliveryOutcome outcome, bool removed)
    {
        var apple = new FakeApplePush(outcome);
        using var web = KeylessWebPush();

        var result = await new PushDispatcher(apple).SendAsync(AppleRow(), Payload, web, CancellationToken.None);

        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(removed, result.RemoveSubscription);
        Assert.False(result.ViaWebPush);
        var sent = Assert.Single(apple.Alerts);
        Assert.Equal(new AppleDeviceTarget("device-token-1"), sent.Target);
        Assert.Equal(new PushAlert("Hello", "World"), sent.Alert);
    }

    [Fact]
    public async Task AppleRow_WithoutAvailableChannel_IsKeptAndNothingIsSent()
    {
        var apple = new FakeApplePush(DeliveryOutcome.TargetGone, available: false);
        using var web = KeylessWebPush();

        var result = await new PushDispatcher(apple).SendAsync(AppleRow(), Payload, web, CancellationToken.None);

        Assert.False(result.RemoveSubscription);
        Assert.False(result.ViaWebPush);
        Assert.Empty(apple.Alerts);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task AppleRow_WithoutToken_IsKeptAndNothingIsSent(string? token)
    {
        var apple = new FakeApplePush(DeliveryOutcome.TargetGone);
        using var web = KeylessWebPush();

        var result = await new PushDispatcher(apple).SendAsync(AppleRow(token), Payload, web, CancellationToken.None);

        Assert.False(result.RemoveSubscription);
        Assert.Empty(apple.Alerts);
    }

    [Fact]
    public async Task WebRow_GoesToWebPushAndNeverToTheApplePort()
    {
        var apple = new FakeApplePush(DeliveryOutcome.Delivered);
        using var web = KeylessWebPush();

        var result = await new PushDispatcher(apple).SendAsync(WebRow(), Payload, web, CancellationToken.None);

        Assert.True(result.ViaWebPush);
        Assert.Equal(DeliveryOutcome.Failed, result.Outcome); // no VAPID keys: the delivery itself failed
        Assert.IsType<InvalidOperationException>(result.WebPushError);
        Assert.False(result.RemoveSubscription);
        Assert.Empty(apple.Alerts);
    }

    [Fact]
    public async Task SendToAll_ReturnsOnlyTheRowsWhoseTargetIsGone()
    {
        var apple = new FakeApplePush(DeliveryOutcome.TargetGone);
        using var web = KeylessWebPush();
        var appleRow = AppleRow();

        var gone = await new PushDispatcher(apple)
            .SendToAllAsync([appleRow, WebRow()], Payload, web, CancellationToken.None);

        Assert.Same(appleRow, Assert.Single(gone));
        Assert.Single(apple.Alerts);
    }

    [Theory]
    [InlineData("{\"title\":\"T\",\"body\":\"B\"}", "T", "B")]
    [InlineData("{\"body\":\"B\"}", "StudyAtrium", "B")]
    [InlineData("not json", "StudyAtrium", "not json")]
    public void PushAlert_FromPayloadJson_KeepsTheWebPushPayloadSemantics(string json, string title, string body)
        => Assert.Equal(new PushAlert(title, body), PushAlert.FromPayloadJson(json));
}
