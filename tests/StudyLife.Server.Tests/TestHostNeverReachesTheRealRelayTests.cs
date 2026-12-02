// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using StudyLife.Server.Configuration;
using StudyLife.Server.Services;
using StudyLife.Server.Services.Push;

namespace StudyLife.Server.Tests;

/// <summary>
/// The push relay is on by default on every server, so the test suite has to keep it off on its
/// own: nothing in it may ever send a request to push.studyatrium.app. The shared test host sets
/// <c>PushRelay:Enabled=false</c> (CustomWebApplicationFactory), so no identity exists and the
/// production adapter builds no client; a test that needs a relay uses a fake port
/// (RecordingRelayPush) or the real adapter over a fake transport (RelayPushHarness), which never
/// touches the network either.
/// </summary>
public class TestHostNeverReachesTheRealRelayTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public TestHostNeverReachesTheRealRelayTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        factory.CreateClient(); // starts the host: Program.cs initialises the relay identity
    }

    [Fact]
    public void TheSharedTestHost_HasTheRelayOff_NoIdentityAndNothingToSendThrough()
    {
        Assert.False(_factory.Services.GetRequiredService<IOptions<PushRelayOptions>>().Value.Enabled);
        Assert.Null(_factory.Services.GetRequiredService<IPushRelayServerInfo>().Current);
        Assert.Null(_factory.Services.GetRequiredService<PushRelayIdentityProvider>().Identity);
        Assert.False(_factory.Services.GetRequiredService<IRelayDevicePush>().IsAvailable);
    }

    [Fact]
    public async Task WithTheRelayOff_EveryPushIsAnOutcomeWithoutAnyNetworkTraffic()
    {
        var relay = _factory.Services.GetRequiredService<IRelayDevicePush>();
        var target = new RelayDeviceTarget(RelayTestValues.NewTicket(), new byte[32], "k1");

        // No client is ever built without an identity: the answer is "not sent", not an exception
        // and not a connection attempt.
        Assert.Equal(DeliveryOutcome.Failed,
            await relay.SendAlertAsync(target, new PushAlert("t", "b"), CancellationToken.None));
    }

    [Fact]
    public void TheBuiltInRelayIsTheStudyAtriumOne()
    {
        // The only address and app id a server ever sends to; not configuration.
        Assert.Equal("studyatrium", PushRelayApp.AppId);
        Assert.Equal("https://push.studyatrium.app/", PushRelayApp.BaseAddress.AbsoluteUri);
    }
}
